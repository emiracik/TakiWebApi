-- 019: Planlı yolculukta tahmini ücretin para birimi (2026-12-26, Eren iş 60).
--
-- ScheduledRides.CurrencyCode: plan oluşturulurken alış noktasının bölgesinde, planın araç
-- sınıfı için yayımlanmış tarifenin para birimi (tarife yoksa TRY). Sunucu yazar; istemci
-- göndermez (eski uygulamaların plan isteği değişmez, iş 52).
-- Eski kayıtlar NULL kalır: o zamana kadar tüm planlar TL tarifesiyle hesaplandı, uygulama
-- NULL'u TRY sayar (bulunulan bölgenin simgesi kullanılmaz).
-- Yalnızca sütun ekler; tekrar çalıştırmak güvenlidir.

IF COL_LENGTH(N'dbo.ScheduledRides', N'CurrencyCode') IS NULL
    ALTER TABLE dbo.ScheduledRides ADD CurrencyCode char(3) NULL;
GO
