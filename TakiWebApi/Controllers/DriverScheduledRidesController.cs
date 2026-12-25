using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TakiWebApi.Data;
using TakiWebApi.Models;
using TakiWebApi.Security;
using TakiWebApi.Services;

namespace TakiWebApi.Controllers;

/// <summary>
/// Şoförün planlı yolculukları önceden üstlenmesi (Migrations/009).
///   GET    api/driver/scheduled/rules              kurallar + şoförün durumu (ceza, engel)
///   GET    api/driver/scheduled/areas              şoförün bölgeleri
///   POST   api/driver/scheduled/areas              {label, latitude, longitude, radiusKm}
///   DELETE api/driver/scheduled/areas/{id}
///   GET    api/driver/scheduled/open?lat=&amp;lng=     bölgelerindeki açık planlar
///   GET    api/driver/scheduled/mine               üstlendiklerim
///   POST   api/driver/scheduled/{id}/claim         üstlen
///   POST   api/driver/scheduled/{id}/release       bırak (süre yakınsa ceza)
///   POST   api/driver/scheduled/{id}/start         yola çık -> normal yolculuk (tripId döner)
///   GET    api/driver/scheduled/penalties
///   GET    api/driver/scheduled/penalty-status     ödenmemiş ceza özeti + engel durumu
/// Gelmeme cezası arka planda <see cref="ScheduledRideReminderService"/> tarafından işlenir.
/// </summary>
[ApiController]
[Route("api/driver/scheduled")]
[Authorize]
public class DriverScheduledRidesController : ControllerBase
{
    private const int MaxAreas = 5;

    private readonly IScheduledRideRepository _rides;
    private readonly IDriverScheduleRepository _schedule;
    private readonly IDriverRepository _drivers;
    private readonly IMatchingRepository _matching;
    private readonly ITripRepository _trips;
    private readonly IPushNotificationService _push;
    private readonly ScheduledRideRules _rules;
    private readonly IRealtimeNotifier _realtime;
    private readonly IDriverPenaltyService _penalties;
    private readonly ILogger<DriverScheduledRidesController> _logger;

    public DriverScheduledRidesController(IScheduledRideRepository rides, IDriverScheduleRepository schedule,
        IDriverRepository drivers, IMatchingRepository matching, ITripRepository trips, IPushNotificationService push,
        IConfiguration configuration, IRealtimeNotifier realtime, IDriverPenaltyService penalties,
        ILogger<DriverScheduledRidesController> logger)
    {
        _penalties = penalties;
        _rides = rides;
        _schedule = schedule;
        _drivers = drivers;
        _matching = matching;
        _trips = trips;
        _push = push;
        _rules = ScheduledRideRules.From(configuration);
        _realtime = realtime;
        _logger = logger;
    }

    private int? DriverId => User.IsAnyDriver() ? User.CallerId() : null;

    public record AreaRequest(string Label, double Latitude, double Longitude, decimal RadiusKm);

    [HttpGet("rules")]
    public async Task<IActionResult> Rules()
    {
        if (DriverId is not int driverId) return Forbid();
        var bannedUntil = await BannedUntilAsync(driverId);
        var penalty = await _penalties.GetStatusAsync(driverId);
        var amount = await _penalties.AmountAsync();
        return Ok(new
        {
            _rules.FreeReleaseHours,
            lateReleasePenalty = amount,
            noShowPenalty = amount,
            _rules.StartWindowMinutesBefore,
            _rules.StartDeadlineMinutesBefore,
            _rules.MaxActiveClaims,
            noShowBanEnabled = await _penalties.NoShowBanEnabledAsync(),
            _rules.NoShowBanThreshold,
            _rules.NoShowBanDays,
            bannedUntil,
            pendingPenaltyTotal = penalty.UnpaidTotal,
            penaltyBlocked = penalty.Blocked,
            penaltyMessage = penalty.Message,
        });
    }

