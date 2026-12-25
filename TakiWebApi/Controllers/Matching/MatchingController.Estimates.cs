using TakiWebApi.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using TakiWebApi.Data;
using TakiWebApi.Services;
using TakiWebApi.Models;
using System.ComponentModel.DataAnnotations;

namespace TakiWebApi.Controllers;

public partial class MatchingController
{
    public class FareEstimateRequest
    {
        public double PickupLatitude { get; set; }
        public double PickupLongitude { get; set; }
        public double DropoffLatitude { get; set; }
        public double DropoffLongitude { get; set; }
        public List<StopPoint>? Stops { get; set; }
    }

    /// <summary>
    /// Talep oluşturmadan önce ücret önizlemesi: gerçek yol mesafesi, süre ve
    /// her araç sınıfının ücreti. Talepte aynı hesap kullanılır.
    /// </summary>
    [HttpPost("estimate")]
    public async Task<IActionResult> EstimateFare([FromBody] FareEstimateRequest req)
    {
        var route = await _matchingRepository.EstimateRouteAsync(new CreateMatchingRequest
        {
            PickupLatitude = req.PickupLatitude,
            PickupLongitude = req.PickupLongitude,
            DropoffLatitude = req.DropoffLatitude,
            DropoffLongitude = req.DropoffLongitude,
            Stops = req.Stops,
        });
        // Her sınıfın ücreti ve para birimi (bölge tarifesi; yoksa sabit TRY). currencyCode: ekonomi
        // sınıfınınki — uygulama bölgenin para birimi olarak kullanır.
        var fares = new Dictionary<string, decimal>();
        var currencies = new Dictionary<string, string>();
        foreach (var type in new[] { "economy", "comfort", "premium" })
        {
            var quote = await _matchingRepository.FareQuoteAsync(route.DistanceKm, type, req.PickupLatitude, req.PickupLongitude);
            fares[type] = quote.Amount;
            currencies[type] = quote.Currency;
        }
        // unavailable (yeni, isteğe bağlı — iş 61): bölgenin yerel para biriminde yayımlı tarifesi
        // olmayan sınıflar (ücretleri TRY sabitlerinden çıkıyor, ör. Bakü'de ₺350). Yeni uygulama bu
        // sınıflarda fiyat göstermez ve seçtirmez. fares/currencies/currencyCode eskisi gibi (iş 52).
        var unavailable = new List<string>();
        try
        {
            var zone = await Area.ZoneAtAsync(req.PickupLatitude, req.PickupLongitude);
            if (zone != null)
                unavailable.AddRange(currencies.Where(c => c.Value != zone.CountryCurrency).Select(c => c.Key));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ücret önizlemesinde bölge okunamadı; tüm sınıflar açık bırakıldı.");
        }
        return Ok(new
        {
            distanceKm = route.DistanceKm,
            durationMinutes = route.DurationMinutes,
            isRoadDistance = route.IsRoadDistance,
            fares,
            currencies,
            currencyCode = currencies["economy"],
            unavailable,
        });
    }

    /// <summary>
    /// Haritadan seçilen nokta araçla ulaşılabilir mi: en yakın araç yolu 150 m'den uzaksa
    /// (deniz, göl, yolsuz alan) reachable=false. Rota servisine ulaşılamazsa engellemez
    /// (reachable=true, distanceMeters=null). Yeni uç; mevcut uçlar değişmedi (iş 52).
    /// </summary>
    [HttpGet("reachable")]
    public async Task<IActionResult> Reachable([FromQuery, Required] double latitude, [FromQuery, Required] double longitude,
        [FromServices] IRouteService routes)
    {
        const double maxMeters = 150;
        var road = await routes.NearestRoadAsync(latitude, longitude);
        if (road == null)
        {
            return Ok(new { reachable = true, distanceMeters = (double?)null, roadLatitude = (double?)null, roadLongitude = (double?)null });
        }
        return Ok(new
        {
            reachable = road.DistanceMeters <= maxMeters,
            distanceMeters = (double?)Math.Round(road.DistanceMeters),
            roadLatitude = (double?)road.Latitude,
            roadLongitude = (double?)road.Longitude,
        });
    }

