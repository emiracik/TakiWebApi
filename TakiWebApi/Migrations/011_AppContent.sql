-- 011: Uygulamanın yeni sürüm gerektirmeden panelden değiştirilen kısımları.
--
-- 1) SystemSettings "App." anahtarları — GET api/app-config ile uygulamaya gider (giriş gerektirmez,
--    gizli bilgi KONMAZ). Değer boşsa uygulama kendi içindeki varsayılanı kullanır.
--      App.SoberDriverEnabled   1 = Ayık Sürücü girişi yayın sürümünde de görünür   (0)
--      App.SupportPhone         destek telefonu (boş = uygulamadaki)
--      App.SupportEmail         destek e-postası (boş = uygulamadaki)
--
-- 2) FAQs.Audience ('passenger' | 'driver' | 'all') ve FAQs.LanguageCode ('tr','az','en','ru','uz','bg').
--    GET api/app-config/faqs?audience=..&lang=.. yalnızca Audience dolu satırları döner. O kitle+dil için
--    hiç satır yoksa uygulama kendi SSS'sini gösterir; satır varsa listenin TAMAMI bunlarla değişir.
--    Haziran'dan kalan 6 eski örnek satırın Audience'ı boş kalır, uygulamaya gitmez.
--
-- 3) AppTranslations — uygulamadaki herhangi bir metnin düzeltmesi. SourceText, koddaki Türkçe metnin
--    birebir aynısıdır (yer tutucular {0}, {1} dahil); Translation o dildeki yeni metindir.
--    LanguageCode 'tr' de olabilir: Türkçe metni düzeltmek için. En geç ~1 dk + uygulama açılışında gelir.
-- Tekrar çalıştırmak güvenlidir.

MERGE dbo.SystemSettings AS t
USING (VALUES
    ('App.SoberDriverEnabled', N'0', N'1: Ayık Sürücü yayın sürümünde de görünür'),
    ('App.SupportPhone',       N'',  N'Destek telefonu (boş: uygulamadaki varsayılan)'),
    ('App.SupportEmail',       N'',  N'Destek e-postası (boş: uygulamadaki varsayılan)')
) AS s (SettingKey, SettingValue, Description)
ON t.SettingKey = s.SettingKey
WHEN NOT MATCHED THEN INSERT (SettingKey, SettingValue, Description) VALUES (s.SettingKey, s.SettingValue, s.Description);
GO

IF COL_LENGTH(N'dbo.FAQs', N'Audience') IS NULL
    ALTER TABLE dbo.FAQs ADD Audience varchar(20) NULL;
IF COL_LENGTH(N'dbo.FAQs', N'LanguageCode') IS NULL
    ALTER TABLE dbo.FAQs ADD LanguageCode varchar(5) NOT NULL CONSTRAINT DF_FAQs_LanguageCode DEFAULT ('tr');
GO

IF OBJECT_ID(N'dbo.AppTranslations', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.AppTranslations (
        TranslationID     int IDENTITY(1,1) NOT NULL CONSTRAINT PK_AppTranslations PRIMARY KEY,
        LanguageCode      varchar(5)     NOT NULL,
        SourceText        nvarchar(max)  NOT NULL,
        Translation       nvarchar(max)  NOT NULL,
        IsActive          bit            NOT NULL CONSTRAINT DF_AppTranslations_Active DEFAULT (1),
        UpdatedDate       datetime2      NOT NULL CONSTRAINT DF_AppTranslations_Updated DEFAULT SYSUTCDATETIME(),
        UpdatedByAdminID  int            NULL
    );
    CREATE INDEX IX_AppTranslations_Lang ON dbo.AppTranslations (LanguageCode) WHERE IsActive = 1;
END
GO