    [HttpGet("areas")]
    public async Task<IActionResult> Areas()
    {
        if (DriverId is not int driverId) return Forbid();
        return Ok(await _schedule.GetAreasAsync(driverId));
    }

    [HttpPost("areas")]
    public async Task<IActionResult> AddArea([FromBody] AreaRequest body)
    {
        if (DriverId is not int driverId) return Forbid();
        var label = (body.Label ?? "").Trim();
        if (label.Length is 0 or > 100) return BadRequest("Bölge adı 1-100 karakter olmalı.");
        if (body.Latitude is < -90 or > 90 || body.Longitude is < -180 or > 180) return BadRequest("Geçersiz konum.");
        if (body.RadiusKm is < 1 or > 30) return BadRequest("Yarıçap 1-30 km olmalı.");
        if ((await _schedule.GetAreasAsync(driverId)).Count >= MaxAreas)
            return BadRequest($"En fazla {MaxAreas} bölge seçebilirsin.");
        var id = await _schedule.AddAreaAsync(driverId, label, body.Latitude, body.Longitude, body.RadiusKm);
        return Ok(new { areaId = id });
    }

    [HttpDelete("areas/{areaId:int}")]
    public async Task<IActionResult> DeleteArea(int areaId)
    {
        if (DriverId is not int driverId) return Forbid();
        return await _schedule.DeleteAreaAsync(driverId, areaId) ? NoContent() : NotFound();
    }

    /// <summary>
    /// Bölgelerindeki açık planlar. Bölge seçilmemişse verilen konumun 10 km çevresi.
    /// Yolcunun adı/telefonu üstlenmeden önce gösterilmez.
    /// </summary>
    [HttpGet("open")]
    public async Task<IActionResult> Open([FromQuery] double? lat, [FromQuery] double? lng)
    {
        if (DriverId is not int driverId) return Forbid();
        var areas = await _schedule.GetAreasAsync(driverId);
        if (areas.Count == 0 && lat.HasValue && lng.HasValue)
            areas = [new DriverScheduleArea(0, "", lat.Value, lng.Value, 10)];
        if (areas.Count == 0) return Ok(Array.Empty<object>());

        var open = await _rides.GetOpenAsync(_rules.ClaimMinLead, TimeSpan.FromDays(7));
        var result = open
            .Select(r => new
            {
                Ride = r,
                Area = areas
                    .Select(a => (a, km: Geo.Km(a.Latitude, a.Longitude, r.PickupLatitude, r.PickupLongitude)))
                    .Where(x => x.km <= (double)x.a.RadiusKm)
                    .OrderBy(x => x.km)
                    .Select(x => ((string Label, double Km)?)(x.a.Label, x.km))
                    .FirstOrDefault()
            })
            .Where(x => x.Area != null)
            .Take(100)
            .Select(x => new
            {
                x.Ride.ScheduledRideID,
                x.Ride.ScheduledTime,
                x.Ride.PickupAddress,
                x.Ride.PickupLatitude,
                x.Ride.PickupLongitude,
                x.Ride.DropoffAddress,
                x.Ride.DropoffLatitude,
                x.Ride.DropoffLongitude,
                x.Ride.VehicleType,
                x.Ride.PaymentMethod,
                x.Ride.EstimatedCost,
                currencyCode = x.Ride.CurrencyCode ?? "TRY",
                areaLabel = x.Area!.Value.Label,
                distanceToAreaKm = Math.Round(x.Area.Value.Km, 1),
            });
        return Ok(result);
    }

    [HttpGet("mine")]
    public async Task<IActionResult> Mine()
    {
        if (DriverId is not int driverId) return Forbid();
        return Ok(await _rides.GetByDriverAsync(driverId));
    }