    /// <summary>
    /// Hizmet bölgesi bilgisi (Eren iş 53, 55, 56): alış noktası aktif bir bölgede mi, bölgenin
    /// kimliği ve ücretlerin para birimi. Varış noktası verilirse aynı bölgede mi (sameZone).
    /// Sürücü araması ya da talep başlatmaz; çağrıdaki kuralla (ZoneMatchSql + muafiyet) aynıdır.
    /// Yeni uç; mevcut çağrı ve ücret uçları bölge bilgisi istemez (iş 52).
    /// currencyCode: ücret önizlemesinin göstereceği para birimi (yayımlı tarife; yoksa TRY).
    /// tariffMissing: bölgenin yerel para birimi TRY değil ama yayımlı tarife yok (ücret TRY sabitleriyle çıkar).
    /// </summary>
    [HttpGet("coverage")]
    public async Task<IActionResult> Coverage([FromQuery, Required] double latitude, [FromQuery, Required] double longitude,
        [FromQuery] double? dropoffLatitude = null, [FromQuery] double? dropoffLongitude = null)
    {
        try
        {
            var zone = await Area.ZoneAtAsync(latitude, longitude);
            var exempt = zone == null && !User.IsAnyDriver() && User.CallerId() is int uid && await Area.IsExemptAsync(uid);
            object? dropoff = null;
            if (dropoffLatitude is double dLat && dropoffLongitude is double dLng)
            {
                var dz = await Area.ZoneAtAsync(dLat, dLng);
                dropoff = new
                {
                    inService = dz != null,
                    zoneId = dz?.ZoneId,
                    zoneName = dz?.Name,
                    // Muaf hesap bölge dışından çağırıyorsa hedef kısıtlanmaz.
                    sameZone = zone == null ? exempt : dz?.ZoneId == zone.ZoneId,
                };
            }
            return Ok(new
            {
                inService = zone != null || exempt,
                zoneId = zone?.ZoneId,
                zoneName = zone?.Name,
                countryCode = zone?.CountryCode,
                currencyCode = zone?.TariffCurrency ?? "TRY",
                countryCurrency = zone?.CountryCurrency,
                tariffMissing = zone != null && zone.TariffCurrency == null && zone.CountryCurrency != "TRY",
                dropoff,
            });
        }
        catch (Exception ex)
        {
            // Uygulama bu yanıtta kullanıcıyı engellemez (çağrıdaki kontrol yine çalışır).
            _logger.LogError(ex, "Kapsama kontrolü başarısız ({Lat}, {Lng})", latitude, longitude);
            return StatusCode(503, new { code = "coverage_unavailable" });
        }
    }

    /// <summary>
    /// İki nokta arasındaki mesafeyi hesaplar
    /// </summary>
    [HttpGet("calculate-distance")]
    public async Task<ActionResult<double>> CalculateDistance(
        [FromQuery, Required] double lat1,
        [FromQuery, Required] double lng1,
        [FromQuery, Required] double lat2,
        [FromQuery, Required] double lng2)
    {
        try
        {
            var distance = await _matchingRepository.CalculateDistanceAsync(lat1, lng1, lat2, lng2);
            return Ok(Math.Round(distance, 2));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calculating distance");
            return StatusCode(500, "Mesafe hesaplanırken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Tahmini varış süresini hesaplar
    /// </summary>
    [HttpGet("estimate-arrival")]
    public async Task<ActionResult<int>> EstimateArrivalTime(
        [FromQuery, Required] double distanceKm,
        [FromQuery] double avgSpeed = 30.0)
    {
        try
        {
            var estimatedTime = await _matchingRepository.EstimateArrivalTimeAsync(distanceKm, avgSpeed);
            return Ok(estimatedTime);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error estimating arrival time");
            return StatusCode(500, "Varış süresi hesaplanırken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Yolculuk maliyetini hesaplar
    /// </summary>
    [HttpGet("calculate-cost")]
    public async Task<ActionResult<decimal>> CalculateCost(
        [FromQuery, Required] double distanceKm,
        [FromQuery, Required] double durationMinutes,
        [FromQuery] string? vehicleType = null)
    {
        try
        {
            var cost = await _matchingRepository.CalculateEstimatedCostAsync(distanceKm, durationMinutes, vehicleType);
            return Ok(cost);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error calculating cost");
            return StatusCode(500, "Maliyet hesaplanırken bir hata oluştu.");
        }
    }

    private static string GetStatusMessage(MatchingStatus status)
    {
        return status switch
        {
            MatchingStatus.Pending => "Talep beklemede",
            MatchingStatus.Accepted => "Talep kabul edildi",
            MatchingStatus.Rejected => "Talep reddedildi",
            MatchingStatus.Cancelled => "Talep iptal edildi",
            MatchingStatus.Expired => "Talep süresi doldu",
            MatchingStatus.CounterOffered => "Sürücü karşı teklif verdi",
            _ => "Bilinmeyen durum"
        };
    }
}
