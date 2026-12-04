using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace TakiWebApi.Services;

/// <summary>
/// SMTP ile e-posta (noreply@veloxtaxi.com). Ayarlar appsettings.Production.json → "Smtp"
/// (Host, Port, User, Password, FromName). 465 = doğrudan SSL, 587 = STARTTLS.
/// Ayar yoksa <see cref="IsConfigured"/> false döner ve gönderim yapılmaz.
/// </summary>
public interface IEmailSender
{
    bool IsConfigured { get; }
    Task<bool> SendAsync(string to, string subject, string htmlBody, string? textBody = null, CancellationToken ct = default);
    /// <summary>Sunucuya bağlanıp oturum açar, mail göndermez (ayar doğrulaması için).</summary>
    Task<(bool Ok, string? Error)> CheckLoginAsync(CancellationToken ct = default);
}

public class SmtpEmailSender : IEmailSender
{
    private readonly IConfiguration _config;
    private readonly ILogger<SmtpEmailSender> _logger;

    public SmtpEmailSender(IConfiguration config, ILogger<SmtpEmailSender> logger)
    {
        _config = config;
        _logger = logger;
    }

    private string? Host => _config["Smtp:Host"];
    private int Port => int.TryParse(_config["Smtp:Port"], out var p) ? p : 465;
    private string? User => _config["Smtp:User"];
    private string? Password => _config["Smtp:Password"];
    private string FromName => _config["Smtp:FromName"] ?? "Velox Taxi";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(User) && !string.IsNullOrWhiteSpace(Password);

    private SecureSocketOptions Security => Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable;

    public async Task<bool> SendAsync(string to, string subject, string htmlBody, string? textBody = null, CancellationToken ct = default)
    {
        if (!IsConfigured)
        {
            _logger.LogWarning("Smtp ayarlı değil; e-posta gönderilmedi ({Subject})", subject);
            return false;
        }
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(FromName, User));
        msg.To.Add(MailboxAddress.Parse(to));
        msg.Subject = subject;
        msg.Body = new BodyBuilder { HtmlBody = htmlBody, TextBody = textBody }.ToMessageBody();
        try
        {
            using var client = new SmtpClient();
            await client.ConnectAsync(Host, Port, Security, ct);
            await client.AuthenticateAsync(User, Password, ct);
            await client.SendAsync(new SmtpSendRequest(msg), ct);
            await client.DisconnectAsync(true, ct);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "E-posta gönderilemedi ({Subject})", subject);
            return false;
        }
    }

    public async Task<(bool Ok, string? Error)> CheckLoginAsync(CancellationToken ct = default)
    {
        if (!IsConfigured) return (false, "Smtp ayarlı değil");
        try
        {
            using var client = new SmtpClient();
            await client.ConnectAsync(Host, Port, Security, ct);
            await client.AuthenticateAsync(User, Password, ct);
            await client.DisconnectAsync(true, ct);
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.GetType().Name + ": " + ex.Message);
        }
    }
}
