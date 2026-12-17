using System.Data;
using Microsoft.Data.SqlClient;
using TakiWebApi.Models;

namespace TakiWebApi.Data;

public interface IPromotionRepository
{
    /// <summary>Şu an geçerli, kodu olan kampanyalar.</summary>
    Task<IEnumerable<Promotion>> GetActiveAsync(int? userId = null);

    /// <summary>Kod geçerliyse kampanyayı döner (tarih, aktiflik, kullanım limiti).</summary>
    Task<Promotion?> GetValidByCodeAsync(string code);

    Task<bool> HasUserUsedAsync(int promotionId, int userId);

    /// <summary>Kullanımı kaydeder ve sayacı artırır; kullanıcı kodu daha önce kullandıysa false.</summary>
    Task<bool> RecordUsageAsync(int promotionId, int userId, int? matchingRequestId, decimal discount);

    /// <summary>Tek kullanımlık, yalnızca <paramref name="userId"/> için geçerli sabit tutarlı kupon; (id, kod) döner.</summary>
    Task<(int Id, string Code)> CreatePersonalCouponAsync(int userId, decimal amount, int validDays, string title, string? description);

    /// <summary>Talep yolculuğa dönüşmeden bittiyse (süresi doldu / iptal / teklif reddedildi)
    /// o talepte kullanılan kupon yolcuya geri verilir: kullanım silinir, sayaç azalır.</summary>
    Task<bool> ReleaseUsageForRequestAsync(int matchingRequestId);
}

public class PromotionRepository : IPromotionRepository
{
    private readonly string _connectionString;

    public PromotionRepository(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("SqlServerConnection")
            ?? throw new ArgumentNullException(nameof(configuration));
    }

    private const string Columns = @"PromotionID, Code, Title, CAST(Description AS nvarchar(max)) AS Description,
        DiscountType, DiscountValue, MinimumAmount, MaximumDiscount, StartDate, EndDate,
        UsageLimit, UsedCount, IsActive, TargetUserID";

    private const string ValidWhere = @"IsActive = 1 AND Code IS NOT NULL
        AND StartDate <= GETDATE() AND EndDate >= GETDATE()
        AND (UsageLimit IS NULL OR UsedCount < UsageLimit)";

