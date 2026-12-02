-- Servis bölgeleri, tarifeler, komisyon, fiyat teklifi ve iptal kuralları.
-- Kaynak: taxiapp/docs/Servis-Bolgeleri-Tarife-ve-Komisyon-Plani.md (bölüm 11.2, 11.6, 13.1).
-- Tekrar çalıştırılabilir: her tablo yoksa oluşturulur.
IF COL_LENGTH(N'dbo.Admins', N'AdminID') IS NULL
    THROW 51000, N'Panel veritabanı ve AdminID anahtarı doğrulanmalı.', 1;
GO

IF OBJECT_ID(N'dbo.ServiceCountries', N'U') IS NULL
CREATE TABLE dbo.ServiceCountries (
    CountryId int IDENTITY PRIMARY KEY,
    CountryCode char(2) NOT NULL UNIQUE,
    Name nvarchar(100) NOT NULL,
    CurrencyCode char(3) NOT NULL,
    CurrencyScale tinyint NOT NULL CHECK (CurrencyScale BETWEEN 0 AND 4),
    CoverageMode varchar(12) NOT NULL CHECK (CoverageMode IN ('Country','Zones')),
    Status varchar(10) NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Active','Closed')),
    Revision rowversion
);
GO

IF OBJECT_ID(N'dbo.FareZones', N'U') IS NULL
BEGIN
CREATE TABLE dbo.FareZones (
    ZoneId int IDENTITY PRIMARY KEY,
    CountryId int NOT NULL REFERENCES dbo.ServiceCountries(CountryId),
    Name nvarchar(150) NOT NULL,
    ZoneType varchar(8) NOT NULL CHECK (ZoneType IN ('Country','Local')),
    Boundary geography NULL,
    TimeZoneId nvarchar(100) NOT NULL,
    Status varchar(10) NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Active','Closed')),
    Revision rowversion,
    UNIQUE (CountryId, ZoneId),
    CHECK ((ZoneType='Country' AND Boundary IS NULL) OR
           (ZoneType='Local' AND Boundary IS NOT NULL AND Boundary.STSrid=4326
            AND Boundary.STIsValid()=1 AND Boundary.STIsEmpty()=0
            AND Boundary.STGeometryType() IN ('Polygon','MultiPolygon')))
);
CREATE UNIQUE INDEX UX_FareZones_CountryDefault ON dbo.FareZones(CountryId) WHERE ZoneType='Country';
END
GO

IF OBJECT_ID(N'dbo.FareTariffs', N'U') IS NULL
BEGIN
CREATE TABLE dbo.FareTariffs (
    TariffId bigint IDENTITY PRIMARY KEY,
    ZoneId int NOT NULL REFERENCES dbo.FareZones(ZoneId),
    VehicleClass varchar(30) NOT NULL,
    Version int NOT NULL CHECK (Version>0),
    PricingMethod varchar(10) NOT NULL CHECK (PricingMethod IN ('Estimate','Upfront')),
    CurrencyCode char(3) NOT NULL,
    OpeningFare decimal(15,4) NOT NULL CHECK (OpeningFare>=0),
    PerKmRate decimal(15,4) NOT NULL CHECK (PerKmRate>=0),
    MinimumFare decimal(15,4) NOT NULL CHECK (MinimumFare>=0),
    ValidFromUtc datetime2(3) NOT NULL,
    ValidToUtc datetime2(3) NULL,
    Status varchar(10) NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Published')),
    Revision rowversion,
    CHECK (ValidToUtc IS NULL OR ValidToUtc>ValidFromUtc),
    UNIQUE (ZoneId,VehicleClass,Version),
    UNIQUE (ZoneId,TariffId,CurrencyCode)
);
CREATE INDEX IX_FareTariffs_Lookup ON dbo.FareTariffs(ZoneId,VehicleClass,ValidFromUtc)
    INCLUDE (ValidToUtc) WHERE Status='Published';
END
GO

IF OBJECT_ID(N'dbo.CommissionRules', N'U') IS NULL
BEGIN
CREATE TABLE dbo.CommissionRules (
    RuleId bigint IDENTITY PRIMARY KEY,
    CountryId int NOT NULL REFERENCES dbo.ServiceCountries(CountryId),
    Version int NOT NULL CHECK (Version>0),
    RatePercent decimal(7,4) NOT NULL CHECK (RatePercent BETWEEN 0 AND 100),
    CommissionBase varchar(24) NOT NULL CHECK (CommissionBase IN ('AcceptedRideFare')),
    ValidFromUtc datetime2(3) NOT NULL,
    ValidToUtc datetime2(3) NULL,
    Status varchar(10) NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Published')),
    Revision rowversion,
    CHECK (ValidToUtc IS NULL OR ValidToUtc>ValidFromUtc),
    UNIQUE (CountryId,Version),
    UNIQUE (CountryId,RuleId)
);
CREATE INDEX IX_CommissionRules_Lookup ON dbo.CommissionRules(CountryId,ValidFromUtc)
    INCLUDE (ValidToUtc) WHERE Status='Published';
