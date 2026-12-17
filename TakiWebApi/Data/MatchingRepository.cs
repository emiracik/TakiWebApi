using Microsoft.Data.SqlClient;
using TakiWebApi.Models;
using System.Data;

namespace TakiWebApi.Data;

public partial class MatchingRepository : IMatchingRepository
{
    private readonly string _connectionString;
    private readonly IDriverRatingRepository _driverRatingRepository;

    private readonly TakiWebApi.Services.IRouteService _routes;

    public MatchingRepository(IConfiguration configuration, IDriverRatingRepository driverRatingRepository,
        TakiWebApi.Services.IRouteService routes)
    {
        _routes = routes;
        _connectionString = configuration.GetConnectionString("DefaultConnection") 
            ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
        _driverRatingRepository = driverRatingRepository;
    }

    // Ücret tarifesi — Temmuz 2026 UKOME kararı, İstanbul taksi segmentleri.
    // Tamamen KM bazlı: taksimetre açılışı + (km * km ücreti), indi-bindi
    // (minimum) ücretin altına inmez. Tek yerden ayarlanır.
    // "economy" (Sarı Taksi) varsayılan/eski davranışla geriye dönük uyumlu.
    public const decimal OpeningFare = 71.94m;   // açılış — Sarı Taksi (TL)
    public const decimal PerKmRate = 47.92m;     // km başına — Sarı Taksi (TL)
    public const decimal MinimumFare = 230.00m;  // minimum — Sarı Taksi (TL)

    private static MatchingRequest MapMatchingRequestFromReader(SqlDataReader reader)
    {
        return new MatchingRequest
        {
            MatchingRequestID = reader.GetInt32("MatchingRequestID"),
            PassengerID = reader.GetInt32("PassengerID"),
            DriverID = reader.IsDBNull("DriverID") ? null : reader.GetInt32("DriverID"),
            PickupAddress = reader.GetString("PickupAddress"),
            DropoffAddress = reader.GetString("DropoffAddress"),
            PickupLatitude = reader.GetDouble("PickupLatitude"),
            PickupLongitude = reader.GetDouble("PickupLongitude"),
            DropoffLatitude = reader.GetDouble("DropoffLatitude"),
            DropoffLongitude = reader.GetDouble("DropoffLongitude"),
            EstimatedCost = reader.IsDBNull("EstimatedCost") ? null : reader.GetDecimal("EstimatedCost"),
            EstimatedDistance = reader.IsDBNull("EstimatedDistance") ? null : reader.GetDouble("EstimatedDistance"),
            EstimatedDuration = reader.IsDBNull("EstimatedDuration") ? null : reader.GetInt32("EstimatedDuration"),
            Status = (MatchingStatus)reader.GetInt32("Status"),
            RequestTime = reader.GetDateTime("RequestTime"),
            AcceptedTime = reader.IsDBNull("AcceptedTime") ? null : reader.GetDateTime("AcceptedTime"),
            ExpiryTime = reader.IsDBNull("ExpiryTime") ? null : reader.GetDateTime("ExpiryTime"),
            Notes = reader.IsDBNull("Notes") ? null : reader.GetString("Notes"),
            MaxWaitTime = reader.IsDBNull("MaxWaitTime") ? null : reader.GetDouble("MaxWaitTime"),
            MinRating = reader.IsDBNull("MinRating") ? null : reader.GetDouble("MinRating"),
            MaxDistance = reader.IsDBNull("MaxDistance") ? null : reader.GetDouble("MaxDistance"),
            CreatedBy = reader.IsDBNull("CreatedBy") ? null : reader.GetInt32("CreatedBy"),
            CreatedDate = reader.GetDateTime("CreatedDate"),
            UpdatedBy = reader.IsDBNull("UpdatedBy") ? null : reader.GetInt32("UpdatedBy"),
            UpdatedDate = reader.IsDBNull("UpdatedDate") ? null : reader.GetDateTime("UpdatedDate"),
            DeletedBy = reader.IsDBNull("DeletedBy") ? null : reader.GetInt32("DeletedBy"),
            DeletedDate = reader.IsDBNull("DeletedDate") ? null : reader.GetDateTime("DeletedDate"),
            IsDeleted = reader.GetBoolean("IsDeleted"),
            VehicleClass = OptionalString(reader, "VehicleClass") ?? "economy",
            CurrencyCode = OptionalString(reader, "CurrencyCode") ?? "TRY",
        };
    }

    // Sütun seçilmediyse ya da NULL ise null (Migrations/017 öncesi sorgular için güvenli).
    private static string? OptionalString(SqlDataReader reader, string column)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (string.Equals(reader.GetName(i), column, StringComparison.OrdinalIgnoreCase))
                return reader.IsDBNull(i) ? null : reader.GetString(i).Trim();
        }
        return null;
    }

    private static DriverLocation MapDriverLocationFromReader(SqlDataReader reader)
    {
        return new DriverLocation
        {
            LocationID = reader.GetInt32("LocationID"),
            DriverID = reader.GetInt32("DriverID"),
            Latitude = reader.GetDouble("Latitude"),
            Longitude = reader.GetDouble("Longitude"),
            IsAvailable = reader.GetBoolean("IsAvailable"),
            CurrentAddress = reader.IsDBNull("CurrentAddress") ? null : reader.GetString("CurrentAddress"),
            LocationTime = reader.GetDateTime("LocationTime"),
            Speed = reader.IsDBNull("Speed") ? null : reader.GetDouble("Speed"),
            Heading = reader.IsDBNull("Heading") ? null : reader.GetDouble("Heading"),
            IsOnline = reader.GetBoolean("IsOnline"),
            CreatedDate = reader.GetDateTime("CreatedDate"),
            UpdatedDate = reader.IsDBNull("UpdatedDate") ? null : reader.GetDateTime("UpdatedDate")
        };
    }
}