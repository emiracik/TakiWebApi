-- 012: Yasal metin adresleri (GET api/app-config ile uygulamaya gider; boşsa uygulamadaki varsayılan).
--      App.TermsUrl          Kullanım koşulları / sürücü sözleşmesi sayfası.
--                            Uygulamadaki varsayılan boş: kayıt ekranında "Metin henüz yayınlanmadı" der.
--                            Sayfa sitede yayınlanınca (ör. https://veloxtaxi.com/kullanim-kosullari)
--                            yalnızca bu değer doldurulur, yeni sürüm gerekmez.
--      App.PrivacyPolicyUrl  Gizlilik politikası (boş = https://veloxtaxi.com/gizlilik).
-- Tekrar çalıştırmak güvenlidir; var olan değerlere dokunmaz.

MERGE dbo.SystemSettings AS t
USING (VALUES
    ('App.TermsUrl',         N'', N'Kullanım koşulları sayfa adresi (boş: uygulamadaki varsayılan)'),
    ('App.PrivacyPolicyUrl', N'', N'Gizlilik politikası sayfa adresi (boş: uygulamadaki varsayılan)')
) AS s (SettingKey, SettingValue, Description)
ON t.SettingKey = s.SettingKey
WHEN NOT MATCHED THEN INSERT (SettingKey, SettingValue, Description) VALUES (s.SettingKey, s.SettingValue, s.Description);
GO