    public async Task<IEnumerable<Promotion>> GetActiveAsync(int? userId = null)
    {
        var list = new List<Promotion>();
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            $"SELECT {Columns} FROM Promotions WHERE {ValidWhere} AND (TargetUserID IS NULL OR TargetUserID = @U) ORDER BY EndDate", connection);
        command.Parameters.AddWithValue("@U", (object?)userId ?? DBNull.Value);
        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) list.Add(Map(reader));
        return list;
    }

    public async Task<Promotion?> GetValidByCodeAsync(string code)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            $"SELECT TOP 1 {Columns} FROM Promotions WHERE Code = @Code AND {ValidWhere}", connection);
        command.Parameters.AddWithValue("@Code", code.Trim().ToUpperInvariant());
        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? Map(reader) : null;
    }

    public async Task<bool> HasUserUsedAsync(int promotionId, int userId)
    {
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(
            "SELECT 1 FROM PromotionUsages WHERE PromotionID = @P AND UserID = @U", connection);
        command.Parameters.AddWithValue("@P", promotionId);
        command.Parameters.AddWithValue("@U", userId);
        await connection.OpenAsync();
        return await command.ExecuteScalarAsync() is not null;
    }

    public async Task<bool> RecordUsageAsync(int promotionId, int userId, int? matchingRequestId, decimal discount)
    {
        const string sql = @"
            IF NOT EXISTS (SELECT 1 FROM PromotionUsages WHERE PromotionID = @P AND UserID = @U)
            BEGIN
                INSERT INTO PromotionUsages (PromotionID, UserID, MatchingRequestID, DiscountAmount)
                VALUES (@P, @U, @M, @D);
                UPDATE Promotions SET UsedCount = UsedCount + 1 WHERE PromotionID = @P;
                SELECT 1;
            END";
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@P", promotionId);
        command.Parameters.AddWithValue("@U", userId);
        command.Parameters.AddWithValue("@M", (object?)matchingRequestId ?? DBNull.Value);
        command.Parameters.AddWithValue("@D", discount);
        await connection.OpenAsync();
        try
        {
            return await command.ExecuteScalarAsync() is not null;
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            return false; // eşzamanlı ikinci kullanım (unique index)
        }
    }

    public async Task<bool> ReleaseUsageForRequestAsync(int matchingRequestId)
    {
        const string sql = @"
            SET XACT_ABORT ON;
            BEGIN TRAN;
            DECLARE @released TABLE (PromotionID int);
            DELETE FROM PromotionUsages OUTPUT deleted.PromotionID INTO @released
            WHERE MatchingRequestID = @M;
            UPDATE p SET UsedCount = CASE WHEN p.UsedCount > 0 THEN p.UsedCount - 1 ELSE 0 END
            FROM Promotions p JOIN @released r ON r.PromotionID = p.PromotionID;
            COMMIT;
            SELECT COUNT(*) FROM @released;";
        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@M", matchingRequestId);
        await connection.OpenAsync();
        return Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
    }

    public async Task<(int Id, string Code)> CreatePersonalCouponAsync(int userId, decimal amount, int validDays,
        string title, string? description)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        for (var attempt = 0; ; attempt++)
        {
            var code = "VLX" + new string(Enumerable.Range(0, 7)
                .Select(_ => alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(alphabet.Length)]).ToArray());
            using var command = new SqlCommand(@"
                IF EXISTS (SELECT 1 FROM Promotions WHERE Code = @Code) SELECT CAST(NULL AS int)
                ELSE BEGIN
                    INSERT INTO Promotions (Title, Description, DiscountType, DiscountValue, StartDate, EndDate,
                                            UsageLimit, UsedCount, IsActive, CreatedDate, IsDeleted, Code, TargetUserID)
                    VALUES (@T, @Desc, 'FixedAmount', @A, GETDATE(), DATEADD(day, @Days, GETDATE()),
                            1, 0, 1, GETDATE(), 0, @Code, @U);
                    SELECT CAST(SCOPE_IDENTITY() AS int);
                END", connection);
            command.Parameters.AddWithValue("@T", title);
            command.Parameters.AddWithValue("@Desc", (object?)description ?? DBNull.Value);
            command.Parameters.AddWithValue("@A", amount);
            command.Parameters.AddWithValue("@Days", validDays);
            command.Parameters.AddWithValue("@Code", code);
            command.Parameters.AddWithValue("@U", userId);
            if (await command.ExecuteScalarAsync() is int id) return (id, code);
            if (attempt >= 5) throw new InvalidOperationException("Kupon kodu üretilemedi.");
        }
    }

    private static Promotion Map(SqlDataReader r) => new()
    {
        PromotionID = r.GetInt32("PromotionID"),
        Code = r.IsDBNull("Code") ? null : r.GetString("Code"),
        Title = r.GetString("Title"),
        Description = r.IsDBNull("Description") ? null : r.GetString("Description"),
        DiscountType = r.GetString("DiscountType"),
        DiscountValue = r.GetDecimal("DiscountValue"),
        MinimumAmount = r.IsDBNull("MinimumAmount") ? null : r.GetDecimal("MinimumAmount"),
        MaximumDiscount = r.IsDBNull("MaximumDiscount") ? null : r.GetDecimal("MaximumDiscount"),
        StartDate = r.GetDateTime("StartDate"),
        EndDate = r.GetDateTime("EndDate"),
        UsageLimit = r.IsDBNull("UsageLimit") ? null : r.GetInt32("UsageLimit"),
        UsedCount = r.GetInt32("UsedCount"),
        IsActive = r.GetBoolean("IsActive"),
        TargetUserID = r.IsDBNull("TargetUserID") ? null : r.GetInt32("TargetUserID"),
    };
}
