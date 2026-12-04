using System.Text;
using System.Text.Json;

namespace TakiWebApi.Services;

/// <summary>
/// Velox SMS servisi (netgsm.veloxtaxi.com) üzerinden gönderim. Servis NetGSM'in
/// OTP kanalını kullanır; doğrulama kodları standart toplu SMS kanalına göre
/// daha hızlı ve güvenilir iletilir. Panel de aynı servisi kullanır.
/// Ayar (appsettings.Production.json, git'e girmez):
///   "SmsApi": { "BaseUrl": "https://netgsm.veloxtaxi.com/", "ApiKey": "..." }
/// Belge: sunucuda netgsm.veloxtaxi.com\docs\postman\VeloxTaxi-SMS.postman_collection.json
///   POST api/sms/otp            {phoneNumber, text, createdBy} -> 202 {jobId, providerCode, status}
///   GET  api/sms/{jobId}/report -> 200 [{status, statusCode, operatorCode, ...}] | 404 (henüz yok)
/// X-Velox-Client-IP: servisin TrustedBackendIps listesinde olduğumuzda kullanıcının IP'si
/// olarak sayılır (servisin IP başına sınırları kullanıcı başına işler); değilsek yok sayılır.
/// </summary>
public class VeloxSmsServiceSender : ISmsSender
{
    private readonly HttpClient _http;
    private readonly ILogger<VeloxSmsServiceSender> _logger;

    public VeloxSmsServiceSender(HttpClient http, IConfiguration configuration, ILogger<VeloxSmsServiceSender> logger)
    {
        _http = http;
        _logger = logger;
        _http.BaseAddress ??= new Uri(configuration["SmsApi:BaseUrl"] ?? "https://netgsm.veloxtaxi.com/");
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.Remove("X-Api-Key");
        _http.DefaultRequestHeaders.Add("X-Api-Key", configuration["SmsApi:ApiKey"] ?? "");
    }

    public async Task<SmsResult> SendAsync(string phoneNumber, string message, string? clientIp = null)
    {
        var payload = new { phoneNumber = PhoneNumbers.Normalize(phoneNumber), text = message, createdBy = (int?)null };
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/sms/otp")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(clientIp)) request.Headers.Add("X-Velox-Client-IP", clientIp);

        try
        {
            using var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            string? jobId = null, code = null, title = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (p.NameEquals("jobId")) jobId = p.Value.ToString();
                        else if (p.NameEquals("providerCode")) code = p.Value.ToString();
                        else if (p.NameEquals("title")) title = p.Value.ToString();
                    }
                }
            }
            catch (JsonException)
            {
                // Düz metin hata gövdesi.
            }

            var success = response.IsSuccessStatusCode && !string.IsNullOrEmpty(jobId);
            if (!success)
                _logger.LogWarning("SMS servisi gönderim hatası {Status}: {Body}", (int)response.StatusCode, body);
            return new SmsResult(success, code ?? ((int)response.StatusCode).ToString(),
                success ? "OK otp" : title ?? (body.Length > 300 ? body[..300] : body), jobId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SMS servisine ulaşılamadı");
            return new SmsResult(false, null, ex.Message);
        }
    }

    public async Task<string?> GetReportAsync(string jobId, DateTime sentUtc)
    {
        try
        {
            using var response = await _http.GetAsync($"api/sms/{Uri.EscapeDataString(jobId)}/report?page=1&pageSize=10");
            return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SMS servisinden rapor alınamadı");
            return null;
        }
    }
}
