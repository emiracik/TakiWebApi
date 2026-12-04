using Microsoft.Data.SqlClient;
using TakiWebApi.Models;
using System.Data;

namespace TakiWebApi.Data;

public partial class MatchingRepository
{
    public async Task UpdateDriverLocationAsync(int driverId, UpdateDriverLocationRequest locationRequest)
    {
        const string sql = @"
            MERGE DriverLocations AS target
            USING (SELECT @DriverID as DriverID) AS source
            ON target.DriverID = source.DriverID
            WHEN MATCHED THEN
                UPDATE SET 
                    Latitude = @Latitude,
                    Longitude = @Longitude,
                    IsAvailable = @IsAvailable,
                    CurrentAddress = @CurrentAddress,
                    LocationTime = @LocationTime,
                    Speed = @Speed,
                    Heading = @Heading,
                    IsOnline = 1,
                    UpdatedDate = @UpdatedDate
            WHEN NOT MATCHED THEN
                INSERT (DriverID, Latitude, Longitude, IsAvailable, CurrentAddress, 
                        LocationTime, Speed, Heading, IsOnline, CreatedDate)
                VALUES (@DriverID, @Latitude, @Longitude, @IsAvailable, @CurrentAddress,
                        @LocationTime, @Speed, @Heading, 1, @CreatedDate);";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        command.Parameters.AddWithValue("@DriverID", driverId);
        command.Parameters.AddWithValue("@Latitude", locationRequest.Latitude);
        command.Parameters.AddWithValue("@Longitude", locationRequest.Longitude);
        command.Parameters.AddWithValue("@IsAvailable", locationRequest.IsAvailable);
        command.Parameters.AddWithValue("@CurrentAddress", (object?)locationRequest.CurrentAddress ?? DBNull.Value);
        command.Parameters.AddWithValue("@LocationTime", DateTime.UtcNow);
        command.Parameters.AddWithValue("@Speed", (object?)locationRequest.Speed ?? DBNull.Value);
        command.Parameters.AddWithValue("@Heading", (object?)locationRequest.Heading ?? DBNull.Value);
        command.Parameters.AddWithValue("@CreatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@UpdatedDate", DateTime.UtcNow);

        await connection.OpenAsync();
        await command.ExecuteNonQueryAsync();
    }

    public async Task<bool> IsDriverAvailableAsync(int driverId)
    {
        const string sql = @"
            SELECT COUNT(1) 
            FROM DriverLocations dl
            WHERE dl.DriverID = @DriverId 
                AND dl.IsAvailable = 1 
                AND dl.IsOnline = 1
                AND dl.LocationTime > DATEADD(MINUTE, -30, GETUTCDATE())";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DriverId", driverId);

        await connection.OpenAsync();
        var count = (int)await command.ExecuteScalarAsync();
        
        return count > 0;
    }

    public async Task<double> GetDriverAverageRatingAsync(int driverId)
    {
        return (double)await _driverRatingRepository.GetAverageRatingByDriverIdAsync(driverId);
    }

    public async Task<DriverLocation?> GetDriverLocationAsync(int driverId)
    {
        const string sql = @"
            SELECT LocationID, DriverID, Latitude, Longitude, IsAvailable, CurrentAddress,
                   LocationTime, Speed, Heading, IsOnline, CreatedDate, UpdatedDate
            FROM DriverLocations 
            WHERE DriverID = @DriverId";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DriverId", driverId);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        if (await reader.ReadAsync())
        {
            return MapDriverLocationFromReader(reader);
        }

        return null;
    }

    public async Task<IEnumerable<DriverLocation>> GetAllDriverLocationsAsync()
    {
        var locations = new List<DriverLocation>();
        const string sql = @"
            SELECT LocationID, DriverID, Latitude, Longitude, IsAvailable, CurrentAddress,
                   LocationTime, Speed, Heading, IsOnline, CreatedDate, UpdatedDate
            FROM DriverLocations 
            WHERE IsOnline = 1 AND LocationTime > DATEADD(MINUTE, -30, GETUTCDATE())
            ORDER BY LocationTime DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            locations.Add(MapDriverLocationFromReader(reader));
        }

        return locations;
    }

    public async Task SetDriverAvailabilityAsync(int driverId, bool isAvailable)
    {
        const string sql = @"
            UPDATE DriverLocations 
            SET IsAvailable = @IsAvailable, UpdatedDate = @UpdatedDate
            WHERE DriverID = @DriverId";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@IsAvailable", isAvailable);
        command.Parameters.AddWithValue("@UpdatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@DriverId", driverId);

        await connection.OpenAsync();
        await command.ExecuteNonQueryAsync();
    }

    public async Task<int> GetAvailableDriversCountAsync()
    {
        const string sql = @"
            SELECT COUNT(DISTINCT dl.DriverID)
            FROM DriverLocations dl
            INNER JOIN Drivers d ON dl.DriverID = d.DriverID
            WHERE dl.IsAvailable = 1 
                AND dl.IsOnline = 1 
                AND d.IsDeleted = 0
                AND dl.LocationTime > DATEADD(MINUTE, -30, GETUTCDATE())";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        await connection.OpenAsync();
        return (int)await command.ExecuteScalarAsync();
    }
}
