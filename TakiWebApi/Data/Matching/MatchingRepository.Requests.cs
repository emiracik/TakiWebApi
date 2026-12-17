using Microsoft.Data.SqlClient;
using TakiWebApi.Models;
using System.Data;

namespace TakiWebApi.Data;

public partial class MatchingRepository
{
    public async Task<MatchingRequest> CreateMatchingRequestAsync(MatchingRequest request)
    {
        const string sql = @"
            INSERT INTO MatchingRequests 
            (PassengerID, PickupAddress, DropoffAddress, PickupLatitude, PickupLongitude, 
             DropoffLatitude, DropoffLongitude, EstimatedCost, EstimatedDistance, EstimatedDuration,
             Status, RequestTime, ExpiryTime, Notes, MaxWaitTime, MinRating, MaxDistance, CreatedBy, CreatedDate,
             VehicleClass, CurrencyCode)
            VALUES
            (@PassengerID, @PickupAddress, @DropoffAddress, @PickupLatitude, @PickupLongitude,
             @DropoffLatitude, @DropoffLongitude, @EstimatedCost, @EstimatedDistance, @EstimatedDuration,
             @Status, @RequestTime, @ExpiryTime, @Notes, @MaxWaitTime, @MinRating, @MaxDistance, @CreatedBy, @CreatedDate,
             @VehicleClass, @CurrencyCode);
            SELECT SCOPE_IDENTITY();";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        command.Parameters.AddWithValue("@PassengerID", request.PassengerID);
        command.Parameters.AddWithValue("@PickupAddress", request.PickupAddress);
        command.Parameters.AddWithValue("@DropoffAddress", request.DropoffAddress);
        command.Parameters.AddWithValue("@PickupLatitude", request.PickupLatitude);
        command.Parameters.AddWithValue("@PickupLongitude", request.PickupLongitude);
        command.Parameters.AddWithValue("@DropoffLatitude", request.DropoffLatitude);
        command.Parameters.AddWithValue("@DropoffLongitude", request.DropoffLongitude);
        command.Parameters.AddWithValue("@EstimatedCost", (object?)request.EstimatedCost ?? DBNull.Value);
        command.Parameters.AddWithValue("@EstimatedDistance", (object?)request.EstimatedDistance ?? DBNull.Value);
        command.Parameters.AddWithValue("@EstimatedDuration", (object?)request.EstimatedDuration ?? DBNull.Value);
        command.Parameters.AddWithValue("@Status", (int)request.Status);
        command.Parameters.AddWithValue("@RequestTime", request.RequestTime);
        command.Parameters.AddWithValue("@ExpiryTime", (object?)request.ExpiryTime ?? DBNull.Value);
        command.Parameters.AddWithValue("@Notes", (object?)request.Notes ?? DBNull.Value);
        command.Parameters.AddWithValue("@MaxWaitTime", (object?)request.MaxWaitTime ?? DBNull.Value);
        command.Parameters.AddWithValue("@MinRating", (object?)request.MinRating ?? DBNull.Value);
        command.Parameters.AddWithValue("@MaxDistance", (object?)request.MaxDistance ?? DBNull.Value);
        command.Parameters.AddWithValue("@CreatedBy", (object?)request.CreatedBy ?? DBNull.Value);
        command.Parameters.AddWithValue("@CreatedDate", request.CreatedDate);
        command.Parameters.AddWithValue("@VehicleClass", VehicleClassOf(request.VehicleClass));
        command.Parameters.AddWithValue("@CurrencyCode", string.IsNullOrWhiteSpace(request.CurrencyCode) ? "TRY" : request.CurrencyCode);

        await connection.OpenAsync();
        var id = Convert.ToInt32(await command.ExecuteScalarAsync());
        request.MatchingRequestID = id;
        
        return request;
    }

    public async Task<MatchingRequest?> GetMatchingRequestByIdAsync(int requestId)
    {
        const string sql = @"
            SELECT MatchingRequestID, PassengerID, DriverID, PickupAddress, DropoffAddress,
                   PickupLatitude, PickupLongitude, DropoffLatitude, DropoffLongitude,
                   EstimatedCost, EstimatedDistance, EstimatedDuration, Status, RequestTime,
                   AcceptedTime, ExpiryTime, Notes, MaxWaitTime, MinRating, MaxDistance,
                   CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, VehicleClass, CurrencyCode
            FROM MatchingRequests 
            WHERE MatchingRequestID = @RequestId AND IsDeleted = 0";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@RequestId", requestId);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        if (await reader.ReadAsync())
        {
            return MapMatchingRequestFromReader(reader);
        }

