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
    /// Eşleştirme talebi durumunu getirir
    /// </summary>
    [HttpGet("request/{requestId}/status")]
    public async Task<ActionResult<MatchingResponse>> GetMatchingRequestStatus(int requestId)
    {
        try
        {
            var request = await _matchingRepository.GetMatchingRequestByIdAsync(requestId);
            
            if (request == null)
            {
                return NotFound("Eşleştirme talebi bulunamadı.");
            }
            // Talebin yolcusu, atanan sürücü veya talebi kabul etmeden önce
            // durumunu kontrol eden herhangi bir sürücü görebilir.
            if (!User.IsPartyOf(request.PassengerID, request.DriverID) && !User.IsAnyDriver())
            {
                return Forbid();
            }
            // Süresi dolan bekleyen talep Expired olur: yolcu "süresi doldu" görür, sürücü listesinden düşer.
            if (request.Status == MatchingStatus.Pending && await _matchingRepository.ExpireIfDueAsync(requestId))
            {
                request.Status = MatchingStatus.Expired;
                await _promotions.ReleaseUsageForRequestAsync(requestId); // yolculuk olmadı: kupon geri
            }

            var response = new MatchingResponse
            {
                MatchingRequestID = request.MatchingRequestID,
                Status = request.Status,
                DriverID = request.DriverID,
                EstimatedCost = request.EstimatedCost,
                CurrencyCode = request.CurrencyCode,
                Distance = request.EstimatedDistance,
                RequestTime = request.RequestTime,
                AcceptedTime = request.AcceptedTime,
                Message = GetStatusMessage(request.Status)
            };

            return Ok(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error getting matching request status for ID {requestId}");
            return StatusCode(500, "Talep durumu alınırken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Yolcunun tüm eşleştirme taleplerini getirir
    /// </summary>
    [HttpGet("passenger/{passengerId}/requests")]
    public async Task<ActionResult<IEnumerable<MatchingRequest>>> GetPassengerMatchingRequests(int passengerId)
    {
        try
        {
            var requests = await _matchingRepository.GetMatchingRequestsByPassengerAsync(passengerId);
            return Ok(requests);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error getting matching requests for passenger {passengerId}");
            return StatusCode(500, "Yolcu talepleri alınırken bir hata oluştu.");
        }
    }

    /// <summary>
    /// İptal ücreti önizlemesi: yolcu onay vermeden önce uygulanacak tutar, para birimi ve
    /// ücretsiz süre. İptalin kendisiyle aynı hesaplama (ülke kuralı PassengerCancel).
    /// feeNow: şimdi iptal edilirse alınacak tutar (0 = ücret yok);
    /// freeSecondsLeft: ücretsiz sürenin kalanı (kabul edilmediyse ya da ücret 0 ise null).
    /// </summary>
    [HttpGet("request/{requestId}/cancellation-terms")]
    public async Task<IActionResult> GetCancellationTerms(int requestId)
    {
        if (await RequestAccessAsync(requestId, r => User.IsPassenger(r.PassengerID)) is ActionResult denied)
        {
            return denied;
        }
        var request = (await _matchingRepository.GetMatchingRequestByIdAsync(requestId))!;
        var terms = await Area.CancellationTermsAsync(
            request.PickupLatitude, request.PickupLongitude, ServiceAreaService.PassengerCancel);
        int? freeLeft = null;
        if (request.Status == MatchingStatus.Accepted && request.AcceptedTime is DateTime accepted && terms.Fee > 0)
        {
            var left = terms.WaitSeconds - (int)(DateTime.UtcNow - accepted).TotalSeconds;
            freeLeft = left > 0 ? left : null;
        }
        return Ok(new
        {
            feeNow = CancellationFeeNow(request, terms) ?? 0m,
            fee = terms.Fee,
            currencyCode = terms.CurrencyCode,
            graceSeconds = terms.WaitSeconds,
            freeSecondsLeft = freeLeft,
        });
    }

    // Yolcu şimdi iptal ederse alınacak ücret: sürücü kabul etmiş, ücretsiz süre (WaitSeconds)
    // geçmiş ve kural ücreti 0'dan büyükse tutar; yoksa null.
    private static decimal? CancellationFeeNow(MatchingRequest request, CancellationTerms terms) =>
        request.Status == MatchingStatus.Accepted && request.AcceptedTime is DateTime accepted
        && terms.Fee > 0 && DateTime.UtcNow - accepted > TimeSpan.FromSeconds(terms.WaitSeconds)
            ? terms.Fee
            : null;

    /// <summary>
    /// Eşleştirme talebini iptal eder
    /// </summary>
    [HttpDelete("request/{requestId}")]
    public async Task<ActionResult<MatchingResponse>> CancelMatchingRequest(int requestId,
        [FromQuery] string? reason = null, [FromQuery] decimal? expectedFee = null)
    {
        try
        {
            if (await RequestAccessAsync(requestId, r => User.IsPartyOf(r.PassengerID, r.DriverID)) is ActionResult denied)
            {
                return denied;
            }
            var before = await _matchingRepository.GetMatchingRequestByIdAsync(requestId);

            // Yolcu iptalinde ücret İPTALDEN ÖNCE hesaplanır ve yolcunun ekranda onayladığı tutarla
            // (expectedFee) karşılaştırılır. Ekran açıkken ücretsiz süre dolduysa ya da istemci tutar
            // göndermediyse ücret onaysız yazılmaz: 409 + güncel koşullar döner, yolcu yeniden onaylar.
            decimal? fee = null;
            string? feeCurrency = null;
            decimal feePlatformShare = 0m;
            if (before is { Status: MatchingStatus.Accepted, DriverID: int } && User.IsPassenger(before.PassengerID))
            {
                var terms = await Area.CancellationTermsAsync(
                    before.PickupLatitude, before.PickupLongitude, ServiceAreaService.PassengerCancel);
                fee = CancellationFeeNow(before, terms);
                feeCurrency = terms.CurrencyCode;
                feePlatformShare = terms.PlatformSharePercent;
                if ((fee ?? 0m) != (expectedFee ?? 0m))
                {
                    return Conflict(new
                    {
                        code = "cancellation_fee_changed",
                        message = "İptal ücreti değişti, lütfen yeniden onaylayın.",
                        feeNow = fee ?? 0m,
                        fee = terms.Fee,
                        currencyCode = terms.CurrencyCode,
                    });
                }
            }

            // Talep + bağlı yolculuk + sürücü durumu tek işlemde (Migrations/015). Sürücü yolculuğu
            // bitirdiyse (onay bekliyor / tamamlandı) hiçbir şey değişmez: iptal yerine onay gerekir.
            var code = await _matchingRepository.CancelRequestWithTripAsync(requestId);
            if (code == CancelRequestCode.TripFinishing)
            {
                return Conflict(new
                {
                    code = "trip_finishing",
                    message = "Sürücü yolculuğu bitirdi; iptal edilemez. Lütfen ücreti onaylayın."
                });
            }
            var response = new MatchingResponse
            {
                MatchingRequestID = requestId,
                Status = code == CancelRequestCode.Ok ? MatchingStatus.Cancelled : (before?.Status ?? MatchingStatus.Pending),
                Message = code == CancelRequestCode.Ok ? "Talep iptal edildi." : "Talep iptal edilemedi."
            };

            if (response.Status == MatchingStatus.Cancelled)
            {
                if (before is { Status: MatchingStatus.Accepted, DriverID: int driverId })
                {
                    if (User.IsPassenger(before.PassengerID))
                    {
                        _push.Notify(driverId, "driver", "Yolculuk iptal edildi",
                            "Yolcu yolculuğu iptal etti.",
                            new Dictionary<string, string> { ["type"] = "trip_cancelled", ["requestId"] = requestId.ToString() });
                    }
                }

                var cleanReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()[..Math.Min(reason.Trim().Length, 200)];
                await _matchingRepository.SetCancellationInfoAsync(requestId, cleanReason, fee);
                // Yolculuk gerçekleşmedi: bu talepte kullanılan kupon yolcuya geri verilir.
                await _promotions.ReleaseUsageForRequestAsync(requestId);
                // İptal ücreti: cüzdan ödemeliyse bir kez tahsil, sürücüye (100 - platform payı)%.
                if (fee is decimal due && due > 0 && await _tripRepository.GetTripIdForRequestAsync(requestId) is int feeTripId)
                {
                    await HttpContext.RequestServices.GetRequiredService<ITripSettlementService>()
                        .SettleCancellationFeeAsync(feeTripId, due, feePlatformShare);
                }
                if (before != null && !User.IsPassenger(before.PassengerID))
                {
                    _realtime.Send(before.PassengerID, "user", "request_cancelled",
                        new Dictionary<string, string> { ["requestId"] = requestId.ToString() });
                }
                _realtime.ToDrivers("pending_changed");
                response.CancellationFee = fee;
                response.CancellationCurrency = fee is null ? null : feeCurrency;
                if (fee is decimal f)
                {
                    response.Message = $"Talep iptal edildi. İptal ücreti: {f:0.##} {feeCurrency}";
                }
                return Ok(response);
            }
            
            return BadRequest(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error cancelling matching request {requestId}");
            return StatusCode(500, "Talep iptal edilirken bir hata oluştu.");
        }
    }
}
