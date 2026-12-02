-- Ayık Sürücü: yolcunun kendi aracını, onay verdiği bir Velox şoförü
-- varış noktasına sürer (alkol, yorgunluk, ilaç vb.). Tasarım:
-- taxiapp/docs/AYIK_SURUCU.md. Tekrar çalıştırılabilir.
--
-- Fiyat ayrı tablo istemez: FareTariffs'te VehicleClass='sober_driver'
-- satırı kullanılır (aşağıda İstanbul için taslak tarife eklenir).

-- 1) Şoför yetkinliği: hangi şoför ayık sürücü işine bakabilir.
IF OBJECT_ID(N'dbo.SoberDriverProfiles', N'U') IS NULL
CREATE TABLE dbo.SoberDriverProfiles (
    DriverID int NOT NULL PRIMARY KEY REFERENCES dbo.Drivers(DriverID),
    Status varchar(10) NOT NULL DEFAULT 'Pending'
        CHECK (Status IN ('Pending','Approved','Suspended','Rejected')),
    CanDriveManual bit NOT NULL DEFAULT 0,
    CanDriveAutomatic bit NOT NULL DEFAULT 1,
    LicenseClass varchar(10) NOT NULL DEFAULT 'B',
    LicenseIssuedDate date NULL,              -- en az 3 yıllık ehliyet şartı API'de kontrol edilir
    ArrivalMode varchar(10) NOT NULL DEFAULT 'Foot'
        CHECK (ArrivalMode IN ('Foot','Scooter','Bike','Transit','Other')),
    ApprovedByAdminId int NULL REFERENCES dbo.Admins(AdminID),
    ApprovedAtUtc datetime2(3) NULL,
    Note nvarchar(500) NULL,
    CreatedAtUtc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedAtUtc datetime2(3) NULL,
    CHECK (CanDriveManual = 1 OR CanDriveAutomatic = 1)
);
GO

-- 2) Yolcunun kayıtlı araçları (ayık sürücü yalnızca kayıtlı araçla çağrılır).
IF OBJECT_ID(N'dbo.UserVehicles', N'U') IS NULL
BEGIN
CREATE TABLE dbo.UserVehicles (
    VehicleId int IDENTITY PRIMARY KEY,
    UserID int NOT NULL REFERENCES dbo.Users(UserID),
    Plate nvarchar(15) NOT NULL,
    Brand nvarchar(50) NOT NULL,
    Model nvarchar(50) NOT NULL,
    Color nvarchar(30) NULL,
    ModelYear smallint NULL,
    Transmission varchar(10) NOT NULL CHECK (Transmission IN ('Manual','Automatic')),
    FuelType varchar(10) NULL CHECK (FuelType IN ('Gasoline','Diesel','LPG','Hybrid','Electric')),
    IsOwner bit NOT NULL DEFAULT 1,            -- 0 ise ruhsat sahibinin izniyle kullanılıyor
    HasInsurance bit NOT NULL DEFAULT 1,       -- zorunlu trafik sigortası beyanı
    IsDefault bit NOT NULL DEFAULT 0,
    IsDeleted bit NOT NULL DEFAULT 0,
    CreatedAtUtc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedAtUtc datetime2(3) NULL
);
CREATE INDEX IX_UserVehicles_User ON dbo.UserVehicles(UserID) WHERE IsDeleted = 0;
END
GO

