-- 017: Sürücü araç sınıfı ve yolculuk para birimi (2026-12-17).
--
-- Drivers.VehicleClass: 'economy' | 'comfort' | 'premium' (varsayılan economy; panelden
-- değiştirilir). Sürücü kendi sınıfındaki ve daha alt sınıftaki talepleri görür/kabul eder
-- (premium araç ekonomi talebi alabilir, tersi olmaz).
-- MatchingRequests.VehicleClass: talebin istediği sınıf (eskiden yalnızca Notes içinde
-- "vehicleType=..."; eski kayıtlar oradan doldurulur).
-- MatchingRequests.CurrencyCode / Trips.CurrencyCode: ücretin para birimi — bölgede panelde
-- yayımlanmış tarifenin para birimi, tarife yoksa TRY (sabit fiyatlar). Eski kayıtlar TRY.
-- Tekrar çalıştırmak güvenlidir.

IF COL_LENGTH(N'dbo.Drivers', N'VehicleClass') IS NULL
    ALTER TABLE dbo.Drivers ADD VehicleClass varchar(12) NOT NULL
        CONSTRAINT DF_Drivers_VehicleClass DEFAULT 'economy'
        CONSTRAINT CK_Drivers_VehicleClass CHECK (VehicleClass IN ('economy', 'comfort', 'premium'));
IF COL_LENGTH(N'dbo.MatchingRequests', N'VehicleClass') IS NULL
    ALTER TABLE dbo.MatchingRequests ADD VehicleClass varchar(12) NULL;
IF COL_LENGTH(N'dbo.MatchingRequests', N'CurrencyCode') IS NULL
    ALTER TABLE dbo.MatchingRequests ADD CurrencyCode char(3) NULL;
IF COL_LENGTH(N'dbo.Trips', N'CurrencyCode') IS NULL
    ALTER TABLE dbo.Trips ADD CurrencyCode char(3) NULL;
GO

UPDATE dbo.MatchingRequests
SET VehicleClass = CASE
        WHEN Notes LIKE 'vehicleType=comfort%' OR Notes LIKE 'vehicleType=konfor%' OR Notes LIKE 'vehicleType=turkuaz%' THEN 'comfort'
        WHEN Notes LIKE 'vehicleType=premium%' OR Notes LIKE 'vehicleType=vip%' OR Notes LIKE 'vehicleType=lux%'
             OR Notes LIKE 'vehicleType=siyah%' THEN 'premium'
        ELSE 'economy' END
WHERE VehicleClass IS NULL;
UPDATE dbo.MatchingRequests SET CurrencyCode = 'TRY' WHERE CurrencyCode IS NULL;
UPDATE dbo.Trips SET CurrencyCode = 'TRY' WHERE CurrencyCode IS NULL;
GO
