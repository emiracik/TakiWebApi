using Microsoft.Data.SqlClient;
using TakiWebApi.Models;
using System.Data;

namespace TakiWebApi.Data;

public partial class MatchingRepository
{
    /// Sürücü sınıfının sırası: premium (3) ≥ comfort (2) ≥ economy (1). Sürücü kendi sınıfındaki
    /// ve daha alt sınıftaki talepleri alır (Migrations/017). SQL ifadesi: sütun adı verilir.
    internal static string ClassRankSql(string column) =>
        $"CASE {column} WHEN 'premium' THEN 3 WHEN 'comfort' THEN 2 ELSE 1 END";

    public async Task<IEnumerable<NearbyDriverResponse>> FindNearbyDriversAsync(
        double latitude, double longitude, double radiusKm, int maxResults, double? minRating = null,
        string? vehicleClass = null)
    {
        var nearbyDrivers = new List<NearbyDriverResponse>();
        
        // Mesafe SQL'de hesaplanır ve önce yarıçap, sonra mesafe sıralaması uygulanır (eskiden
        // önce puana göre ilk N sürücü alınıp mesafeye sonra bakılıyordu: yakındaki uygun araç
        // listeden düşebiliyordu — Eren 14 Aralık, madde 5). Puanı olmayan yeni sürücü en az puan
        // şartından muaftır (eskiden 0 sayılıp hiç eşleşmiyordu). Eşit mesafede yüksek puan önce.
        // Araç sınıfı verilirse yalnızca o sınıfa ya da üstüne uygun sürücüler (Migrations/017).
        var sql = $@"
            SELECT TOP (@MaxResults) * FROM (
                SELECT d.DriverID, d.FullName, d.PhoneNumber, d.VehiclePlate, d.VehicleModel, d.VehicleColor,
                    dl.Latitude, dl.Longitude, dl.IsAvailable,
                    COALESCE(r.AverageRating, 0) AS AverageRating, COALESCE(r.TotalRatings, 0) AS TotalRatings,
                    geography::Point(dl.Latitude, dl.Longitude, 4326)
                        .STDistance(geography::Point(@Lat, @Lng, 4326)) / 1000.0 AS DistanceKm
                FROM Drivers d
                INNER JOIN DriverLocations dl ON d.DriverID = dl.DriverID
                OUTER APPLY (SELECT AVG(CAST(dr.Rating AS FLOAT)) AS AverageRating, COUNT(*) AS TotalRatings
                             FROM DriverRatings dr WHERE dr.DriverID = d.DriverID AND dr.IsDeleted = 0) r
                WHERE d.IsDeleted = 0
                    AND dl.IsAvailable = 1
                    AND dl.IsOnline = 1
                    -- Çevrimiçi sayılma: son 3 dk içinde konum (sürücü uygulaması arka planda bile 10 sn'de
                    -- bir gönderir). Uygulaması kapanan sürücü en geç 3 dk sonra eşleşmeden düşer (eskiden 30 dk).
                    AND dl.LocationTime > DATEADD(MINUTE, -3, GETUTCDATE())
                    AND dl.Latitude BETWEEN -90 AND 90 AND dl.Longitude BETWEEN -180 AND 180
                    AND (@Class IS NULL OR {ClassRankSql("d.VehicleClass")} >= {ClassRankSql("@Class")})
            ) x
            WHERE x.DistanceKm <= @Radius
              AND (@MinRating IS NULL OR x.TotalRatings = 0 OR x.AverageRating >= @MinRating)
            ORDER BY x.DistanceKm, x.AverageRating DESC";

        using var connection = new SqlConnection(_connectionString);
        using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@MaxResults", maxResults);
        command.Parameters.AddWithValue("@MinRating", (object?)minRating ?? DBNull.Value);
        command.Parameters.AddWithValue("@Lat", latitude);
        command.Parameters.AddWithValue("@Lng", longitude);
        command.Parameters.AddWithValue("@Radius", radiusKm);
        command.Parameters.AddWithValue("@Class", vehicleClass is null ? DBNull.Value : VehicleClassOf(vehicleClass));

        await connection.OpenAsync();
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            var driverLat = reader.GetDouble("Latitude");
            var driverLng = reader.GetDouble("Longitude");
            var distance = reader.GetDouble("DistanceKm");

            {
                var estimatedArrival = await EstimateArrivalTimeAsync(distance);
                
                nearbyDrivers.Add(new NearbyDriverResponse
                {
                    DriverID = reader.GetInt32("DriverID"),
                    FullName = reader.GetString("FullName"),
                    PhoneNumber = reader.GetString("PhoneNumber"),
                    VehiclePlate = reader.IsDBNull("VehiclePlate") ? null : reader.GetString("VehiclePlate"),
                    VehicleModel = reader.IsDBNull("VehicleModel") ? null : reader.GetString("VehicleModel"),
                    VehicleColor = reader.IsDBNull("VehicleColor") ? null : reader.GetString("VehicleColor"),
                    Distance = Math.Round(distance, 2),
                    AverageRating = Math.Round(reader.GetDouble("AverageRating"), 2),
                    TotalRatings = reader.GetInt32("TotalRatings"),
                    IsAvailable = reader.GetBoolean("IsAvailable"),
                    EstimatedArrival = $"{estimatedArrival} dakika",
                    Latitude = driverLat,
                    Longitude = driverLng
                });
            }
        }