    [HttpPost("{id:int}/claim")]
    public async Task<IActionResult> Claim(int id)
    {
        if (DriverId is not int driverId) return Forbid();
        var (approval, _) = await _drivers.GetApprovalAsync(driverId);
        if (approval != "Approved") return StatusCode(403, new { message = "Hesabın onaylanınca planlı yolculuk alabilirsin." });

        var bannedUntil = await BannedUntilAsync(driverId);
        if (bannedUntil != null)
            return StatusCode(403, new
            {
                code = "scheduled_banned",
                bannedUntil,
                message = "Üstlendiğin yolculuklara gitmediğin için planlı yolculuk alman geçici olarak kapalı."
            });

        var penaltyStatus = await _penalties.GetStatusAsync(driverId);
        if (penaltyStatus.Blocked)
            return StatusCode(403, new { code = "driver_penalty_unpaid", unpaidTotal = penaltyStatus.UnpaidTotal, message = penaltyStatus.Message });

        var ride = await _rides.GetByIdAsync(id);
        if (ride == null) return NotFound();
        if (ride.Status != "Scheduled" || ride.AssignedDriverID != null)
            return Conflict(new { message = "Bu yolculuk başka bir şoför tarafından alındı." });

        var mine = (await _rides.GetByDriverAsync(driverId)).Where(r => r.Status == "Assigned").ToList();
        if (mine.Count >= _rules.MaxActiveClaims)
            return BadRequest(new { message = $"Aynı anda en fazla {_rules.MaxActiveClaims} planlı yolculuk üstlenebilirsin." });
        if (mine.Any(r => Math.Abs((r.ScheduledTime - ride.ScheduledTime).TotalMinutes) < _rules.MinGapMinutes))
            return BadRequest(new { message = $"Bu saate yakın ({_rules.MinGapMinutes} dk) başka bir planlı yolculuğun var." });

        if (!await _rides.ClaimAsync(id, driverId, _rules.ClaimMinLead))
            return Conflict(new { message = "Bu yolculuk artık alınamıyor." });

        var claimed = await _rides.GetByIdAsync(id);
        _push.Notify(ride.UserID, "user", "Planlı yolculuğuna şoför atandı",
            string.Join(" · ", new[] { claimed?.AssignedDriverName, claimed?.AssignedVehiclePlate }
                .Where(s => !string.IsNullOrWhiteSpace(s))),
            new Dictionary<string, string> { ["type"] = "scheduled_assigned", ["scheduledRideId"] = id.ToString() });
        return Ok(claimed);
    }

    [HttpPost("{id:int}/release")]
    public async Task<IActionResult> Release(int id)
    {
        if (DriverId is not int driverId) return Forbid();
        var ride = await _rides.GetByIdAsync(id);
        if (ride == null || ride.AssignedDriverID != driverId || ride.Status != "Assigned") return NotFound();

        var late = ride.ScheduledTime - DateTime.UtcNow < TimeSpan.FromHours(_rules.FreeReleaseHours);
        if (!await _rides.ReleaseAsync(id, driverId)) return Conflict();
        var penalty = late
            ? await _penalties.IssueAsync(driverId, id, ride.UserID, "LateRelease",
                $"Yolculuğa {_rules.FreeReleaseHours} saatten az kala bırakıldı.")
            : 0m;
        _push.Notify(ride.UserID, "user", "Planlı yolculuğunun şoförü değişti",
            "Yolculuğun için yeni şoför aranıyor; bulunamazsa saatinden önce sana hatırlatacağız.",
            new Dictionary<string, string> { ["type"] = "scheduled_released", ["scheduledRideId"] = id.ToString() });
        return Ok(new { penalty });
    }

