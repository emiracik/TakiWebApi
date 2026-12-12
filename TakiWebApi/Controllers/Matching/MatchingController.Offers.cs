using TakiWebApi.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using TakiWebApi.Data;
using TakiWebApi.Services;
using TakiWebApi.Models;
using System.ComponentModel.DataAnnotations;

namespace TakiWebApi.Controllers;

public partial class MatchingController
{
    /// <summary>
    /// Sürücü eşleştirme talebini kabul eder
    /// </summary>
    [HttpPost("driver/{driverId}/accept/{requestId}")]
    public async Task<ActionResult<MatchingResponse>> AcceptMatchingRequest(int driverId, int requestId)
    {
        try
        {
            if (await RequireApprovedDriverAsync(driverId) is ActionResult notApproved)
            {
                return notApproved;
            }
            // Check if driver is available
            var isAvailable = await _matchingRepository.IsDriverAvailableAsync(driverId);
            if (!isAvailable)
            {
                return BadRequest("Sürücü şu anda müsait değil.");
            }

            var response = await _matchingRepository.AcceptMatchingRequestAsync(driverId, requestId);

            if (response.Status == MatchingStatus.Accepted)
            {
                await CreateTripForAcceptedRequestAsync(response, requestId, driverId);
                var accepted = await _matchingRepository.GetMatchingRequestByIdAsync(requestId);
                if (accepted != null)
                {
                    _push.Notify(accepted.PassengerID, "user", "Sürücünüz yola çıktı",
                        string.Join(" · ", new[] { response.DriverName, response.VehiclePlate }
                            .Where(s => !string.IsNullOrWhiteSpace(s))),
                        new Dictionary<string, string> { ["type"] = "request_accepted", ["requestId"] = requestId.ToString() });
                }
                _realtime.ToDrivers("pending_changed");
            }

            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error accepting matching request {requestId} by driver {driverId}");
            return StatusCode(500, "Talep kabul edilirken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Sürücü, bekleyen bir talebe kabul yerine kendi fiyatını önerir
    /// (karşı teklif). Yolcu bu teklifi kabul/red edene kadar talep bu
    /// sürücüye "ayrılmış" olur.
    /// </summary>
    [HttpPost("driver/{driverId}/counter/{requestId}")]
    public async Task<ActionResult<MatchingResponse>> DriverCounterOffer(int driverId, int requestId, [FromBody] decimal amount)
    {
        try
        {
            if (amount <= 0)
            {
                return BadRequest("Geçerli bir tutar giriniz.");
            }
            if (await RequireApprovedDriverAsync(driverId) is ActionResult notApproved)
            {
                return notApproved;
            }
            var isAvailable = await _matchingRepository.IsDriverAvailableAsync(driverId);
            if (!isAvailable)
            {
                return BadRequest("Sürücü şu anda müsait değil.");
            }

            // Sürücünün absürt (çok düşük/çok yüksek) teklif vermesini engelle —
            // yolcunun istediği/hesaplanan ücretin %100 - %150 aralığıyla sınırla.
            var existingRequest = await _matchingRepository.GetMatchingRequestByIdAsync(requestId);
            if (existingRequest?.EstimatedCost is decimal baseFare && baseFare > 0)
            {
                var minAllowed = Math.Round(baseFare * 1.0m, 2);
                var maxAllowed = Math.Round(baseFare * 1.5m, 2);
                if (amount < minAllowed || amount > maxAllowed)
                {
                    return BadRequest($"Teklif ₺{minAllowed:0} ile ₺{maxAllowed:0} arasında olmalı.");
                }
            }

            var response = await _matchingRepository.DriverCounterOfferAsync(driverId, requestId, amount);
            if (existingRequest != null)
            {
                _push.Notify(existingRequest.PassengerID, "user", "Sürücüden karşı teklif",
                    $"Sürücü yolculuk için ₺{amount:0} teklif etti.",
                    new Dictionary<string, string> { ["type"] = "counter_offer", ["requestId"] = requestId.ToString() });
            }
            _realtime.ToDrivers("pending_changed");
            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error making counter offer for request {requestId} by driver {driverId}");
            return StatusCode(500, "Teklif gönderilirken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Yolcu, sürücünün karşı teklifini kabul eder — yolculuk başlar.
    /// </summary>
    [HttpPost("request/{requestId}/counter/accept")]
    public async Task<ActionResult<MatchingResponse>> AcceptCounterOffer(int requestId)
    {
        try
        {
            // Karşı teklife sadece talebin yolcusu yanıt verebilir.
            if (await RequestAccessAsync(requestId, r => User.IsPassenger(r.PassengerID)) is ActionResult denied)
            {
                return denied;
            }
            var countered = await _matchingRepository.GetMatchingRequestByIdAsync(requestId);
            var response = await _matchingRepository.RespondToCounterOfferAsync(requestId, true);
            if (countered?.DriverID is int offerDriverId && response.Status == MatchingStatus.Accepted)
            {
                _push.Notify(offerDriverId, "driver", "Teklifiniz kabul edildi", "Yolcuyu almak için yola çıkabilirsiniz.",
                    new Dictionary<string, string> { ["type"] = "counter_accepted", ["requestId"] = requestId.ToString() });
            }
            if (response.Status == MatchingStatus.Accepted && response.DriverID is int driverId)
            {
                await CreateTripForAcceptedRequestAsync(response, requestId, driverId);
            }
            _realtime.ToDrivers("pending_changed");
            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error accepting counter offer for request {requestId}");
            return StatusCode(500, "Teklif kabul edilirken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Yolcu, sürücünün karşı teklifini reddeder — görüşme/talep biter.
    /// </summary>
    [HttpPost("request/{requestId}/counter/reject")]
    public async Task<ActionResult<MatchingResponse>> RejectCounterOffer(int requestId)
    {
        try
        {
            // Karşı teklife sadece talebin yolcusu yanıt verebilir.
            if (await RequestAccessAsync(requestId, r => User.IsPassenger(r.PassengerID)) is ActionResult denied)
            {
                return denied;
            }
            var countered = await _matchingRepository.GetMatchingRequestByIdAsync(requestId);
            var response = await _matchingRepository.RespondToCounterOfferAsync(requestId, false);
            if (countered?.DriverID is int offerDriverId)
            {
                _push.Notify(offerDriverId, "driver", "Teklifiniz reddedildi", "Yolcu karşı teklifinizi kabul etmedi.",
                    new Dictionary<string, string> { ["type"] = "counter_rejected", ["requestId"] = requestId.ToString() });
            }
            _realtime.ToDrivers("pending_changed");
            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error rejecting counter offer for request {requestId}");
            return StatusCode(500, "Teklif reddedilirken bir hata oluştu.");
        }
    }

    // Talep yoksa 404, çağıran yetkili değilse 403 döner; izin varsa null.
    private async Task<ActionResult?> RequestAccessAsync(int requestId, Func<MatchingRequest, bool> allowed)
    {
        var request = await _matchingRepository.GetMatchingRequestByIdAsync(requestId);
        if (request == null)
        {
            return NotFound("Eşleştirme talebi bulunamadı.");
        }
        return User.IsAdmin() || allowed(request) ? null : Forbid();
    }

    // Kabul edilen bir talep için gerçek Trip kaydını oluşturur ve sürücüyü
    // meşgul yapar — hem normal kabul hem karşı-teklif-kabul akışında
    // kullanılıyor.
    private async Task CreateTripForAcceptedRequestAsync(MatchingResponse response, int requestId, int driverId)
    {
        await _matchingRepository.SetDriverAvailabilityAsync(driverId, false);
        try
        {
            var matchingRequest = await _matchingRepository.GetMatchingRequestByIdAsync(requestId);
            if (matchingRequest != null)
            {
                var trip = await _tripRepository.CreateTripAsync(new Trip
                {
                    PassengerID = matchingRequest.PassengerID,
                    DriverID = driverId,
                    StartAddress = matchingRequest.PickupAddress,
                    EndAddress = matchingRequest.DropoffAddress,
                    StartLatitude = matchingRequest.PickupLatitude,
                    StartLongitude = matchingRequest.PickupLongitude,
                    EndLatitude = matchingRequest.DropoffLatitude,
                    EndLongitude = matchingRequest.DropoffLongitude,
                    StartTime = DateTime.UtcNow,
                    Cost = matchingRequest.EstimatedCost,
                    Distance = matchingRequest.EstimatedDistance,
                    Status = RideStatus.inProgress
                });
                response.TripID = trip.TripID;
                // Komisyon: kabul anında alış noktasının ülkesinde geçerli kural (Migrations/013).
                // Yazılamazsa hakediş oranı 0 kalır (TripsController log düşer).
                try
                {
                    await Area.StampTripAsync(trip.TripID, matchingRequest.PickupLatitude, matchingRequest.PickupLongitude);
                }
                catch (Exception stampEx)
                {
                    _logger.LogError(stampEx, $"Komisyon kuralı yolculuğa yazılamadı (tripId={trip.TripID})");
                }
            }
        }
        catch (Exception tripEx)
        {
            // Trip kaydı oluşturulamasa bile eşleştirme kabulü geçerli
            // kalsın — sadece logla.
            _logger.LogError(tripEx, $"Trip kaydı oluşturulamadı (requestId={requestId})");
        }
    }

    /// <summary>
    /// Sürücü eşleştirme talebini reddeder
    /// </summary>
    [HttpPost("driver/{driverId}/reject/{requestId}")]
    public async Task<ActionResult<MatchingResponse>> RejectMatchingRequest(int driverId, int requestId)
    {
        try
        {
            var response = await _matchingRepository.RejectMatchingRequestAsync(driverId, requestId);
            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error rejecting matching request {requestId} by driver {driverId}");
            return StatusCode(500, "Talep reddedilirken bir hata oluştu.");
        }
    }
}
