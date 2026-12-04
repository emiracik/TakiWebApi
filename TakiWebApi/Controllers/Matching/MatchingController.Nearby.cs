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
    /// Yakındaki müsait sürücüleri bulur
    /// </summary>
    [HttpGet("nearby-drivers")]
    public async Task<ActionResult<IEnumerable<NearbyDriverResponse>>> GetNearbyDrivers(
        [FromQuery, Required] double latitude,
        [FromQuery, Required] double longitude,
        [FromQuery, Range(0.1, 50.0)] double radius = 5.0,
        [FromQuery, Range(1, 100)] int maxResults = 10,
        [FromQuery, Range(0.0, 5.0)] double? minRating = null)
    {
        try
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            _logger.LogInformation($"Searching for nearby drivers at {latitude}, {longitude} within {radius}km");

            var nearbyDrivers = await _matchingRepository.FindNearbyDriversAsync(
                latitude, longitude, radius, maxResults, minRating);

            return Ok(nearbyDrivers);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error finding nearby drivers");
            return StatusCode(500, "Yakındaki sürücüler aranırken bir hata oluştu.");
        }
    }

    /// <summary>
    /// Yakındaki müsait sürücüleri POST ile bulur (daha detaylı filtreler için)
    /// </summary>
    [HttpPost("find-nearby-drivers")]
    public async Task<ActionResult<IEnumerable<NearbyDriverResponse>>> FindNearbyDrivers([FromBody] FindNearbyDriversRequest request)
    {
        try
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(ModelState);
            }

            var nearbyDrivers = await _matchingRepository.FindNearbyDriversAsync(
                request.Latitude, request.Longitude, request.Radius, request.MaxResults, request.MinRating);

            return Ok(nearbyDrivers);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error finding nearby drivers");
            return StatusCode(500, "Yakındaki sürücüler aranırken bir hata oluştu.");
        }
    }
}