    /// <summary>
    /// "Yola çık": planı normal yolculuğa çevirir (kabul edilmiş MatchingRequest + Trip).
    /// Bundan sonra iki uygulama da mevcut yolculuk akışını kullanır.
    /// </summary>
    [HttpPost("{id:int}/start")]
    public async Task<IActionResult> Start(int id)
    {
        if (DriverId is not int driverId) return Forbid();
        var ride = await _rides.GetByIdAsync(id);
        if (ride == null || ride.AssignedDriverID != driverId || ride.Status != "Assigned") return NotFound();

        var until = ride.ScheduledTime - DateTime.UtcNow;
        if (until > TimeSpan.FromMinutes(_rules.StartWindowMinutesBefore))
            return BadRequest(new { message = $"Yolculuğa {_rules.StartWindowMinutesBefore} dakika kala yola çıkabilirsin." });
        if (await _trips.GetActiveTripByDriverIdAsync(driverId) != null)
            return BadRequest(new { message = "Önce devam eden yolculuğunu bitir." });

        var route = await _matching.EstimateRouteAsync(new CreateMatchingRequest
        {
            PassengerID = ride.UserID,
            PickupAddress = ride.PickupAddress,
            DropoffAddress = ride.DropoffAddress,
            PickupLatitude = ride.PickupLatitude,
            PickupLongitude = ride.PickupLongitude,
            DropoffLatitude = ride.DropoffLatitude,
            DropoffLongitude = ride.DropoffLongitude,
            VehicleType = ride.VehicleType,
        });
        // Ücret ve para birimi: bölge tarifesi (Migrations/017); plandaki tahmini ücret varsa o tutar.
        var quote = await _matching.FareQuoteAsync(route.DistanceKm, ride.VehicleType, ride.PickupLatitude, ride.PickupLongitude);
        // Plandaki tutar başka para biriminde hesaplanmışsa (o arada tarife değişti) geçersiz: güncel tarife.
        var cost = ride.EstimatedCost is decimal planned && (ride.CurrencyCode ?? "TRY") == quote.Currency
            ? planned
            : quote.Amount;

        var request = await _matching.CreateMatchingRequestAsync(new MatchingRequest
        {
            PassengerID = ride.UserID,
            PickupAddress = ride.PickupAddress,
            DropoffAddress = ride.DropoffAddress,
            PickupLatitude = ride.PickupLatitude,
            PickupLongitude = ride.PickupLongitude,
            DropoffLatitude = ride.DropoffLatitude,
            DropoffLongitude = ride.DropoffLongitude,
            EstimatedCost = cost,
            EstimatedDistance = route.DistanceKm,
            EstimatedDuration = route.DurationMinutes,
            Notes = $"Planlı yolculuk #{ride.ScheduledRideID}",
            Status = MatchingStatus.Pending,
            ExpiryTime = DateTime.UtcNow.AddMinutes(15),
            VehicleClass = MatchingRepository.VehicleClassOf(ride.VehicleType),
            CurrencyCode = quote.Currency,
        });
        // Komisyon: başlatma anında alış noktasının ülkesinde geçerli kural (Migrations/013);
        // teknik hatada oran NULL kalır, tamamlanınca yeniden aranır.
        var rule = await HttpContext.RequestServices.GetRequiredService<IServiceAreaService>()
            .TryCommissionAtAsync(ride.PickupLatitude, ride.PickupLongitude, DateTime.UtcNow);
        // Kabul + yolculuk kaydı (talebe bağlı) + sürücü meşgul tek işlemde (Migrations/015).
        // Olmazsa talep kapatılır, plan "Assigned" kalır ve şoför yeniden deneyebilir.
        AcceptTripResult accepted;
        try
        {
            accepted = await _matching.AcceptWithTripAsync(request.MatchingRequestID, driverId, MatchingStatus.Pending,
                requireAvailable: false, rule?.RuleId, rule?.RatePercent, ride.PaymentMethod);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Planlı yolculuk {Id} başlatılamadı (talep {Req})", id, request.MatchingRequestID);
            accepted = new AcceptTripResult(AcceptTripCode.RequestNotAvailable, null);
        }
        if (accepted.Code != AcceptTripCode.Ok || accepted.TripId is not int tripId)
        {
            await _matching.CancelPendingRequestAsync(request.MatchingRequestID);
            return StatusCode(500, new { message = "Yolculuk başlatılamadı, lütfen tekrar dene." });
        }
        var trip = new Trip { TripID = tripId };
        await _rides.MarkStartedAsync(id, driverId, request.MatchingRequestID);

        _push.Notify(ride.UserID, "user", "Şoförün yola çıktı",
            string.Join(" · ", new[] { ride.AssignedDriverName, ride.AssignedVehiclePlate }
                .Where(s => !string.IsNullOrWhiteSpace(s))),
            new Dictionary<string, string> { ["type"] = "request_accepted", ["requestId"] = request.MatchingRequestID.ToString() });
        // Yolcu uygulaması o an açıksa yolculuk ekranına hemen geçsin.
        _realtime.Send(ride.UserID, "user", "scheduled_started",
            new Dictionary<string, string> { ["tripId"] = trip.TripID.ToString() });
        _logger.LogInformation("Planlı yolculuk {Id} başladı: talep {Req}, yolculuk {Trip}", id, request.MatchingRequestID, trip.TripID);
        return Ok(new { tripId = trip.TripID, matchingRequestId = request.MatchingRequestID });
    }

