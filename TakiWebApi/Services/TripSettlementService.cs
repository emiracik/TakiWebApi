using Microsoft.Data.SqlClient;
using TakiWebApi.Data;
using TakiWebApi.Models;

namespace TakiWebApi.Services;

/// Sürücü hakedişi ve platform payı (Migrations/013, 014, 016).
/// DriverEarning: hakediş yazıldıysa tutarı; Pending: oran okunamadı, sonra yeniden denenecek.
public record EarningResult(decimal? DriverEarning, decimal? PlatformCommission, bool Pending);

public interface ITripSettlementService
{
    /// Tamamlanan yolculuğun hakedişi: yazılmışsa kayıtlı tutar döner (yeniden hesaplanmaz);
    /// yoksa yolculuğa kabulde yazılan komisyon oranıyla yazılır. Oran okunamazsa Pending.
    Task<EarningResult> SettleEarningAsync(int tripId, int? driverId, decimal fare);

    /// İptal / gelmeme ücreti: cüzdan ödemeliyse yolcudan bir kez çekilir ve ücretin
    /// (100 - PlatformSharePercent)% kadarı sürücüye hakediş yazılır. Nakit/kart ödemeli
    /// yolculukta ücret tahsil edilemediği için hakediş yazılmaz (ücret yolculukta kayıtlı kalır).
    /// Dönen: tahsil edildiyse true.
    Task<bool> SettleCancellationFeeAsync(int tripId, decimal fee, decimal platformSharePercent);

    /// Tamamlanmış ama hakedişi yazılmamış yolculukları (son 7 gün) işler; işlenen sayısı.
    Task<int> SettlePendingEarningsAsync(CancellationToken ct);
}

public class TripSettlementService : ITripSettlementService
{
    // Gelir modeli: true = ücretin tamamı platforma (sürücü hakedişi 0), false = komisyon modeli.
    public const bool PlatformTakesFullFare = false;

    private readonly ITripRepository _trips;
    private readonly IWalletRepository _wallets;
    private readonly IDriverEarningRepository _earnings;
    private readonly IServiceAreaService _area;
    private readonly ILogger<TripSettlementService> _logger;
    private readonly string _cs;

    public TripSettlementService(ITripRepository trips, IWalletRepository wallets, IDriverEarningRepository earnings,
        IServiceAreaService area, ILogger<TripSettlementService> logger, IConfiguration configuration)
    {
        _trips = trips;
        _wallets = wallets;
        _earnings = earnings;
        _area = area;
        _logger = logger;
        _cs = configuration.GetConnectionString("SqlServerConnection")
              ?? throw new ArgumentNullException(nameof(configuration));
    }

    public async Task<EarningResult> SettleEarningAsync(int tripId, int? driverId, decimal fare)
    {
        if (await _earnings.GetAmountForTripAsync(tripId) is decimal stored)
            return new EarningResult(stored, fare - stored, false);
        if (driverId is not int d || fare <= 0)
            return new EarningResult(0m, fare, false);

        decimal rate;
        try
        {
            rate = await _area.TripRateAsync(tripId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Yolculuk {TripId} komisyon oranı okunamadı; hakediş bekletiliyor.", tripId);
            return new EarningResult(null, null, true);
        }

        var earning = PlatformTakesFullFare ? 0m : Math.Round(fare * (1 - rate / 100m), 2, MidpointRounding.AwayFromZero);
        var commission = fare - earning;
        await _area.SetTripCommissionAsync(tripId, commission);
        await WriteEarningAsync(d, tripId, earning);
        return new EarningResult(earning, commission, false);
    }

    public async Task<bool> SettleCancellationFeeAsync(int tripId, decimal fee, decimal platformSharePercent)
    {
        if (fee <= 0) return false;
        var trip = await _trips.GetTripByIdAsync(tripId);
        if (trip?.PassengerID is not int passengerId) return false;
        var method = (trip.PaymentMethod ?? "cash").ToLowerInvariant();
        if (method != "wallet" || trip.CurrencyCode != "TRY") // cüzdan TL
        {
            _logger.LogInformation("Yolculuk {TripId}: {Fee} iptal ücreti {Method} ödemeli, tahsil edilemedi; kayıtlı.",
                tripId, fee, method);
            return false;
        }
        var charge = await _wallets.ChargeTripOnceAsync(passengerId, tripId, fee, "CancellationFee");
        if (charge == TripChargeResult.InsufficientBalance)
        {
            _logger.LogWarning("Yolculuk {TripId}: cüzdan bakiyesi {Fee} iptal ücretine yetmedi.", tripId, fee);
            return false;
        }
        if (trip.DriverID is int driverId)
        {
            var share = Math.Clamp(platformSharePercent, 0m, 100m);
            var driverPart = Math.Round(fee * (1 - share / 100m), 2, MidpointRounding.AwayFromZero);
            await _area.SetTripCommissionAsync(tripId, fee - driverPart);
            await WriteEarningAsync(driverId, tripId, driverPart);
        }
        return true;
    }

    public async Task<int> SettlePendingEarningsAsync(CancellationToken ct)
    {
        var due = new List<(int TripId, int DriverId, decimal Cost)>();
        await using (var c = new SqlConnection(_cs))
        {
            await c.OpenAsync(ct);
            await using var cmd = new SqlCommand(@"
                SELECT TOP 200 t.TripID, t.DriverID, t.Cost FROM dbo.Trips t
                WHERE t.Status = 'completed' AND t.IsDeleted = 0 AND t.DriverID IS NOT NULL AND t.Cost > 0
                  AND t.EndTime >= DATEADD(DAY, -7, SYSUTCDATETIME())
                  AND NOT EXISTS (SELECT 1 FROM dbo.DriverEarnings e WHERE e.TripID = t.TripID AND e.IsDeleted = 0)
                ORDER BY t.EndTime", c);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                due.Add((rd.GetInt32(0), rd.GetInt32(1), rd.GetDecimal(2)));
        }

        var done = 0;
        foreach (var (tripId, driverId, cost) in due)
        {
            if (ct.IsCancellationRequested) break;
            var r = await SettleEarningAsync(tripId, driverId, cost);
            if (!r.Pending) done++;
        }
        if (done > 0) _logger.LogInformation("Bekleyen {Count} hakediş işlendi.", done);
        return done;
    }

    private async Task WriteEarningAsync(int driverId, int tripId, decimal amount)
    {
        try
        {
            await _earnings.CreateAsync(new DriverEarning
            {
                DriverID = driverId,
                TripID = tripId,
                Amount = amount,
                EarnedAt = DateTime.UtcNow,
            });
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            // Eşzamanlı çağrı hakedişi az önce yazdı (UX_DriverEarnings_Trip).
        }
    }
}

/// Bekleyen hakedişleri (oran okunamadığı için yazılamamış) yolcunun yeniden onayını beklemeden
/// 10 dakikada bir işler (Eren 14 Aralık).
public class PendingEarningsWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PendingEarningsWorker> _logger;

    public PendingEarningsWorker(IServiceScopeFactory scopes, ILogger<PendingEarningsWorker> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ITripSettlementService>()
                    .SettlePendingEarningsAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Bekleyen hakedişler işlenemedi.");
            }
            await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
        }
    }
}
