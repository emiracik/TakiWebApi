using Microsoft.Data.SqlClient;
using TakiWebApi.Data;

namespace TakiWebApi.Services;

/// <summary>
/// Hizmet bölgesi ve ülke bazlı komisyon — hepsi panel verisinden (Migrations/007, 013):
/// <list type="bullet">
/// <item>Alış noktası <c>FareZones</c>'ta Status='Active' bir sınırın içinde değilse hizmet yok.</item>
/// <item>Komisyon: o bölgenin ülkesinde verilen anda geçerli, Status='Published' <c>CommissionRules</c>.
///   Kabul anında yolculuğa yazılır (yolculuk kaydıyla aynı INSERT), hakediş o oranla hesaplanır.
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

    /// <summary>Yolculuk açılırken: kural (koordinat yoksa oran 0); teknik hatada null ve log.</summary>
    Task<CommissionRule?> TryCommissionAtAsync(double? latitude, double? longitude, DateTime utc);

    /// <summary>Yolculuğun kabulde yazılan oranı. Yazılamamışsa kabul anının kuralıyla yeniden
    /// arar ve yazar; o da olmazsa fırlatır (hakediş yazılmaz).</summary>
    Task<decimal> TripRateAsync(int tripId);

    /// <summary>Tamamlanan yolculuğun kesinti tutarını kaydeder.</summary>
    Task SetTripCommissionAsync(int tripId, decimal amount);

    /// <summary>İptal (PassengerCancel) / gelmeme (PassengerNoShow) koşulları: noktadaki aktif bölgenin
    /// ülkesinde şu an geçerli Published CancellationRules. Önizleme ve işlem aynı fonksiyonu kullanır.
    /// Kural yoksa ücret 0 ve varsayılan bekleme (iptal 3 dk, gelmeme 5 dk), log.</summary>
    Task<CancellationTerms> CancellationTermsAsync(double latitude, double longitude, string eventType);

    /// <summary>Noktayı kapsayan aktif bölge (çağrıdaki kuralla aynı, yerel önce); yoksa null.</summary>
    Task<ZoneInfo?> ZoneAtAsync(double latitude, double longitude);

    /// <summary>Mağaza inceleme hesabı gibi bölge kontrolünden muaf yolcu mu.</summary>
    Task<bool> IsExemptAsync(int passengerId);
}

/// <param name="TariffCurrency">Ücret önizlemesinin kullanacağı yayımlı ekonomi tarifesinin para birimi;
/// null: tarife yok, ücret sabit TRY ile hesaplanır.</param>
public record ZoneInfo(int ZoneId, string Name, string CountryCode, string CountryCurrency, string? TariffCurrency);

/// <param name="RuleId">null: bölge ya da yayımlı kural bulunamadı (oran 0).</param>
public record CommissionRule(long? RuleId, decimal RatePercent);

/// <param name="WaitSeconds">İptalde: kabulden sonra ücretsiz süre. Gelmemede: kapıya varıştan sonra asgari bekleme.</param>
/// <param name="CurrencyCode">null: kural yok (ücret 0).</param>
// PlatformSharePercent: iptal/gelmeme ücretinin platforma kalan yüzdesi; kalanı sürücünün hakedişi.
public record CancellationTerms(long? RuleId, int WaitSeconds, decimal Fee, string? CurrencyCode,
    decimal PlatformSharePercent = 0m);

public class ServiceAreaService : IServiceAreaService
{
    public const string KeyExempt = "ServiceArea.ExemptUserIds";
    /// <summary>Panel anahtarı: 1 = komisyon kurallarına bakılır, 0/yok = komisyon kesilmez.</summary>
    public const string KeyEnabled = "Commission.Enabled";
    public const string OutOfAreaMessage = "Bulunduğun bölge hizmet kapsamı dışında.";
    public const string PassengerCancel = "PassengerCancel";
    public const string PassengerNoShow = "PassengerNoShow";
    private const int DefaultCancelGraceSeconds = 180;
    private const int DefaultNoShowWaitSeconds = 300;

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

