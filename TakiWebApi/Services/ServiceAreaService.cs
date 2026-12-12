using Microsoft.Data.SqlClient;
using TakiWebApi.Data;

namespace TakiWebApi.Services;

/// <summary>
/// Hizmet bölgesi ve ülke bazlı komisyon — hepsi panel verisinden (Migrations/007, 013):
/// <list type="bullet">
/// <item>Alış noktası <c>FareZones</c>'ta Status='Active' bir sınırın içinde değilse hizmet yok.</item>
/// <item>Komisyon: o bölgenin ülkesinde verilen anda geçerli, Status='Published' <c>CommissionRules</c>.
///   Kabul anında yolculuğa yazılır (<see cref="StampTripAsync"/>), hakediş o oranla hesaplanır.
///   Kural yoksa oran 0 ve log.</item>
/// <item>Panelde <c>Commission.Enabled</c> kapalıysa (varsayılan) kurallara bakılmaz, oran 0.</item>
/// <item>Muafiyet: SystemSettings <c>ServiceArea.ExemptUserIds</c> (mağaza inceleme hesapları).</item>
/// </list>
/// </summary>
public interface IServiceAreaService
{
    /// <summary>Yolcu bu noktadan çağrı açabilir mi (bölge içi ya da muaf).</summary>
    Task<bool> CanRequestAsync(int passengerId, double latitude, double longitude);

    /// <summary>Noktadaki aktif bölgenin ülkesinde, verilen anda geçerli komisyon kuralı.</summary>
    Task<CommissionRule> CommissionAtAsync(double latitude, double longitude, DateTime utc);

    /// <summary>Kabul edilen yolculuğa o anki kuralı yazar.</summary>
    Task StampTripAsync(int tripId, double? latitude, double? longitude);

    /// <summary>Yolculuğa yazılmış oran (yüzde); yazılmamışsa 0.</summary>
    Task<decimal> TripRateAsync(int tripId);

    /// <summary>Tamamlanan yolculuğun kesinti tutarını kaydeder.</summary>
    Task SetTripCommissionAsync(int tripId, decimal amount);
}

/// <param name="RuleId">null: bölge ya da yayımlı kural bulunamadı (oran 0).</param>
public record CommissionRule(long? RuleId, decimal RatePercent);

public class ServiceAreaService : IServiceAreaService
{
    public const string KeyExempt = "ServiceArea.ExemptUserIds";
    /// <summary>Panel anahtarı: 1 = komisyon kurallarına bakılır, 0/yok = komisyon kesilmez.</summary>
    public const string KeyEnabled = "Commission.Enabled";
    public const string OutOfAreaMessage = "Bulunduğun bölge hizmet kapsamı dışında.";

    private readonly string _cs;
    private readonly ISystemSettings _settings;
    private readonly ILogger<ServiceAreaService> _logger;

    public ServiceAreaService(IConfiguration configuration, ISystemSettings settings, ILogger<ServiceAreaService> logger)
    {
        _cs = configuration.GetConnectionString("SqlServerConnection")
            ?? throw new ArgumentNullException(nameof(configuration));
        _settings = settings;
        _logger = logger;
    }

    // Aktif bölge: yerel bölge, ülke geneli bölgeden önce.
    private const string ZoneSql =
        "SELECT TOP 1 z.CountryId FROM dbo.FareZones z " +
        "WHERE z.Status = 'Active' AND z.Boundary IS NOT NULL " +
        "AND z.Boundary.STIntersects(geography::Point(@Lat, @Lng, 4326)) = 1 " +
        "ORDER BY CASE WHEN z.ZoneType = 'Local' THEN 0 ELSE 1 END, z.ZoneId";

    public async Task<bool> CanRequestAsync(int passengerId, double latitude, double longitude)
    {
        if (await IsExemptAsync(passengerId)) return true;
        await using var c = new SqlConnection(_cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(ZoneSql, c);
        AddPoint(cmd, latitude, longitude);
        return await cmd.ExecuteScalarAsync() is int;
    }

    public async Task<CommissionRule> CommissionAtAsync(double latitude, double longitude, DateTime utc)
    {
        if (!await _settings.GetBoolAsync(KeyEnabled, false))
            return new CommissionRule(null, 0m);

        await using var c = new SqlConnection(_cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT TOP 1 r.RuleId, r.RatePercent FROM dbo.CommissionRules r " +
            $"WHERE r.CountryId = ({ZoneSql}) AND r.Status = 'Published' " +
            "AND r.ValidFromUtc <= @At AND (r.ValidToUtc IS NULL OR r.ValidToUtc > @At) " +
            "ORDER BY r.ValidFromUtc DESC, r.Version DESC", c);
        AddPoint(cmd, latitude, longitude);
        cmd.Parameters.AddWithValue("@At", utc);
        await using var rd = await cmd.ExecuteReaderAsync();
        if (await rd.ReadAsync())
            return new CommissionRule(rd.GetInt64(0), Math.Clamp(rd.GetDecimal(1), 0m, 100m));

        _logger.LogWarning("Komisyon kuralı bulunamadı ({Lat}, {Lng}); oran 0.", latitude, longitude);
        return new CommissionRule(null, 0m);
    }

    public async Task StampTripAsync(int tripId, double? latitude, double? longitude)
    {
        var rule = latitude is double lat && longitude is double lng
            ? await CommissionAtAsync(lat, lng, DateTime.UtcNow)
            : new CommissionRule(null, 0m);
        await using var c = new SqlConnection(_cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(
            "UPDATE dbo.Trips SET CommissionRuleId = @R, CommissionRatePercent = @P WHERE TripID = @T", c);
        cmd.Parameters.AddWithValue("@R", (object?)rule.RuleId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@P", rule.RatePercent);
        cmd.Parameters.AddWithValue("@T", tripId);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<decimal> TripRateAsync(int tripId)
    {
        await using var c = new SqlConnection(_cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CommissionRatePercent FROM dbo.Trips WHERE TripID = @T", c);
        cmd.Parameters.AddWithValue("@T", tripId);
        if (await cmd.ExecuteScalarAsync() is decimal rate) return Math.Clamp(rate, 0m, 100m);
        _logger.LogWarning("Yolculuk {TripId} için kayıtlı komisyon yok; oran 0.", tripId);
        return 0m;
    }

    public async Task SetTripCommissionAsync(int tripId, decimal amount)
    {
        await using var c = new SqlConnection(_cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand("UPDATE dbo.Trips SET CommissionAmount = @A WHERE TripID = @T", c);
        cmd.Parameters.AddWithValue("@A", amount);
        cmd.Parameters.AddWithValue("@T", tripId);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<bool> IsExemptAsync(int passengerId)
    {
        var list = await _settings.GetAsync(KeyExempt);
        if (string.IsNullOrWhiteSpace(list)) return false;
        var id = passengerId.ToString();
        return list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Contains(id);
    }

    private static void AddPoint(SqlCommand cmd, double lat, double lng)
    {
        cmd.Parameters.AddWithValue("@Lat", lat);
        cmd.Parameters.AddWithValue("@Lng", lng);
    }
}
