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
        const string sql = @"
            UPDATE MatchingRequests 
            SET Status = @Status, UpdatedDate = @UpdatedDate
            WHERE MatchingRequestID = @RequestId AND Status = @PendingStatus";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);

        command.Parameters.AddWithValue("@Status", (int)MatchingStatus.Rejected);
        command.Parameters.AddWithValue("@UpdatedDate", DateTime.UtcNow);
        command.Parameters.AddWithValue("@RequestId", requestId);
        command.Parameters.AddWithValue("@PendingStatus", (int)MatchingStatus.Pending);

        await connection.OpenAsync();
        var rowsAffected = await command.ExecuteNonQueryAsync();

        return new MatchingResponse
        {
            MatchingRequestID = requestId,
            Status = rowsAffected > 0 ? MatchingStatus.Rejected : MatchingStatus.Pending,
            Message = rowsAffected > 0 ? "Talep reddedildi." : "Talep reddedilemedi."
        };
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