    // Noktayı kapsayan bölge (alias z, parametreler @Lat/@Lng) — taksi, ayık sürücü önizleme ve
    // gerçek çağrı aynı kuralı kullanır: Active bölge, sınırı noktayı içerir; ülke geneli bölge
    // yalnızca ülkenin CoverageMode'u 'Country' iken sayılır. Sıralamada yerel bölge önce gelir.
    public const string ZoneMatchSql =
        "z.Status = 'Active' AND z.Boundary IS NOT NULL " +
        "AND z.Boundary.STIntersects(geography::Point(@Lat, @Lng, 4326)) = 1 " +
        "AND (z.ZoneType = 'Local' OR EXISTS (SELECT 1 FROM dbo.ServiceCountries sc " +
        "WHERE sc.CountryId = z.CountryId AND sc.CoverageMode = 'Country')) " +
        // Ülke panelde 'Closed' ise o ülkenin hiçbir bölgesi hizmet vermez ('Draft' engellemez).
        "AND NOT EXISTS (SELECT 1 FROM dbo.ServiceCountries sx WHERE sx.CountryId = z.CountryId AND sx.Status = 'Closed')";
    public const string ZoneOrderSql = "CASE WHEN z.ZoneType = 'Local' THEN 0 ELSE 1 END";

    private const string ZoneSql =
        "SELECT TOP 1 z.CountryId FROM dbo.FareZones z WHERE " + ZoneMatchSql +
        " ORDER BY " + ZoneOrderSql + ", z.ZoneId";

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
        // Ayar okunamazsa fırlatır (oran %0'a düşmez): kabulde oran NULL kalır, tamamlanınca
        // yeniden aranır; yine okunamazsa hakediş bekletilir (Eren 14 Aralık).
        if (!await _settings.GetBoolStrictAsync(KeyEnabled, false))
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

    public async Task<CommissionRule?> TryCommissionAtAsync(double? latitude, double? longitude, DateTime utc)
    {
        if (latitude is not double lat || longitude is not double lng) return new CommissionRule(null, 0m);
        try
        {
            return await CommissionAtAsync(lat, lng, utc);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Komisyon kuralı okunamadı ({Lat}, {Lng}); yolculuk oransız açılıyor, tamamlanınca yeniden aranacak.", lat, lng);
            return null;
        }
    }

