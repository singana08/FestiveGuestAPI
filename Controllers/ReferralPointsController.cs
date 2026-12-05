using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using FestiveGuestAPI.DTOs;
using FestiveGuestAPI.Services;
using FestiveGuestAPI.Configuration;

namespace FestiveGuestAPI.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class ReferralPointsController : ControllerBase
{
    private readonly IReferralPointsService _pointsService;
    private readonly IUserRepository _userRepository;

    public ReferralPointsController(IReferralPointsService pointsService, IUserRepository userRepository)
    {
        _pointsService = pointsService;
        _userRepository = userRepository;
    }

    [HttpPost("redeem")]
    public async Task<IActionResult> RedeemPoints()
    {
        var userId = User.FindFirst("userId")?.Value;
        if (string.IsNullOrEmpty(userId))
            return Unauthorized();

        // The rules (launch, renewals, lapsed points) live in ReferralPointsService.
        var result = await _pointsService.RedeemPointsForSubscriptionAsync(userId);
        if (result.Error != null)
            return BadRequest(new { success = false, message = result.Error });

        return Ok(new RedeemPointsResponse
        {
            Success = true,
            Message = $"Done! You have Premium until {result.PaidUntil:d MMM yyyy}.",
            RemainingPoints = result.RemainingPoints,
            SubscriptionStatus = "paid",
            SubscriptionExpiryDate = result.PaidUntil
        });
    }

    [HttpGet("history")]
    public async Task<IActionResult> GetPointsHistory()
    {
        var userId = User.FindFirst("userId")?.Value;
        if (string.IsNullOrEmpty(userId))
            return Unauthorized();

        var history = await _pointsService.GetPointsHistoryAsync(userId);
        
        var formattedHistory = new List<object>();
        foreach (var h in history)
        {
            string referredUserName = "";
            
            // Extract referred user ID from description if it's an earned transaction
            if (h.Type == "earned" && h.Description.Contains("referring user "))
            {
                var parts = h.Description.Split("referring user ");
                if (parts.Length > 1)
                {
                    var referredUserId = parts[1].Trim();
                    var referredUser = await _userRepository.GetUserByIdAsync(referredUserId);
                    referredUserName = referredUser?.Name ?? referredUserId;
                }
            }
            
            formattedHistory.Add(new
            {
                referredUserName = referredUserName,
                points = h.Points,
                type = h.Type,
                description = h.Description,
                createdDate = h.CreatedDate.ToString("yyyy-MM-ddTHH:mm:ssZ")
            });
        }
        
        return Ok(formattedHistory);
    }

    [HttpPost("adjust")]
    [AdminAuthorize]
    public async Task<IActionResult> AdjustPoints([FromBody] AdjustPointsRequest request)
    {
        var adminEmail = User.FindFirst("email")?.Value ?? "unknown";
        
        await _pointsService.AdjustPointsAsync(request.UserId, request.Points, request.Description, adminEmail);
        
        var user = await _userRepository.GetUserByIdAsync(request.UserId);
        return Ok(new 
        { 
            success = true, 
            message = "Points adjusted successfully",
            newBalance = user?.ReferralPoints ?? 0
        });
    }
}
