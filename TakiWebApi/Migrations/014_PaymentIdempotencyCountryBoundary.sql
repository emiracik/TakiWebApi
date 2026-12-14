-- 014: Eren'in 13 Aralık kontrolü (2026-12-13).
--
-- 1) Yolculuk ödemesi tek sefer: WalletTransactions.TripID + filtreli tekil indeks.
--    Aynı yolculuk için ikinci 'TripPayment' satırı veritabanı tarafından reddedilir
--    (onay/tamamlama tekrar çağrılsa da yolcudan ikinci kez para çekilmez).
--    Eski 'Yolculuk ödemesi (#123)' açıklamalarından TripID geri doldurulur.
--    DriverEarnings(TripID) da tekil: hakediş yolculuk başına bir satır.
-- 2) Ülke geneli bölge sınırı: FareZones'da ZoneType='Country' artık isteğe bağlı bir sınır
--    (Polygon/MultiPolygon, SRID 4326) taşıyabilir. Sınırsız ülke bölgesi kapsam dışı sayılır.
--    API önce yerel bölgeye, sonra ülke sınırına bakar; ülke sınırı yalnızca
--    ServiceCountries.CoverageMode='Country' iken kullanılır.
-- Tekrar çalıştırmak güvenlidir.

IF COL_LENGTH(N'dbo.WalletTransactions', N'TripID') IS NULL
    ALTER TABLE dbo.WalletTransactions ADD TripID int NULL;
GO

UPDATE dbo.WalletTransactions
SET TripID = TRY_CAST(SUBSTRING(Description, CHARINDEX('(#', Description) + 2,
        CHARINDEX(')', Description, CHARINDEX('(#', Description)) - CHARINDEX('(#', Description) - 2) AS int)
WHERE TripID IS NULL AND TransactionType = 'TripPayment'
  AND Description LIKE N'%(#%)%';
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_WalletTransactions_TripPayment'
               AND object_id = OBJECT_ID(N'dbo.WalletTransactions'))
    CREATE UNIQUE INDEX UX_WalletTransactions_TripPayment ON dbo.WalletTransactions(TripID)
        WHERE TripID IS NOT NULL AND TransactionType = 'TripPayment';
GO

-- Hakediş de yolculuk başına tek satır (eşzamanlı onay/tamamlama çift hakediş yazmasın).
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_DriverEarnings_Trip'
               AND object_id = OBJECT_ID(N'dbo.DriverEarnings'))
    CREATE UNIQUE INDEX UX_DriverEarnings_Trip ON dbo.DriverEarnings(TripID)
        WHERE TripID IS NOT NULL AND IsDeleted = 0;
GO

-- 007'deki adsız sınır kısıtını kaldır, adlı ve ülke sınırına izin veren kısıtı ekle.
DECLARE @old sysname = (
    SELECT TOP 1 name FROM sys.check_constraints
    WHERE parent_object_id = OBJECT_ID(N'dbo.FareZones')
      AND definition LIKE N'%Country%Boundary%IS NULL%'
      AND name <> N'CK_FareZones_Boundary');
DECLARE @drop nvarchar(400) = N'ALTER TABLE dbo.FareZones DROP CONSTRAINT ' + QUOTENAME(@old);
IF @old IS NOT NULL
    EXEC (@drop);
GO

IF NOT EXISTS (SELECT 1 FROM sys.check_constraints WHERE name = N'CK_FareZones_Boundary')
    ALTER TABLE dbo.FareZones ADD CONSTRAINT CK_FareZones_Boundary CHECK (
        (ZoneType = 'Country' AND Boundary IS NULL) OR
        (ZoneType IN ('Country', 'Local') AND Boundary IS NOT NULL AND Boundary.STSrid = 4326
         AND Boundary.STIsValid() = 1 AND Boundary.STIsEmpty() = 0
         AND Boundary.STGeometryType() IN ('Polygon', 'MultiPolygon')));
GO
