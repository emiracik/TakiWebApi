-- 016: Sürücü bazlı talep reddi (Eren 14 Aralık, madde 5).
--
-- Eskiden bir sürücünün "reddet"i talebi herkes için Rejected yapıyordu (yolcu "sürücü
-- bulunamadı" görüyordu). Artık red yalnızca o sürücünün listesinden düşürür; talep
-- süresi dolana ya da başka sürücü kabul edene kadar diğer sürücülere açık kalır.
-- Tekrar çalıştırmak güvenlidir.

IF OBJECT_ID(N'dbo.MatchingRejections', N'U') IS NULL
CREATE TABLE dbo.MatchingRejections (
    MatchingRequestID int NOT NULL REFERENCES dbo.MatchingRequests(MatchingRequestID),
    DriverID int NOT NULL,
    RejectedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
    CONSTRAINT PK_MatchingRejections PRIMARY KEY (MatchingRequestID, DriverID)
);
GO

-- İptal/gelmeme ücreti de cüzdandan yolculuk başına bir kez çekilir.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_WalletTransactions_CancellationFee'
               AND object_id = OBJECT_ID(N'dbo.WalletTransactions'))
    CREATE UNIQUE INDEX UX_WalletTransactions_CancellationFee ON dbo.WalletTransactions(TripID)
        WHERE TripID IS NOT NULL AND TransactionType = 'CancellationFee';
GO
