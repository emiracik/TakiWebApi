using Microsoft.Data.SqlClient;
using TakiWebApi.Models;
using System.Data;

namespace TakiWebApi.Data;

public partial class MatchingRepository
{
    public async Task<MatchingResponse> AcceptMatchingRequestAsync(int driverId, int requestId)
    {
        const string sql = @"
            UPDATE MatchingRequests 
            SET DriverID = @DriverId, Status = @Status, AcceptedTime = @AcceptedTime, UpdatedDate = @UpdatedDate
            WHERE MatchingRequestID = @RequestId AND Status = @PendingStatus";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        command.Parameters.AddWithValue("@DriverId", driverId);
        command.Parameters.AddWithValue("@Status", (int)MatchingStatus.Accepted);
        command.Parameters.AddWithValue("@AcceptedTime", DateTime.UtcNow);
        command.Parameters.AddWithValue("@UpdatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@RequestId", requestId);
        command.Parameters.AddWithValue("@PendingStatus", (int)MatchingStatus.Pending);

        await connection.OpenAsync();
        var rowsAffected = await command.ExecuteNonQueryAsync();

        if (rowsAffected > 0)
        {
            var request = await GetMatchingRequestByIdAsync(requestId);
            return new MatchingResponse
            {
                MatchingRequestID = requestId,
                Status = MatchingStatus.Accepted,
                DriverID = driverId,
                RequestTime = request?.RequestTime ?? DateTime.UtcNow,
                AcceptedTime = DateTime.UtcNow,
                Message = "Talep başarıyla kabul edildi."
            };
        }

        return new MatchingResponse
        {
            MatchingRequestID = requestId,
            Status = MatchingStatus.Rejected,
            Message = "Talep kabul edilemedi. Talep bulunamadı veya zaten işlem görmüş."
        };
    }

    public async Task<MatchingResponse> RejectMatchingRequestAsync(int driverId, int requestId)
    {
        // Red yalnızca bu sürücü için (Migrations/016): talep diğer sürücülere açık kalır,
        // yolcu "reddedildi" görmez; süre dolunca Expired olur.
        const string sql = @"
            IF EXISTS (SELECT 1 FROM MatchingRequests WHERE MatchingRequestID = @RequestId AND Status = @PendingStatus)
               AND NOT EXISTS (SELECT 1 FROM MatchingRejections WHERE MatchingRequestID = @RequestId AND DriverID = @DriverId)
                INSERT INTO MatchingRejections (MatchingRequestID, DriverID) VALUES (@RequestId, @DriverId);
            SELECT @@ROWCOUNT;";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@RequestId", requestId);
        command.Parameters.AddWithValue("@DriverId", driverId);
        command.Parameters.AddWithValue("@PendingStatus", (int)MatchingStatus.Pending);

        await connection.OpenAsync();
        var rowsAffected = Convert.ToInt32(await command.ExecuteScalarAsync());

