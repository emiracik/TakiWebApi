-- 015: Talep ile yolculuk kalıcı bağlantısı (Eren 14 Aralık, madde 2-3).
--
-- MatchingRequests.TripID: kabulde, yolculuk kaydı ve sürücünün meşgul yapılmasıyla aynı
-- veritabanı işleminde yazılır. İptal bu bağlantı üzerinden yolculuğu bulur (sürücünün
-- "aktif yolculuğu" tahminiyle değil); uygulama yeniden açılınca talep numarası
-- yolculuktan geri alınır.
-- Eski kayıtlar: aynı yolcu+sürücü, yolculuk başlangıcı kabul anına ±2 dk yakın olan
-- yolculukla eşleştirilir (eşleşmeyen NULL kalır).
-- Tekrar çalıştırmak güvenlidir.

IF COL_LENGTH(N'dbo.MatchingRequests', N'TripID') IS NULL
    ALTER TABLE dbo.MatchingRequests ADD TripID int NULL
        CONSTRAINT FK_MatchingRequests_Trips REFERENCES dbo.Trips(TripID);
GO

UPDATE mr SET TripID = x.TripID
FROM dbo.MatchingRequests mr
CROSS APPLY (
    SELECT TOP 1 t.TripID FROM dbo.Trips t
    WHERE t.PassengerID = mr.PassengerID AND t.DriverID = mr.DriverID
      AND ABS(DATEDIFF(SECOND, t.StartTime, mr.AcceptedTime)) <= 120
      AND NOT EXISTS (SELECT 1 FROM dbo.MatchingRequests o WHERE o.TripID = t.TripID)
    ORDER BY ABS(DATEDIFF(SECOND, t.StartTime, mr.AcceptedTime))
) x
WHERE mr.TripID IS NULL AND mr.AcceptedTime IS NOT NULL AND mr.DriverID IS NOT NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_MatchingRequests_Trip'
               AND object_id = OBJECT_ID(N'dbo.MatchingRequests'))
    CREATE UNIQUE INDEX UX_MatchingRequests_Trip ON dbo.MatchingRequests(TripID) WHERE TripID IS NOT NULL;
GO
