using System.Data;
using Microsoft.Data.SqlClient;
using TakiWebApi.Models;

namespace TakiWebApi.Data;

public interface IScheduledRideRepository
{
    Task<int> CreateAsync(ScheduledRide ride);
    Task<ScheduledRide?> GetByIdAsync(int id);

    /// <summary>Yolcunun iptal edilmemiş, saati geçmemiş (1 saat tolerans) planları.</summary>
    Task<IEnumerable<ScheduledRide>> GetUpcomingByUserAsync(int userId);

    Task<bool> CancelAsync(int id);

    /// <summary>Saati <paramref name="within"/> içinde gelen ve henüz hatırlatılmamış planlar.</summary>
    Task<IEnumerable<ScheduledRide>> GetDueForReminderAsync(TimeSpan within);

    Task MarkRemindedAsync(int id);

    // Şoför tarafı (Migrations/009)
    Task<List<ScheduledRide>> GetOpenAsync(TimeSpan minLead, TimeSpan maxLead);
    Task<List<ScheduledRide>> GetByDriverAsync(int driverId);
    Task<bool> ClaimAsync(int id, int driverId, TimeSpan minLead);
    Task<bool> ReleaseAsync(int id, int driverId);
    Task<bool> MarkStartedAsync(int id, int driverId, int matchingRequestId);
    Task<List<ScheduledRide>> GetDueDriverRemindersAsync(TimeSpan within);
    Task MarkDriverRemindedAsync(int id);
    Task<List<ScheduledRide>> GetDriverNoShowsAsync(TimeSpan deadlineBefore);
    Task<bool> RevertNoShowAsync(int id, int driverId);
}

public class ScheduledRideRepository : IScheduledRideRepository
{
    private readonly string _connectionString;

    public ScheduledRideRepository(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("SqlServerConnection")
            ?? throw new ArgumentNullException(nameof(configuration));
    }

    private const string Columns = @"ScheduledRideID, UserID, PickupAddress, PickupLatitude, PickupLongitude,
        DropoffAddress, DropoffLatitude, DropoffLongitude, ScheduledTime, VehicleType, PaymentMethod,
        EstimatedCost, CurrencyCode, Status, CreatedDate, AssignedDriverID, AssignedAt, StartedAt, MatchingRequestID,
        (SELECT d.FullName FROM Drivers d WHERE d.DriverID = ScheduledRides.AssignedDriverID) AS AssignedDriverName,
        (SELECT d.VehiclePlate FROM Drivers d WHERE d.DriverID = ScheduledRides.AssignedDriverID) AS AssignedVehiclePlate,
        (SELECT d.VehicleModel FROM Drivers d WHERE d.DriverID = ScheduledRides.AssignedDriverID) AS AssignedVehicleModel";

    private async Task<List<ScheduledRide>> QueryAsync(string where, params (string Name, object Value)[] args)
    {
        var list = new List<ScheduledRide>();
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand($"SELECT {Columns} FROM ScheduledRides WHERE {where}", connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) list.Add(Map(reader));
        return list;
    }