        return null;
    }

    public async Task<IEnumerable<MatchingRequest>> GetPendingMatchingRequestsAsync()
    {
        var requests = new List<MatchingRequest>();
        const string sql = @"
            SELECT MatchingRequestID, PassengerID, DriverID, PickupAddress, DropoffAddress,
                   PickupLatitude, PickupLongitude, DropoffLatitude, DropoffLongitude,
                   EstimatedCost, EstimatedDistance, EstimatedDuration, Status, RequestTime,
                   AcceptedTime, ExpiryTime, Notes, MaxWaitTime, MinRating, MaxDistance,
                   CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, VehicleClass, CurrencyCode
            FROM MatchingRequests 
            WHERE Status = @Status AND IsDeleted = 0 
            ORDER BY RequestTime ASC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Status", (int)MatchingStatus.Pending);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            requests.Add(MapMatchingRequestFromReader(reader));
        }

        return requests;
    }

    public async Task<IEnumerable<MatchingRequest>> GetMatchingRequestsByPassengerAsync(int passengerId)
    {
        var requests = new List<MatchingRequest>();
        const string sql = @"
            SELECT MatchingRequestID, PassengerID, DriverID, PickupAddress, DropoffAddress,
                   PickupLatitude, PickupLongitude, DropoffLatitude, DropoffLongitude,
                   EstimatedCost, EstimatedDistance, EstimatedDuration, Status, RequestTime,
                   AcceptedTime, ExpiryTime, Notes, MaxWaitTime, MinRating, MaxDistance,
                   CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, VehicleClass, CurrencyCode
            FROM MatchingRequests 
            WHERE PassengerID = @PassengerId AND IsDeleted = 0 
            ORDER BY RequestTime DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@PassengerId", passengerId);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            requests.Add(MapMatchingRequestFromReader(reader));
        }

        return requests;
    }

    public async Task<IEnumerable<MatchingRequest>> GetMatchingRequestsByDriverAsync(int driverId)
    {
        var requests = new List<MatchingRequest>();
        const string sql = @"
            SELECT MatchingRequestID, PassengerID, DriverID, PickupAddress, DropoffAddress,
                   PickupLatitude, PickupLongitude, DropoffLatitude, DropoffLongitude,
                   EstimatedCost, EstimatedDistance, EstimatedDuration, Status, RequestTime,
                   AcceptedTime, ExpiryTime, Notes, MaxWaitTime, MinRating, MaxDistance,
                   CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, VehicleClass, CurrencyCode
            FROM MatchingRequests 
            WHERE DriverID = @DriverId AND IsDeleted = 0 
            ORDER BY RequestTime DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DriverId", driverId);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            requests.Add(MapMatchingRequestFromReader(reader));
        }

        return requests;
    }

    public async Task<MatchingRequest> UpdateMatchingRequestAsync(MatchingRequest request)
    {
        const string sql = @"
            UPDATE MatchingRequests 
            SET DriverID = @DriverID, Status = @Status, AcceptedTime = @AcceptedTime,
                UpdatedBy = @UpdatedBy, UpdatedDate = @UpdatedDate
            WHERE MatchingRequestID = @MatchingRequestID";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        command.Parameters.AddWithValue("@DriverID", (object?)request.DriverID ?? DBNull.Value);
        command.Parameters.AddWithValue("@Status", (int)request.Status);
        command.Parameters.AddWithValue("@AcceptedTime", (object?)request.AcceptedTime ?? DBNull.Value);
        command.Parameters.AddWithValue("@UpdatedBy", (object?)request.UpdatedBy ?? DBNull.Value);
        command.Parameters.AddWithValue("@UpdatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@MatchingRequestID", request.MatchingRequestID);

        await connection.OpenAsync();
        await command.ExecuteNonQueryAsync();

        return request;
    }

    public async Task<bool> DeleteMatchingRequestAsync(int requestId)
    {
        const string sql = @"
            UPDATE MatchingRequests 
            SET IsDeleted = 1, DeletedDate = @DeletedDate
            WHERE MatchingRequestID = @RequestId";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@RequestId", requestId);
        command.Parameters.AddWithValue("@DeletedDate", DateTime.UtcNow);

        await connection.OpenAsync();
        var rowsAffected = await command.ExecuteNonQueryAsync();
        
        return rowsAffected > 0;
    }

    public async Task<int> GetActiveMatchingRequestsCountAsync()
    {
        const string sql = @"
            SELECT COUNT(1) 
            FROM MatchingRequests 
            WHERE Status IN (@PendingStatus, @AcceptedStatus) AND IsDeleted = 0";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@PendingStatus", (int)MatchingStatus.Pending);
        command.Parameters.AddWithValue("@AcceptedStatus", (int)MatchingStatus.Accepted);

        await connection.OpenAsync();
        return (int)await command.ExecuteScalarAsync();
    }

    public async Task<IEnumerable<MatchingRequest>> GetMatchingRequestsByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        var requests = new List<MatchingRequest>();
        const string sql = @"
            SELECT MatchingRequestID, PassengerID, DriverID, PickupAddress, DropoffAddress,
                   PickupLatitude, PickupLongitude, DropoffLatitude, DropoffLongitude,
                   EstimatedCost, EstimatedDistance, EstimatedDuration, Status, RequestTime,
                   AcceptedTime, ExpiryTime, Notes, MaxWaitTime, MinRating, MaxDistance,
                   CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, VehicleClass, CurrencyCode
            FROM MatchingRequests 
            WHERE RequestTime >= @StartDate AND RequestTime <= @EndDate AND IsDeleted = 0 
            ORDER BY RequestTime DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@StartDate", startDate);
        command.Parameters.AddWithValue("@EndDate", endDate);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            requests.Add(MapMatchingRequestFromReader(reader));
        }

        return requests;
    }
}
