-- 013: Ülke bazlı komisyon ve hizmet bölgesi kontrolü (Eren'in bulgusu, 2026-12-12).
--
-- Komisyon artık SystemSettings 'Commission.RatePercent' (tek oran) yerine panelde ülkeye göre
-- yayımlanan dbo.CommissionRules'tan gelir. Yolculuk kabul edildiği anda alış noktasının bulunduğu
-- aktif bölgenin ülkesinde o an geçerli 'Published' kural bulunur; kural numarası ve oranı
-- yolculuğa yazılır, hakediş tamamlanınca bu kayıtlı oranla hesaplanır. Böylece sonradan
-- yayımlanan kural eski yolculukları değiştirmez ve her kesintinin dayandığı kural görülür.
-- Panel anahtarı SystemSettings 'Commission.Enabled': 1 ise kurallara bakılır, 0 (varsayılan) ise
-- komisyon kesilmez. Anahtar yolculuğun kabul edildiği anda okunur.
-- Kural bulunamazsa oran 0 yazılır (CommissionRuleId NULL) ve API log düşer.
--
-- Hizmet bölgesi: alış noktası Status='Active' bir FareZones sınırı içinde değilse API yeni
-- yolculuk / planlı yolculuk / ayık sürücü çağrısını "hizmet kapsamı dışında" diyerek reddeder.
-- Muafiyet (mağaza inceleme hesapları): SystemSettings 'ServiceArea.ExemptUserIds' = virgülle
-- yolcu UserID listesi (ör. '12'). Muaf yolcunun yolculuğu bölge dışındaysa komisyon 0.
-- Tekrar çalıştırmak güvenlidir.

IF COL_LENGTH(N'dbo.Trips', N'CommissionRuleId') IS NULL
    ALTER TABLE dbo.Trips ADD CommissionRuleId bigint NULL
        CONSTRAINT FK_Trips_CommissionRules REFERENCES dbo.CommissionRules(RuleId);
IF COL_LENGTH(N'dbo.Trips', N'CommissionRatePercent') IS NULL
    ALTER TABLE dbo.Trips ADD CommissionRatePercent decimal(7,4) NULL;
IF COL_LENGTH(N'dbo.Trips', N'CommissionAmount') IS NULL
    ALTER TABLE dbo.Trips ADD CommissionAmount decimal(15,4) NULL;

IF COL_LENGTH(N'dbo.SoberDriverRequests', N'CommissionRuleId') IS NULL
    ALTER TABLE dbo.SoberDriverRequests ADD CommissionRuleId bigint NULL
        CONSTRAINT FK_SoberDriverRequests_CommissionRules REFERENCES dbo.CommissionRules(RuleId);
IF COL_LENGTH(N'dbo.SoberDriverRequests', N'CommissionRatePercent') IS NULL
    ALTER TABLE dbo.SoberDriverRequests ADD CommissionRatePercent decimal(7,4) NULL;
GO

MERGE dbo.SystemSettings AS t
USING (VALUES
    ('ServiceArea.ExemptUserIds', N'', N'Bölge kontrolünden muaf yolcu UserID listesi, virgülle (mağaza inceleme hesapları)'),
    ('Commission.Enabled',        N'0', N'1: komisyon panelde ülkeye göre yayımlanan kurallardan kesilir; 0: komisyon kesilmez')
) AS s (SettingKey, SettingValue, Description)
ON t.SettingKey = s.SettingKey
WHEN NOT MATCHED THEN INSERT (SettingKey, SettingValue, Description) VALUES (s.SettingKey, s.SettingValue, s.Description);
GO