    private async Task<int> ExecAsync(string sql, params (string Name, object Value)[] args)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value);
        await connection.OpenAsync();
        return await command.ExecuteNonQueryAsync();
    }

    // --- Şoför tarafı (Migrations/009) ---

    public Task<List<ScheduledRide>> GetOpenAsync(TimeSpan minLead, TimeSpan maxLead) => QueryAsync(
        @"Status = 'Scheduled' AND AssignedDriverID IS NULL
          AND ScheduledTime > @From AND ScheduledTime <= @Until ORDER BY ScheduledTime",
        ("@From", DateTime.UtcNow.Add(minLead)), ("@Until", DateTime.UtcNow.Add(maxLead)));

    public Task<List<ScheduledRide>> GetByDriverAsync(int driverId) => QueryAsync(
        @"AssignedDriverID = @D AND Status IN ('Assigned', 'Started')
          AND ScheduledTime > DATEADD(hour, -6, SYSUTCDATETIME()) ORDER BY ScheduledTime",
        ("@D", driverId));

    public async Task<bool> ClaimAsync(int id, int driverId, TimeSpan minLead) => await ExecAsync(
        @"UPDATE ScheduledRides SET Status = 'Assigned', AssignedDriverID = @D, AssignedAt = SYSUTCDATETIME(),
                 DriverRemindedAt = NULL
          WHERE ScheduledRideID = @Id AND Status = 'Scheduled' AND AssignedDriverID IS NULL AND ScheduledTime > @From",
        ("@Id", id), ("@D", driverId), ("@From", DateTime.UtcNow.Add(minLead))) > 0;

    /// <summary>Şoför bırakır: plan yeniden açılır (başka şoför alabilir / yolcuya normal hatırlatma).</summary>
    public async Task<bool> ReleaseAsync(int id, int driverId) => await ExecAsync(
        @"UPDATE ScheduledRides SET Status = 'Scheduled', AssignedDriverID = NULL, AssignedAt = NULL, DriverRemindedAt = NULL
          WHERE ScheduledRideID = @Id AND Status = 'Assigned' AND AssignedDriverID = @D",
        ("@Id", id), ("@D", driverId)) > 0;

    public async Task<bool> MarkStartedAsync(int id, int driverId, int matchingRequestId) => await ExecAsync(
        @"UPDATE ScheduledRides SET Status = 'Started', StartedAt = SYSUTCDATETIME(), MatchingRequestID = @M
          WHERE ScheduledRideID = @Id AND Status = 'Assigned' AND AssignedDriverID = @D",
        ("@Id", id), ("@D", driverId), ("@M", matchingRequestId)) > 0;

    public Task<List<ScheduledRide>> GetDueDriverRemindersAsync(TimeSpan within) => QueryAsync(
        "Status = 'Assigned' AND DriverRemindedAt IS NULL AND ScheduledTime <= @Until",
        ("@Until", DateTime.UtcNow.Add(within)));

    public Task MarkDriverRemindedAsync(int id) => ExecAsync(
        "UPDATE ScheduledRides SET DriverRemindedAt = SYSUTCDATETIME() WHERE ScheduledRideID = @Id", ("@Id", id));

    /// <summary>Son başlama anı (saatten <paramref name="deadlineBefore"/> önce) geçmiş, hâlâ başlatılmamış üstlenmeler.</summary>
    public Task<List<ScheduledRide>> GetDriverNoShowsAsync(TimeSpan deadlineBefore) => QueryAsync(
        "Status = 'Assigned' AND ScheduledTime <= @Until",
        ("@Until", DateTime.UtcNow.Add(deadlineBefore)));

    /// <summary>Gelmeyen şoförü plandan çıkarır; yolcuya "hemen taksi çağır" denir (Reminded).</summary>
    public async Task<bool> RevertNoShowAsync(int id, int driverId) => await ExecAsync(
        @"UPDATE ScheduledRides SET Status = 'Reminded', AssignedDriverID = NULL, AssignedAt = NULL
          WHERE ScheduledRideID = @Id AND Status = 'Assigned' AND AssignedDriverID = @D",
        ("@Id", id), ("@D", driverId)) > 0;

    public async Task<int> CreateAsync(ScheduledRide ride)
    {
        const string sql = @"
            INSERT INTO ScheduledRides (UserID, PickupAddress, PickupLatitude, PickupLongitude,
                DropoffAddress, DropoffLatitude, DropoffLongitude, ScheduledTime, VehicleType, PaymentMethod, EstimatedCost, CurrencyCode)
            VALUES (@UserID, @PickupAddress, @PickupLatitude, @PickupLongitude,
                @DropoffAddress, @DropoffLatitude, @DropoffLongitude, @ScheduledTime, @VehicleType, @PaymentMethod, @EstimatedCost, @CurrencyCode);
            SELECT CAST(SCOPE_IDENTITY() AS int);";
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@UserID", ride.UserID);
        command.Parameters.AddWithValue("@PickupAddress", ride.PickupAddress);
        command.Parameters.AddWithValue("@PickupLatitude", ride.PickupLatitude);
        command.Parameters.AddWithValue("@PickupLongitude", ride.PickupLongitude);
        command.Parameters.AddWithValue("@DropoffAddress", ride.DropoffAddress);
        command.Parameters.AddWithValue("@DropoffLatitude", ride.DropoffLatitude);
        command.Parameters.AddWithValue("@DropoffLongitude", ride.DropoffLongitude);
        command.Parameters.AddWithValue("@ScheduledTime", ride.ScheduledTime);
        command.Parameters.AddWithValue("@VehicleType", (object?)ride.VehicleType ?? DBNull.Value);
        command.Parameters.AddWithValue("@PaymentMethod", (object?)ride.PaymentMethod ?? DBNull.Value);
        command.Parameters.AddWithValue("@EstimatedCost", (object?)ride.EstimatedCost ?? DBNull.Value);
        command.Parameters.AddWithValue("@CurrencyCode", (object?)ride.CurrencyCode ?? DBNull.Value);
        await connection.OpenAsync();
        return (int)(await command.ExecuteScalarAsync())!;
    }

    public async Task<ScheduledRide?> GetByIdAsync(int id)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand($"SELECT {Columns} FROM ScheduledRides WHERE ScheduledRideID = @Id", connection);
        command.Parameters.AddWithValue("@Id", id);
        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Map(reader) : null;
    }

    public async Task<IEnumerable<ScheduledRide>> GetUpcomingByUserAsync(int userId)
    {
        const string where = @"UserID = @UserId AND Status <> 'Cancelled'
            AND ScheduledTime > DATEADD(hour, -1, SYSUTCDATETIME())";
        var list = new List<ScheduledRide>();
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            $"SELECT {Columns} FROM ScheduledRides WHERE {where} ORDER BY ScheduledTime", connection);
        command.Parameters.AddWithValue("@UserId", userId);
        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) list.Add(Map(reader));
        return list;
    }

    public async Task<bool> CancelAsync(int id)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            "UPDATE ScheduledRides SET Status = 'Cancelled' WHERE ScheduledRideID = @Id AND Status NOT IN ('Cancelled', 'Started')", connection);
        command.Parameters.AddWithValue("@Id", id);
        await connection.OpenAsync();
        return await command.ExecuteNonQueryAsync() > 0;
    }

    public async Task<IEnumerable<ScheduledRide>> GetDueForReminderAsync(TimeSpan within)
    {
        var list = new List<ScheduledRide>();
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            $@"SELECT {Columns} FROM ScheduledRides
               WHERE Status = 'Scheduled' AND ScheduledTime <= @Until
                 AND ScheduledTime > DATEADD(hour, -1, SYSUTCDATETIME())", connection);
        command.Parameters.AddWithValue("@Until", DateTime.UtcNow.Add(within));
        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) list.Add(Map(reader));
        return list;
    }

    public async Task MarkRemindedAsync(int id)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            "UPDATE ScheduledRides SET Status = 'Reminded' WHERE ScheduledRideID = @Id AND Status = 'Scheduled'", connection);
        command.Parameters.AddWithValue("@Id", id);
        await connection.OpenAsync();
        await command.ExecuteNonQueryAsync();
    }

    private static ScheduledRide Map(SqlDataReader r) => new()
    {
        ScheduledRideID = r.GetInt32("ScheduledRideID"),
        UserID = r.GetInt32("UserID"),
        PickupAddress = r.GetString("PickupAddress"),
        PickupLatitude = r.GetDouble("PickupLatitude"),
        PickupLongitude = r.GetDouble("PickupLongitude"),
        DropoffAddress = r.GetString("DropoffAddress"),
        DropoffLatitude = r.GetDouble("DropoffLatitude"),
        DropoffLongitude = r.GetDouble("DropoffLongitude"),
        ScheduledTime = DateTime.SpecifyKind(r.GetDateTime("ScheduledTime"), DateTimeKind.Utc),
        VehicleType = r.IsDBNull("VehicleType") ? null : r.GetString("VehicleType"),
        PaymentMethod = r.IsDBNull("PaymentMethod") ? null : r.GetString("PaymentMethod"),
        EstimatedCost = r.IsDBNull("EstimatedCost") ? null : r.GetDecimal("EstimatedCost"),
        CurrencyCode = r.IsDBNull("CurrencyCode") ? null : r.GetString("CurrencyCode").Trim(),
        Status = r.GetString("Status"),
        CreatedDate = DateTime.SpecifyKind(r.GetDateTime("CreatedDate"), DateTimeKind.Utc),
        AssignedDriverID = r.IsDBNull("AssignedDriverID") ? null : r.GetInt32("AssignedDriverID"),
        AssignedAt = r.IsDBNull("AssignedAt") ? null : DateTime.SpecifyKind(r.GetDateTime("AssignedAt"), DateTimeKind.Utc),
        StartedAt = r.IsDBNull("StartedAt") ? null : DateTime.SpecifyKind(r.GetDateTime("StartedAt"), DateTimeKind.Utc),
        MatchingRequestID = r.IsDBNull("MatchingRequestID") ? null : r.GetInt32("MatchingRequestID"),
        AssignedDriverName = r.IsDBNull("AssignedDriverName") ? null : r.GetString("AssignedDriverName"),
        AssignedVehiclePlate = r.IsDBNull("AssignedVehiclePlate") ? null : r.GetString("AssignedVehiclePlate"),
        AssignedVehicleModel = r.IsDBNull("AssignedVehicleModel") ? null : r.GetString("AssignedVehicleModel"),
    };
}
