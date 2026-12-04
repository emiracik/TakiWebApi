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
    /// Sürücünün konum bilgisini günceller
    /// </summary>
    [HttpPut("driver/{driverId}/location")]
    public async Task<IActionResult> UpdateDriverLocation(int driverId, [FromBody] UpdateDriverLocationRequest locationRequest)
    {
        try
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            if (locationRequest.IsAvailable && await RequireApprovedDriverAsync(driverId) is not null)
            {
                locationRequest.IsAvailable = false; // konum paylaşabilir ama müsait görünmez
            }
            await _matchingRepository.UpdateDriverLocationAsync(driverId, locationRequest);
            _realtime.DriverLocation(driverId, locationRequest.Latitude, locationRequest.Longitude);
            
            return Ok(new { message = "Sürücü konumu başarıyla güncellendi." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error updating driver location for driver {driverId}");
            return StatusCode(500, "Sürücü konumu güncellenirken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Sürücünün mevcut konum bilgisini getirir
    /// </summary>
    [HttpGet("driver/{driverId}/location")]
    [AllowAnyCaller]
    public async Task<ActionResult<DriverLocation>> GetDriverLocation(int driverId)
    {
        try
        {
            var location = await _matchingRepository.GetDriverLocationAsync(driverId);
            
            if (location == null)
            {
                return NotFound("Sürücü konum bilgisi bulunamadı.");
            }

            return Ok(location);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error getting driver location for driver {driverId}");
            return StatusCode(500, "Sürücü konumu alınırken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Sürücünün müsaitlik durumunu ayarlar
    /// </summary>
    [HttpPut("driver/{driverId}/availability")]
    public async Task<IActionResult> SetDriverAvailability(int driverId, [FromBody] bool isAvailable)
    {
        try
        {
            if (isAvailable && await RequireApprovedDriverAsync(driverId) is ActionResult notApproved)
            {
                return notApproved;
            }
            await _matchingRepository.SetDriverAvailabilityAsync(driverId, isAvailable);
            
            var status = isAvailable ? "müsait" : "meşgul";
            return Ok(new { message = $"Sürücü durumu '{status}' olarak güncellendi." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error setting driver availability for driver {driverId}");
            return StatusCode(500, "Sürücü müsaitlik durumu güncellenirken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Sürücünün bekleyen taleplerini getirir
    /// </summary>
    [HttpGet("driver/{driverId}/requests")]
    public async Task<ActionResult<IEnumerable<MatchingRequest>>> GetDriverMatchingRequests(int driverId)
    {
        try
        {
            var requests = await _matchingRepository.GetMatchingRequestsByDriverAsync(driverId);
            return Ok(requests);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error getting matching requests for driver {driverId}");
            return StatusCode(500, "Sürücü talepleri alınırken bir hata oluştu.");
        }
    }
}
