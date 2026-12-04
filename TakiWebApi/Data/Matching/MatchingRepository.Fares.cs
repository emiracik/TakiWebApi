using Microsoft.Data.SqlClient;
using TakiWebApi.Models;
using System.Data;

namespace TakiWebApi.Data;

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

    public async Task<decimal> CalculateEstimatedCostAsync(double distanceKm, double durationMinutes, string? vehicleType = null)
    {
        // KM bazlı hesap: açılış + (km * km ücreti); minimum ücretin altına inmez.
        var (opening, perKm, minimum) = GetFareRates(vehicleType);
        var totalCost = opening + ((decimal)distanceKm * perKm);

        if (totalCost < minimum) totalCost = minimum;

        return await Task.FromResult(Math.Round(totalCost, 2));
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
