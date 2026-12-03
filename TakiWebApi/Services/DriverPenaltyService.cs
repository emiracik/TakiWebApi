using TakiWebApi.Data;

namespace TakiWebApi.Services;

/// <summary>
/// Şoför cezalarının tek giriş noktası (Migrations/010). Davranış panelden
/// <c>SystemSettings</c> ile aç/kapa yapılır:
///   DriverPenalty.Amount             tutar (varsayılan 50 ₺)
///   DriverPenalty.CouponToPassenger  ceza tutarında kupon mağdur yolcuya
///   DriverPenalty.BlockUntilPaid     ödenmemiş ceza varken şoför çalışamaz
///   DriverPenalty.NoShowBan          tekrarlayan gelmemede planlı yolculuk yasağı
/// Hepsi kapalıyken ceza yalnızca kaydedilir ve şoföre uyarı olarak gösterilir.
/// </summary>
public interface IDriverPenaltyService
{
    Task<decimal> AmountAsync();

    /// <summary>Cezayı kaydeder, açıksa yolcuya kupon verir; işlenen tutarı döner.</summary>
    Task<decimal> IssueAsync(int driverId, int scheduledRideId, int passengerUserId, string type, string note);

    Task<PenaltyStatus> GetStatusAsync(int driverId);

    Task<bool> NoShowBanEnabledAsync();
}

/// <param name="Blocked">Ödenmemiş ceza var ve panelde "ödenene kadar çalışamaz" açık.</param>
public record PenaltyStatus(int UnpaidCount, decimal UnpaidTotal, bool BlockEnabled, bool Blocked, string? Message);

public class DriverPenaltyService : IDriverPenaltyService
{
    public const string KeyAmount = "DriverPenalty.Amount";
    public const string KeyCoupon = "DriverPenalty.CouponToPassenger";
    public const string KeyCouponDays = "DriverPenalty.CouponValidDays";
    public const string KeyBlock = "DriverPenalty.BlockUntilPaid";
    public const string KeyBan = "DriverPenalty.NoShowBan";

    private readonly ISystemSettings _settings;
    private readonly IDriverScheduleRepository _schedule;
    private readonly IPromotionRepository _promotions;
    private readonly IPushNotificationService _push;
    private readonly ILogger<DriverPenaltyService> _logger;

    public DriverPenaltyService(ISystemSettings settings, IDriverScheduleRepository schedule,
        IPromotionRepository promotions, IPushNotificationService push, ILogger<DriverPenaltyService> logger)
    {
        _settings = settings;
        _schedule = schedule;
        _promotions = promotions;
        _push = push;
        _logger = logger;
    }

    public Task<decimal> AmountAsync() => _settings.GetDecimalAsync(KeyAmount, 50m);

    public Task<bool> NoShowBanEnabledAsync() => _settings.GetBoolAsync(KeyBan);

    public async Task<decimal> IssueAsync(int driverId, int scheduledRideId, int passengerUserId, string type, string note)
    {
        var amount = await AmountAsync();
        if (amount <= 0) return 0;
        var penaltyId = await _schedule.AddPenaltyAsync(driverId, scheduledRideId, type, amount, note, passengerUserId);

        if (await _settings.GetBoolAsync(KeyCoupon))
        {
            try
            {
                var days = await _settings.GetIntAsync(KeyCouponDays, 30);
                var (promoId, code) = await _promotions.CreatePersonalCouponAsync(passengerUserId, amount, days,
                    "Özür kuponu", "Planlı yolculuğundaki aksaklık için.");
                await _schedule.SetPenaltyCouponAsync(penaltyId, promoId);
                _push.Notify(passengerUserId, "user", $"{amount:0} ₺ özür kuponun hazır",
                    $"Planlı yolculuğundaki aksaklık için bir sonraki yolculuğunda {code} kodunu kullanabilirsin.",
                    new Dictionary<string, string> { ["type"] = "coupon", ["code"] = code });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Ceza {Penalty} için yolcu {User} kuponu oluşturulamadı", penaltyId, passengerUserId);
            }
        }
        return amount;
    }

    public async Task<PenaltyStatus> GetStatusAsync(int driverId)
    {
        var (count, total) = await _schedule.GetUnpaidAsync(driverId);
        var blockEnabled = await _settings.GetBoolAsync(KeyBlock);
        var blocked = blockEnabled && count > 0;
        string? message = count == 0 ? null
            : blocked ? $"Ödenmemiş {total:0} ₺ cezan var. Ceza ödenene kadar yolculuk alamazsın."
            : $"Ödenmemiş {total:0} ₺ cezan var. Lütfen en kısa sürede öde.";
        return new PenaltyStatus(count, total, blockEnabled, blocked, message);
    }
}
