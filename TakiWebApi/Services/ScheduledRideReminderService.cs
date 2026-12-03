using TakiWebApi.Data;

namespace TakiWebApi.Services;

/// <summary>
/// Dakikada bir, saatine 15 dakika kalan planlı yolculuklar için yolcuya
/// "taksi çağır" bildirimi gönderir. Tablo yoksa (Migrations/003
/// çalıştırılmadıysa) sessizce bekler.
/// </summary>
public class ScheduledRideReminderService : BackgroundService
{
    private static readonly TimeSpan Lead = TimeSpan.FromMinutes(15);

    private readonly IServiceScopeFactory _scopes;
    private readonly IPushNotificationService _push;
    private readonly ILogger<ScheduledRideReminderService> _logger;
    private readonly Controllers.ScheduledRideRules _rules;

    public ScheduledRideReminderService(IServiceScopeFactory scopes, IPushNotificationService push,
        IConfiguration configuration, ILogger<ScheduledRideReminderService> logger)
    {
        _scopes = scopes;
        _push = push;
        _logger = logger;
        _rules = Controllers.ScheduledRideRules.From(configuration);
    }

    /// <summary>
    /// Şoförün üstlendiği planlar (Migrations/009): saatine 30 dk kala şoföre hatırlatma;
    /// son başlama anı (saatten StartDeadlineMinutesBefore önce) geçtiyse gelmeme cezası,
    /// şoför plandan çıkarılır ve yolcuya hemen taksi çağırması söylenir.
    /// </summary>
    private async Task HandleDriverAssignmentsAsync(IServiceProvider services)
    {
        var repo = services.GetRequiredService<IScheduledRideRepository>();
        var schedule = services.GetRequiredService<IDriverScheduleRepository>();

        foreach (var ride in await repo.GetDriverNoShowsAsync(TimeSpan.FromMinutes(_rules.StartDeadlineMinutesBefore)))
        {
            var driverId = ride.AssignedDriverID!.Value;
            if (!await repo.RevertNoShowAsync(ride.ScheduledRideID, driverId)) continue;
            await schedule.AddPenaltyAsync(driverId, ride.ScheduledRideID, "DriverNoShow", _rules.NoShowPenalty,
                "Üstlenilen planlı yolculuk için zamanında yola çıkılmadı.");
            var local = TimeZoneInfo.ConvertTimeFromUtc(ride.ScheduledTime, TurkeyTime);
            _push.Notify(driverId, "driver", "Planlı yolculuğa çıkmadın",
                $"{local:HH:mm} yolculuğu senden alındı ve {_rules.NoShowPenalty:0} ₺ ceza işlendi.",
                new Dictionary<string, string> { ["type"] = "scheduled_no_show", ["scheduledRideId"] = ride.ScheduledRideID.ToString() });
            _push.Notify(ride.UserID, "user", "Şoförün yola çıkmadı",
                $"{local:HH:mm} yolculuğun için hemen taksi çağırmak üzere dokun. Özür dileriz.",
                new Dictionary<string, string> { ["type"] = "scheduled_ride", ["scheduledRideId"] = ride.ScheduledRideID.ToString() });
            _logger.LogWarning("Planlı yolculuk {Id}: şoför {Driver} gelmedi, ceza işlendi", ride.ScheduledRideID, driverId);
        }

        foreach (var ride in await repo.GetDueDriverRemindersAsync(TimeSpan.FromMinutes(30)))
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(ride.ScheduledTime, TurkeyTime);
            var deadline = local.AddMinutes(-_rules.StartDeadlineMinutesBefore);
            _push.Notify(ride.AssignedDriverID!.Value, "driver", "Planlı yolculuğun yaklaşıyor",
                $"{local:HH:mm} · {ride.PickupAddress}. En geç {deadline:HH:mm}'de yola çık.",
                new Dictionary<string, string> { ["type"] = "scheduled_driver", ["scheduledRideId"] = ride.ScheduledRideID.ToString() });
            await repo.MarkDriverRemindedAsync(ride.ScheduledRideID);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var repo = scope.ServiceProvider.GetRequiredService<IScheduledRideRepository>();
                foreach (var ride in await repo.GetDueForReminderAsync(Lead))
                {
                    var local = TimeZoneInfo.ConvertTimeFromUtc(ride.ScheduledTime, TurkeyTime);
                    _push.Notify(ride.UserID, "user", "Planladığın yolculuk yaklaşıyor",
                        $"{local:HH:mm} · {ride.PickupAddress} → {ride.DropoffAddress}. Taksi çağırmak için dokun.",
                        new Dictionary<string, string>
                        {
                            ["type"] = "scheduled_ride",
                            ["scheduledRideId"] = ride.ScheduledRideID.ToString()
                        });
                    await repo.MarkRemindedAsync(ride.ScheduledRideID);
                }
                await HandleDriverAssignmentsAsync(scope.ServiceProvider);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Planlı yolculuk hatırlatmaları gönderilemedi");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static TimeZoneInfo TurkeyTime
    {
        get
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Turkey Standard Time"); }
            catch { return TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul"); }
        }
    }
}