END
GO

IF OBJECT_ID(N'dbo.PricingAuditLog', N'U') IS NULL
BEGIN
CREATE TABLE dbo.PricingAuditLog (
    LogId bigint IDENTITY PRIMARY KEY,
    ChangeSetId uniqueidentifier NOT NULL,
    ActorAdminId int NOT NULL REFERENCES dbo.Admins(AdminID),
    EntityType varchar(30) NOT NULL, EntityId bigint NOT NULL,
    Action varchar(30) NOT NULL,
    BeforeJson nvarchar(max) NULL CHECK (ISJSON(BeforeJson)=1),
    AfterJson nvarchar(max) NULL CHECK (ISJSON(AfterJson)=1),
    Reason nvarchar(500) NOT NULL CHECK (LEN(LTRIM(RTRIM(Reason)))>0),
    ChangedAtUtc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
    EffectiveAtUtc datetime2(3) NULL
);
CREATE INDEX IX_PricingAuditLog_Entity ON dbo.PricingAuditLog(EntityType,EntityId,LogId DESC);
END
GO

IF OBJECT_ID(N'dbo.FareQuotes', N'U') IS NULL
BEGIN
CREATE TABLE dbo.FareQuotes (
    QuoteId uniqueidentifier PRIMARY KEY DEFAULT NEWID(),
    ParentQuoteId uniqueidentifier NULL REFERENCES dbo.FareQuotes(QuoteId),
    PassengerId int NOT NULL,
    CountryId int NOT NULL,
    ZoneId int NOT NULL,
    TariffId bigint NOT NULL,
    RuleId bigint NOT NULL,
    CurrencyCode char(3) NOT NULL,
    VehicleClass varchar(30) NOT NULL,
    RouteHash binary(32) NOT NULL,
    DistanceKm decimal(12,4) NOT NULL CHECK (DistanceKm>=0),
    TariffFare decimal(15,4) NOT NULL CHECK (TariffFare>=0),
    OfferedFare decimal(15,4) NULL CHECK (OfferedFare>=0),
    RideFare decimal(15,4) NOT NULL CHECK (RideFare>=0),
    RatePercent decimal(7,4) NOT NULL CHECK (RatePercent BETWEEN 0 AND 100),
    CommissionAmount decimal(15,4) NOT NULL,
    BreakdownJson nvarchar(max) NOT NULL CHECK (ISJSON(BreakdownJson)=1),
    CreatedAtUtc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
    ExpiresAtUtc datetime2(3) NOT NULL,
    AcceptedAtUtc datetime2(3) NULL,
    MatchingRequestId int NULL, TripId int NULL,
    FOREIGN KEY (CountryId,ZoneId) REFERENCES dbo.FareZones(CountryId,ZoneId),
    FOREIGN KEY (ZoneId,TariffId,CurrencyCode) REFERENCES dbo.FareTariffs(ZoneId,TariffId,CurrencyCode),
    FOREIGN KEY (CountryId,RuleId) REFERENCES dbo.CommissionRules(CountryId,RuleId),
    CHECK (CommissionAmount BETWEEN 0 AND RideFare),
    CHECK (ExpiresAtUtc>CreatedAtUtc),
    CHECK ((AcceptedAtUtc IS NULL AND MatchingRequestId IS NULL AND TripId IS NULL)
        OR (AcceptedAtUtc IS NOT NULL AND MatchingRequestId IS NOT NULL
            AND AcceptedAtUtc>=CreatedAtUtc AND AcceptedAtUtc<ExpiresAtUtc))
);
CREATE UNIQUE INDEX UX_FareQuotes_AcceptedRequest ON dbo.FareQuotes(MatchingRequestId) WHERE MatchingRequestId IS NOT NULL;
CREATE UNIQUE INDEX UX_FareQuotes_Trip ON dbo.FareQuotes(TripId) WHERE TripId IS NOT NULL;
END
GO

IF OBJECT_ID(N'dbo.CancellationRules', N'U') IS NULL
BEGIN
CREATE TABLE dbo.CancellationRules (
    CancellationRuleId bigint IDENTITY PRIMARY KEY,
    CountryId int NOT NULL REFERENCES dbo.ServiceCountries(CountryId),
    EventType varchar(24) NOT NULL CHECK (EventType IN ('PassengerCancel','PassengerNoShow')),
    Version int NOT NULL CHECK (Version > 0),
    WaitSeconds int NOT NULL CHECK (WaitSeconds >= 0),
    CurrencyCode char(3) NOT NULL,
    FeeAmount decimal(15,4) NOT NULL CHECK (FeeAmount >= 0),
    PlatformSharePercent decimal(7,4) NOT NULL CHECK (PlatformSharePercent BETWEEN 0 AND 100),
    ValidFromUtc datetime2(3) NOT NULL,
    ValidToUtc datetime2(3) NULL,
    Status varchar(10) NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Published')),
    Revision rowversion,
    UNIQUE (CountryId, EventType, Version),
    CHECK (ValidToUtc IS NULL OR ValidToUtc > ValidFromUtc),
    CHECK (FeeAmount > 0 OR PlatformSharePercent = 0)
);
CREATE INDEX IX_CancellationRules_Lookup ON dbo.CancellationRules(CountryId, EventType, ValidFromUtc)
    INCLUDE (ValidToUtc) WHERE Status='Published';