        return nearbyDrivers.OrderBy(d => d.Distance).Take(maxResults);
    }

    public async Task<MatchingResponse?> FindBestMatchAsync(CreateMatchingRequest request)
    {
        // 1. Calculate trip distance and cost (ara duraklar varsa rota onlardan geçer)
        var stops = (request.Stops ?? new List<StopPoint>()).Take(2).ToList();
        // Gerçek yol mesafesi (rota servisi); ulaşılamazsa kuş uçuşu × yol katsayısı.
        var route = await EstimateRouteAsync(request);
        var tripDistance = route.DistanceKm;
        var estimatedDuration = route.DurationMinutes;
        var quote = await FareQuoteAsync(tripDistance, request.VehicleType, request.PickupLatitude, request.PickupLongitude);
        var calculatedCost = quote.Amount;
        var vehicleClass = VehicleClassOf(request.VehicleType);

        // Teklif sistemi: yolcu kendi ücretini önerdiyse (ör. "400 TL'ye götürür
        // müsün?"), hesaplanan tarife yerine bu tutar geçerli olur (bölgenin para biriminde).
        var isCustomOffer = request.OfferedFare.HasValue && request.OfferedFare.Value > 0;
        var estimatedCost = isCustomOffer ? request.OfferedFare!.Value : calculatedCost;

        // Promosyon indirimi (teklif verilen yolculuklarda uygulanmaz). Kupon tutarları TL olduğu
        // için yalnızca TRY yolculuklarda uygulanır.
        var discount = !isCustomOffer && quote.Currency == "TRY" && request.AppliedPromotion is Promotion promo
            ? promo.DiscountFor(estimatedCost)
            : 0m;
        estimatedCost -= discount;

        // 2. Find nearby available drivers (talebin sınıfına uygun araçlar)
        var nearbyDrivers = await FindNearbyDriversAsync(
            request.PickupLatitude, request.PickupLongitude,
            request.MaxDistance ?? 10.0, 5, request.MinRating, vehicleClass);

        if (!nearbyDrivers.Any())
        {
            // null dönmeli: controller bunu 404'e çeviriyor. 200 + sahte bir
            // MatchingResponse dönmek, client'ın "matchingRequestID != null" kontrolünü
            // (0 da null değildir) yanıltıp sürücü bulunmamasına rağmen "eşleşme bulundu"
            // göstermesine sebep oluyordu.
            return null;
        }

        // 3. Select best driver (closest with good rating)
        var bestDriver = nearbyDrivers.First();

        // 4. Create matching request
        var matchingRequest = new MatchingRequest
        {
            PassengerID = request.PassengerID,
            PickupAddress = request.PickupAddress,
            DropoffAddress = request.DropoffAddress,
            PickupLatitude = request.PickupLatitude,
            PickupLongitude = request.PickupLongitude,
            DropoffLatitude = request.DropoffLatitude,
            DropoffLongitude = request.DropoffLongitude,
            EstimatedCost = estimatedCost,
            EstimatedDistance = tripDistance,
            EstimatedDuration = estimatedDuration,
            MaxWaitTime = request.MaxWaitTime,
            MinRating = request.MinRating,
            MaxDistance = request.MaxDistance,
            Notes = BuildNotes(request.Notes, request.VehicleType, isCustomOffer, calculatedCost,
                stops, discount > 0 ? request.AppliedPromotion?.Code : null, discount),
            Status = MatchingStatus.Pending,
            ExpiryTime = DateTime.UtcNow.AddMinutes(request.MaxWaitTime ?? 15),
            VehicleClass = vehicleClass,
            CurrencyCode = quote.Currency,
        };

        var createdRequest = await CreateMatchingRequestAsync(matchingRequest);

        return new MatchingResponse
        {
            MatchingRequestID = createdRequest.MatchingRequestID,
            Status = MatchingStatus.Pending,
            DriverID = bestDriver.DriverID,
            DriverName = bestDriver.FullName,
            VehiclePlate = bestDriver.VehiclePlate,
            DriverPhone = bestDriver.PhoneNumber,
            Distance = bestDriver.Distance,
            EstimatedCost = estimatedCost,
            CurrencyCode = quote.Currency,
            EstimatedArrival = bestDriver.EstimatedArrival,
            RequestTime = createdRequest.RequestTime,
            Discount = discount > 0 ? discount : null,
            Message = isCustomOffer
                ? $"En uygun sürücü bulundu. Teklifiniz ({estimatedCost:0.##} {quote.Currency}) ile talep oluşturuldu."
                : "En uygun sürücü bulundu ve talep oluşturuldu."
        };
    }

    // request.Notes + araç sınıfı + teklif bilgisini tek bir metne paketler
    // (şema değişikliği yapmadan iz tutmak için). Format: "vehicleType=comfort;offeredFare=true;calculatedFare=230.00 | <kullanıcı notu>"
    // Ara duraklar: "stops=Adres@41.01,28.97^Adres2@41.02,28.98"; promosyon: "promo=KOD;discount=50.00".
    private static string? BuildNotes(string? userNotes, string? vehicleType, bool isCustomOffer, decimal calculatedCost,
        IReadOnlyList<StopPoint>? stops = null, string? promoCode = null, decimal discount = 0)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var meta = $"vehicleType={(string.IsNullOrWhiteSpace(vehicleType) ? "economy" : vehicleType)};offeredFare={isCustomOffer.ToString().ToLowerInvariant()};calculatedFare={calculatedCost.ToString("0.00", inv)}";
        if (promoCode != null)
        {
            meta += $";promo={promoCode};discount={discount.ToString("0.00", inv)}";
        }
        if (stops is { Count: > 0 })
        {
            static string Clean(string a) =>
                new string(a.Where(c => c is not (';' or '|' or '^' or '@')).ToArray()).Trim();
            var parts = stops.Select(s =>
                $"{Clean(s.Address)[..Math.Min(Clean(s.Address).Length, 150)]}@{s.Latitude.ToString("0.000000", inv)},{s.Longitude.ToString("0.000000", inv)}");
            meta += ";stops=" + string.Join("^", parts);
        }
        var notes = string.IsNullOrWhiteSpace(userNotes) ? meta : $"{meta} | {userNotes}";
        return notes.Length > 1000 ? notes[..1000] : notes;
    }
}
