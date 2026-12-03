-- 010: Şoför cezası ayarları (panelden aç/kapa) + cezanın yolcuya kupon olarak verilmesi.
--
-- SystemSettings: panelin değiştirdiği genel anahtar/değer ayarları. API 30 sn önbellekle okur.
--   DriverPenalty.Amount             ceza tutarı (₺), geç bırakma ve gelmeme için aynı      (50)
--   DriverPenalty.CouponToPassenger  1 = ceza tutarında kişiye özel kupon yolcuya verilir  (0 = kapalı)
--   DriverPenalty.CouponValidDays    kuponun geçerlilik süresi (gün)                        (30)
--   DriverPenalty.BlockUntilPaid     1 = ödenmemiş cezası olan şoför çevrimiçi olamaz,
--                                    planlı yolculuk üstlenemez                             (0 = yalnızca uyarı)
--   DriverPenalty.NoShowBan          1 = 30 günde 2 gelmeme -> 7 gün planlı yolculuk kapalı (0 = kapalı)
--
-- DriverPenalties.Status: Pending (ödenmedi) | Paid (ödendi) | Waived (affedildi).
--   Panel ödemeyi aldığında Status='Paid', PaidAt, ResolvedByAdminID, ResolvedAt yazar.
-- Promotions.TargetUserID: doluysa kod yalnızca o yolcuya geçerlidir ve yalnızca onun listesinde görünür.
-- Tekrar çalıştırmak güvenlidir.

IF OBJECT_ID(N'dbo.SystemSettings', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.SystemSettings (
        SettingKey        varchar(100)   NOT NULL CONSTRAINT PK_SystemSettings PRIMARY KEY,
        SettingValue      nvarchar(400)  NOT NULL,
        Description       nvarchar(400)  NULL,
        UpdatedDate       datetime2      NOT NULL CONSTRAINT DF_SystemSettings_Updated DEFAULT SYSUTCDATETIME(),
        UpdatedByAdminID  int            NULL
    );
END
GO

MERGE dbo.SystemSettings AS t
USING (VALUES
    ('DriverPenalty.Amount',            N'50', N'Şoför cezası tutarı (₺): geç bırakma ve gelmeme'),
    ('DriverPenalty.CouponToPassenger', N'0',  N'1: ceza tutarında kupon mağdur yolcuya verilir'),
    ('DriverPenalty.CouponValidDays',   N'30', N'Ceza kuponunun geçerlilik süresi (gün)'),
    ('DriverPenalty.BlockUntilPaid',    N'0',  N'1: ödenmemiş cezası olan şoför çalışamaz; 0: yalnızca uyarı'),
    ('DriverPenalty.NoShowBan',         N'0',  N'1: 30 günde 2 gelmeme -> 7 gün planlı yolculuk kapalı')
) AS s (SettingKey, SettingValue, Description)
ON t.SettingKey = s.SettingKey
WHEN NOT MATCHED THEN INSERT (SettingKey, SettingValue, Description) VALUES (s.SettingKey, s.SettingValue, s.Description);
GO

IF COL_LENGTH(N'dbo.DriverPenalties', N'PaidAt') IS NULL
    ALTER TABLE dbo.DriverPenalties ADD PaidAt datetime2 NULL;
IF COL_LENGTH(N'dbo.DriverPenalties', N'PassengerUserID') IS NULL
    ALTER TABLE dbo.DriverPenalties ADD PassengerUserID int NULL;
IF COL_LENGTH(N'dbo.DriverPenalties', N'CouponPromotionID') IS NULL
    ALTER TABLE dbo.DriverPenalties ADD CouponPromotionID int NULL;
IF COL_LENGTH(N'dbo.Promotions', N'TargetUserID') IS NULL
    ALTER TABLE dbo.Promotions ADD TargetUserID int NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DriverPenalties_Unpaid')
    CREATE INDEX IX_DriverPenalties_Unpaid ON dbo.DriverPenalties (DriverID, Status) INCLUDE (Amount);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Promotions_TargetUser')
    CREATE INDEX IX_Promotions_TargetUser ON dbo.Promotions (TargetUserID) WHERE TargetUserID IS NOT NULL;
GO

-- 009'da işlenmiş eski "Applied" cezaları yeni anlamda ödenmemiş sayılır.
UPDATE dbo.DriverPenalties SET Status = 'Pending' WHERE Status = 'Applied';
GO
