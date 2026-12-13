using System.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using TakiWebApi.Data;
using TakiWebApi.Security;
using TakiWebApi.Services;

namespace TakiWebApi.Controllers;

/// <summary>
/// Ayık Sürücü: yolcunun kendi aracını Velox şoförü varış noktasına sürer.
/// Tasarım: taxiapp/docs/ortak/AYIK_SURUCU.md · Tablolar: Migrations/008_SoberDriver.sql.
/// Durum: Searching → Accepted → Arrived → VehicleCheck → InProgress → Delivered → Completed.
/// Her geçiş tek koşullu UPDATE ile yapılır (iki şoför aynı çağrıyı kabul edemez)
/// ve SoberDriverRequestEvents'e yazılır.
/// </summary>
[ApiController]
[Authorize]
public class SoberDriverController : ControllerBase
{
    private const string VehicleClass = "sober_driver";
    private static readonly string[] RequiredSides = { "Front", "Rear", "Left", "Right", "Dashboard" };
    private static readonly string[] OpenStatuses = { "Searching", "Accepted", "Arrived", "VehicleCheck", "InProgress", "Delivered" };

    private readonly string _cs;

    public SoberDriverController(IConfiguration config)
    {
        _cs = config.GetConnectionString("SqlServerConnection") ?? "";
    }

    // ───────────────────────── Yolcunun araçları ─────────────────────────

    public record VehicleDto(string Plate, string Brand, string Model, string? Color, short? ModelYear,
        string Transmission, string? FuelType, bool IsOwner = true, bool HasInsurance = true, bool IsDefault = false);

    [HttpGet("api/my-vehicles")]
    public async Task<IActionResult> MyVehicles()
    {
        if (!IsPassengerCaller(out var uid)) return Forbid();
        return Ok(await QueryAsync(
            "SELECT VehicleId, Plate, Brand, Model, Color, ModelYear, Transmission, FuelType, IsOwner, HasInsurance, IsDefault " +
            "FROM UserVehicles WHERE UserID = @U AND IsDeleted = 0 ORDER BY IsDefault DESC, VehicleId DESC",
            ("@U", uid)));
    }

    [HttpPost("api/my-vehicles")]
    public async Task<IActionResult> AddVehicle([FromBody] VehicleDto v)
    {
        if (!IsPassengerCaller(out var uid)) return Forbid();
        if (Validate(v) is string err) return BadRequest(new { message = err });
        await using var c = await OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (v.IsDefault)
            await ExecAsync(c, tx, "UPDATE UserVehicles SET IsDefault = 0 WHERE UserID = @U", ("@U", uid));
        var id = await ScalarAsync<int>(c, tx,
            "INSERT UserVehicles (UserID, Plate, Brand, Model, Color, ModelYear, Transmission, FuelType, IsOwner, HasInsurance, IsDefault) " +
            "OUTPUT inserted.VehicleId VALUES (@U, @P, @B, @M, @C, @Y, @T, @F, @O, @I, @D)",
            ("@U", uid), ("@P", NormalizePlate(v.Plate)), ("@B", v.Brand.Trim()), ("@M", v.Model.Trim()), ("@C", v.Color),
            ("@Y", v.ModelYear), ("@T", v.Transmission), ("@F", v.FuelType), ("@O", v.IsOwner), ("@I", v.HasInsurance), ("@D", v.IsDefault));
        await tx.CommitAsync();
        return Ok(new { vehicleId = id });
    }

    [HttpPut("api/my-vehicles/{id:int}")]
    public async Task<IActionResult> UpdateVehicle(int id, [FromBody] VehicleDto v)
    {
        if (!IsPassengerCaller(out var uid)) return Forbid();
        if (Validate(v) is string err) return BadRequest(new { message = err });
        await using var c = await OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        if (v.IsDefault)
            await ExecAsync(c, tx, "UPDATE UserVehicles SET IsDefault = 0 WHERE UserID = @U", ("@U", uid));
        var n = await ExecAsync(c, tx,
            "UPDATE UserVehicles SET Plate=@P, Brand=@B, Model=@M, Color=@C, ModelYear=@Y, Transmission=@T, FuelType=@F, " +
            "IsOwner=@O, HasInsurance=@I, IsDefault=@D, UpdatedAtUtc=SYSUTCDATETIME() WHERE VehicleId=@Id AND UserID=@U AND IsDeleted=0",
            ("@Id", id), ("@U", uid), ("@P", NormalizePlate(v.Plate)), ("@B", v.Brand.Trim()), ("@M", v.Model.Trim()), ("@C", v.Color),
            ("@Y", v.ModelYear), ("@T", v.Transmission), ("@F", v.FuelType), ("@O", v.IsOwner), ("@I", v.HasInsurance), ("@D", v.IsDefault));
        if (n == 0) return NotFound();
        await tx.CommitAsync();
        return Ok();
    }

    [HttpDelete("api/my-vehicles/{id:int}")]
    public async Task<IActionResult> DeleteVehicle(int id)
    {
        if (!IsPassengerCaller(out var uid)) return Forbid();
        await using var c = await OpenAsync();
        var n = await ExecAsync(c, null,
            "UPDATE UserVehicles SET IsDeleted = 1, IsDefault = 0, UpdatedAtUtc = SYSUTCDATETIME() WHERE VehicleId=@Id AND UserID=@U AND IsDeleted=0",
            ("@Id", id), ("@U", uid));
        return n == 0 ? NotFound() : Ok();
    }

