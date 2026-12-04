using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace TakiWebApi.Services;

public enum OtpSendStatus { Sent, TooSoon, TooMany, SmsFailed }

public interface IOtpService
{
    Task<OtpSendStatus> SendAsync(string phoneNumber, string purpose, string? ip);

    /// <summary>Kod doğruysa kısa ömürlü doğrulama jetonu, değilse null.</summary>
    Task<string?> VerifyAsync(string phoneNumber, string purpose, string code);

    /// <summary>Jeton bu telefon ve amaç için geçerli mi (süresi dolmamış, imzası doğru).</summary>
    bool ValidateToken(string? token, string phoneNumber, string purpose);
}

/// <summary>
/// SMS doğrulama kodu (OTP). Kod veritabanında (dbo.OtpRequests) düz değil
/// HMAC olarak saklanır, 5 dk geçerlidir, en fazla 5 deneme hakkı vardır.
/// Aynı numaraya 60 sn'de bir, 24 saatte en fazla 6 kod gönderilir.
/// Doğrulanınca 15 dk geçerli, imzalı bir jeton döner; kayıt ve şifre
/// sıfırlama bu jetonu ister (Migrations/006_otp.sql).
/// </summary>
public class OtpService : IOtpService
{
    private const int CodeLength = 6;
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ResendAfter = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(15);
    private const int MaxPerDay = 6;
    private const int MaxAttempts = 5;

    private readonly string _connectionString;
    private readonly byte[] _key;
    private readonly ISmsSender _sms;
    private readonly ILogger<OtpService> _logger;

    public OtpService(IConfiguration configuration, ISmsSender sms, ILogger<OtpService> logger)
    {
        _connectionString = configuration.GetConnectionString("SqlServerConnection")
            ?? throw new ArgumentNullException(nameof(configuration), "Connection string cannot be null");
        var secret = configuration["Otp:Secret"] ?? configuration["JwtSettings:SecretKey"]
            ?? throw new ArgumentNullException(nameof(configuration), "OTP anahtarı yok");
        _key = SHA256.HashData(Encoding.UTF8.GetBytes("velox-otp|" + secret));
        _sms = sms;
        _logger = logger;
    }

