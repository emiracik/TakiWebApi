-- 018: Sürücü arama yarıçapı üst sınırı (Eren iş 48, 2026-12-24).
--
-- Uygulama find-best-match / create-request isteğinde maxDistance olarak 15 km gönderiyor.
-- API bunu SystemSettings 'Matching.MaxPickupKm' ile kırpar (yoksa 10 km). Talebe kırpılmış
-- değer yazılır; sürücü yalnızca alış noktası bu yarıçap içindeki talepleri görür.
-- Panelden değiştirilebilir; tekrar çalıştırmak güvenlidir.

MERGE dbo.SystemSettings AS t
USING (VALUES
    ('Matching.MaxPickupKm', N'10', N'Sürücü arama yarıçapı üst sınırı (km): alış noktası bu mesafeden uzak sürücüye talep gitmez')
) AS s (SettingKey, SettingValue, Description)
ON t.SettingKey = s.SettingKey
WHEN NOT MATCHED THEN INSERT (SettingKey, SettingValue, Description) VALUES (s.SettingKey, s.SettingValue, s.Description);
GO
