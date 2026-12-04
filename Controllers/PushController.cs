using System.ComponentModel.DataAnnotations;
using FestiveGuestAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FestiveGuestAPI.Controllers;

/// <summary>Browser notifications: the key a browser subscribes with, and turning them on and off for this device.</summary>
[ApiController]
[Route("api/push")]
public class PushController : ControllerBase
{
    private readonly IPushService _push;

    public PushController(IPushService push) => _push = push;

    private string? Me => User.FindFirst("userId")?.Value;

    /// <summary>404 while notifications are off on this server (no VAPID keys): the website then doesn't offer them.</summary>
    [HttpGet("key")]
    [AllowAnonymous]
    public IActionResult Key() => _push.IsConfigured ? Ok(new { publicKey = _push.PublicKey }) : NotFound();

    [HttpPost("subscribe")]
    [Authorize]
    public async Task<IActionResult> Subscribe([FromBody] PushSubscribeRequest request)
    {
        if (Me is not { } userId) return Unauthorized();
        if (!_push.IsConfigured) return NotFound();
        var ok = await _push.SubscribeAsync(userId, request.Endpoint, request.Keys?.P256dh ?? "", request.Keys?.Auth ?? "",
            NotificationService.DeviceName(Request.Headers.UserAgent));
        return ok ? Ok(new { success = true }) : BadRequest(new { success = false, message = "That isn't a browser notification address." });
    }

    [HttpPost("unsubscribe")]
    [Authorize]
    public async Task<IActionResult> Unsubscribe([FromBody] PushUnsubscribeRequest request)
    {
        if (Me is not { } userId) return Unauthorized();
        await _push.UnsubscribeAsync(userId, request.Endpoint);
        return Ok(new { success = true });
    }
}

/// <summary>What the browser's PushSubscription.toJSON() gives.</summary>
public class PushSubscribeRequest
{
    [Required] public string Endpoint { get; set; } = string.Empty;
    public PushSubscriptionKeys? Keys { get; set; }
}

public class PushSubscriptionKeys
{
    public string P256dh { get; set; } = string.Empty;
    public string Auth { get; set; } = string.Empty;
}

public class PushUnsubscribeRequest
{
    [Required] public string Endpoint { get; set; } = string.Empty;
}
