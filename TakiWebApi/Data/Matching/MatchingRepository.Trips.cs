using Microsoft.Data.SqlClient;
using TakiWebApi.Models;

namespace TakiWebApi.Data;

/// Kabul → yolculuk ve iptal, tek veritabanı işleminde (Eren 14 Aralık, madde 2-3; Migrations/015).
public enum AcceptTripCode
{
    Ok = 0,
    RequestNotAvailable = 1, // talep artık beklenen durumda değil / süresi dolmuş
    DriverNotAvailable = 2,  // sürücü müsait değil (başka yolculukta, çevrimdışı)
    VehicleClassMismatch = 3, // sürücünün araç sınıfı talebin sınıfından düşük (Migrations/017)
}

public enum CancelRequestCode
{
    Ok = 0,
    NotCancellable = 1,  // talep iptal edilebilir durumda değil
    TripFinishing = 2,   // sürücü yolculuğu bitirdi / tamamlandı: iptal yerine onay
}

public record AcceptTripResult(AcceptTripCode Code, int? TripId);

public partial class MatchingRepository
{
    /// <summary>
    /// Talebi kabul eder, yolculuk kaydını oluşturur, talebe bağlar ve sürücüyü meşgul yapar —
    /// hepsi tek işlemde; herhangi biri olmazsa hiçbiri olmaz.
    /// fromStatus: Pending (sürücü kabulü; süresi geçmiş talep kabul edilmez) ya da
    /// CounterOffered (yolcu karşı teklifi kabul ediyor; talep o sürücüye ayrılmış olmalı).
    /// requireAvailable: sürücü müsait ve çevrimiçi değilse kabul edilmez (planlı başlatmada false).
    /// </summary>
    public async Task<AcceptTripResult> AcceptWithTripAsync(int requestId, int driverId, MatchingStatus fromStatus,
        bool requireAvailable, long? commissionRuleId, decimal? commissionRatePercent, string? paymentMethod)
    {
        var sql = @"
SET XACT_ABORT ON;
BEGIN TRAN;
DECLARE @Now datetime2 = SYSUTCDATETIME();
-- Önce sürücü: müsaitlik kontrolü + meşgul. Talep güncellemesinden ÖNCE olmalı — MatchingRequests'teki
-- TR_MatchingRequests_AcceptRequest tetikleyicisi kabulde sürücüyü zaten meşgul yapar, sonra
-- bakılırsa sürücü hep 'müsait değil' görünür.
IF @RequireAvailable = 1
BEGIN
    -- Araç sınıfı: sürücü talebin sınıfında ya da üstünde olmalı (premium ≥ comfort ≥ economy).
    IF NOT EXISTS (SELECT 1 FROM Drivers d CROSS JOIN MatchingRequests mr
                   WHERE d.DriverID = @D AND mr.MatchingRequestID = @R
                     AND " + ClassRankSql("d.VehicleClass") + " >= " + ClassRankSql("ISNULL(mr.VehicleClass, 'economy')") + @")
    BEGIN
        ROLLBACK; SELECT 3, CAST(NULL AS int); RETURN;
    END
    UPDATE DriverLocations SET IsAvailable = 0, UpdatedDate = @Now
    WHERE DriverID = @D AND IsAvailable = 1 AND IsOnline = 1
      AND LocationTime > DATEADD(MINUTE, -30, GETUTCDATE());
    IF @@ROWCOUNT = 0
    BEGIN
        ROLLBACK; SELECT 2, CAST(NULL AS int); RETURN;
    END
END
ELSE
    UPDATE DriverLocations SET IsAvailable = 0, UpdatedDate = @Now WHERE DriverID = @D;

UPDATE MatchingRequests
SET DriverID = @D, Status = @Accepted, AcceptedTime = @Now, UpdatedDate = @Now
WHERE MatchingRequestID = @R AND IsDeleted = 0 AND Status = @From AND TripID IS NULL
  AND (@From <> @Pending OR ExpiryTime IS NULL OR ExpiryTime > @Now)
  AND (@From = @Pending OR DriverID = @D);
-- @@ROWCOUNT yerine kaydın kendisine bakılır (tetikleyici satır sayısını etkileyebilir).
IF NOT EXISTS (SELECT 1 FROM MatchingRequests WHERE MatchingRequestID = @R AND Status = @Accepted
               AND DriverID = @D AND AcceptedTime = @Now AND TripID IS NULL)
BEGIN
    ROLLBACK; SELECT 1, CAST(NULL AS int); RETURN;
END

INSERT INTO Trips (PassengerID, DriverID, StartAddress, EndAddress, StartLatitude, StartLongitude,
    EndLatitude, EndLongitude, StartTime, Cost, PaymentMethod, Distance, Status, CreatedDate, IsDeleted,
    CommissionRuleId, CommissionRatePercent, CurrencyCode)
SELECT PassengerID, @D, PickupAddress, DropoffAddress, PickupLatitude, PickupLongitude,
    DropoffLatitude, DropoffLongitude, @Now, EstimatedCost, @Pm, EstimatedDistance, @InProgress, @Now, 0,
    @RuleId, @Rate, ISNULL(CurrencyCode, 'TRY')
FROM MatchingRequests WHERE MatchingRequestID = @R;
DECLARE @T int = CAST(SCOPE_IDENTITY() AS int);
UPDATE MatchingRequests SET TripID = @T WHERE MatchingRequestID = @R;
COMMIT;
SELECT 0, @T;";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@R", requestId);
        command.Parameters.AddWithValue("@D", driverId);
        command.Parameters.AddWithValue("@From", (int)fromStatus);
        command.Parameters.AddWithValue("@Pending", (int)MatchingStatus.Pending);
        command.Parameters.AddWithValue("@Accepted", (int)MatchingStatus.Accepted);
        command.Parameters.AddWithValue("@RequireAvailable", requireAvailable);
        command.Parameters.AddWithValue("@InProgress", RideStatus.inProgress.ToString());
        command.Parameters.AddWithValue("@Pm", (object?)paymentMethod ?? DBNull.Value);
        command.Parameters.AddWithValue("@RuleId", (object?)commissionRuleId ?? DBNull.Value);
        command.Parameters.AddWithValue("@Rate", (object?)commissionRatePercent ?? DBNull.Value);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        var code = (AcceptTripCode)reader.GetInt32(0);
        int? tripId = reader.IsDBNull(1) ? null : reader.GetInt32(1);
        return new AcceptTripResult(code, tripId);
    }

    /// <summary>
    /// Talebi iptal eder; bağlı yolculuk hâlâ devam ediyorsa onu da iptal eder ve kabul etmiş
    /// sürücüyü müsait yapar — tek işlemde. Sürücü yolculuğu bitirmişse (onay bekliyor /
    /// tamamlandı) hiçbir şey değişmez ve TripFinishing döner.
    /// Bağlantısı olmayan eski kabullerde yolculuk, sürücü+yolcunun açık yolculuğundan bulunur.
    /// </summary>
    public async Task<CancelRequestCode> CancelRequestWithTripAsync(int requestId)
    {
        const string sql = @"
SET XACT_ABORT ON;
BEGIN TRAN;
DECLARE @Now datetime2 = SYSUTCDATETIME();
DECLARE @Status int, @D int, @P int, @T int;
SELECT @Status = Status, @D = DriverID, @P = PassengerID, @T = TripID
FROM MatchingRequests WITH (UPDLOCK, HOLDLOCK)
WHERE MatchingRequestID = @R AND IsDeleted = 0;
IF @Status IS NULL OR @Status NOT IN (@Pending, @Accepted)
BEGIN
    ROLLBACK; SELECT 1; RETURN;
END
IF @T IS NULL AND @Status = @Accepted
    SELECT TOP 1 @T = TripID FROM Trips
    WHERE DriverID = @D AND PassengerID = @P AND IsDeleted = 0 AND Status IN (@InProgress, @Awaiting)
    ORDER BY StartTime DESC;
IF @T IS NOT NULL AND EXISTS (SELECT 1 FROM Trips WITH (UPDLOCK)
                              WHERE TripID = @T AND Status IN (@Awaiting, @Completed))
BEGIN
    ROLLBACK; SELECT 2; RETURN;
END
UPDATE MatchingRequests SET Status = @Cancelled, UpdatedDate = @Now WHERE MatchingRequestID = @R;
IF @T IS NOT NULL
    UPDATE Trips SET Status = @CancelledTrip, EndTime = @Now, UpdatedDate = @Now
    WHERE TripID = @T AND Status = @InProgress;
IF @Status = @Accepted AND @D IS NOT NULL
    UPDATE DriverLocations SET IsAvailable = 1, UpdatedDate = @Now WHERE DriverID = @D;
COMMIT;
SELECT 0;";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@R", requestId);
        command.Parameters.AddWithValue("@Pending", (int)MatchingStatus.Pending);
        command.Parameters.AddWithValue("@Accepted", (int)MatchingStatus.Accepted);
        command.Parameters.AddWithValue("@Cancelled", (int)MatchingStatus.Cancelled);
        command.Parameters.AddWithValue("@InProgress", RideStatus.inProgress.ToString());
        command.Parameters.AddWithValue("@Awaiting", RideStatus.awaitingConfirmation.ToString());
        command.Parameters.AddWithValue("@Completed", RideStatus.completed.ToString());
        command.Parameters.AddWithValue("@CancelledTrip", RideStatus.cancelled.ToString());

        await connection.OpenAsync();
        return (CancelRequestCode)Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    /// Planlı başlatma kabul edilemediyse oluşturulan talebi kapatır.
    public async Task CancelPendingRequestAsync(int requestId)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            "UPDATE MatchingRequests SET Status = @C, UpdatedDate = SYSUTCDATETIME() WHERE MatchingRequestID = @R AND Status = @P",
            connection);
        command.Parameters.AddWithValue("@C", (int)MatchingStatus.Cancelled);
        command.Parameters.AddWithValue("@P", (int)MatchingStatus.Pending);
        command.Parameters.AddWithValue("@R", requestId);
        await connection.OpenAsync();
        await command.ExecuteNonQueryAsync();
    }
}
