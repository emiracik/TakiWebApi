using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace TakiWebApi.Services;

public record SmsResult(bool Success, string? Code, string? Message, string? JobId = null);

public interface ISmsSender
{
    /// <summary>Telefon "+90..." ya da "05..." biçiminde olabilir.</summary>
    /// <param name="clientIp">Uygulamayı kullanan kişinin IP'si (SMS servisinin kötüye kullanım sınırları için).</param>
    Task<SmsResult> SendAsync(string phoneNumber, string message, string? clientIp = null);

    /// <summary>Teslim raporu: "HTTP-durum ham-gövde"; ağ hatasında null.</summary>
    Task<string?> GetReportAsync(string jobId, DateTime sentUtc);
}

/// <summary>
/// NetGSM REST v2 ile SMS gönderimi (D:\GitHub\SmsApi'deki sarmalayıcının
/// buraya taşınmış hali). Ayar (appsettings.Production.json, git'e girmez):
///   "NetGsm": { "UserCode": "...", "Password": "...", "MsgHeader": "..." }
/// Ayar yoksa gönderim başarısız döner ve loglanır.
/// "SmsApi:ApiKey" tanımlıysa bunun yerine <see cref="VeloxSmsServiceSender"/> kullanılır (Program.cs).
/// </summary>
public class NetGsmSmsSender : ISmsSender
{
    private readonly HttpClient _http;
    private readonly IConfiguration _configuration;
    private readonly ILogger<NetGsmSmsSender> _logger;

    public NetGsmSmsSender(HttpClient http, IConfiguration configuration, ILogger<NetGsmSmsSender> logger)
    {
        _http = http;
        _configuration = configuration;
        _logger = logger;
        _http.BaseAddress ??= new Uri(configuration["NetGsm:BaseUrl"] ?? "https://api.netgsm.com.tr/");
        _http.Timeout = TimeSpan.FromSeconds(15);
    }

    public async Task<SmsResult> SendAsync(string phoneNumber, string message, string? clientIp = null)
    {
        var userCode = _configuration["NetGsm:UserCode"];
        var password = _configuration["NetGsm:Password"];
        var header = _configuration["NetGsm:MsgHeader"];
        if (string.IsNullOrEmpty(userCode) || string.IsNullOrEmpty(password))
        {
            _logger.LogError("NetGsm:UserCode / NetGsm:Password tanımlı değil; SMS gönderilemedi.");
            return new SmsResult(false, null, "SMS servisi yapılandırılmamış");
        }

        // NetGSM numarayı başında 0/90 olmadan 10 hane bekler.
        var tenDigits = PhoneNumbers.Normalize(phoneNumber)[3..];
        var payload = new
        {
            msgheader = header,
            encoding = "TR",
            iysfilter = "0",
            appname = "VeloxTaxi",
            messages = new[] { new { msg = message, no = tenDigits } }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "sms/rest/v2/send")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userCode}:{password}")));

        try
        {
            using var response = await _http.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            string? code = null, jobId = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.NameEquals("code")) code = p.Value.ToString();
                    else if (p.Name.Equals("jobid", StringComparison.OrdinalIgnoreCase)) jobId = p.Value.ToString();
                }
            }
            catch (JsonException)
            {
                // Bazı hatalarda düz metin döner.
            }

            var error = Describe(code);
            var success = response.IsSuccessStatusCode && code != null && error == null;
            if (!success)
                _logger.LogWarning("NetGSM gönderim hatası {Status} kod {Code}: {Body}", (int)response.StatusCode, code, body);
            return new SmsResult(success, code, success ? "OK" : error ?? body, jobId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "NetGSM'e ulaşılamadı");
            return new SmsResult(false, null, ex.Message);
        }
    }

    public async Task<string?> GetReportAsync(string jobId, DateTime sentUtc)
    {
        var userCode = _configuration["NetGsm:UserCode"];
        var password = _configuration["NetGsm:Password"];
        if (string.IsNullOrEmpty(userCode) || string.IsNullOrEmpty(password)) return null;

        // NetGSM tarihleri Türkiye saatiyle ister; iş numarası da verilir.
        var tr = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "Turkey Standard Time" : "Europe/Istanbul");
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(sentUtc, DateTimeKind.Utc), tr);
        var payload = new
        {
            bulkIds = new[] { jobId },
            startdate = local.AddMinutes(-5).ToString("dd.MM.yyyy HH:mm:ss"),
            stopdate = local.AddMinutes(60).ToString("dd.MM.yyyy HH:mm:ss"),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "sms/rest/v2/report")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userCode}:{password}")));
        try
        {
            using var response = await _http.SendAsync(request);
            return $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "NetGSM raporu alınamadı");
            return null;
        }
    }

    private static string? Describe(string? code) => code switch
    {
        "20" => "Mesaj metni hatalı veya çok uzun",
        "30" => "Geçersiz kullanıcı adı/şifre veya API erişim izni yok (IP kısıtı olabilir)",
        "40" => "Mesaj başlığı sistemde tanımlı değil",
        "50" => "Hesapla İYS kontrollü gönderim yapılamıyor",
        "51" => "İYS marka bilgisi bulunamadı",
        "70" => "Hatalı parametre",
        "80" => "Gönderim sınırı aşıldı",
        "85" => "Aynı numaraya 1 dakika içinde tekrar gönderim",
        _ => null
    };
}
