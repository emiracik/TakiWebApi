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
    // Hizmet bölgesi + ülke bazlı komisyon (Services/ServiceAreaService.cs, Migrations/013).
    private IServiceAreaService Area => HttpContext.RequestServices.GetRequiredService<IServiceAreaService>();

    // Alış noktası panelde aktif bir bölgede değilse 422 { code: "out_of_service_area" }; değilse null.
    private async Task<ActionResult?> OutOfServiceAreaAsync(CreateMatchingRequest request) =>
        await Area.CanRequestAsync(request.PassengerID, request.PickupLatitude, request.PickupLongitude)
            ? null
            : UnprocessableEntity(new { code = "out_of_service_area", message = ServiceAreaService.OutOfAreaMessage });

    // Sürücü arama yarıçapı üst sınırı (km): panel SystemSettings 'Matching.MaxPickupKm', yoksa 10.
    // Uygulama maxDistance olarak 15 gönderiyor (Apple'daki sürüm dahil); istek alanı değişmeden
    // sunucuda kırpılır (Eren iş 48 ve 52). Talebe yazılan MaxDistance sürücü listesinde de kullanılır.
    private const string MaxPickupKmKey = "Matching.MaxPickupKm";

    private async Task ClampPickupRadiusAsync(CreateMatchingRequest request)
    {
        var max = (double)await HttpContext.RequestServices.GetRequiredService<ISystemSettings>()
            .GetDecimalAsync(MaxPickupKmKey, 10m);
        if (max <= 0) max = 10;
        request.MaxDistance = Math.Min(request.MaxDistance is double d && d > 0 ? d : max, max);
    }

    /// <summary>
    /// Sürücünün "yeni talep" bildirimi (yeni tasarım):
    /// başlık "Sultanahmet → Nişantaşı", gövde "₺460 · Sana 1,2 km · 8,1 km".
    /// </summary>
    private static (string Title, string Body) NewRequestNotificationText(
        CreateMatchingRequest request, MatchingResponse result)
    {
        static string Short(string address)
        {
            var first = (address ?? "").Split(',')[0].Trim();
            return first.Length > 28 ? first[..27] + "…" : first;
        }

        var tr = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
        var pickup = Short(request.PickupAddress);
        var dropoff = Short(request.DropoffAddress);
        var title = pickup.Length > 0 && dropoff.Length > 0 ? $"{pickup} → {dropoff}" : "Yeni yolculuk talebi";

        // Yolculuk mesafesi: kuş uçuşu × 1,3 (uygulamadaki tahminle aynı).
        double tripKm = 0;
        if (request.PickupLatitude != 0 && request.DropoffLatitude != 0)
        {
            const double r = 6371.0;
            double Rad(double d) => d * Math.PI / 180;
            var dLat = Rad(request.DropoffLatitude - request.PickupLatitude);
            var dLng = Rad(request.DropoffLongitude - request.PickupLongitude);
            var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                    Math.Cos(Rad(request.PickupLatitude)) * Math.Cos(Rad(request.DropoffLatitude)) *
                    Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
            tripKm = r * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a)) * 1.3;
        }

        var parts = new List<string>();
        if (result.EstimatedCost is decimal cost && cost > 0)
            parts.Add(result.CurrencyCode is null or "TRY"
                ? "₺" + Math.Round(cost).ToString("N0", tr)
                : Math.Round(cost).ToString("N0", tr) + " " + result.CurrencyCode);
        if (result.Distance is double toPickup && toPickup > 0)
            parts.Add($"Sana {toPickup.ToString("0.0", tr)} km");
        if (tripKm > 0)
            parts.Add($"{tripKm.ToString("0.0", tr)} km");
        var body = parts.Count > 0 ? string.Join(" · ", parts) : $"{request.PickupAddress} → {request.DropoffAddress}";
        return (title, body);
    }

    /// <summary>
    /// Otomatik en iyi eşleştirmeyi yapar
    /// </summary>
    [HttpPost("find-best-match")]
    public async Task<ActionResult<MatchingResponse>> FindBestMatch([FromBody] CreateMatchingRequest request)
    {
        try
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }
            if (!User.IsPassenger(request.PassengerID))
            {
                return Forbid();
            }
            if (await OutOfServiceAreaAsync(request) is ActionResult outOfArea)
            {
                return outOfArea;
            }
            await ClampPickupRadiusAsync(request);

            _logger.LogInformation($"Finding best match for passenger {request.PassengerID}");

            if (!string.IsNullOrWhiteSpace(request.PromoCode))
            {
                var promo = await _promotions.GetValidByCodeAsync(request.PromoCode);
                if (promo == null || (promo.TargetUserID is int target && target != request.PassengerID))
                {
                    return BadRequest("Promosyon kodu geçersiz veya süresi dolmuş.");
                }
                if (await _promotions.HasUserUsedAsync(promo.PromotionID, request.PassengerID))
                {
                    return BadRequest("Bu promosyon kodunu daha önce kullandın.");
                }
                request.AppliedPromotion = promo;
            }

            var matchingResult = await _matchingRepository.FindBestMatchAsync(request);
            
            if (matchingResult == null)
            {
                return NotFound("Uygun sürücü bulunamadı.");
            }

            if (request.AppliedPromotion is Promotion applied && matchingResult.Discount is decimal discount)
            {
                await _promotions.RecordUsageAsync(applied.PromotionID, request.PassengerID,
                    matchingResult.MatchingRequestID, discount);
            }

            if (matchingResult.DriverID is int bestDriverId)
            {
                var (title, body) = NewRequestNotificationText(request, matchingResult);
                _push.Notify(bestDriverId, "driver", title, body,
                    new Dictionary<string, string>
                    {
                        ["type"] = "new_request",
                        ["requestId"] = matchingResult.MatchingRequestID.ToString()
                    });
            }
            _realtime.ToDrivers("pending_changed");

            return Ok(matchingResult);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in auto matching");
            return StatusCode(500, "Otomatik eşleştirme sırasında bir hata oluştu.");
        }
    }

    /// <summary>
    /// Manuel eşleştirme talebi oluşturur
    /// </summary>
    [HttpPost("create-request")]
    public async Task<ActionResult<MatchingResponse>> CreateMatchingRequest([FromBody] CreateMatchingRequest request)
    {
        try
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (!User.IsPassenger(request.PassengerID))
            {
                return Forbid();
            }
            if (await OutOfServiceAreaAsync(request) is ActionResult outOfArea)
            {
                return outOfArea;
            }
            await ClampPickupRadiusAsync(request);

            // Gerçek yol mesafesi (duraklar dahil)
            var route = await _matchingRepository.EstimateRouteAsync(request);
            var tripDistance = route.DistanceKm;
            var estimatedDuration = route.DurationMinutes;
            var quote = await _matchingRepository.FareQuoteAsync(tripDistance, request.VehicleType,
                request.PickupLatitude, request.PickupLongitude);
            var isCustomOffer = request.OfferedFare.HasValue && request.OfferedFare.Value > 0;
            var estimatedCost = isCustomOffer ? request.OfferedFare!.Value : quote.Amount;

            var matchingRequest = new MatchingRequest
            {
                PassengerID = request.PassengerID,
                PickupAddress = request.PickupAddress,
                DropoffAddress = request.DropoffAddress,
                PickupLatitude = request.PickupLatitude,
                PickupLongitude = request.PickupLongitude,
                DropoffLatitude = request.DropoffLatitude,
                DropoffLongitude = request.DropoffLongitude,
                EstimatedCost = estimatedCost,
                EstimatedDistance = tripDistance,
                EstimatedDuration = estimatedDuration,
                MaxWaitTime = request.MaxWaitTime,
                MinRating = request.MinRating,
                MaxDistance = request.MaxDistance,
                Notes = request.Notes,
                Status = MatchingStatus.Pending,
                ExpiryTime = DateTime.UtcNow.AddMinutes(request.MaxWaitTime ?? 15),
                VehicleClass = MatchingRepository.VehicleClassOf(request.VehicleType),
                CurrencyCode = quote.Currency,
            };

            var createdRequest = await _matchingRepository.CreateMatchingRequestAsync(matchingRequest);
            _realtime.ToDrivers("pending_changed");

            var response = new MatchingResponse
            {
                MatchingRequestID = createdRequest.MatchingRequestID,
                Status = MatchingStatus.Pending,
                EstimatedCost = estimatedCost,
                CurrencyCode = quote.Currency,
                Distance = tripDistance,
                RequestTime = createdRequest.RequestTime,
                Message = "Eşleştirme talebi başarıyla oluşturuldu."
            };

            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating matching request");
            return StatusCode(500, "Eşleştirme talebi oluşturulurken bir hata oluştu.");
        }
    }
}