    /// <summary>Ödenmemiş ceza özeti; şoför ana ekranı uyarıyı buradan gösterir.</summary>
    [HttpGet("penalty-status")]
    public async Task<IActionResult> PenaltyStatus()
    {
        if (DriverId is not int driverId) return Forbid();
        return Ok(await _penalties.GetStatusAsync(driverId));
    }

    [HttpGet("penalties")]
    public async Task<IActionResult> Penalties()
    {
        if (DriverId is not int driverId) return Forbid();
        return Ok(await _schedule.GetPenaltiesAsync(driverId));
    }

    private async Task<DateTime?> BannedUntilAsync(int driverId)
    {
        if (!await _penalties.NoShowBanEnabledAsync()) return null;
        var noShows = await _schedule.GetRecentNoShowsAsync(driverId, 30);
        if (noShows.Count < _rules.NoShowBanThreshold) return null;
        var until = noShows[0].AddDays(_rules.NoShowBanDays);
        return until > DateTime.UtcNow ? until : null;
    }
}

/// <summary>Planlı yolculuk kuralları; appsettings "ScheduledRides" bölümünden ayarlanır.</summary>
public record ScheduledRideRules(
    double FreeReleaseHours,
    int StartWindowMinutesBefore,
    int StartDeadlineMinutesBefore,
    int ClaimMinLeadMinutes,
    int MaxActiveClaims,
    int MinGapMinutes,
    int NoShowBanThreshold,
    int NoShowBanDays)
{
    public TimeSpan ClaimMinLead => TimeSpan.FromMinutes(ClaimMinLeadMinutes);

    public static ScheduledRideRules From(IConfiguration c) => new(
        c.GetValue("ScheduledRides:FreeReleaseHours", 2.0),
        c.GetValue("ScheduledRides:StartWindowMinutesBefore", 60),
        c.GetValue("ScheduledRides:StartDeadlineMinutesBefore", 10),
        c.GetValue("ScheduledRides:ClaimMinLeadMinutes", 45),
        c.GetValue("ScheduledRides:MaxActiveClaims", 5),
        c.GetValue("ScheduledRides:MinGapMinutes", 60),
        c.GetValue("ScheduledRides:NoShowBanThreshold", 2),
        c.GetValue("ScheduledRides:NoShowBanDays", 7));
}

internal static class Geo
{
    public static double Km(double lat1, double lng1, double lat2, double lng2)
    {
        const double r = 6371;
        double rad(double d) => d * Math.PI / 180;
        var dLat = rad(lat2 - lat1);
        var dLng = rad(lng2 - lng1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(rad(lat1)) * Math.Cos(rad(lat2)) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * r * Math.Asin(Math.Sqrt(a));
    }
}