-- 3) Ayık sürücü çağrısı (MatchingRequests'ten ayrı: araç ve teslim akışı farklı).
IF OBJECT_ID(N'dbo.SoberDriverRequests', N'U') IS NULL
BEGIN
CREATE TABLE dbo.SoberDriverRequests (
    RequestId int IDENTITY PRIMARY KEY,
    PassengerID int NOT NULL REFERENCES dbo.Users(UserID),
    VehicleId int NOT NULL REFERENCES dbo.UserVehicles(VehicleId),
    DriverID int NULL REFERENCES dbo.Drivers(DriverID),
    Status varchar(20) NOT NULL DEFAULT 'Searching' CHECK (Status IN (
        'Searching',        -- şoför aranıyor
        'Accepted',         -- şoför kabul etti, yola çıktı
        'Arrived',          -- şoför aracın yanında
        'VehicleCheck',     -- teslim öncesi araç kontrolü / fotoğraflar
        'InProgress',       -- araç sürülüyor
        'Delivered',        -- varışta araç teslim edildi, son fotoğraflar
        'Completed',        -- ödeme alındı
        'CancelledByPassenger','CancelledByDriver','Expired')),
    PickupAddress nvarchar(500) NOT NULL,
    PickupLatitude float NOT NULL, PickupLongitude float NOT NULL,
    DropoffAddress nvarchar(500) NOT NULL,
    DropoffLatitude float NOT NULL, DropoffLongitude float NOT NULL,
    PassengerRidesAlong bit NOT NULL DEFAULT 1, -- yolcu aracında yolculuk ediyor
    ExtraPassengers tinyint NOT NULL DEFAULT 0 CHECK (ExtraPassengers <= 4),
    TariffId bigint NULL REFERENCES dbo.FareTariffs(TariffId),
    CurrencyCode char(3) NOT NULL DEFAULT 'TRY',
    EstimatedDistanceKm decimal(12,4) NULL,
    EstimatedFare decimal(15,4) NULL CHECK (EstimatedFare >= 0),
    FinalDistanceKm decimal(12,4) NULL,
    FinalFare decimal(15,4) NULL CHECK (FinalFare >= 0),
    CommissionAmount decimal(15,4) NULL,
    PaymentMethod varchar(10) NOT NULL DEFAULT 'Cash' CHECK (PaymentMethod IN ('Cash','Card','Wallet')),
    -- Yolcunun onayı: aracın şoföre emanet edilmesi, hasar/ceza kuralları.
    ConsentTextVersion varchar(20) NOT NULL,
    ConsentAcceptedAtUtc datetime2(3) NOT NULL,
    OdometerStartKm int NULL, OdometerEndKm int NULL,
    FuelLevelStart tinyint NULL CHECK (FuelLevelStart <= 100),
    FuelLevelEnd tinyint NULL CHECK (FuelLevelEnd <= 100),
    Notes nvarchar(500) NULL,
    CancelReason nvarchar(300) NULL,
    PassengerRating tinyint NULL CHECK (PassengerRating BETWEEN 1 AND 5), -- yolcunun şoföre verdiği puan
    DriverRating tinyint NULL CHECK (DriverRating BETWEEN 1 AND 5),       -- şoförün yolcuya verdiği puan
    RequestedAtUtc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
    AcceptedAtUtc datetime2(3) NULL,
    ArrivedAtUtc datetime2(3) NULL,
    StartedAtUtc datetime2(3) NULL,
    DeliveredAtUtc datetime2(3) NULL,
    CompletedAtUtc datetime2(3) NULL,
    CancelledAtUtc datetime2(3) NULL,
    CHECK (Status = 'Searching' OR Status = 'Expired' OR Status = 'CancelledByPassenger' OR DriverID IS NOT NULL),
    CHECK (OdometerEndKm IS NULL OR OdometerStartKm IS NULL OR OdometerEndKm >= OdometerStartKm),
    CHECK (CommissionAmount IS NULL OR (CommissionAmount >= 0 AND (FinalFare IS NULL OR CommissionAmount <= FinalFare)))
);
CREATE INDEX IX_SoberDriverRequests_Passenger ON dbo.SoberDriverRequests(PassengerID, RequestedAtUtc DESC);
CREATE INDEX IX_SoberDriverRequests_Driver ON dbo.SoberDriverRequests(DriverID, RequestedAtUtc DESC) WHERE DriverID IS NOT NULL;
CREATE INDEX IX_SoberDriverRequests_Open ON dbo.SoberDriverRequests(Status, RequestedAtUtc)
    WHERE Status IN ('Searching','Accepted','Arrived','VehicleCheck','InProgress','Delivered');
END
GO

-- 4) Araç teslim kontrolü: başlangıçta ve teslimde fotoğraf + not.
IF OBJECT_ID(N'dbo.SoberDriverVehicleChecks', N'U') IS NULL
BEGIN
CREATE TABLE dbo.SoberDriverVehicleChecks (
    CheckId int IDENTITY PRIMARY KEY,
    RequestId int NOT NULL REFERENCES dbo.SoberDriverRequests(RequestId),
    Stage varchar(8) NOT NULL CHECK (Stage IN ('Before','After')),
    Side varchar(12) NOT NULL CHECK (Side IN ('Front','Rear','Left','Right','Dashboard','Interior','Other')),
    PhotoUrl nvarchar(500) NOT NULL,
    DamageNoted bit NOT NULL DEFAULT 0,
    Note nvarchar(300) NULL,
    CreatedByDriverID int NOT NULL REFERENCES dbo.Drivers(DriverID),
    CreatedAtUtc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME()
);
CREATE INDEX IX_SoberDriverVehicleChecks_Request ON dbo.SoberDriverVehicleChecks(RequestId, Stage);
END
GO

