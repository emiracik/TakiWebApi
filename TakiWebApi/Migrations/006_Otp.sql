-- SMS doğrulama (OTP): kod HMAC olarak saklandığı için sütun genişletilir,
-- deneme sayısı tutulur. Tekrar çalıştırılabilir.
IF EXISTS (SELECT 1 FROM INFORMATION_SCHEMA.COLUMNS
           WHERE TABLE_NAME = 'OtpRequests' AND COLUMN_NAME = 'OTPCode' AND CHARACTER_MAXIMUM_LENGTH < 100)
    ALTER TABLE OtpRequests ALTER COLUMN OTPCode NVARCHAR(100) NOT NULL;
GO

IF COL_LENGTH('OtpRequests', 'Attempts') IS NULL
    ALTER TABLE OtpRequests ADD Attempts INT NOT NULL CONSTRAINT DF_OtpRequests_Attempts DEFAULT 0;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_OtpRequests_Phone_Created')
    CREATE INDEX IX_OtpRequests_Phone_Created ON OtpRequests (PhoneNumber, CreatedDate DESC);
GO
