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

            var request = await _matchingRepository.GetMatchingRequestByIdAsync(requestId);
            if (request == null)
            {
                return NotFound("Eşleştirme talebi bulunamadı.");
            }

            // Kabul + yolculuk kaydı + sürücünün meşgul olması tek işlemde: biri olmazsa hiçbiri olmaz.
            var result = await AcceptWithTripAsync(request, driverId, MatchingStatus.Pending);
            if (result.Code == AcceptTripCode.DriverNotAvailable)
            {
                return BadRequest("Sürücü şu anda müsait değil.");
            }
            if (result.Code == AcceptTripCode.VehicleClassMismatch)
            {
                return BadRequest("Bu talep daha üst sınıf bir araç istiyor; aracın bu talebe uygun değil.");
            }
            if (result.Code != AcceptTripCode.Ok)
            {
                return Ok(new MatchingResponse
                {
                    MatchingRequestID = requestId,
                    Status = MatchingStatus.Rejected,
                    Message = "Talep kabul edilemedi. Talep bulunamadı, süresi dolmuş veya zaten işlem görmüş."
                });
            }

            var driver = await _drivers.GetDriverByIdAsync(driverId);
            _push.Notify(request.PassengerID, "user", "Sürücünüz yola çıktı",
                string.Join(" · ", new[] { driver?.FullName, driver?.VehiclePlate }
                    .Where(s => !string.IsNullOrWhiteSpace(s))),
                new Dictionary<string, string> { ["type"] = "request_accepted", ["requestId"] = requestId.ToString() });
            _realtime.ToDrivers("pending_changed");

            return Ok(new MatchingResponse
            {
                MatchingRequestID = requestId,
                Status = MatchingStatus.Accepted,
                DriverID = driverId,
                TripID = result.TripId,
                RequestTime = request.RequestTime,
                AcceptedTime = DateTime.UtcNow,
                Message = "Talep başarıyla kabul edildi."
            });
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
                    var cur = existingRequest.CurrencyCode;
                    return BadRequest($"Teklif {MoneyText.Format(minAllowed, cur, "0")} ile {MoneyText.Format(maxAllowed, cur, "0")} arasında olmalı.");
                }
            }

            var response = await _matchingRepository.DriverCounterOfferAsync(driverId, requestId, amount);
            if (existingRequest != null)
            {
                _push.Notify(existingRequest.PassengerID, "user", "Sürücüden karşı teklif",
                    $"Sürücü yolculuk için {MoneyText.Format(amount, existingRequest.CurrencyCode, "0")} teklif etti.",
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
            if (countered is not { Status: MatchingStatus.CounterOffered, DriverID: int offerDriverId })
            {
                return Ok(new MatchingResponse
                {
                    MatchingRequestID = requestId,
                    Status = MatchingStatus.Rejected,
                    Message = "Bu teklif artık geçerli değil."
                });
            }

            // Sürücü hâlâ müsait mi, kabul + yolculuk + meşgul tek işlemde.
            var result = await AcceptWithTripAsync(countered, offerDriverId, MatchingStatus.CounterOffered);
            if (result.Code is AcceptTripCode.DriverNotAvailable or AcceptTripCode.VehicleClassMismatch)
            {
                // Sürücü bu arada başka yolculuğa geçti (ya da aracı bu sınıfa uygun değil): teklif
                // düşer, yolcu yeniden çağırabilir.
                await _matchingRepository.RespondToCounterOfferAsync(requestId, false);
                await _promotions.ReleaseUsageForRequestAsync(requestId); // kupon geri
                _realtime.ToDrivers("pending_changed");
                return Ok(new MatchingResponse
                {
                    MatchingRequestID = requestId,
                    Status = MatchingStatus.Rejected,
                    Message = "Sürücü artık müsait değil. Lütfen yeniden araç çağırın."
                });
            }
            if (result.Code != AcceptTripCode.Ok)
            {
                return Ok(new MatchingResponse
                {
                    MatchingRequestID = requestId,
                    Status = MatchingStatus.Rejected,
                    Message = "Bu teklif artık geçerli değil."
                });
            }

            _push.Notify(offerDriverId, "driver", "Teklifiniz kabul edildi", "Yolcuyu almak için yola çıkabilirsiniz.",
                new Dictionary<string, string> { ["type"] = "counter_accepted", ["requestId"] = requestId.ToString() });
            _realtime.ToDrivers("pending_changed");
            return Ok(new MatchingResponse
            {
                MatchingRequestID = requestId,
                Status = MatchingStatus.Accepted,
                DriverID = offerDriverId,
                TripID = result.TripId,
                EstimatedCost = countered.EstimatedCost,
                CurrencyCode = countered.CurrencyCode,
                RequestTime = countered.RequestTime,
                AcceptedTime = DateTime.UtcNow,
                Message = "Teklif kabul edildi."
            });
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
            if (response.Status == MatchingStatus.Cancelled)
            {
                await _promotions.ReleaseUsageForRequestAsync(requestId); // yolculuk olmadı: kupon geri
            }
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

    // Kabul: talep Accepted + yolculuk kaydı (talebe bağlı, Migrations/015) + sürücü meşgul,
    // tek veritabanı işleminde. Hata olursa hiçbiri yazılmaz ve çağıran 500 döner (eskiden
    // yolculuk kaydı oluşmasa da "kabul edildi" dönüyordu, sürücü meşgul kalıyordu).
    // Komisyon: kabul anında alış noktasının ülkesinde geçerli kural (Migrations/013); teknik
    // hatada oran NULL kalır, tamamlanınca yeniden aranır.
    private async Task<AcceptTripResult> AcceptWithTripAsync(MatchingRequest request, int driverId, MatchingStatus from)
    {
        var rule = await Area.TryCommissionAtAsync(request.PickupLatitude, request.PickupLongitude, DateTime.UtcNow);
        return await _matchingRepository.AcceptWithTripAsync(request.MatchingRequestID, driverId, from,
            requireAvailable: true, rule?.RuleId, rule?.RatePercent, paymentMethod: null);
    }

    /// <summary>
    /// Sürücü eşleştirme talebini reddeder
    /// </summary>
    [HttpPost("driver/{driverId}/reject/{requestId}")]
    public async Task<ActionResult<MatchingResponse>> RejectMatchingRequest(int driverId, int requestId)
    {
        try
        {
            if (!User.IsDriver(driverId) && !User.IsAdmin())
            {
                return Forbid();
            }
            // Red yalnızca bu sürücünün listesinden düşürür (Migrations/016).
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
