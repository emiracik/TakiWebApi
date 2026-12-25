using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using TakiWebApi.Data;

namespace TakiWebApi.Controllers;

/// <summary>
/// Uygulamanın yeni sürüm gerektirmeden panelden değiştirilebilen kısımları (Migrations/011):
/// <list type="bullet">
/// <item><c>GET api/app-config?lang=xx</c> — SystemSettings'teki "App." ile başlayan ayarlar
///   (önek atılarak) ve seçili dil için metin düzeltmeleri (AppTranslations).</item>
/// <item><c>GET api/app-config/faqs?audience=passenger|driver&amp;lang=xx</c> — SSS listesi
///   (FAQs.Audience/LanguageCode). Boş dönerse uygulama kendi içindeki SSS'yi gösterir.</item>
/// </list>
/// Giriş gerektirmez: açılışta ve giriş ekranında da okunur. Gizli bilgi konmamalıdır.
/// </summary>
[ApiController]
[AllowAnonymous]
public class AppConfigController : ControllerBase
{
    private const string SettingPrefix = "App.";
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    private static readonly HashSet<string> Languages = new(StringComparer.OrdinalIgnoreCase)
        { "tr", "az", "en", "ru", "uz", "bg" };
    private static readonly HashSet<string> Audiences = new(StringComparer.OrdinalIgnoreCase)
        { "passenger", "driver" };

    private static readonly ConcurrentDictionary<string, (DateTime At, object Value)> Cache = new();

    private readonly ISystemSettings _settings;
    private readonly string _cs;
    private readonly ILogger<AppConfigController> _logger;

    public AppConfigController(ISystemSettings settings, IConfiguration config, ILogger<AppConfigController> logger)
    {
        _settings = settings;
        _cs = config.GetConnectionString("SqlServerConnection") ?? "";
        _logger = logger;
    }

    [HttpGet("api/app-config")]
    public async Task<IActionResult> Get([FromQuery] string? lang)
    {
        var settings = (await _settings.GetAllAsync())
            .Where(kv => kv.Key.StartsWith(SettingPrefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(kv => kv.Key[SettingPrefix.Length..], kv => kv.Value);

        var code = lang is not null && Languages.Contains(lang) ? lang.ToLowerInvariant() : null;
        var translations = code is null
            ? new Dictionary<string, string>()
            : await CachedAsync($"tr:{code}", () => LoadTranslationsAsync(code));

        return Ok(new { settings, translations });
    }

    public record FaqItem(string Question, string Answer);

    [HttpGet("api/app-config/faqs")]
    public async Task<IActionResult> Faqs([FromQuery] string audience, [FromQuery] string? lang)
    {
        if (!Audiences.Contains(audience)) return BadRequest(new { message = "audience: passenger | driver" });
        var code = lang is not null && Languages.Contains(lang) ? lang.ToLowerInvariant() : "tr";
        var aud = audience.ToLowerInvariant();
        var items = await CachedAsync($"faq:{aud}:{code}", () => LoadFaqsAsync(aud, code));
        return Ok(items);
    }

    private static async Task<T> CachedAsync<T>(string key, Func<Task<T>> load) where T : class
    {
        if (Cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < CacheFor) return (T)hit.Value;
        var value = await load();
        Cache[key] = (DateTime.UtcNow, value);
        return value;
    }

    private async Task<Dictionary<string, string>> LoadTranslationsAsync(string lang)
    {
        var map = new Dictionary<string, string>();
        try
        {
            await using var c = new SqlConnection(_cs);
            await c.OpenAsync();
            await using var cmd = new SqlCommand(
                "IF OBJECT_ID(N'dbo.AppTranslations', N'U') IS NOT NULL " +
                "SELECT SourceText, Translation FROM dbo.AppTranslations WHERE LanguageCode=@L AND IsActive=1", c);
            cmd.Parameters.AddWithValue("@L", lang);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) map[r.GetString(0)] = r.GetString(1);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AppTranslations okunamadı ({Lang})", lang);
        }
        return map;
    }

    private async Task<List<FaqItem>> LoadFaqsAsync(string audience, string lang)
    {
        var list = new List<FaqItem>();
        try
        {
            await using var c = new SqlConnection(_cs);
            await c.OpenAsync();
            await using var cmd = new SqlCommand(
                "IF COL_LENGTH(N'dbo.FAQs', N'Audience') IS NOT NULL " +
                "EXEC sp_executesql N'SELECT Question, Answer FROM dbo.FAQs " +
                "WHERE IsActive=1 AND ISNULL(IsDeleted,0)=0 AND ISNULL(NULLIF(Audience, ''''), ''all'') IN (@A, ''all'') AND LanguageCode=@L " +
                "ORDER BY ISNULL(SortOrder, 2147483647), FAQID', N'@A varchar(20), @L varchar(5)', @A=@A, @L=@L", c);
            cmd.Parameters.AddWithValue("@A", audience);
            cmd.Parameters.AddWithValue("@L", lang);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) list.Add(new FaqItem(r.GetString(0), r.GetString(1)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FAQs okunamadı ({Audience}/{Lang})", audience, lang);
        }
        return list;
    }
}
