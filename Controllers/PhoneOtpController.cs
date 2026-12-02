using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using FestiveGuestAPI.DTOs;
using FestiveGuestAPI.Services;

namespace FestiveGuestAPI.Controllers;

[ApiController]
[Route("api/phone-otp")]
public class PhoneOtpController : ControllerBase
{
    private static readonly string[] ValidPurposes = { "register", "login", "reset", "verify" };

    public const string PhoneAlreadyRegisteredMessage = "An account with this phone number already exists."; // the page adds "Sign in instead"

    private readonly ISmsOtpService _smsOtpService;
    private readonly IUserRepository _users;

    public PhoneOtpController(ISmsOtpService smsOtpService, IUserRepository users)
    {
        _smsOtpService = smsOtpService;
        _users = users;
    }

    [HttpPost("send")]
    [EnableRateLimiting("otp")]
    public async Task<IActionResult> Send([FromBody] SendPhoneOtpRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        // Signing up with a number a verified account already has: say so now, before an SMS is sent, as
        // email/send-otp does for emails. (RegisterAsync keeps its own check as a backstop.) The "otp" rate limit
        // above keeps anyone from testing many numbers this way.
        if (request.Purpose == "register" && await _users.GetVerifiedUserByPhoneAsync(request.Phone) != null)
            return Conflict(new PhoneOtpResponse { Success = false, Message = PhoneAlreadyRegisteredMessage });

        var result = await _smsOtpService.SendOtpAsync(request.Phone);
        return result.Success ? Ok(result) : BadRequest(result);
    }

    [HttpPost("verify")]
    public async Task<IActionResult> Verify([FromBody] VerifyPhoneOtpRequest request)
    {
        if (!ModelState.IsValid)
            return BadRequest(ModelState);

        if (!ValidPurposes.Contains(request.Purpose))
            return BadRequest(new PhoneOtpResponse { Success = false, Message = "Invalid purpose." });

        var result = await _smsOtpService.VerifyOtpAsync(request.SessionId, request.Otp, request.Phone, request.Purpose);
        return result.Success ? Ok(result) : BadRequest(result);
    }
}