    // ───────────────────────── Fiyat ve çağrı (yolcu) ─────────────────────────

    public record QuoteRequest(double PickupLatitude, double PickupLongitude, double DropoffLatitude, double DropoffLongitude,
        double? DistanceKm);

    [HttpPost("api/sober-driver/quote")]
    public async Task<IActionResult> Quote([FromBody] QuoteRequest q)
    {
        await using var c = await OpenAsync();
        var quote = await PriceAsync(c, null, q);
        if (quote == null) return UnprocessableEntity(new { message = "Bu bölgede ayık sürücü hizmeti henüz yok." });
        return Ok(quote);
    }

    public record CreateRequest(int VehicleId, string PickupAddress, double PickupLatitude, double PickupLongitude,
        string DropoffAddress, double DropoffLatitude, double DropoffLongitude, double? DistanceKm,
        string ConsentTextVersion, bool ConsentAccepted, byte ExtraPassengers = 0, string? Notes = null);

    [HttpPost("api/sober-driver/requests")]
    public async Task<IActionResult> Create([FromBody] CreateRequest r)
    {
        if (!IsPassengerCaller(out var uid)) return Forbid();
        if (!r.ConsentAccepted || string.IsNullOrWhiteSpace(r.ConsentTextVersion))
            return BadRequest(new { message = "Aracın şoföre emanet onayı gerekli." });
        if (string.IsNullOrWhiteSpace(r.PickupAddress) || string.IsNullOrWhiteSpace(r.DropoffAddress))
            return BadRequest(new { message = "Alış ve varış adresi gerekli." });
        var area = HttpContext.RequestServices.GetRequiredService<IServiceAreaService>();
        if (!await area.CanRequestAsync(uid, r.PickupLatitude, r.PickupLongitude))
            return UnprocessableEntity(new { code = "out_of_service_area", message = ServiceAreaService.OutOfAreaMessage });

        await using var c = await OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);

        var vehicle = await RowAsync(c, tx, "SELECT HasInsurance FROM UserVehicles WHERE VehicleId=@V AND UserID=@U AND IsDeleted=0",
            ("@V", r.VehicleId), ("@U", uid));
        if (vehicle == null) return BadRequest(new { message = "Araç bulunamadı." });
        if (!(bool)vehicle["HasInsurance"]!) return BadRequest(new { message = "Zorunlu trafik sigortası olmayan araçla çağrı açılamaz." });

        var open = await ScalarAsync<int>(c, tx,
            $"SELECT COUNT(*) FROM SoberDriverRequests WHERE PassengerID=@U AND Status IN ({InList(OpenStatuses)})", ("@U", uid));
        if (open > 0) return Conflict(new { message = "Devam eden bir ayık sürücü çağrın var." });

        // Gerçek çağrı: yalnız aktif bölge + yürürlükteki yayımlanmış tarife (taslak yalnız önizlemede).
        var quote = await PriceAsync(c, tx, new QuoteRequest(r.PickupLatitude, r.PickupLongitude, r.DropoffLatitude, r.DropoffLongitude, r.DistanceKm), publishedOnly: true);
        if (quote == null) return UnprocessableEntity(new { code = "no_published_tariff", message = "Bu bölgede ayık sürücü tarifesi henüz yayımlanmadı." });

