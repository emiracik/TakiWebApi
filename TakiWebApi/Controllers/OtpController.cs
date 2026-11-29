using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TakiWebApi.Data;
using TakiWebApi.Services;

namespace TakiWebApi.Controllers;

/// <summary>
/// SMS doğrulama (uygulamadaki OtpService ile aynı sözleşme):
///   POST api/Auth/otp/send     {phoneNumber, purpose: "register"|"reset"} -> 200
///   POST api/Auth/otp/verify   {phoneNumber, code, purpose}               -> 200 {verificationToken}
///   POST api/Auth/reset-password {phoneNumber, verificationToken, newPassword} -> 200
/// </summary>
[ApiController]
[Route("api/Auth")]
[AllowAnonymous]
[EnableRateLimiting("auth")]
public class OtpController : ControllerBase
{
    private readonly IOtpService _otp;
    private readonly IUserRepository _users;
    private readonly IPasswordService _passwords;
    private readonly IRefreshTokenRepository _refreshTokens;
    private readonly ILogger<OtpController> _logger;

    public OtpController(IOtpService otp, IUserRepository users, IPasswordService passwords,
        IRefreshTokenRepository refreshTokens, ILogger<OtpController> logger)
    {
        _otp = otp;
        _users = users;
        _passwords = passwords;
        _refreshTokens = refreshTokens;
        _logger = logger;
    }

    /// <summary>Uygulama kayıtta SMS doğrulaması isteyip istemeyeceğini buradan öğrenir
    /// (Otp:RequiredForRegister=false ile uygulama güncellemeden kapatılabilir).</summary>
    [HttpGet("otp/status")]
    public IActionResult Status([FromServices] IConfiguration configuration) =>
        Ok(new { required = configuration["Otp:RequiredForRegister"] != "false" });

    [HttpPost("otp/send")]
    public async Task<IActionResult> Send([FromBody] OtpSendRequest request)
    {
        var purpose = request.Purpose;
        if (purpose is not ("register" or "reset"))
            return BadRequest(new { message = "Geçersiz istek." });
        var phone = PhoneNumbers.Normalize(request.PhoneNumber);
        if (phone.Length != 13)
            return BadRequest(new { message = "Geçerli bir cep telefonu numarası gir." });

        var user = await FindUserAsync(request.PhoneNumber);
        if (purpose == "register" && user != null)
            return BadRequest(new { message = "Bu numarayla zaten bir hesap var. Giriş yapabilir ya da şifreni sıfırlayabilirsin." });
        if (purpose == "reset" && user == null)
            return BadRequest(new { message = "Bu numarayla kayıtlı bir hesap bulunamadı." });

        var status = await _otp.SendAsync(phone, purpose, HttpContext.Connection.RemoteIpAddress?.ToString());
        return status switch
        {
            OtpSendStatus.Sent => Ok(new { message = "Kod gönderildi." }),
            OtpSendStatus.TooSoon => StatusCode(429, new { message = "Yeni kod için 1 dakika bekle." }),
            OtpSendStatus.TooMany => StatusCode(429, new { message = "Bugün çok fazla kod istendi. Yarın tekrar dene." }),
            _ => StatusCode(502, new { message = "SMS şu an gönderilemedi. Biraz sonra tekrar dene." }),
        };
    }

    [HttpPost("otp/verify")]
    public async Task<IActionResult> Verify([FromBody] OtpVerifyRequest request)
    {
        if (request.Purpose is not ("register" or "reset"))
            return BadRequest(new { message = "Geçersiz istek." });
        var token = await _otp.VerifyAsync(request.PhoneNumber, request.Purpose, request.Code);
        if (token == null)
            return BadRequest(new { message = "Kod hatalı veya süresi dolmuş." });
        return Ok(new { verificationToken = token });
    }

    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword([FromBody] ResetPasswordRequest request)
    {
        if (!_otp.ValidateToken(request.VerificationToken, request.PhoneNumber, "reset"))
            return BadRequest(new { message = "Doğrulama süresi doldu. Kodu yeniden iste." });
        if (string.IsNullOrWhiteSpace(request.NewPassword) || request.NewPassword.Length < 6)
            return BadRequest(new { message = "Şifre en az 6 karakter olmalı." });

        var user = await FindUserAsync(request.PhoneNumber);
        if (user == null)
            return BadRequest(new { message = "Bu numarayla kayıtlı bir hesap bulunamadı." });

        var ok = await _users.UpdateUserPasswordAsync(user.UserID, _passwords.HashPassword(request.NewPassword));
        if (!ok)
            return StatusCode(500, new { message = "Şifre güncellenemedi." });

        // Eski oturumlar kapansın.
        try
        {
            await _refreshTokens.RevokeAllAsync(user.UserID, "user");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Şifre sıfırlamada oturumlar kapatılamadı: {UserId}", user.UserID);
        }
        return Ok(new { message = "Şifren güncellendi." });
    }

    private async Task<Models.User?> FindUserAsync(string phoneNumber)
    {
        foreach (var candidate in PhoneNumbers.Candidates(phoneNumber))
        {
            var user = await _users.GetUserByPhoneNumberAsync(candidate);
            if (user != null) return user;
        }
        return null;
    }
}

public class OtpSendRequest
{
    public string PhoneNumber { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
}

public class OtpVerifyRequest
{
    public string PhoneNumber { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
}

public class ResetPasswordRequest
{
    public string PhoneNumber { get; set; } = string.Empty;
    public string VerificationToken { get; set; } = string.Empty;
    public string NewPassword { get; set; } = string.Empty;
}