-- 5) Durum geçmişi: anlaşmazlıkta kim, ne zaman, nerede.
IF OBJECT_ID(N'dbo.SoberDriverRequestEvents', N'U') IS NULL
BEGIN
CREATE TABLE dbo.SoberDriverRequestEvents (
    EventId bigint IDENTITY PRIMARY KEY,
    RequestId int NOT NULL REFERENCES dbo.SoberDriverRequests(RequestId),
    Status varchar(20) NOT NULL,
    ActorType varchar(10) NOT NULL CHECK (ActorType IN ('Passenger','Driver','Admin','System')),
    ActorId int NULL,
    Latitude float NULL, Longitude float NULL,
    Note nvarchar(300) NULL,
    CreatedAtUtc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME()
);
CREATE INDEX IX_SoberDriverRequestEvents_Request ON dbo.SoberDriverRequestEvents(RequestId, EventId);
END
GO

-- 6) Olay bildirimi: hasar, trafik cezası, davranış şikâyeti.
IF OBJECT_ID(N'dbo.SoberDriverIncidents', N'U') IS NULL
BEGIN
CREATE TABLE dbo.SoberDriverIncidents (
    IncidentId int IDENTITY PRIMARY KEY,
    RequestId int NOT NULL REFERENCES dbo.SoberDriverRequests(RequestId),
    ReportedBy varchar(10) NOT NULL CHECK (ReportedBy IN ('Passenger','Driver','Admin')),
    IncidentType varchar(15) NOT NULL CHECK (IncidentType IN ('Damage','TrafficFine','Accident','Behavior','Other')),
    Description nvarchar(1000) NOT NULL,
    Status varchar(10) NOT NULL DEFAULT 'Open' CHECK (Status IN ('Open','Reviewing','Resolved','Rejected')),
    ResolvedByAdminId int NULL REFERENCES dbo.Admins(AdminID),
    Resolution nvarchar(1000) NULL,
    CreatedAtUtc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
    ResolvedAtUtc datetime2(3) NULL
);
CREATE INDEX IX_SoberDriverIncidents_Open ON dbo.SoberDriverIncidents(Status, CreatedAtUtc) WHERE Status IN ('Open','Reviewing');
END
GO

-- İstanbul için taslak ayık sürücü tarifesi (temsili; panelden onaylanıp yayımlanmalı).
IF EXISTS (SELECT 1 FROM dbo.FareZones z JOIN dbo.ServiceCountries c ON c.CountryId = z.CountryId
           WHERE c.CountryCode = 'TR' AND z.Name = N'İstanbul')
   AND NOT EXISTS (SELECT 1 FROM dbo.FareTariffs t JOIN dbo.FareZones z ON z.ZoneId = t.ZoneId
                   WHERE z.Name = N'İstanbul' AND t.VehicleClass = 'sober_driver')
    INSERT dbo.FareTariffs (ZoneId,VehicleClass,Version,PricingMethod,CurrencyCode,OpeningFare,PerKmRate,MinimumFare,ValidFromUtc,Status)
    SELECT z.ZoneId,'sober_driver',1,'Upfront','TRY',400.00,35.00,750.00,'2027-01-01T00:00:00','Draft'
    FROM dbo.FareZones z JOIN dbo.ServiceCountries c ON c.CountryId = z.CountryId
    WHERE c.CountryCode = 'TR' AND z.Name = N'İstanbul';
GO
