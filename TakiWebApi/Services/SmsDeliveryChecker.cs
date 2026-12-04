using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace TakiWebApi.Services;

/// <summary>
/// NetGSM'in "00" yanıtı yalnızca gönderimin kuyruğa alındığını söyler; telefona
/// ulaşıp ulaşmadığını söylemez. Bu servis dakikada bir, son 6 saatte iş numarası
/// (" job:...") ile kaydedilmiş SMS'lerin teslim raporunu NetGSM'den alıp
/// SmsLogs.ProviderResponse sonuna " | rapor: ..." olarak ekler. Rapor sunucudan
/// istenir (NetGSM API'si IP kısıtlı; geliştirici makinesinden sorgulanamaz).
/// </summary>
public class SmsDeliveryChecker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly string? _connectionString;
    private readonly ILogger<SmsDeliveryChecker> _logger;

    public SmsDeliveryChecker(IServiceScopeFactory scopes, IConfiguration configuration,
        ILogger<SmsDeliveryChecker> logger)
    {
        _scopes = scopes;
        _connectionString = configuration.GetConnectionString("SqlServerConnection");
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(_connectionString)) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CheckAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SMS teslim raporları kontrol edilemedi");
            }
        }
    }

    private async Task CheckAsync()
    {
        var pending = new List<(int Id, DateTime SentAt, string Response)>();
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        using (var select = new SqlCommand(@"
            SELECT TOP 10 SmsID, SentAt, ProviderResponse FROM SmsLogs
            WHERE SentAt > DATEADD(hour, -6, SYSUTCDATETIME())
              AND SentAt < DATEADD(second, -60, SYSUTCDATETIME())
              AND ProviderResponse LIKE '% job:%'
              AND ProviderResponse NOT LIKE '%| rapor:%'
            ORDER BY SmsID", connection))
        using (var reader = await select.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                pending.Add((reader.GetInt32(0), reader.GetDateTime(1), reader.GetString(2)));
        }
        if (pending.Count == 0) return;

        using var scope = _scopes.CreateScope();
        var sms = scope.ServiceProvider.GetRequiredService<ISmsSender>();
        foreach (var (id, sentAt, response) in pending)
        {
            var jobId = response[(response.IndexOf(" job:", StringComparison.Ordinal) + 5)..].Split(' ')[0];
            var report = await sms.GetReportAsync(jobId, sentAt);
            if (report == null) continue;

            var age = DateTime.UtcNow - sentAt;
            // Operatör raporu dakikalar sürebilir: 30 dk dolana kadar "bekliyor"u yazma.
            if (age < TimeSpan.FromMinutes(30) && IsStillWaiting(report)) continue;

            var updated = response + " | rapor: " + report.Replace("\r", "").Replace("\n", "");
            using var update = new SqlCommand(
                "UPDATE SmsLogs SET ProviderResponse = @R WHERE SmsID = @Id", connection);
            update.Parameters.Add("@R", SqlDbType.NVarChar, 1000).Value =
                updated.Length > 1000 ? updated[..1000] : updated;
            update.Parameters.Add("@Id", SqlDbType.Int).Value = id;
            await update.ExecuteNonQueryAsync();
            _logger.LogInformation("SMS {Id} teslim raporu: {Report}", id, report);
        }
    }

    /// <summary>Rapor henüz yok ya da durum "0" (operatörden yanıt bekleniyor).</summary>
    private static bool IsStillWaiting(string report)
    {
        var space = report.IndexOf(' ');
        if (space < 0) return true;
        // SMS servisi: rapor henüz oluşmadıysa 404 döner.
        if (report.StartsWith("404 ")) return true;
        try
        {
            using var doc = JsonDocument.Parse(report[(space + 1)..]);
            // SMS servisi biçimi: [{status, statusCode, ...}]; statusCode 0 = bekliyor.
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                if (doc.RootElement.GetArrayLength() == 0) return true;
                foreach (var job in doc.RootElement.EnumerateArray())
                    if (job.ValueKind == JsonValueKind.Object &&
                        job.TryGetProperty("statusCode", out var sc) && sc.ToString() == "0")
                        return true;
                return false;
            }
            if (!doc.RootElement.TryGetProperty("jobs", out var jobs) ||
                jobs.ValueKind != JsonValueKind.Array || jobs.GetArrayLength() == 0)
                return true;
            foreach (var job in jobs.EnumerateArray())
                if (job.ValueKind == JsonValueKind.Object &&
                    job.TryGetProperty("status", out var s) && s.ToString() == "0")
                    return true;
            return false;
        }
        catch (JsonException)
        {
            return false; // Beklenmedik biçim: olduğu gibi yaz, teşhis için.
        }
    }
}
