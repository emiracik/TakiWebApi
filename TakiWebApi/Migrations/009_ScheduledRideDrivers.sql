-- 009: Planlı yolculukları şoförün önceden üstlenmesi + söz verip gelmeme cezası.
--
-- Akış (ScheduledRides.Status):
--   Scheduled  -> şoför üstlenir            -> Assigned
--   Assigned   -> şoför bırakır             -> Scheduled  (süre yakınsa LateRelease cezası)
--   Assigned   -> şoför "Yola çık" der      -> Started    (MatchingRequest + Trip oluşur, normal yolculuk akışı)
--   Assigned   -> son başlama anı geçti     -> Reminded   (DriverNoShow cezası; yolcuya "hemen taksi çağır")
--   Scheduled  -> saati yaklaşır            -> Reminded   (eski davranış: yolcuya hatırlatma)
-- Tekrar çalıştırmak güvenlidir.

IF COL_LENGTH(N'dbo.ScheduledRides', N'AssignedDriverID') IS NULL
    ALTER TABLE dbo.ScheduledRides ADD AssignedDriverID int NULL;
IF COL_LENGTH(N'dbo.ScheduledRides', N'AssignedAt') IS NULL
    ALTER TABLE dbo.ScheduledRides ADD AssignedAt datetime2 NULL;
IF COL_LENGTH(N'dbo.ScheduledRides', N'DriverRemindedAt') IS NULL
    ALTER TABLE dbo.ScheduledRides ADD DriverRemindedAt datetime2 NULL;
IF COL_LENGTH(N'dbo.ScheduledRides', N'StartedAt') IS NULL
    ALTER TABLE dbo.ScheduledRides ADD StartedAt datetime2 NULL;
IF COL_LENGTH(N'dbo.ScheduledRides', N'MatchingRequestID') IS NULL
    ALTER TABLE dbo.ScheduledRides ADD MatchingRequestID int NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ScheduledRides_Driver')
    CREATE INDEX IX_ScheduledRides_Driver ON dbo.ScheduledRides (AssignedDriverID, Status, ScheduledTime);
GO

-- Şoförün planlı yolculuk almak istediği bölgeler (merkez + yarıçap).
IF OBJECT_ID(N'dbo.DriverScheduleAreas', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DriverScheduleAreas (
        AreaID      int IDENTITY(1,1) NOT NULL CONSTRAINT PK_DriverScheduleAreas PRIMARY KEY,
        DriverID    int            NOT NULL,
        Label       nvarchar(100)  NOT NULL,
        Latitude    float          NOT NULL,
        Longitude   float          NOT NULL,
        RadiusKm    decimal(5,2)   NOT NULL CONSTRAINT DF_DriverScheduleAreas_Radius DEFAULT 5,
        IsActive    bit            NOT NULL CONSTRAINT DF_DriverScheduleAreas_Active DEFAULT 1,
        CreatedDate datetime2      NOT NULL CONSTRAINT DF_DriverScheduleAreas_Created DEFAULT SYSUTCDATETIME(),
        CONSTRAINT FK_DriverScheduleAreas_Drivers FOREIGN KEY (DriverID) REFERENCES dbo.Drivers (DriverID)
    );
    CREATE INDEX IX_DriverScheduleAreas_Driver ON dbo.DriverScheduleAreas (DriverID, IsActive);
END
GO

-- Şoför cezaları. Tutar işlenir (Pending); kesinleştirme / affetme panelden (Applied / Waived).
IF OBJECT_ID(N'dbo.DriverPenalties', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DriverPenalties (
        PenaltyID         int IDENTITY(1,1) NOT NULL CONSTRAINT PK_DriverPenalties PRIMARY KEY,
        DriverID          int            NOT NULL,
        ScheduledRideID   int            NULL,
        PenaltyType       varchar(30)    NOT NULL,  -- LateRelease | DriverNoShow
        Amount            decimal(10,2)  NOT NULL,
        Status            varchar(20)    NOT NULL CONSTRAINT DF_DriverPenalties_Status DEFAULT 'Pending', -- Pending | Applied | Waived
        Note              nvarchar(500)  NULL,
        CreatedDate       datetime2      NOT NULL CONSTRAINT DF_DriverPenalties_Created DEFAULT SYSUTCDATETIME(),
        ResolvedByAdminID int            NULL,
        ResolvedAt        datetime2      NULL,
        CONSTRAINT FK_DriverPenalties_Drivers FOREIGN KEY (DriverID) REFERENCES dbo.Drivers (DriverID),
        CONSTRAINT FK_DriverPenalties_ScheduledRides FOREIGN KEY (ScheduledRideID) REFERENCES dbo.ScheduledRides (ScheduledRideID)
    );
    CREATE INDEX IX_DriverPenalties_Driver ON dbo.DriverPenalties (DriverID, CreatedDate);
END
GO
