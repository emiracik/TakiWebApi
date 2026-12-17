using Microsoft.Data.SqlClient;
using TakiWebApi.Models;
using System.Data;

namespace TakiWebApi.Data;

/// Ücret ve para birimi (ISO 4217, ör. TRY / AZN).
public record FareQuote(decimal Amount, string Currency);

public partial class MatchingRepository
{
    /// <summary>
    /// Araç sınıfına göre (açılış, km ücreti, minimum ücret) tarifesini döner.
    /// Bilinmeyen/boş değer için Sarı Taksi (economy) tarifesi kullanılır.
    /// </summary>
    public static (decimal Opening, decimal PerKm, decimal Minimum) GetFareRates(string? vehicleType)
    {
        return (vehicleType ?? "").Trim().ToLowerInvariant() switch
        {
            "comfort" or "konfor" or "turkuaz" => (82.73m, 55.10m, 264.50m),
            "premium" or "vip" or "luxury" or "lux" or "siyah" => (122.30m, 81.46m, 391.00m),
            _ => (OpeningFare, PerKmRate, MinimumFare), // "economy" / "normal" / bilinmeyen
        };
    }

    /// Araç sınıfı adı → panel FareTariffs.VehicleClass (economy / comfort / premium).
    public static string VehicleClassOf(string? vehicleType) =>
        (vehicleType ?? "").Trim().ToLowerInvariant() switch
        {
            "comfort" or "konfor" or "turkuaz" => "comfort",
            "premium" or "vip" or "luxury" or "lux" or "siyah" => "premium",
            _ => "economy",
        };

    public async Task<decimal> CalculateEstimatedCostAsync(double distanceKm, double durationMinutes, string? vehicleType = null,
        double? pickupLatitude = null, double? pickupLongitude = null) =>
        (await FareQuoteAsync(distanceKm, vehicleType, pickupLatitude, pickupLongitude)).Amount;

    /// <summary>
    /// Ücret + para birimi. Tarife: alış noktasının bölgesinde bu sınıf için panelde yayımlanmış ve şu
    /// an geçerli tarife (madde 38) — para birimi tarifeninki; yoksa koddaki sabitler (TRY). KM bazlı:
    /// açılış + km × km ücreti, minimum altına inmez. Yuvarlama panelle aynı: 2 hane, yarım yukarı.
    /// </summary>
    public async Task<FareQuote> FareQuoteAsync(double distanceKm, string? vehicleType,
        double? pickupLatitude, double? pickupLongitude)
    {
        var tariff = pickupLatitude is double lat && pickupLongitude is double lng
            ? await PublishedTariffAsync(lat, lng, VehicleClassOf(vehicleType))
            : null;
        var (opening, perKm, minimum) = tariff is { } t ? (t.Opening, t.PerKm, t.Minimum) : GetFareRates(vehicleType);
        var totalCost = opening + ((decimal)distanceKm * perKm);

        if (totalCost < minimum) totalCost = minimum;

        return new FareQuote(Math.Round(totalCost, 2, MidpointRounding.AwayFromZero), tariff?.Currency ?? "TRY");
    }

    // Noktayı kapsayan bölgelerden (yerel önce) bu sınıf için yayımlanmış, geçerli tarifesi olan ilki.
    private async Task<(decimal Opening, decimal PerKm, decimal Minimum, string Currency)?> PublishedTariffAsync(
        double lat, double lng, string vehicleClass)
    {
        try
        {
            using var connection = new SqlConnection(_connectionString);
            using var command = new SqlCommand(
                "SELECT TOP 1 t.OpeningFare, t.PerKmRate, t.MinimumFare, t.CurrencyCode FROM FareTariffs t JOIN FareZones z ON z.ZoneId = t.ZoneId " +
                "WHERE t.VehicleClass = @VC AND t.Status = 'Published' " +
                "AND t.ValidFromUtc <= SYSUTCDATETIME() AND (t.ValidToUtc IS NULL OR t.ValidToUtc > SYSUTCDATETIME()) " +
                "AND " + TakiWebApi.Services.ServiceAreaService.ZoneMatchSql + " " +
                "ORDER BY " + TakiWebApi.Services.ServiceAreaService.ZoneOrderSql + ", t.ValidFromUtc DESC, t.Version DESC",
                connection);
            command.Parameters.AddWithValue("@VC", vehicleClass);
            command.Parameters.AddWithValue("@Lat", lat);
            command.Parameters.AddWithValue("@Lng", lng);
            await connection.OpenAsync();
            using var r = await command.ExecuteReaderAsync();
            if (await r.ReadAsync())
                return (r.GetDecimal(0), r.GetDecimal(1), r.GetDecimal(2), r.GetString(3).Trim());
        }
        catch (SqlException)
        {
            // Tarife okunamadı: sabitlerle devam (ücret önizlemesi ve çağrı durmasın).
        }
        return null;
    }

    /// <summary>Talebin alış → duraklar → varış rotası (ücret bu mesafeyle hesaplanır).</summary>
    public Task<TakiWebApi.Services.RouteEstimate> EstimateRouteAsync(CreateMatchingRequest request)
    {
        var points = new List<TakiWebApi.Services.RoutePoint> { new(request.PickupLatitude, request.PickupLongitude) };
        points.AddRange((request.Stops ?? new List<StopPoint>()).Take(2).Select(s => new TakiWebApi.Services.RoutePoint(s.Latitude, s.Longitude)));
        points.Add(new(request.DropoffLatitude, request.DropoffLongitude));
        return _routes.EstimateAsync(points);
    }

    public async Task<double> CalculateDistanceAsync(double lat1, double lng1, double lat2, double lng2)
    {
        // Haversine formula for distance calculation
        const double earthRadius = 6371; // km

        var dLat = ToRadians(lat2 - lat1);
        var dLng = ToRadians(lng2 - lng1);

        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(ToRadians(lat1)) * Math.Cos(ToRadians(lat2)) *
                Math.Sin(dLng / 2) * Math.Sin(dLng / 2);

        var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
        var distance = earthRadius * c;

        return await Task.FromResult(distance);
    }

    public async Task<int> EstimateArrivalTimeAsync(double distanceKm, double avgSpeed = 30.0)
    {
        var timeInHours = distanceKm / avgSpeed;
        var timeInMinutes = timeInHours * 60;
        
        return await Task.FromResult((int)Math.Ceiling(timeInMinutes));
    }

    private static double ToRadians(double degrees)
    {
        return degrees * (Math.PI / 180);
    }
}