    public async Task<OtpSendStatus> SendAsync(string phoneNumber, string purpose, string? ip)
    {
        var phone = PhoneNumbers.Normalize(phoneNumber);
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        // Sıklık sınırı.
        using (var check = new SqlCommand(@"
            SELECT MAX(CreatedDate), COUNT(*) FROM OtpRequests
            WHERE PhoneNumber = @Phone AND CreatedDate > DATEADD(HOUR, -24, SYSUTCDATETIME())", connection))
        {
            check.Parameters.Add("@Phone", SqlDbType.NVarChar, 20).Value = phone;
            using var reader = await check.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                var last = reader.IsDBNull(0) ? (DateTime?)null : reader.GetDateTime(0);
                var count = reader.GetInt32(1);
                if (last != null && DateTime.UtcNow - DateTime.SpecifyKind(last.Value, DateTimeKind.Utc) < ResendAfter)
                    return OtpSendStatus.TooSoon;
                if (count >= MaxPerDay)
                    return OtpSendStatus.TooMany;
            }
        }

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

        int otpId;
        using (var insert = new SqlCommand(@"
            INSERT INTO OtpRequests (PhoneNumber, OTPCode, ExpirationTime, IsUsed, RequestIP, RequestSource, CreatedDate, IsDeleted, Attempts)
            OUTPUT INSERTED.OtpID
            VALUES (@Phone, @Hash, @Expires, 0, @Ip, @Purpose, SYSUTCDATETIME(), 0, 0)", connection))
        {
            insert.Parameters.Add("@Phone", SqlDbType.NVarChar, 20).Value = phone;
            insert.Parameters.Add("@Hash", SqlDbType.NVarChar, 100).Value = Hash(phone, purpose, code);
            insert.Parameters.Add("@Expires", SqlDbType.DateTime2).Value = DateTime.UtcNow.Add(CodeLifetime);
            insert.Parameters.Add("@Ip", SqlDbType.NVarChar, 50).Value = (object?)ip ?? DBNull.Value;
            insert.Parameters.Add("@Purpose", SqlDbType.NVarChar, 100).Value = purpose;
            otpId = (int)(await insert.ExecuteScalarAsync())!;
        }

        // NetGSM OTP kanalı Türkçe karakter kabul etmez; metin ASCII tutulur.
        var message = $"Velox Taxi dogrulama kodun: {code}. Bu kodu kimseyle paylasma.";
        var result = await _sms.SendAsync(phone, message, ip);

        using (var log = new SqlCommand(@"
            INSERT INTO SmsLogs (PhoneNumber, MessageBody, IsSuccess, SentAt, ProviderResponse, OTPID, CreatedDate, IsDeleted)
            VALUES (@Phone, @Body, @Ok, SYSUTCDATETIME(), @Response, @OtpId, SYSUTCDATETIME(), 0)", connection))
        {
            log.Parameters.Add("@Phone", SqlDbType.NVarChar, 20).Value = phone;
            // Kodun kendisi loglanmaz.
            log.Parameters.Add("@Body", SqlDbType.NVarChar, 1000).Value = message.Replace(code, "******");
            log.Parameters.Add("@Ok", SqlDbType.Bit).Value = result.Success;
            var response = ((result.Code ?? "") + " " + (result.Message ?? "")).Trim();
            // İş numarası: SmsDeliveryChecker bununla NetGSM'den teslim raporunu alır.
            if (!string.IsNullOrEmpty(result.JobId)) response += " job:" + result.JobId;
            log.Parameters.Add("@Response", SqlDbType.NVarChar, 1000).Value =
                response.Length > 1000 ? response[..1000] : response;
            log.Parameters.Add("@OtpId", SqlDbType.Int).Value = otpId;
            await log.ExecuteNonQueryAsync();
        }

        if (!result.Success)
        {
            // Gönderilemeyen kod kullanılamasın ve sıklık sınırını yemesin.
            using var drop = new SqlCommand("DELETE FROM OtpRequests WHERE OtpID = @Id", connection);
            drop.Parameters.Add("@Id", SqlDbType.Int).Value = otpId;
            await drop.ExecuteNonQueryAsync();
            _logger.LogWarning("OTP SMS gönderilemedi: {Message}", result.Message);
            return OtpSendStatus.SmsFailed;
        }
        return OtpSendStatus.Sent;
    }

    public async Task<string?> VerifyAsync(string phoneNumber, string purpose, string code)
    {
        var phone = PhoneNumbers.Normalize(phoneNumber);
        code = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (code.Length != CodeLength) return null;

        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();

        int otpId;
        string hash;
        using (var find = new SqlCommand(@"
            SELECT TOP 1 OtpID, OTPCode FROM OtpRequests
            WHERE PhoneNumber = @Phone AND RequestSource = @Purpose AND IsUsed = 0 AND IsDeleted = 0
              AND ExpirationTime > SYSUTCDATETIME() AND Attempts < @Max
            ORDER BY CreatedDate DESC", connection))
        {
            find.Parameters.Add("@Phone", SqlDbType.NVarChar, 20).Value = phone;
            find.Parameters.Add("@Purpose", SqlDbType.NVarChar, 100).Value = purpose;
            find.Parameters.Add("@Max", SqlDbType.Int).Value = MaxAttempts;
            using var reader = await find.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return null;
            otpId = reader.GetInt32(0);
            hash = reader.GetString(1);
        }

        var ok = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(Hash(phone, purpose, code)));

        using (var update = new SqlCommand(ok
            ? "UPDATE OtpRequests SET IsUsed = 1, UsedAt = SYSUTCDATETIME(), Attempts = Attempts + 1 WHERE OtpID = @Id"
            : "UPDATE OtpRequests SET Attempts = Attempts + 1 WHERE OtpID = @Id", connection))
        {
            update.Parameters.Add("@Id", SqlDbType.Int).Value = otpId;
            await update.ExecuteNonQueryAsync();
        }
        return ok ? CreateToken(phone, purpose) : null;
    }

    public bool ValidateToken(string? token, string phoneNumber, string purpose)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var parts = token.Split('.');
        if (parts.Length != 2) return false;
        string payload;
        try
        {
            payload = Encoding.UTF8.GetString(FromBase64Url(parts[0]));
        }
        catch (FormatException)
        {
            return false;
        }
        var expected = Sign(parts[0]);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(parts[1])))
            return false;

        var fields = payload.Split('|');
        if (fields.Length != 3 || !long.TryParse(fields[2], out var expires)) return false;
        return fields[0] == PhoneNumbers.Normalize(phoneNumber)
            && fields[1] == purpose
            && DateTimeOffset.UtcNow.ToUnixTimeSeconds() < expires;
    }

    private string CreateToken(string phone, string purpose)
    {
        var expires = DateTimeOffset.UtcNow.Add(TokenLifetime).ToUnixTimeSeconds();
        var body = ToBase64Url(Encoding.UTF8.GetBytes($"{phone}|{purpose}|{expires}"));
        return body + "." + Sign(body);
    }

    private string Hash(string phone, string purpose, string code) =>
        Convert.ToBase64String(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"code|{phone}|{purpose}|{code}")));

    private string Sign(string body) =>
        ToBase64Url(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes("token|" + body)));

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