        var id = await ScalarAsync<int>(c, tx,
            "INSERT SoberDriverRequests (PassengerID, VehicleId, PickupAddress, PickupLatitude, PickupLongitude, " +
            "DropoffAddress, DropoffLatitude, DropoffLongitude, ExtraPassengers, TariffId, CurrencyCode, EstimatedDistanceKm, " +
            "EstimatedFare, ConsentTextVersion, ConsentAcceptedAtUtc, Notes) OUTPUT inserted.RequestId " +
            "VALUES (@U, @V, @PA, @PLa, @PLo, @DA, @DLa, @DLo, @X, @T, @Cur, @Km, @Fare, @Cv, SYSUTCDATETIME(), @N)",
            ("@U", uid), ("@V", r.VehicleId), ("@PA", r.PickupAddress.Trim()), ("@PLa", r.PickupLatitude), ("@PLo", r.PickupLongitude),
            ("@DA", r.DropoffAddress.Trim()), ("@DLa", r.DropoffLatitude), ("@DLo", r.DropoffLongitude), ("@X", r.ExtraPassengers),
            ("@T", quote.TariffId), ("@Cur", quote.CurrencyCode), ("@Km", quote.DistanceKm), ("@Fare", quote.Fare),
            ("@Cv", r.ConsentTextVersion.Trim()), ("@N", r.Notes));
        await LogEventAsync(c, tx, id, "Searching", "Passenger", uid, r.PickupLatitude, r.PickupLongitude, null);
        await tx.CommitAsync();
        return Ok(new { requestId = id, quote });
    }

    [HttpGet("api/sober-driver/requests/{id:int}")]
    public async Task<IActionResult> Get(int id)
    {
        await using var c = await OpenAsync();
        var row = await RowAsync(c, null,
            "SELECT r.*, v.Plate, v.Brand, v.Model, v.Color, v.Transmission, d.FullName AS DriverName, d.PhoneNumber AS DriverPhone, " +
            "u.FullName AS PassengerName, u.PhoneNumber AS PassengerPhone " +
            "FROM SoberDriverRequests r JOIN UserVehicles v ON v.VehicleId = r.VehicleId " +
            "JOIN Users u ON u.UserID = r.PassengerID LEFT JOIN Drivers d ON d.DriverID = r.DriverID WHERE r.RequestId = @Id",
            ("@Id", id));
        if (row == null) return NotFound();
        var passengerId = (int)row["PassengerID"]!;
        var driverId = row["DriverID"] as int?;
        var isPassenger = User.IsPassenger(passengerId);
        var isDriver = User.IsDriver(driverId);
        var searchingDriver = row["Status"] as string == "Searching" && User.IsAnyDriver();
        if (!User.IsAdmin() && !isPassenger && !isDriver && !searchingDriver) return Forbid();
        if (searchingDriver && !isDriver && !User.IsAdmin())
        {
            // Kabul edilmemiş çağrıyı gören şoför yolcunun telefonunu görmez.
            row.Remove("PassengerPhone");
        }
        row.Remove("Revision");
        var checks = await QueryAsync(
            "SELECT CheckId, Stage, Side, PhotoUrl, DamageNoted, Note, CreatedAtUtc FROM SoberDriverVehicleChecks WHERE RequestId=@Id ORDER BY CheckId",
            ("@Id", id));
        var checksConfirmed = await ScalarAsync<int>(c, null,
            "SELECT COUNT(*) FROM SoberDriverRequestEvents WHERE RequestId=@Id AND Status='ChecksConfirmed'", ("@Id", id)) > 0;
        return Ok(new { request = row, checks, checksConfirmed });
    }

    /// Token sahibinin (yolcu ya da şoför) geçmiş çağrıları.
    [HttpGet("api/sober-driver/my")]
    public async Task<IActionResult> Mine()
    {
        if (User.CallerId() is not int id) return Forbid();
        var col = User.IsAnyDriver() ? "DriverID" : "PassengerID";
        return Ok(await QueryAsync(
            $"SELECT TOP 50 RequestId, Status, PickupAddress, DropoffAddress, EstimatedFare, FinalFare, CurrencyCode, RequestedAtUtc, CompletedAtUtc " +
            $"FROM SoberDriverRequests WHERE {col} = @Id ORDER BY RequestId DESC", ("@Id", id)));
    }

    public record CancelBody(string? Reason);

    [HttpPost("api/sober-driver/requests/{id:int}/cancel")]
    public async Task<IActionResult> Cancel(int id, [FromBody] CancelBody? body)
    {
        if (User.CallerId() is not int caller) return Forbid();
        await using var c = await OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        int n;
        string status;
        if (User.IsAnyDriver())
        {
            status = "CancelledByDriver";
            // Şoför araç sürülmeye başlamadan bırakabilir.
            n = await ExecAsync(c, tx,
                "UPDATE SoberDriverRequests SET Status=@S, CancelledAtUtc=SYSUTCDATETIME(), CancelReason=@R " +
                "WHERE RequestId=@Id AND DriverID=@C AND Status IN ('Accepted','Arrived','VehicleCheck')",
                ("@S", status), ("@R", body?.Reason), ("@Id", id), ("@C", caller));
        }
        else
        {
            status = "CancelledByPassenger";
            n = await ExecAsync(c, tx,
                "UPDATE SoberDriverRequests SET Status=@S, CancelledAtUtc=SYSUTCDATETIME(), CancelReason=@R " +
                "WHERE RequestId=@Id AND PassengerID=@C AND Status IN ('Searching','Accepted','Arrived','VehicleCheck')",
                ("@S", status), ("@R", body?.Reason), ("@Id", id), ("@C", caller));
        }
        if (n == 0) return Conflict(new { message = "Çağrı bu aşamada iptal edilemez." });
        await LogEventAsync(c, tx, id, status, User.IsAnyDriver() ? "Driver" : "Passenger", caller, null, null, body?.Reason);
        await tx.CommitAsync();
        return Ok();
    }

    /// Yolcu, şoförün başlangıç fotoğraflarını gördüğünü onaylar; sürüş ancak bundan sonra başlar.
    [HttpPost("api/sober-driver/requests/{id:int}/confirm-checks")]
    public async Task<IActionResult> ConfirmChecks(int id)
    {
        if (!IsPassengerCaller(out var uid)) return Forbid();
        await using var c = await OpenAsync();
        var status = await ScalarAsync<string>(c, null,
            "SELECT Status FROM SoberDriverRequests WHERE RequestId=@Id AND PassengerID=@U", ("@Id", id), ("@U", uid));
        if (status == null) return NotFound();
        if (status != "VehicleCheck") return Conflict(new { message = "Araç kontrolü aşamasında değil." });
        if (!await HasRequiredPhotosAsync(c, id, "Before"))
            return Conflict(new { message = "Şoför henüz tüm fotoğrafları yüklemedi." });
        await LogEventAsync(c, null, id, "ChecksConfirmed", "Passenger", uid, null, null, null);
        return Ok();
    }

    // ───────────────────────── Şoför akışı ─────────────────────────

    public record DriverProfileDto(bool CanDriveManual, bool CanDriveAutomatic, DateTime? LicenseIssuedDate, string ArrivalMode = "Foot");

    [HttpGet("api/sober-driver/profile")]
    public async Task<IActionResult> MyProfile()
    {
        if (!IsDriverCaller(out var did)) return Forbid();
        await using var c = await OpenAsync();
        var row = await RowAsync(c, null,
            "SELECT DriverID, Status, CanDriveManual, CanDriveAutomatic, LicenseClass, LicenseIssuedDate, ArrivalMode, Note FROM SoberDriverProfiles WHERE DriverID=@D",
            ("@D", did));
        return row == null ? NotFound() : Ok(row);
    }

    /// Şoförün ayık sürücü başvurusu (ya da güncellemesi; güncelleme onayı yeniden 'Pending'e çeker).
    [HttpPost("api/sober-driver/profile")]
    public async Task<IActionResult> Apply([FromBody] DriverProfileDto p)
    {
        if (!IsDriverCaller(out var did)) return Forbid();
        if (!p.CanDriveManual && !p.CanDriveAutomatic) return BadRequest(new { message = "En az bir vites türü seçilmeli." });
        if (p.LicenseIssuedDate == null || p.LicenseIssuedDate > DateTime.UtcNow.AddYears(-3))
            return BadRequest(new { message = "Ayık sürücü için en az 3 yıllık ehliyet gerekir." });
        if (p.ArrivalMode is not ("Foot" or "Scooter" or "Bike" or "Transit" or "Other"))
            return BadRequest(new { message = "Geçersiz geliş şekli." });
        await using var c = await OpenAsync();
        await ExecAsync(c, null,
            "MERGE SoberDriverProfiles AS t USING (SELECT @D AS DriverID) s ON t.DriverID = s.DriverID " +
            "WHEN MATCHED THEN UPDATE SET CanDriveManual=@M, CanDriveAutomatic=@A, LicenseIssuedDate=@L, ArrivalMode=@Ar, " +
            "  Status = CASE WHEN t.Status='Suspended' THEN 'Suspended' ELSE 'Pending' END, UpdatedAtUtc=SYSUTCDATETIME() " +
            "WHEN NOT MATCHED THEN INSERT (DriverID, CanDriveManual, CanDriveAutomatic, LicenseIssuedDate, ArrivalMode) VALUES (@D, @M, @A, @L, @Ar);",
            ("@D", did), ("@M", p.CanDriveManual), ("@A", p.CanDriveAutomatic), ("@L", p.LicenseIssuedDate), ("@Ar", p.ArrivalMode));
        return Ok(new { status = "Pending" });
    }

    public record ReviewBody(string Status, string? Note);

    /// Panel: şoförün ayık sürücü yetkisini onayla / askıya al / reddet.
    [HttpPost("api/sober-driver/profiles/{targetDriverId:int}/review")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Review(int targetDriverId, [FromBody] ReviewBody b)
    {
        if (b.Status is not ("Approved" or "Suspended" or "Rejected" or "Pending")) return BadRequest();
        await using var c = await OpenAsync();
        var n = await ExecAsync(c, null,
            "UPDATE SoberDriverProfiles SET Status=@S, Note=@N, ApprovedByAdminId=CASE WHEN @S='Approved' THEN @A ELSE ApprovedByAdminId END, " +
            "ApprovedAtUtc=CASE WHEN @S='Approved' THEN SYSUTCDATETIME() ELSE ApprovedAtUtc END, UpdatedAtUtc=SYSUTCDATETIME() WHERE DriverID=@D",
            ("@S", b.Status), ("@N", b.Note), ("@A", User.CallerId()), ("@D", targetDriverId));
        return n == 0 ? NotFound() : Ok();
    }

    /// Şoföre yakın, vites yetkinliğine uygun açık çağrılar.
    [HttpGet("api/sober-driver/open")]
    public async Task<IActionResult> Open([FromQuery] double latitude, [FromQuery] double longitude, [FromQuery] double radiusKm = 10)
    {
        if (!IsDriverCaller(out var did)) return Forbid();
        await using var c = await OpenAsync();
        var profile = await RowAsync(c, null,
            "SELECT Status, CanDriveManual, CanDriveAutomatic FROM SoberDriverProfiles WHERE DriverID=@D", ("@D", did));
        if (profile == null || profile["Status"] as string != "Approved")
            return StatusCode(403, new { message = "Ayık sürücü yetkin onaylı değil." });
        radiusKm = Math.Clamp(radiusKm, 1, 30);
        var rows = await QueryAsync(
            "SELECT TOP 30 r.RequestId, r.PickupAddress, r.PickupLatitude, r.PickupLongitude, r.DropoffAddress, " +
            "r.EstimatedDistanceKm, r.EstimatedFare, r.CurrencyCode, r.RequestedAtUtc, v.Brand, v.Model, v.Transmission, " +
            "geography::Point(r.PickupLatitude, r.PickupLongitude, 4326).STDistance(geography::Point(@Lat, @Lng, 4326)) / 1000.0 AS DistanceToPickupKm " +
            "FROM SoberDriverRequests r JOIN UserVehicles v ON v.VehicleId = r.VehicleId " +
            "WHERE r.Status = 'Searching' AND r.RequestedAtUtc > DATEADD(MINUTE, -30, SYSUTCDATETIME()) " +
            "AND ((v.Transmission = 'Manual' AND @Man = 1) OR (v.Transmission = 'Automatic' AND @Auto = 1)) " +
            "AND geography::Point(r.PickupLatitude, r.PickupLongitude, 4326).STDistance(geography::Point(@Lat, @Lng, 4326)) <= @R * 1000 " +
            "ORDER BY DistanceToPickupKm",
            ("@Lat", latitude), ("@Lng", longitude), ("@R", radiusKm),
            ("@Man", profile["CanDriveManual"]), ("@Auto", profile["CanDriveAutomatic"]));
        return Ok(rows);
    }

    public record PositionBody(double? Latitude, double? Longitude, int? OdometerKm, byte? FuelLevel, double? DistanceKm, string? Note);

    [HttpPost("api/sober-driver/requests/{id:int}/accept")]
    public async Task<IActionResult> Accept(int id, [FromBody] PositionBody? p)
    {
        if (!IsDriverCaller(out var did)) return Forbid();
        await using var c = await OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(IsolationLevel.Serializable);
        var profile = await RowAsync(c, tx,
            "SELECT Status, CanDriveManual, CanDriveAutomatic FROM SoberDriverProfiles WHERE DriverID=@D", ("@D", did));
        if (profile == null || profile["Status"] as string != "Approved")
            return StatusCode(403, new { message = "Ayık sürücü yetkin onaylı değil." });
        var busy = await ScalarAsync<int>(c, tx,
            $"SELECT COUNT(*) FROM SoberDriverRequests WHERE DriverID=@D AND Status IN ({InList(OpenStatuses)})", ("@D", did));
        if (busy > 0) return Conflict(new { message = "Devam eden bir ayık sürücü işin var." });
        // Komisyon: kabul anında alış noktasının ülkesinde geçerli kural (Migrations/013).
        var pickup = await RowAsync(c, tx, "SELECT PickupLatitude, PickupLongitude FROM SoberDriverRequests WHERE RequestId=@Id", ("@Id", id));
        var rule = pickup == null ? new CommissionRule(null, 0m)
            : await HttpContext.RequestServices.GetRequiredService<IServiceAreaService>().CommissionAtAsync(
                Convert.ToDouble(pickup["PickupLatitude"]), Convert.ToDouble(pickup["PickupLongitude"]), DateTime.UtcNow);
        var n = await ExecAsync(c, tx,
            "UPDATE r SET DriverID=@D, Status='Accepted', AcceptedAtUtc=SYSUTCDATETIME(), " +
            "CommissionRuleId=@Rule, CommissionRatePercent=@Rate " +
            "FROM SoberDriverRequests r JOIN UserVehicles v ON v.VehicleId = r.VehicleId " +
            "WHERE r.RequestId=@Id AND r.Status='Searching' " +
            "AND ((v.Transmission='Manual' AND @Man=1) OR (v.Transmission='Automatic' AND @Auto=1))",
            ("@D", did), ("@Id", id), ("@Man", profile["CanDriveManual"]), ("@Auto", profile["CanDriveAutomatic"]),
            ("@Rule", (object?)rule.RuleId ?? DBNull.Value), ("@Rate", rule.RatePercent));
        if (n == 0) return Conflict(new { message = "Çağrı artık açık değil ya da araç vitesi uygun değil." });
        await LogEventAsync(c, tx, id, "Accepted", "Driver", did, p?.Latitude, p?.Longitude, null);
        await tx.CommitAsync();
        return Ok();
    }

    [HttpPost("api/sober-driver/requests/{id:int}/arrive")]
    public Task<IActionResult> Arrive(int id, [FromBody] PositionBody? p) =>
        DriverStep(id, p, "Accepted", "Arrived", "ArrivedAtUtc=SYSUTCDATETIME()");

    /// Araç kontrolü aşaması: şoför km ve yakıtı girer, ardından fotoğrafları yükler.
    [HttpPost("api/sober-driver/requests/{id:int}/begin-check")]
    public Task<IActionResult> BeginCheck(int id, [FromBody] PositionBody? p) =>
        DriverStep(id, p, "Arrived", "VehicleCheck", "OdometerStartKm=@Odo, FuelLevelStart=@Fuel");

    [HttpPost("api/sober-driver/requests/{id:int}/start")]
    public async Task<IActionResult> Start(int id, [FromBody] PositionBody? p)
    {
        if (!IsDriverCaller(out _)) return Forbid();
        await using (var c = await OpenAsync())
        {
            if (!await HasRequiredPhotosAsync(c, id, "Before"))
                return Conflict(new { message = "Ön, arka, sol, sağ ve gösterge fotoğrafları gerekli." });
            var confirmed = await ScalarAsync<int>(c, null,
                "SELECT COUNT(*) FROM SoberDriverRequestEvents WHERE RequestId=@Id AND Status='ChecksConfirmed'", ("@Id", id));
            if (confirmed == 0) return Conflict(new { message = "Yolcu araç fotoğraflarını henüz onaylamadı." });
        }
        return await DriverStep(id, p, "VehicleCheck", "InProgress", "StartedAtUtc=SYSUTCDATETIME()");
    }

    [HttpPost("api/sober-driver/requests/{id:int}/deliver")]
    public Task<IActionResult> Deliver(int id, [FromBody] PositionBody? p) =>
        DriverStep(id, p, "InProgress", "Delivered",
            "DeliveredAtUtc=SYSUTCDATETIME(), OdometerEndKm=@Odo, FuelLevelEnd=@Fuel, FinalDistanceKm=COALESCE(@Km, EstimatedDistanceKm)");

    /// Teslim fotoğrafları yüklendikten ve ödeme (nakit) alındıktan sonra kapanış.
    [HttpPost("api/sober-driver/requests/{id:int}/complete")]
    public async Task<IActionResult> Complete(int id, [FromBody] PositionBody? p)
    {
        if (!IsDriverCaller(out var did)) return Forbid();
        await using var c = await OpenAsync();
        if (!await HasRequiredPhotosAsync(c, id, "After"))
            return Conflict(new { message = "Teslim fotoğrafları (ön, arka, sol, sağ, gösterge) gerekli." });
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        // Önceden onaylanan fiyat: kesin bedel tahmini bedeldir. Komisyon kabul anında
        // çağrıya yazılan orandan (CommissionRules, Migrations/013); yazılmamışsa 0.
        var n = await ExecAsync(c, tx,
            "UPDATE r SET Status='Completed', CompletedAtUtc=SYSUTCDATETIME(), FinalFare=r.EstimatedFare, " +
            "CommissionAmount = ROUND(r.EstimatedFare * ISNULL(r.CommissionRatePercent, 0) / 100.0, 2) " +
            "FROM SoberDriverRequests r WHERE r.RequestId=@Id AND r.DriverID=@D AND r.Status='Delivered'",
            ("@Id", id), ("@D", did));
        if (n == 0) return Conflict(new { message = "Çağrı teslim aşamasında değil." });
        await LogEventAsync(c, tx, id, "Completed", "Driver", did, p?.Latitude, p?.Longitude, null);
        await tx.CommitAsync();
        return Ok();
    }

    public record CheckBody(string Stage, string Side, string PhotoUrl, bool DamageNoted = false, string? Note = null);

    /// Araç fotoğrafı (Before: kontrol aşamasında, After: teslimde). Fotoğraf önce
    /// dosya yükleme ucuyla sunucuya konur, burada adresi kaydedilir.
    [HttpPost("api/sober-driver/requests/{id:int}/checks")]
    public async Task<IActionResult> AddCheck(int id, [FromBody] CheckBody b)
    {
        if (!IsDriverCaller(out var did)) return Forbid();
        if (b.Stage is not ("Before" or "After")) return BadRequest(new { message = "Stage: Before ya da After." });
        if (b.Side is not ("Front" or "Rear" or "Left" or "Right" or "Dashboard" or "Interior" or "Other"))
            return BadRequest(new { message = "Geçersiz Side." });
        if (string.IsNullOrWhiteSpace(b.PhotoUrl) || b.PhotoUrl.Length > 500) return BadRequest(new { message = "Fotoğraf adresi gerekli." });
        await using var c = await OpenAsync();
        var allowed = b.Stage == "Before" ? "'VehicleCheck'" : "'Delivered'";
        var ok = await ScalarAsync<int>(c, null,
            $"SELECT COUNT(*) FROM SoberDriverRequests WHERE RequestId=@Id AND DriverID=@D AND Status IN ({allowed})",
            ("@Id", id), ("@D", did));
        if (ok == 0) return Conflict(new { message = "Bu aşamada fotoğraf eklenemez." });
        var checkId = await ScalarAsync<int>(c, null,
            "INSERT SoberDriverVehicleChecks (RequestId, Stage, Side, PhotoUrl, DamageNoted, Note, CreatedByDriverID) " +
            "OUTPUT inserted.CheckId VALUES (@Id, @St, @Si, @U, @Dm, @N, @D)",
            ("@Id", id), ("@St", b.Stage), ("@Si", b.Side), ("@U", b.PhotoUrl.Trim()), ("@Dm", b.DamageNoted), ("@N", b.Note), ("@D", did));
        return Ok(new { checkId });
    }

    // ───────────────────────── Olay ve puan (iki taraf) ─────────────────────────

    public record IncidentBody(string IncidentType, string Description);

    [HttpPost("api/sober-driver/requests/{id:int}/incidents")]
    public async Task<IActionResult> Incident(int id, [FromBody] IncidentBody b)
    {
        if (b.IncidentType is not ("Damage" or "TrafficFine" or "Accident" or "Behavior" or "Other")) return BadRequest();
        if (string.IsNullOrWhiteSpace(b.Description)) return BadRequest(new { message = "Açıklama gerekli." });
        await using var c = await OpenAsync();
        var party = await RowAsync(c, null, "SELECT PassengerID, DriverID FROM SoberDriverRequests WHERE RequestId=@Id", ("@Id", id));
        if (party == null) return NotFound();
        if (!User.IsPartyOf(party["PassengerID"] as int?, party["DriverID"] as int?)) return Forbid();
        var by = User.IsAdmin() ? "Admin" : User.IsAnyDriver() ? "Driver" : "Passenger";
        var incidentId = await ScalarAsync<int>(c, null,
            "INSERT SoberDriverIncidents (RequestId, ReportedBy, IncidentType, Description) OUTPUT inserted.IncidentId VALUES (@Id, @B, @T, @D)",
            ("@Id", id), ("@B", by), ("@T", b.IncidentType), ("@D", b.Description.Trim()));
        return Ok(new { incidentId });
    }

    public record RateBody(byte Rating);

    [HttpPost("api/sober-driver/requests/{id:int}/rate")]
    public async Task<IActionResult> Rate(int id, [FromBody] RateBody b)
    {
        if (b.Rating is < 1 or > 5) return BadRequest();
        if (User.CallerId() is not int caller) return Forbid();
        await using var c = await OpenAsync();
        var n = User.IsAnyDriver()
            ? await ExecAsync(c, null, "UPDATE SoberDriverRequests SET DriverRating=@R WHERE RequestId=@Id AND DriverID=@C AND Status='Completed'",
                ("@R", b.Rating), ("@Id", id), ("@C", caller))
            : await ExecAsync(c, null, "UPDATE SoberDriverRequests SET PassengerRating=@R WHERE RequestId=@Id AND PassengerID=@C AND Status='Completed'",
                ("@R", b.Rating), ("@Id", id), ("@C", caller));
        return n == 0 ? Conflict(new { message = "Yalnızca tamamlanan çağrı puanlanabilir." }) : Ok();
    }

    // ───────────────────────── Yardımcılar ─────────────────────────

    public record QuoteResult(long TariffId, string CurrencyCode, double DistanceKm, decimal Fare,
        decimal OpeningFare, decimal PerKmRate, decimal MinimumFare, bool Provisional);

    /// Alış noktasının bölgesindeki 'sober_driver' tarifesi. Yayımlanmış tarife
    /// yoksa (ilk aşama) en son taslak kullanılır ve Provisional=true döner.
    private static async Task<QuoteResult?> PriceAsync(SqlConnection c, SqlTransaction? tx, QuoteRequest q,
        bool publishedOnly = false)
    {
        // publishedOnly: alış noktasını sınırı içine alan Active bölge ve
        // ValidFrom <= şimdi < ValidTo aralığındaki Published tarife. Önizlemede taslak da olur.
        var t = publishedOnly
            ? await RowAsync(c, tx,
                "SELECT TOP 1 t.TariffId, t.CurrencyCode, t.OpeningFare, t.PerKmRate, t.MinimumFare, t.Status " +
                "FROM FareTariffs t JOIN FareZones z ON z.ZoneId = t.ZoneId " +
                "WHERE t.VehicleClass = @VC AND t.Status = 'Published' AND z.Status = 'Active' " +
                "AND z.Boundary IS NOT NULL AND z.Boundary.STIntersects(geography::Point(@Lat, @Lng, 4326)) = 1 " +
                "AND t.ValidFromUtc <= SYSUTCDATETIME() AND (t.ValidToUtc IS NULL OR t.ValidToUtc > SYSUTCDATETIME()) " +
                "ORDER BY CASE WHEN z.ZoneType = 'Local' THEN 0 ELSE 1 END, t.ValidFromUtc DESC, t.Version DESC",
                ("@VC", VehicleClass), ("@Lat", q.PickupLatitude), ("@Lng", q.PickupLongitude))
            : await RowAsync(c, tx,
            "SELECT TOP 1 t.TariffId, t.CurrencyCode, t.OpeningFare, t.PerKmRate, t.MinimumFare, t.Status " +
            "FROM FareTariffs t JOIN FareZones z ON z.ZoneId = t.ZoneId " +
            "WHERE t.VehicleClass = @VC AND z.Status <> 'Closed' " +
            "AND (z.ZoneType = 'Country' OR z.Boundary.STIntersects(geography::Point(@Lat, @Lng, 4326)) = 1 OR t.Status = 'Draft') " +
            "AND (t.ValidToUtc IS NULL OR t.ValidToUtc > SYSUTCDATETIME()) " +
            "AND (t.Status = 'Draft' OR t.ValidFromUtc <= SYSUTCDATETIME()) " +
            "ORDER BY CASE WHEN t.Status = 'Published' THEN 0 ELSE 1 END, " +
            "CASE WHEN z.ZoneType = 'Local' AND z.Boundary.STIntersects(geography::Point(@Lat, @Lng, 4326)) = 1 THEN 0 ELSE 1 END, t.Version DESC",
            ("@VC", VehicleClass), ("@Lat", q.PickupLatitude), ("@Lng", q.PickupLongitude));
        if (t == null) return null;

        // Yol mesafesi istemciden (OSRM) gelebilir; kuş uçuşunun 1–3 katı aralığına sıkıştırılır.
        var straight = HaversineKm(q.PickupLatitude, q.PickupLongitude, q.DropoffLatitude, q.DropoffLongitude);
        var km = q.DistanceKm is double d && d > 0 ? Math.Clamp(d, straight, Math.Max(straight * 3, 0.5)) : straight * 1.3;
        km = Math.Round(km, 2);

        var opening = (decimal)t["OpeningFare"]!;
        var perKm = (decimal)t["PerKmRate"]!;
        var minimum = (decimal)t["MinimumFare"]!;
        var fare = Math.Round(Math.Max(minimum, opening + perKm * (decimal)km), 2, MidpointRounding.AwayFromZero);
        return new QuoteResult((long)t["TariffId"]!, ((string)t["CurrencyCode"]!).Trim(), km, fare, opening, perKm, minimum,
            (string)t["Status"]! != "Published");
    }

    private async Task<IActionResult> DriverStep(int id, PositionBody? p, string from, string to, string setSql)
    {
        if (!IsDriverCaller(out var did)) return Forbid();
        await using var c = await OpenAsync();
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
        var n = await ExecAsync(c, tx,
            $"UPDATE SoberDriverRequests SET Status=@To, {setSql} WHERE RequestId=@Id AND DriverID=@D AND Status=@From",
            ("@To", to), ("@From", from), ("@Id", id), ("@D", did),
            ("@Odo", p?.OdometerKm), ("@Fuel", p?.FuelLevel), ("@Km", p?.DistanceKm));
        if (n == 0) return Conflict(new { message = $"Çağrı '{from}' aşamasında değil." });
        await LogEventAsync(c, tx, id, to, "Driver", did, p?.Latitude, p?.Longitude, p?.Note);
        await tx.CommitAsync();
        return Ok();
    }

    private static async Task<bool> HasRequiredPhotosAsync(SqlConnection c, int id, string stage) =>
        await ScalarAsync<int>(c, null,
            $"SELECT COUNT(DISTINCT Side) FROM SoberDriverVehicleChecks WHERE RequestId=@Id AND Stage=@St AND Side IN ({InList(RequiredSides)})",
            ("@Id", id), ("@St", stage)) == RequiredSides.Length;

    private static Task LogEventAsync(SqlConnection c, SqlTransaction? tx, int id, string status, string actorType, int? actorId,
        double? lat, double? lng, string? note) =>
        ExecAsync(c, tx,
            "INSERT SoberDriverRequestEvents (RequestId, Status, ActorType, ActorId, Latitude, Longitude, Note) VALUES (@Id, @S, @AT, @AI, @La, @Lo, @N)",
            ("@Id", id), ("@S", status), ("@AT", actorType), ("@AI", actorId), ("@La", lat), ("@Lo", lng), ("@N", note));

    private bool IsPassengerCaller(out int id)
    {
        id = User.CallerId() ?? 0;
        return id > 0 && User.IsPassenger(id);
    }

    private bool IsDriverCaller(out int id)
    {
        id = User.CallerId() ?? 0;
        return id > 0 && User.IsDriver(id);
    }

    private static string? Validate(VehicleDto v)
    {
        if (string.IsNullOrWhiteSpace(v.Plate) || NormalizePlate(v.Plate).Length is < 5 or > 15) return "Plaka geçersiz.";
        if (string.IsNullOrWhiteSpace(v.Brand) || string.IsNullOrWhiteSpace(v.Model)) return "Marka ve model gerekli.";
        if (v.Transmission is not ("Manual" or "Automatic")) return "Vites türü Manual ya da Automatic olmalı.";
        if (v.FuelType is not (null or "Gasoline" or "Diesel" or "LPG" or "Hybrid" or "Electric")) return "Yakıt türü geçersiz.";
        if (v.ModelYear is < 1950 or > 2100) return "Model yılı geçersiz.";
        return null;
    }

    private static string NormalizePlate(string plate) =>
        new string(plate.ToUpperInvariant().Where(ch => !char.IsWhiteSpace(ch) && ch != '-').ToArray());

    private static double HaversineKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double r = 6371;
        double dLat = (lat2 - lat1) * Math.PI / 180, dLon = (lon2 - lon1) * Math.PI / 180;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * r * Math.Asin(Math.Sqrt(a));
    }

    private static string InList(IEnumerable<string> values) => string.Join(",", values.Select(v => $"'{v}'"));

    private async Task<SqlConnection> OpenAsync()
    {
        var c = new SqlConnection(_cs);
        await c.OpenAsync();
        return c;
    }

    private static SqlCommand Cmd(SqlConnection c, SqlTransaction? tx, string sql, (string, object?)[] ps)
    {
        var cmd = new SqlCommand(sql, c, tx);
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    private static async Task<int> ExecAsync(SqlConnection c, SqlTransaction? tx, string sql, params (string, object?)[] ps)
    {
        await using var cmd = Cmd(c, tx, sql, ps);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T?> ScalarAsync<T>(SqlConnection c, SqlTransaction? tx, string sql, params (string, object?)[] ps)
    {
        await using var cmd = Cmd(c, tx, sql, ps);
        var o = await cmd.ExecuteScalarAsync();
        return o is null or DBNull ? default : (T)Convert.ChangeType(o, typeof(T));
    }

    private static async Task<Dictionary<string, object?>?> RowAsync(SqlConnection c, SqlTransaction? tx, string sql, params (string, object?)[] ps)
    {
        await using var cmd = Cmd(c, tx, sql, ps);
        await using var rd = await cmd.ExecuteReaderAsync();
        if (!await rd.ReadAsync()) return null;
        return ReadRow(rd);
    }

    private async Task<List<Dictionary<string, object?>>> QueryAsync(string sql, params (string, object?)[] ps)
    {
        await using var c = await OpenAsync();
        await using var cmd = Cmd(c, null, sql, ps);
        await using var rd = await cmd.ExecuteReaderAsync();
        var list = new List<Dictionary<string, object?>>();
        while (await rd.ReadAsync()) list.Add(ReadRow(rd));
        return list;
    }

    private static Dictionary<string, object?> ReadRow(SqlDataReader rd)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rd.FieldCount; i++)
        {
            var v = rd.GetValue(i);
            row[char.ToLowerInvariant(rd.GetName(i)[0]) + rd.GetName(i)[1..]] = v is DBNull ? null : v;
        }
        return row;
    }
}
