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
    /// Tüm bekleyen eşleştirme taleplerini getirir
    /// </summary>
    [HttpGet("pending-requests")]
    public async Task<ActionResult<IEnumerable<MatchingRequest>>> GetPendingMatchingRequests()
    {
        try
        {
            // Bekleyen talepler (yolcu adresleri dahil) sadece sürücülere açık.
            if (!User.IsAnyDriver() && !User.IsAdmin())
            {
                return Forbid();
            }
            // Sürücüye yalnızca yakınındaki, süresi dolmamış ve reddetmediği talepler (madde 5);
            // yönetici tümünü görür.
            var requests = User.IsAdmin()
                ? await _matchingRepository.GetPendingMatchingRequestsAsync()
                : User.IsAnyDriver() && User.CallerId() is int driverId
                    ? await _matchingRepository.GetPendingRequestsForDriverAsync(driverId)
                    : Enumerable.Empty<MatchingRequest>();
            return Ok(requests);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting pending matching requests");
            return StatusCode(500, "Bekleyen talepler alınırken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Aktif eşleştirme talepleri sayısını getirir
    /// </summary>
    [HttpGet("statistics/active-requests")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<int>> GetActiveMatchingRequestsCount()
    {
        try
        {
            var count = await _matchingRepository.GetActiveMatchingRequestsCountAsync();
            return Ok(count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting active requests count");
            return StatusCode(500, "Aktif talep sayısı alınırken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Müsait sürücü sayısını getirir
    /// </summary>
    [HttpGet("statistics/available-drivers")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<int>> GetAvailableDriversCount()
    {
        try
        {
            var count = await _matchingRepository.GetAvailableDriversCountAsync();
            return Ok(count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting available drivers count");
            return StatusCode(500, "Müsait sürücü sayısı alınırken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Tüm sürücü konumlarını getirir (admin için)
    /// </summary>
    [HttpGet("all-driver-locations")]
    [Authorize(Roles = "Admin,SuperAdmin")]
    public async Task<ActionResult<IEnumerable<DriverLocation>>> GetAllDriverLocations()
    {
        try
        {
            var locations = await _matchingRepository.GetAllDriverLocationsAsync();
            return Ok(locations);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting all driver locations");
            return StatusCode(500, "Sürücü konumları alınırken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Tarih aralığında eşleştirme taleplerini getirir
    /// </summary>
    [HttpGet("requests/date-range")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<IEnumerable<MatchingRequest>>> GetMatchingRequestsByDateRange(
        [FromQuery] DateTime startDate, 
        [FromQuery] DateTime endDate)
    {
        try
        {
            if (startDate > endDate)
            {
                return BadRequest("Başlangıç tarihi bitiş tarihinden büyük olamaz.");
            }

            var requests = await _matchingRepository.GetMatchingRequestsByDateRangeAsync(startDate, endDate);
            return Ok(requests);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting matching requests by date range");
            return StatusCode(500, "Tarih aralığında talepler alınırken bir hata oluştu.");
        }
    }
}