    public async Task<decimal> TripRateAsync(int tripId)
    {
        await using var c = new SqlConnection(_cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT CommissionRatePercent, StartLatitude, StartLongitude, StartTime FROM dbo.Trips WHERE TripID = @T", c);
        cmd.Parameters.AddWithValue("@T", tripId);
        double? lat = null, lng = null;
        DateTime at = DateTime.UtcNow;
        await using (var rd = await cmd.ExecuteReaderAsync())
        {
            if (!await rd.ReadAsync()) throw new InvalidOperationException($"Yolculuk {tripId} bulunamadı.");
            if (!rd.IsDBNull(0)) return Math.Clamp(rd.GetDecimal(0), 0m, 100m);
            if (!rd.IsDBNull(1)) lat = rd.GetDouble(1);
            if (!rd.IsDBNull(2)) lng = rd.GetDouble(2);
            if (!rd.IsDBNull(3)) at = rd.GetDateTime(3);
        }

        // Kabulde yazılamamış: kabul anının kuralıyla yeniden ara (hata olursa fırlatır,
        // hakediş yazılmaz ve sonraki onay/tamamlama denemesinde tekrar aranır).
        _logger.LogWarning("Yolculuk {TripId} oransız; kabul anı ({At}) kuralı yeniden aranıyor.", tripId, at);
        var rule = lat is double la && lng is double lo ? await CommissionAtAsync(la, lo, at) : new CommissionRule(null, 0m);
        await using var up = new SqlCommand(
            "UPDATE dbo.Trips SET CommissionRuleId = @R, CommissionRatePercent = @P WHERE TripID = @T AND CommissionRatePercent IS NULL", c);
        up.Parameters.AddWithValue("@R", (object?)rule.RuleId ?? DBNull.Value);
        up.Parameters.AddWithValue("@P", rule.RatePercent);
        up.Parameters.AddWithValue("@T", tripId);
        await up.ExecuteNonQueryAsync();
        return rule.RatePercent;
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

    public async Task<CancellationTerms> CancellationTermsAsync(double latitude, double longitude, string eventType)
    {
        await using var c = new SqlConnection(_cs);
        await c.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT TOP 1 r.CancellationRuleId, r.WaitSeconds, r.FeeAmount, r.CurrencyCode, r.PlatformSharePercent FROM dbo.CancellationRules r " +
            $"WHERE r.CountryId = ({ZoneSql}) AND r.EventType = @E AND r.Status = 'Published' " +
            "AND r.ValidFromUtc <= SYSUTCDATETIME() AND (r.ValidToUtc IS NULL OR r.ValidToUtc > SYSUTCDATETIME()) " +
            "ORDER BY r.ValidFromUtc DESC, r.Version DESC", c);
        AddPoint(cmd, latitude, longitude);
        cmd.Parameters.AddWithValue("@E", eventType);
        await using var rd = await cmd.ExecuteReaderAsync();
        if (await rd.ReadAsync())
            return new CancellationTerms(rd.GetInt64(0), rd.GetInt32(1), Math.Max(0m, rd.GetDecimal(2)), rd.GetString(3).Trim(),
                Math.Clamp(rd.GetDecimal(4), 0m, 100m));

        var wait = eventType == PassengerNoShow ? DefaultNoShowWaitSeconds : DefaultCancelGraceSeconds;
        _logger.LogWarning("{Event} kuralı bulunamadı ({Lat}, {Lng}); ücret 0, bekleme {Wait} sn.", eventType, latitude, longitude, wait);
        return new CancellationTerms(null, wait, 0m, null);
    }

    public async Task<ZoneInfo?> ZoneAtAsync(double latitude, double longitude)
    {
        await using var c = new SqlConnection(_cs);
        await c.OpenAsync();
        // Tarife para birimi: MatchingRepository.PublishedTariffAsync ile aynı sıra; önce ekonomi,
        // ekonomi yoksa yayımlı herhangi bir sınıf (iş 61: tek sınıf tanımlıyken "tarife yok" denmesin).
        await using var cmd = new SqlCommand(
            "SELECT TOP 1 z.ZoneId, z.Name, sc.CountryCode, sc.CurrencyCode, " +
            "(SELECT TOP 1 t.CurrencyCode FROM dbo.FareTariffs t JOIN dbo.FareZones z2 ON z2.ZoneId = t.ZoneId " +
            " WHERE t.Status = 'Published' " +
            " AND t.ValidFromUtc <= SYSUTCDATETIME() AND (t.ValidToUtc IS NULL OR t.ValidToUtc > SYSUTCDATETIME()) " +
            " AND " + ZoneMatchSql.Replace("z.", "z2.") + " " +
            " ORDER BY CASE WHEN t.VehicleClass = 'economy' THEN 0 ELSE 1 END, " +
            ZoneOrderSql.Replace("z.", "z2.") + ", t.ValidFromUtc DESC, t.Version DESC) " +
            "FROM dbo.FareZones z JOIN dbo.ServiceCountries sc ON sc.CountryId = z.CountryId WHERE " + ZoneMatchSql +
            " ORDER BY " + ZoneOrderSql + ", z.ZoneId", c);
        AddPoint(cmd, latitude, longitude);
        await using var rd = await cmd.ExecuteReaderAsync();
        if (!await rd.ReadAsync()) return null;
        return new ZoneInfo(rd.GetInt32(0), rd.GetString(1), rd.GetString(2).Trim(), rd.GetString(3).Trim(),
            rd.IsDBNull(4) ? null : rd.GetString(4).Trim());
    }

    public async Task<bool> IsExemptAsync(int passengerId)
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
