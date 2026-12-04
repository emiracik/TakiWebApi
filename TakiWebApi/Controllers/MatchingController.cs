using TakiWebApi.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using TakiWebApi.Data;
using TakiWebApi.Services;
using TakiWebApi.Models;
using System.ComponentModel.DataAnnotations;

namespace TakiWebApi.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public partial class MatchingController : ControllerBase
{
    private readonly IMatchingRepository _matchingRepository;
    private readonly ITripRepository _tripRepository;
    private readonly ILogger<MatchingController> _logger;
    private readonly IPushNotificationService _push;
    private readonly IPromotionRepository _promotions;
    private readonly IConfiguration _config;
    private readonly IDriverRepository _drivers;
    private readonly IRealtimeNotifier _realtime;
    private readonly IDriverPenaltyService _penalties;

    public MatchingController(IMatchingRepository matchingRepository, ITripRepository tripRepository, ILogger<MatchingController> logger,
        IPushNotificationService push, IPromotionRepository promotions, IConfiguration config, IDriverRepository drivers,
        IRealtimeNotifier realtime, IDriverPenaltyService penalties)
    {
        _realtime = realtime;
        _penalties = penalties;
        _drivers = drivers;
        _matchingRepository = matchingRepository;
        _tripRepository = tripRepository;
        _logger = logger;
        _push = push;
        _promotions = promotions;
        _config = config;
    }

    // Onaylanmamış (belgeleri incelenmemiş) sürücü talep alamaz (Migrations/004).
    private async Task<ActionResult?> RequireApprovedDriverAsync(int driverId)
    {
        var (status, note) = await _drivers.GetApprovalAsync(driverId);
        if (status == "Approved")
        {
            // Ödenmemiş ceza: panelde "ödenene kadar çalışamaz" açıksa (Migrations/010).
            var penalty = await _penalties.GetStatusAsync(driverId);
            return penalty.Blocked
                ? StatusCode(403, new { code = "driver_penalty_unpaid", unpaidTotal = penalty.UnpaidTotal, message = penalty.Message })
                : null;
        }
        return StatusCode(403, new
        {
            code = "driver_not_approved",
            approvalStatus = status,
            message = status == "Rejected"
                ? $"Başvurun onaylanmadı{(string.IsNullOrWhiteSpace(note) ? "." : ": " + note)}"
                : "Hesabın inceleniyor. Belgelerin onaylanınca yolculuk almaya başlayabilirsin."
        });
    }

    // Sürücü kabul ettikten bu kadar dakika sonra yolcu iptal ederse iptal ücreti uygulanır.
    private int CancellationGraceMinutes => _config.GetValue("Fares:CancellationGraceMinutes", 3);
    private decimal CancellationFee => _config.GetValue("Fares:CancellationFee", 50m);
}