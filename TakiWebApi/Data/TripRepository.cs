using System.Data;
using Microsoft.Data.SqlClient;
using TakiWebApi.Models;

namespace TakiWebApi.Data;

public class TripRepository : ITripRepository
{
    private readonly string _connectionString;

    public TripRepository(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("SqlServerConnection") 
            ?? throw new ArgumentNullException(nameof(configuration), "Connection string cannot be null");
    }

    public async Task<IEnumerable<Trip>> GetAllTripsAsync()
    {
        var trips = new List<Trip>();
     const string sql = @"
         SELECT TripID, PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
             EndLatitude, EndLongitude, StartTime, EndTime, Cost, PaymentMethod, Distance, Status,
             CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, CurrencyCode
         FROM Trips
         ORDER BY CreatedDate DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            trips.Add(MapTripFromReader(reader));
        }

        return trips;
    }

    public async Task<Trip?> GetTripByIdAsync(int tripId)
    {
     const string sql = @"
         SELECT TripID, PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
             EndLatitude, EndLongitude, StartTime, EndTime, Cost, PaymentMethod, Distance, Status,
             CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, CurrencyCode
         FROM Trips
         WHERE TripID = @TripId";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@TripId", tripId);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        if (await reader.ReadAsync())
        {
            return MapTripFromReader(reader);
        }

        return null;
    }

    public async Task<IEnumerable<Trip>> GetTripsByPassengerIdAsync(int passengerId)
    {
        var trips = new List<Trip>();
     const string sql = @"
         SELECT TripID, PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
             EndLatitude, EndLongitude, StartTime, EndTime, Cost, PaymentMethod, Distance, Status,
             CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, CurrencyCode
         FROM Trips
         WHERE PassengerID = @PassengerId
         ORDER BY CreatedDate DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@PassengerId", passengerId);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            trips.Add(MapTripFromReader(reader));
        }

        return trips;
    }

    public async Task<IEnumerable<Trip>> GetTripsByDriverIdAsync(int driverId)
    {
        var trips = new List<Trip>();
     const string sql = @"
         SELECT TripID, PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
             EndLatitude, EndLongitude, StartTime, EndTime, Cost, PaymentMethod, Distance, Status,
             CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, CurrencyCode
         FROM Trips
         WHERE DriverID = @DriverId
         ORDER BY CreatedDate DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DriverId", driverId);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            trips.Add(MapTripFromReader(reader));
        }

        return trips;
    }

    public async Task<IEnumerable<Trip>> GetActiveTripsAsync()
    {
        var trips = new List<Trip>();
     const string sql = @"
         SELECT TripID, PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
             EndLatitude, EndLongitude, StartTime, EndTime, Cost, PaymentMethod, Distance, Status,
             CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, CurrencyCode
         FROM Trips
         WHERE IsDeleted = 0
         ORDER BY CreatedDate DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            trips.Add(MapTripFromReader(reader));
        }

        return trips;
    }

    public async Task<IEnumerable<Trip>> GetTripsPaginatedAsync(int pageNumber, int pageSize)
    {
        var trips = new List<Trip>();
     const string sql = @"
         SELECT TripID, PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
             EndLatitude, EndLongitude, StartTime, EndTime, Cost, PaymentMethod, Distance, Status,
             CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, CurrencyCode
         FROM Trips
         ORDER BY CreatedDate DESC
         OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Offset", (pageNumber - 1) * pageSize);
        command.Parameters.AddWithValue("@PageSize", pageSize);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            trips.Add(MapTripFromReader(reader));
        }

        return trips;
    }

    public async Task<int> GetTotalTripsCountAsync()
    {
        const string sql = "SELECT COUNT(*) FROM Trips";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        await connection.OpenAsync();
        var result = await command.ExecuteScalarAsync();

        return Convert.ToInt32(result);
    }

    public async Task<int> GetActiveTripsCountAsync()
    {
        const string sql = "SELECT COUNT(*) FROM Trips WHERE IsDeleted = 0";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        await connection.OpenAsync();
        var result = await command.ExecuteScalarAsync();

        return Convert.ToInt32(result);
    }

    public async Task<IEnumerable<Trip>> GetTripsByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        var trips = new List<Trip>();
        const string sql = @"
            SELECT TripID, PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
                   EndLatitude, EndLongitude, StartTime, EndTime, Cost, PaymentMethod,
                   CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, CurrencyCode
            FROM Trips
            WHERE StartTime >= @StartDate AND StartTime <= @EndDate
            ORDER BY StartTime DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@StartDate", startDate);
        command.Parameters.AddWithValue("@EndDate", endDate);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            trips.Add(MapTripFromReader(reader));
        }

        return trips;
    }

    public async Task<IEnumerable<Trip>> GetTripsByPaymentMethodAsync(string paymentMethod)
    {
        var trips = new List<Trip>();
        const string sql = @"
            SELECT TripID, PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
                   EndLatitude, EndLongitude, StartTime, EndTime, Cost, PaymentMethod,
                   CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, CurrencyCode
            FROM Trips
            WHERE PaymentMethod = @PaymentMethod
            ORDER BY CreatedDate DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@PaymentMethod", paymentMethod);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            trips.Add(MapTripFromReader(reader));
        }

        return trips;
    }

    public async Task<decimal> GetTotalTripCostByDateRangeAsync(DateTime startDate, DateTime endDate)
    {
        const string sql = @"
            SELECT ISNULL(SUM(Cost), 0) 
            FROM Trips 
            WHERE StartTime >= @StartDate AND StartTime <= @EndDate AND IsDeleted = 0";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@StartDate", startDate);
        command.Parameters.AddWithValue("@EndDate", endDate);

        await connection.OpenAsync();
        var result = await command.ExecuteScalarAsync();

        return Convert.ToDecimal(result);
    }

    public async Task<decimal> GetTotalTripCostByPassengerIdAsync(int passengerId)
    {
        const string sql = @"
            SELECT SUM(Cost)
            FROM Trips
            WHERE PassengerID = @PassengerId AND IsDeleted = 0";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@PassengerId", passengerId);

        await connection.OpenAsync();
        var result = await command.ExecuteScalarAsync();
        return result != DBNull.Value ? Convert.ToDecimal(result) : 0;
    }

    public async Task<Trip> CreateTripAsync(Trip trip)
    {
        const string sql = @"
            INSERT INTO Trips (PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
                EndLatitude, EndLongitude, StartTime, Cost, PaymentMethod, Distance, Status, CreatedDate, IsDeleted,
                CommissionRuleId, CommissionRatePercent)
            VALUES (@PassengerID, @DriverID, @StartAddress, @EndAddress, @StartLatitude, @StartLongitude,
                @EndLatitude, @EndLongitude, @StartTime, @Cost, @PaymentMethod, @Distance, @Status, @CreatedDate, 0,
                @CommissionRuleId, @CommissionRatePercent);
            SELECT CAST(SCOPE_IDENTITY() as int);";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@PassengerID", (object?)trip.PassengerID ?? DBNull.Value);
        command.Parameters.AddWithValue("@DriverID", (object?)trip.DriverID ?? DBNull.Value);
        command.Parameters.AddWithValue("@StartAddress", (object?)trip.StartAddress ?? DBNull.Value);
        command.Parameters.AddWithValue("@EndAddress", (object?)trip.EndAddress ?? DBNull.Value);
        command.Parameters.AddWithValue("@StartLatitude", (object?)trip.StartLatitude ?? DBNull.Value);
        command.Parameters.AddWithValue("@StartLongitude", (object?)trip.StartLongitude ?? DBNull.Value);
        command.Parameters.AddWithValue("@EndLatitude", (object?)trip.EndLatitude ?? DBNull.Value);
        command.Parameters.AddWithValue("@EndLongitude", (object?)trip.EndLongitude ?? DBNull.Value);
        command.Parameters.AddWithValue("@StartTime", (object?)trip.StartTime ?? DateTime.UtcNow);
        command.Parameters.AddWithValue("@Cost", (object?)trip.Cost ?? DBNull.Value);
        command.Parameters.AddWithValue("@PaymentMethod", (object?)trip.PaymentMethod ?? DBNull.Value);
        command.Parameters.AddWithValue("@Distance", (object?)trip.Distance ?? DBNull.Value);
        command.Parameters.AddWithValue("@Status", trip.Status?.ToString() ?? RideStatus.inProgress.ToString());
        command.Parameters.AddWithValue("@CreatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@CommissionRuleId", (object?)trip.CommissionRuleId ?? DBNull.Value);
        command.Parameters.AddWithValue("@CommissionRatePercent", (object?)trip.CommissionRatePercent ?? DBNull.Value);

        await connection.OpenAsync();
        var newId = (int)(await command.ExecuteScalarAsync() ?? 0);
        trip.TripID = newId;
        return trip;
    }

    public async Task<bool> CompleteTripAsync(int tripId, decimal? finalCost)
    {
        const string sql = @"
            UPDATE Trips
            SET Status = @Status,
                EndTime = CASE WHEN Status = @Awaiting AND EndTime IS NOT NULL THEN EndTime ELSE @EndTime END,
                Cost = ISNULL(@Cost, Cost),
                UpdatedDate = @UpdatedDate
            WHERE TripID = @TripId AND IsDeleted = 0 AND Status IN (@InProgress, @Awaiting)";
        // Yalnızca devam eden / onay bekleyen yolculuk tamamlanır: tamamlanmışın ücreti ve bitiş
        // saati tekrar çağrıda değişmez, iptal edilmiş yolculuk tamamlanamaz (Eren 14 Aralık).
        // Sürücünün "bitir" anındaki bitiş saati korunur.

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@InProgress", RideStatus.inProgress.ToString());
        command.Parameters.AddWithValue("@Awaiting", RideStatus.awaitingConfirmation.ToString());
        command.Parameters.AddWithValue("@Status", RideStatus.completed.ToString());
        command.Parameters.AddWithValue("@EndTime", DateTime.UtcNow);
        command.Parameters.AddWithValue("@Cost", (object?)finalCost ?? DBNull.Value);
        command.Parameters.AddWithValue("@UpdatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@TripId", tripId);

        await connection.OpenAsync();
        var rowsAffected = await command.ExecuteNonQueryAsync();
        return rowsAffected > 0;
    }

    public async Task<bool> DriverFinishTripAsync(int tripId, decimal? finalCost)
    {
        const string sql = @"
            UPDATE Trips
            SET Status = @Status,
                EndTime = @EndTime,
                Cost = ISNULL(@Cost, Cost),
                UpdatedDate = @UpdatedDate
            WHERE TripID = @TripId AND IsDeleted = 0 AND Status = @InProgress";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Status", RideStatus.awaitingConfirmation.ToString());
        command.Parameters.AddWithValue("@EndTime", DateTime.UtcNow);
        command.Parameters.AddWithValue("@Cost", (object?)finalCost ?? DBNull.Value);
        command.Parameters.AddWithValue("@UpdatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@TripId", tripId);
        command.Parameters.AddWithValue("@InProgress", RideStatus.inProgress.ToString());

        await connection.OpenAsync();
        var rowsAffected = await command.ExecuteNonQueryAsync();
        return rowsAffected > 0;
    }

    public async Task<bool> CancelInProgressTripAsync(int tripId)
    {
        const string sql = @"
            UPDATE Trips
            SET Status = @Cancelled, EndTime = @Now, UpdatedDate = @Now
            WHERE TripID = @TripId AND IsDeleted = 0 AND Status = @InProgress";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Cancelled", RideStatus.cancelled.ToString());
        command.Parameters.AddWithValue("@Now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@TripId", tripId);
        command.Parameters.AddWithValue("@InProgress", RideStatus.inProgress.ToString());

        await connection.OpenAsync();
        return await command.ExecuteNonQueryAsync() > 0;
    }

    public async Task<(DateTime? ArrivedAt, DateTime? PickedUpAt)> GetStagesAsync(int tripId)
    {
        try
        {
            using var connection = new SqlConnection(_connectionString);
            using var command = new SqlCommand("SELECT ArrivedAt, PickedUpAt FROM Trips WHERE TripID = @Id", connection);
            command.Parameters.AddWithValue("@Id", tripId);
            await connection.OpenAsync();
            using var r = await command.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return (null, null);
            static DateTime? Utc(SqlDataReader x, int i) =>
                x.IsDBNull(i) ? null : DateTime.SpecifyKind(x.GetDateTime(i), DateTimeKind.Utc);
            return (Utc(r, 0), Utc(r, 1));
        }
        catch (SqlException ex) when (ex.Number == 207)
        {
            return (null, null);
        }
    }

    public Task<bool> MarkArrivedAsync(int tripId) => SetStageAsync(tripId,
        "UPDATE Trips SET ArrivedAt = @Now, UpdatedDate = @Now WHERE TripID = @Id AND Status = @InProgress AND ArrivedAt IS NULL");

    public Task<bool> MarkPickedUpAsync(int tripId) => SetStageAsync(tripId,
        "UPDATE Trips SET PickedUpAt = @Now, ArrivedAt = ISNULL(ArrivedAt, @Now), UpdatedDate = @Now WHERE TripID = @Id AND Status = @InProgress AND PickedUpAt IS NULL");

    public async Task<bool> MarkNoShowAsync(int tripId, decimal fee)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            @"UPDATE Trips SET Status = @Cancelled, Cost = @Fee, EndTime = @Now, UpdatedDate = @Now
              WHERE TripID = @Id AND Status = @InProgress AND ArrivedAt IS NOT NULL AND PickedUpAt IS NULL", connection);
        command.Parameters.AddWithValue("@Cancelled", RideStatus.cancelled.ToString());
        command.Parameters.AddWithValue("@Fee", fee);
        command.Parameters.AddWithValue("@Now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@Id", tripId);
        command.Parameters.AddWithValue("@InProgress", RideStatus.inProgress.ToString());
        await connection.OpenAsync();
        return await command.ExecuteNonQueryAsync() > 0;
    }

    private async Task<bool> SetStageAsync(int tripId, string sql)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@Id", tripId);
        command.Parameters.AddWithValue("@InProgress", RideStatus.inProgress.ToString());
        await connection.OpenAsync();
        return await command.ExecuteNonQueryAsync() > 0;
    }

    public async Task<bool> SetTipAsync(int tripId, decimal amount)
    {
        const string sql = @"
            UPDATE Trips
            SET TipAmount = @Amount, UpdatedDate = @Now
            WHERE TripID = @TripId AND IsDeleted = 0 AND Status = @Completed AND TipAmount IS NULL";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Amount", amount);
        command.Parameters.AddWithValue("@Now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@TripId", tripId);
        command.Parameters.AddWithValue("@Completed", RideStatus.completed.ToString());

        await connection.OpenAsync();
        return await command.ExecuteNonQueryAsync() > 0;
    }

    public async Task<bool> SetPaymentMethodAsync(int tripId, string paymentMethod)
    {
        const string sql = @"
            UPDATE Trips
            SET PaymentMethod = @PaymentMethod, UpdatedDate = @UpdatedDate
            WHERE TripID = @TripId AND IsDeleted = 0";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@PaymentMethod", paymentMethod);
        command.Parameters.AddWithValue("@UpdatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@TripId", tripId);

        await connection.OpenAsync();
        var rowsAffected = await command.ExecuteNonQueryAsync();
        return rowsAffected > 0;
    }

    public async Task<int?> GetTripIdForRequestAsync(int requestId)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            "SELECT TripID FROM MatchingRequests WHERE MatchingRequestID = @R", connection);
        command.Parameters.AddWithValue("@R", requestId);
        await connection.OpenAsync();
        return await command.ExecuteScalarAsync() is int id ? id : null;
    }

    public async Task<int?> GetMatchingRequestIdAsync(int tripId)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            "SELECT TOP 1 MatchingRequestID FROM MatchingRequests WHERE TripID = @T AND IsDeleted = 0", connection);
        command.Parameters.AddWithValue("@T", tripId);
        await connection.OpenAsync();
        return await command.ExecuteScalarAsync() is int id ? id : null;
    }

    public Task<Trip?> GetActiveTripByDriverIdAsync(int driverId) =>
        GetActiveTripAsync("DriverID", driverId);

    public Task<Trip?> GetActiveTripByPassengerIdAsync(int passengerId) =>
        GetActiveTripAsync("PassengerID", passengerId);

    // column yalnızca yukarıdaki iki sabit değerden gelir (SQL'e kullanıcı girdisi girmez).
    private async Task<Trip?> GetActiveTripAsync(string column, int id)
    {
        // "Aktif" = hâlâ devam ediyor VEYA sürücü bitirdi ama yolcu onayı bekleniyor.
        var sql = $@"
            SELECT TOP 1 TripID, PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
                EndLatitude, EndLongitude, StartTime, EndTime, Cost, PaymentMethod, Distance, Status,
                CreatedBy, CreatedDate, UpdatedBy, UpdatedDate, DeletedBy, DeletedDate, IsDeleted, CurrencyCode
            FROM Trips
            WHERE {column} = @Id AND Status IN (@InProgress, @Awaiting) AND IsDeleted = 0
            ORDER BY StartTime DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@InProgress", RideStatus.inProgress.ToString());
        command.Parameters.AddWithValue("@Awaiting", RideStatus.awaitingConfirmation.ToString());

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();
        if (await reader.ReadAsync())
        {
            return MapTripFromReader(reader);
        }
        return null;
    }

    private static Trip MapTripFromReader(SqlDataReader reader)
    {
        return new Trip
        {
            TripID = reader.GetInt32("TripID"),
            PassengerID = reader.IsDBNull("PassengerID") ? null : reader.GetInt32("PassengerID"),
            DriverID = reader.IsDBNull("DriverID") ? null : reader.GetInt32("DriverID"),
            StartAddress = reader.IsDBNull("StartAddress") ? null : reader.GetString("StartAddress"),
            EndAddress = reader.IsDBNull("EndAddress") ? null : reader.GetString("EndAddress"),
            StartLatitude = reader.IsDBNull("StartLatitude") ? null : reader.GetDouble("StartLatitude"),
            StartLongitude = reader.IsDBNull("StartLongitude") ? null : reader.GetDouble("StartLongitude"),
            EndLatitude = reader.IsDBNull("EndLatitude") ? null : reader.GetDouble("EndLatitude"),
            EndLongitude = reader.IsDBNull("EndLongitude") ? null : reader.GetDouble("EndLongitude"),
            StartTime = reader.IsDBNull("StartTime") ? null : reader.GetDateTime("StartTime"),
            EndTime = reader.IsDBNull("EndTime") ? null : reader.GetDateTime("EndTime"),
            Cost = reader.IsDBNull("Cost") ? null : reader.GetDecimal("Cost"),
            PaymentMethod = reader.IsDBNull("PaymentMethod") ? null : reader.GetString("PaymentMethod"),
            Distance = reader.IsDBNull("Distance") ? null : reader.GetDouble("Distance"),
            Status = reader.IsDBNull("Status") ? null : Enum.TryParse<RideStatus>(reader.GetString("Status"), out var status) ? status : null,
            CreatedBy = reader.IsDBNull("CreatedBy") ? null : reader.GetInt32("CreatedBy"),
            CreatedDate = reader.GetDateTime("CreatedDate"),
            UpdatedBy = reader.IsDBNull("UpdatedBy") ? null : reader.GetInt32("UpdatedBy"),
            UpdatedDate = reader.IsDBNull("UpdatedDate") ? null : reader.GetDateTime("UpdatedDate"),
            DeletedBy = reader.IsDBNull("DeletedBy") ? null : reader.GetInt32("DeletedBy"),
            DeletedDate = reader.IsDBNull("DeletedDate") ? null : reader.GetDateTime("DeletedDate"),
            IsDeleted = reader.GetBoolean("IsDeleted"),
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
}
