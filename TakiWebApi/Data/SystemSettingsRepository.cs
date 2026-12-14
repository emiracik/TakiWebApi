using System.Globalization;
using Microsoft.Data.SqlClient;

namespace TakiWebApi.Data;

/// <summary>
/// Panelden değiştirilen anahtar/değer ayarları (dbo.SystemSettings, Migrations/010).
/// 30 sn önbelleklenir; tablo yoksa ya da okunamazsa varsayılan değer döner.
/// </summary>
public interface ISystemSettings
{
    Task<string?> GetAsync(string key);
    Task<bool> GetBoolAsync(string key, bool fallback = false);
    Task<decimal> GetDecimalAsync(string key, decimal fallback);
    Task<int> GetIntAsync(string key, int fallback);
    Task<IReadOnlyDictionary<string, string>> GetAllAsync();
    /// Ayarlar hiç okunamadıysa (teknik hata) fırlatır — para hesaplarında varsayılana düşmemek için.
    Task<bool> GetBoolStrictAsync(string key, bool fallback = false);
}

public class SystemSettingsRepository : ISystemSettings
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private readonly string _connectionString;
    private readonly ILogger<SystemSettingsRepository> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private Dictionary<string, string> _cache = new();
    private DateTime _loadedAt = DateTime.MinValue;
    private bool _everLoaded;

    public SystemSettingsRepository(IConfiguration configuration, ILogger<SystemSettingsRepository> logger)
    {
        _connectionString = configuration.GetConnectionString("SqlServerConnection")
            ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger;
    }

    public async Task<string?> GetAsync(string key)
    {
        if (DateTime.UtcNow - _loadedAt > CacheFor) await ReloadAsync();
        return _cache.TryGetValue(key, out var v) ? v : null;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync()
    {
        if (DateTime.UtcNow - _loadedAt > CacheFor) await ReloadAsync();
        return _cache;
    }

    public async Task<bool> GetBoolAsync(string key, bool fallback = false)
    {
        var v = (await GetAsync(key))?.Trim().ToLowerInvariant();
        return v switch
        {
            "1" or "true" or "on" or "evet" => true,
            "0" or "false" or "off" or "hayır" or "hayir" => false,
            _ => fallback,
        };
    }

    public async Task<bool> GetBoolStrictAsync(string key, bool fallback = false)
    {
        if (DateTime.UtcNow - _loadedAt > CacheFor) await ReloadAsync();
        if (!_everLoaded)
            throw new InvalidOperationException("SystemSettings okunamadı; değer bilinmiyor.");
        return await GetBoolAsync(key, fallback);
    }

    public async Task<decimal> GetDecimalAsync(string key, decimal fallback)
    {
        var v = (await GetAsync(key))?.Trim().Replace(',', '.');
        return decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : fallback;
    }

    public async Task<int> GetIntAsync(string key, int fallback)
    {
        var v = (await GetAsync(key))?.Trim();
        return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : fallback;
    }

    private async Task ReloadAsync()
    {
        await _lock.WaitAsync();
        try
        {
            if (DateTime.UtcNow - _loadedAt <= CacheFor) return;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var c = new SqlConnection(_connectionString);
            await c.OpenAsync();
            using var cmd = new SqlCommand(
                "IF OBJECT_ID(N'dbo.SystemSettings', N'U') IS NOT NULL SELECT SettingKey, SettingValue FROM dbo.SystemSettings", c);
            using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) map[r.GetString(0)] = r.GetString(1);
            _cache = map;
            _loadedAt = DateTime.UtcNow;
            _everLoaded = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SystemSettings okunamadı; önceki/varsayılan değerler kullanılıyor");
            // Hiç okunamadıysa bir sonraki istekte hemen yeniden dene; okunmuşsa önceki değerler 30 sn geçerli.
            _loadedAt = _everLoaded ? DateTime.UtcNow : DateTime.MinValue;
        }
        finally
        {
            _lock.Release();
        }
    }
}