END
GO

-- Örnek taslak kayıtlar (plan bölüm 12.1): TR İstanbul, RU Moskova, AZ Bakü.
-- Hepsi 'Draft'; servisi açmaz. Ülkelerden biri zaten varsa atlanır.
IF NOT EXISTS (SELECT 1 FROM dbo.ServiceCountries WHERE CountryCode IN ('TR','RU','AZ'))
BEGIN
    SET XACT_ABORT ON;
    DECLARE @ActorAdminId int = (SELECT MIN(AdminID) FROM dbo.Admins);
    DECLARE @StartUtc datetime2(3) = '2027-01-01T00:00:00';
    DECLARE @ChangeSet uniqueidentifier = NEWID();
    DECLARE @Seed TABLE (
        Code char(2) PRIMARY KEY, CountryName nvarchar(100), City nvarchar(150),
        Currency char(3), ZoneTime nvarchar(100), BoundaryWkt nvarchar(400),
        Method varchar(10), Opening decimal(15,4), PerKm decimal(15,4),
        Minimum decimal(15,4), Rate decimal(7,4));
    INSERT @Seed VALUES
     ('TR',N'Türkiye',N'İstanbul','TRY',N'Europe/Istanbul',
      N'POLYGON((28.96 41.00,29.00 41.00,29.00 41.04,28.96 41.04,28.96 41.00))','Estimate',71.94,47.92,230.00,12),
     ('RU',N'Rusya',N'Moskova','RUB',N'Europe/Moscow',
      N'POLYGON((37.59 55.73,37.64 55.73,37.64 55.77,37.59 55.77,37.59 55.73))','Upfront',120.00,25.00,200.00,15),
     ('AZ',N'Azerbaycan',N'Bakü','AZN',N'Asia/Baku',
      N'POLYGON((49.82 40.35,49.88 40.35,49.88 40.40,49.82 40.40,49.82 40.35))','Upfront',2.00,0.80,4.00,10);

    BEGIN TRANSACTION;
    INSERT dbo.ServiceCountries (CountryCode,Name,CurrencyCode,CurrencyScale,CoverageMode,Status)
    SELECT Code,CountryName,Currency,2,'Zones','Draft' FROM @Seed;

    INSERT dbo.FareZones (CountryId,Name,ZoneType,Boundary,TimeZoneId,Status)
    SELECT c.CountryId,s.City,'Local',geography::STGeomFromText(s.BoundaryWkt,4326),s.ZoneTime,'Draft'
    FROM @Seed s JOIN dbo.ServiceCountries c ON c.CountryCode=s.Code;

    INSERT dbo.FareTariffs (ZoneId,VehicleClass,Version,PricingMethod,CurrencyCode,OpeningFare,PerKmRate,MinimumFare,ValidFromUtc,Status)
    SELECT z.ZoneId,'economy',1,s.Method,s.Currency,s.Opening,s.PerKm,s.Minimum,@StartUtc,'Draft'
    FROM @Seed s JOIN dbo.ServiceCountries c ON c.CountryCode=s.Code
    JOIN dbo.FareZones z ON z.CountryId=c.CountryId AND z.Name=s.City;

    INSERT dbo.CommissionRules (CountryId,Version,RatePercent,CommissionBase,ValidFromUtc,Status)
    SELECT c.CountryId,1,s.Rate,'AcceptedRideFare',@StartUtc,'Draft'
    FROM @Seed s JOIN dbo.ServiceCountries c ON c.CountryCode=s.Code;

    INSERT dbo.PricingAuditLog (ChangeSetId,ActorAdminId,EntityType,EntityId,Action,AfterJson,Reason)
    SELECT @ChangeSet,@ActorAdminId,'ServiceCountry',c.CountryId,'Create',
           (SELECT c.CountryCode,c.Name,c.CurrencyCode,c.Status FOR JSON PATH,WITHOUT_ARRAY_WRAPPER),
           N'Üç şehir için örnek servis ve tarife taslakları (migration 007)'
    FROM dbo.ServiceCountries c JOIN @Seed s ON s.Code=c.CountryCode;
    COMMIT;
END
GO
