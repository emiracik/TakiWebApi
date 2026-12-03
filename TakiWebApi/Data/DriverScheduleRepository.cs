using Microsoft.Data.SqlClient;

namespace TakiWebApi.Data;

// Planlı yolculuk için şoför bölgeleri ve şoför cezaları (Migrations/009).
public record DriverScheduleArea(int AreaID, string Label, double Latitude, double Longitude, decimal RadiusKm);

public record DriverPenalty(int PenaltyID, int? ScheduledRideID, string PenaltyType, decimal Amount,
    string Status, string? Note, DateTime CreatedDate);

public interface IDriverScheduleRepository
{
    Task<List<DriverScheduleArea>> GetAreasAsync(int driverId);
    Task<int> AddAreaAsync(int driverId, string label, double lat, double lng, decimal radiusKm);
    Task<bool> DeleteAreaAsync(int driverId, int areaId);

    Task<int> AddPenaltyAsync(int driverId, int? scheduledRideId, string type, decimal amount, string? note, int? passengerUserId = null);
    Task SetPenaltyCouponAsync(int penaltyId, int promotionId);

    /// <summary>Ödenmemiş (Pending) cezaların adedi ve toplamı.</summary>
    Task<(int Count, decimal Total)> GetUnpaidAsync(int driverId);
    Task<List<DriverPenalty>> GetPenaltiesAsync(int driverId, int top = 50);

    /// <summary>Son <paramref name="days"/> günde affedilmemiş "gelmedi" cezaları (en yenisi önce).</summary>
    Task<List<DateTime>> GetRecentNoShowsAsync(int driverId, int days);
}

public class DriverScheduleRepository : IDriverScheduleRepository
{
    private readonly string _connectionString;

    public DriverScheduleRepository(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("SqlServerConnection")
            ?? throw new ArgumentNullException(nameof(configuration));
    }

    private SqlCommand Command(SqlConnection c, string sql, params (string, object?)[] args)
    {
        var cmd = new SqlCommand(sql, c);
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    public async Task<List<DriverScheduleArea>> GetAreasAsync(int driverId)
    {
        var list = new List<DriverScheduleArea>();
        using var c = new SqlConnection(_connectionString);
        await c.OpenAsync();
        using var cmd = Command(c, @"SELECT AreaID, Label, Latitude, Longitude, RadiusKm FROM DriverScheduleAreas
                                     WHERE DriverID = @D AND IsActive = 1 ORDER BY AreaID", ("@D", driverId));
        using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new DriverScheduleArea(r.GetInt32(0), r.GetString(1), r.GetDouble(2), r.GetDouble(3), r.GetDecimal(4)));
        return list;
    }

    public async Task<int> AddAreaAsync(int driverId, string label, double lat, double lng, decimal radiusKm)
    {
        using var c = new SqlConnection(_connectionString);
        await c.OpenAsync();
        using var cmd = Command(c, @"INSERT INTO DriverScheduleAreas (DriverID, Label, Latitude, Longitude, RadiusKm)
                                     VALUES (@D, @L, @Lat, @Lng, @R); SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@D", driverId), ("@L", label), ("@Lat", lat), ("@Lng", lng), ("@R", radiusKm));
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task<bool> DeleteAreaAsync(int driverId, int areaId)
    {
        using var c = new SqlConnection(_connectionString);
        await c.OpenAsync();
        using var cmd = Command(c, "UPDATE DriverScheduleAreas SET IsActive = 0 WHERE AreaID = @A AND DriverID = @D AND IsActive = 1",
            ("@A", areaId), ("@D", driverId));
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    public async Task<int> AddPenaltyAsync(int driverId, int? scheduledRideId, string type, decimal amount, string? note, int? passengerUserId = null)
    {
        using var c = new SqlConnection(_connectionString);
        await c.OpenAsync();
        using var cmd = Command(c, @"INSERT INTO DriverPenalties (DriverID, ScheduledRideID, PenaltyType, Amount, Note, PassengerUserID)
                                     VALUES (@D, @S, @T, @A, @N, @P); SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@D", driverId), ("@S", scheduledRideId), ("@T", type), ("@A", amount), ("@N", note), ("@P", passengerUserId));
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task SetPenaltyCouponAsync(int penaltyId, int promotionId)
    {
        using var c = new SqlConnection(_connectionString);
        await c.OpenAsync();
        using var cmd = Command(c, "UPDATE DriverPenalties SET CouponPromotionID = @C WHERE PenaltyID = @P",
            ("@C", promotionId), ("@P", penaltyId));
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<(int Count, decimal Total)> GetUnpaidAsync(int driverId)
    {
        using var c = new SqlConnection(_connectionString);
        await c.OpenAsync();
        using var cmd = Command(c, @"SELECT COUNT(*), ISNULL(SUM(Amount), 0) FROM DriverPenalties
                                     WHERE DriverID = @D AND Status = 'Pending'", ("@D", driverId));
        using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetInt32(0), r.GetDecimal(1));
    }

    public async Task<List<DriverPenalty>> GetPenaltiesAsync(int driverId, int top = 50)
    {
        var list = new List<DriverPenalty>();
        using var c = new SqlConnection(_connectionString);
        await c.OpenAsync();
        using var cmd = Command(c, $@"SELECT TOP {top} PenaltyID, ScheduledRideID, PenaltyType, Amount, Status, Note, CreatedDate
                                      FROM DriverPenalties WHERE DriverID = @D ORDER BY CreatedDate DESC", ("@D", driverId));
        using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new DriverPenalty(r.GetInt32(0), r.IsDBNull(1) ? null : r.GetInt32(1), r.GetString(2), r.GetDecimal(3),
                r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), DateTime.SpecifyKind(r.GetDateTime(6), DateTimeKind.Utc)));
        return list;
    }

    public async Task<List<DateTime>> GetRecentNoShowsAsync(int driverId, int days)
    {
        var list = new List<DateTime>();
        using var c = new SqlConnection(_connectionString);
        await c.OpenAsync();
        using var cmd = Command(c, @"SELECT CreatedDate FROM DriverPenalties
                                     WHERE DriverID = @D AND PenaltyType = 'DriverNoShow' AND Status <> 'Waived'
                                       AND CreatedDate > DATEADD(day, -@Days, SYSUTCDATETIME())
                                     ORDER BY CreatedDate DESC", ("@D", driverId), ("@Days", days));
        using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(DateTime.SpecifyKind(r.GetDateTime(0), DateTimeKind.Utc));
        return list;
    }
}