        return new MatchingResponse
        {
            MatchingRequestID = requestId,
            Status = MatchingStatus.Rejected,
            Message = rowsAffected > 0 ? "Talep reddedildi." : "Talep zaten listende değil."
        };
    }

    /// <summary>
    /// Sürücünün görebileceği bekleyen talepler: süresi dolmamış, alış noktası sürücünün son
    /// konumuna talebin yarıçapı (MaxDistance, yoksa 10 km) içinde ve bu sürücünün reddetmediği
    /// (Eren 14 Aralık, madde 5 — eskiden tüm sistemdeki bekleyen talepler, süresi dolanlar dahil).
    /// Sürücünün konumu yoksa boş liste.
    /// </summary>
    public async Task<IEnumerable<MatchingRequest>> GetPendingRequestsForDriverAsync(int driverId)
    {
        var requests = new List<MatchingRequest>();
        var sql = @"
            SELECT mr.MatchingRequestID, mr.PassengerID, mr.DriverID, mr.PickupAddress, mr.DropoffAddress,
                   mr.PickupLatitude, mr.PickupLongitude, mr.DropoffLatitude, mr.DropoffLongitude,
                   mr.EstimatedCost, mr.EstimatedDistance, mr.EstimatedDuration, mr.Status, mr.RequestTime,
                   mr.AcceptedTime, mr.ExpiryTime, mr.Notes, mr.MaxWaitTime, mr.MinRating, mr.MaxDistance,
                   mr.CreatedBy, mr.CreatedDate, mr.UpdatedBy, mr.UpdatedDate, mr.DeletedBy, mr.DeletedDate, mr.IsDeleted, mr.VehicleClass, mr.CurrencyCode
            FROM MatchingRequests mr
            CROSS JOIN (SELECT TOP 1 Latitude, Longitude FROM DriverLocations WHERE DriverID = @DriverId) dl
            WHERE mr.Status = @Pending AND mr.IsDeleted = 0
              AND (mr.ExpiryTime IS NULL OR mr.ExpiryTime > SYSUTCDATETIME())
              AND NOT EXISTS (SELECT 1 FROM MatchingRejections x
                              WHERE x.MatchingRequestID = mr.MatchingRequestID AND x.DriverID = @DriverId)
              AND dl.Latitude BETWEEN -90 AND 90 AND dl.Longitude BETWEEN -180 AND 180
              -- Araç sınıfı: sürücü talebin sınıfında ya da üstünde (Migrations/017).
              AND EXISTS (SELECT 1 FROM Drivers d WHERE d.DriverID = @DriverId
                          AND " + ClassRankSql("d.VehicleClass") + " >= " + ClassRankSql("ISNULL(mr.VehicleClass, 'economy')") + @")
              AND geography::Point(dl.Latitude, dl.Longitude, 4326)
                    .STDistance(geography::Point(mr.PickupLatitude, mr.PickupLongitude, 4326))
                  <= ISNULL(mr.MaxDistance, 10.0) * 1000.0
            ORDER BY mr.RequestTime ASC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DriverId", driverId);
        command.Parameters.AddWithValue("@Pending", (int)MatchingStatus.Pending);

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            requests.Add(MapMatchingRequestFromReader(reader));
        }
        return requests;
    }

    /// Bekleyen talebin süresi dolduysa Expired yapar; yaptıysa true.
    public async Task<bool> ExpireIfDueAsync(int requestId)
    {
        const string sql = @"
            UPDATE MatchingRequests SET Status = @Expired, UpdatedDate = SYSUTCDATETIME()
            WHERE MatchingRequestID = @RequestId AND Status = @Pending
              AND ExpiryTime IS NOT NULL AND ExpiryTime <= SYSUTCDATETIME()";
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Expired", (int)MatchingStatus.Expired);
        command.Parameters.AddWithValue("@Pending", (int)MatchingStatus.Pending);
        command.Parameters.AddWithValue("@RequestId", requestId);
        await connection.OpenAsync();
        return await command.ExecuteNonQueryAsync() > 0;
    }

    public async Task SetCancellationInfoAsync(int requestId, string? reason, decimal? fee)
    {
        const string sql = @"
            UPDATE MatchingRequests
            SET CancelReason = @Reason, CancellationFee = @Fee
            WHERE MatchingRequestID = @RequestId";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Reason", (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue("@Fee", (object?)fee ?? DBNull.Value);
        command.Parameters.AddWithValue("@RequestId", requestId);

        await connection.OpenAsync();
        await command.ExecuteNonQueryAsync();
    }

    public async Task<MatchingResponse> CancelMatchingRequestAsync(int requestId)
    {
        const string sql = @"
            UPDATE MatchingRequests 
            SET Status = @Status, UpdatedDate = @UpdatedDate
            WHERE MatchingRequestID = @RequestId AND Status IN (@PendingStatus, @AcceptedStatus)";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        command.Parameters.AddWithValue("@Status", (int)MatchingStatus.Cancelled);
        command.Parameters.AddWithValue("@UpdatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@RequestId", requestId);
        command.Parameters.AddWithValue("@PendingStatus", (int)MatchingStatus.Pending);
        command.Parameters.AddWithValue("@AcceptedStatus", (int)MatchingStatus.Accepted);

        await connection.OpenAsync();
        var rowsAffected = await command.ExecuteNonQueryAsync();

        return new MatchingResponse
        {
            MatchingRequestID = requestId,
            Status = rowsAffected > 0 ? MatchingStatus.Cancelled : MatchingStatus.Pending,
            Message = rowsAffected > 0 ? "Talep iptal edildi." : "Talep iptal edilemedi."
        };
    }

    /// <summary>
    /// Sürücü, bekleyen (Pending) bir talebi doğrudan kabul etmek yerine
    /// kendi fiyatını önerir. Talebi kendine "ayırır" (DriverID atanır) ve
    /// CounterOffered durumuna geçirir — böylece başka sürücüler aynı anda
    /// aynı talebe teklif veremez.
    /// </summary>
    public async Task<MatchingResponse> DriverCounterOfferAsync(int driverId, int requestId, decimal amount)
    {
        const string sql = @"
            UPDATE MatchingRequests
            SET DriverID = @DriverId, Status = @CounterStatus, EstimatedCost = @Amount, UpdatedDate = @UpdatedDate
            WHERE MatchingRequestID = @RequestId AND Status = @PendingStatus";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DriverId", driverId);
        command.Parameters.AddWithValue("@CounterStatus", (int)MatchingStatus.CounterOffered);
        command.Parameters.AddWithValue("@Amount", amount);
        command.Parameters.AddWithValue("@UpdatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@RequestId", requestId);
        command.Parameters.AddWithValue("@PendingStatus", (int)MatchingStatus.Pending);

        await connection.OpenAsync();
        var rowsAffected = await command.ExecuteNonQueryAsync();

        if (rowsAffected > 0)
        {
            var request = await GetMatchingRequestByIdAsync(requestId);
            return new MatchingResponse
            {
                MatchingRequestID = requestId,
                Status = MatchingStatus.CounterOffered,
                DriverID = driverId,
                EstimatedCost = amount,
                RequestTime = request?.RequestTime ?? DateTime.UtcNow,
                Message = "Teklifiniz yolcuya iletildi."
            };
        }

        return new MatchingResponse
        {
            MatchingRequestID = requestId,
            Status = MatchingStatus.Rejected,
            Message = "Bu talep artık uygun değil (başka sürücü almış veya süresi dolmuş olabilir)."
        };
    }

    /// <summary>
    /// Yolcu, sürücünün karşı teklifine yanıt verir. Kabul edilirse talep
    /// Accepted olur (Trip oluşturma işlemi controller'da yapılır). Reddedilirse
    /// — bu sistemde talep tek bir sürücüyü hedeflediği için (yayın/bidding
    /// yok) — görüşme biter ve talep iptal olur.
    /// </summary>
    public async Task<MatchingResponse> RespondToCounterOfferAsync(int requestId, bool accept)
    {
        var newStatus = accept ? MatchingStatus.Accepted : MatchingStatus.Cancelled;
        var sql = accept
            ? @"UPDATE MatchingRequests
                SET Status = @NewStatus, AcceptedTime = @Now, UpdatedDate = @Now
                WHERE MatchingRequestID = @RequestId AND Status = @CounterStatus"
            : @"UPDATE MatchingRequests
                SET Status = @NewStatus, UpdatedDate = @Now
                WHERE MatchingRequestID = @RequestId AND Status = @CounterStatus";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@NewStatus", (int)newStatus);
        command.Parameters.AddWithValue("@Now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@RequestId", requestId);
        command.Parameters.AddWithValue("@CounterStatus", (int)MatchingStatus.CounterOffered);

        await connection.OpenAsync();
        var rowsAffected = await command.ExecuteNonQueryAsync();

        if (rowsAffected == 0)
        {
            return new MatchingResponse
            {
                MatchingRequestID = requestId,
                Status = MatchingStatus.Rejected,
                Message = "Bu teklif artık geçerli değil."
            };
        }

        var request = await GetMatchingRequestByIdAsync(requestId);
        return new MatchingResponse
        {
            MatchingRequestID = requestId,
            Status = newStatus,
            DriverID = request?.DriverID,
            EstimatedCost = request?.EstimatedCost,
            RequestTime = request?.RequestTime ?? DateTime.UtcNow,
            AcceptedTime = accept ? DateTime.UtcNow : null,
            Message = accept ? "Teklif kabul edildi." : "Teklif reddedildi."
        };
    }
}
