using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using FestiveGuestAPI.Configuration;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;

namespace FestiveGuestAPI.Services;

/// <summary>What a browser notification says, and where tapping it goes. Same Tag = the newer one replaces it.</summary>
public record PushNote(string Title, string Body, string Url, string Tag, string Kind);

public interface IPushService
{
    bool IsConfigured { get; }
    string PublicKey { get; }
    Task<bool> SubscribeAsync(string userId, string endpoint, string p256dh, string auth, string device);
    Task UnsubscribeAsync(string userId, string endpoint);
    Task SendAsync(string userId, PushNote note);
}

/// <summary>
/// Browser notifications (Web Push), so members hear about messages and stay requests with the site closed. Each
/// device a member allows is a row in PushSubscriptions (PartitionKey = member, RowKey = a hash of the device's push
/// address). A note goes to all their devices; addresses the push service reports gone are removed. Off until the
/// vault holds the VAPID key pair (vapid-public-key, vapid-private-key).
/// </summary>
public class PushService : IPushService
{
    // Only the browsers' own push services (Chrome, Firefox, Safari, Edge): a member can't make the server send
    // requests anywhere else.
    private static readonly string[] PushHosts =
        { "fcm.googleapis.com", "android.googleapis.com", "updates.push.services.mozilla.com", "push.services.mozilla.com", ".push.apple.com", ".notify.windows.com" };
    private const int MaxDevices = 10;

    private readonly TableClient _table;
    private readonly PushServiceClient _client;
    private readonly AppSecrets _secrets;
    private readonly ILogger<PushService> _logger;

    public PushService(TableServiceClient tables, PushServiceClient client, AppSecrets secrets, ILogger<PushService> logger)
    {
        _table = tables.GetTableClient("PushSubscriptions");
        _client = client;
        _secrets = secrets;
        _logger = logger;
    }

    public bool IsConfigured => !string.IsNullOrEmpty(_secrets.VapidPublicKey) && !string.IsNullOrEmpty(_secrets.VapidPrivateKey);
    public string PublicKey => _secrets.VapidPublicKey;

    public static bool IsPushEndpoint(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && PushHosts.Any(h => h.StartsWith('.')
            ? uri.Host.EndsWith(h, StringComparison.OrdinalIgnoreCase)
            : uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase));

    private static string RowKey(string endpoint) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));

    public async Task<bool> SubscribeAsync(string userId, string endpoint, string p256dh, string auth, string device)
    {
        if (!IsPushEndpoint(endpoint) || string.IsNullOrWhiteSpace(p256dh) || string.IsNullOrWhiteSpace(auth)) return false;
        await _table.CreateIfNotExistsAsync();
        var key = RowKey(endpoint);
        // One member per device: whoever is signed in on this browser now gets its notifications, not someone before.
        await foreach (var other in _table.QueryAsync<TableEntity>(e => e.RowKey == key))
            if (other.PartitionKey != userId) await _table.DeleteEntityAsync(other.PartitionKey, other.RowKey);
        await _table.UpsertEntityAsync(new TableEntity(userId, key)
        {
            ["Endpoint"] = endpoint, ["P256dh"] = p256dh, ["Auth"] = auth, ["Device"] = device, ["CreatedAt"] = DateTime.UtcNow,
        });
        var mine = new List<TableEntity>();
        await foreach (var e in _table.QueryAsync<TableEntity>(e => e.PartitionKey == userId)) mine.Add(e);
        foreach (var old in mine.OrderByDescending(e => e.GetDateTime("CreatedAt")).Skip(MaxDevices))
            await _table.DeleteEntityAsync(old.PartitionKey, old.RowKey);
        return true;
    }

    public async Task UnsubscribeAsync(string userId, string endpoint)
    {
        try { await _table.DeleteEntityAsync(userId, RowKey(endpoint)); }
        catch (RequestFailedException e) when (e.Status == 404) { } // already gone, or nobody has turned them on yet
    }

    /// <summary>Never throws: a notification that can't go out must not break what triggered it.</summary>
    public async Task SendAsync(string userId, PushNote note)
    {
        if (!IsConfigured) return;
        try
        {
            var devices = new List<TableEntity>();
            await foreach (var e in _table.QueryAsync<TableEntity>(e => e.PartitionKey == userId)) devices.Add(e);
            if (devices.Count == 0) return;

            var vapid = new VapidAuthentication(_secrets.VapidPublicKey, _secrets.VapidPrivateKey) { Subject = "mailto:customer-support@festiveguest.com" };
            var payload = JsonSerializer.Serialize(new { title = note.Title, body = note.Body, url = note.Url, tag = note.Tag, kind = note.Kind });
            foreach (var device in devices)
            {
                var subscription = new PushSubscription { Endpoint = device.GetString("Endpoint") };
                subscription.SetKey(PushEncryptionKeyName.P256DH, device.GetString("P256dh"));
                subscription.SetKey(PushEncryptionKeyName.Auth, device.GetString("Auth"));
                try
                {
                    await _client.RequestPushMessageDeliveryAsync(subscription,
                        new PushMessage(payload) { TimeToLive = 86400, Urgency = PushMessageUrgency.High }, vapid);
                }
                catch (PushServiceClientException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    await _table.DeleteEntityAsync(device.PartitionKey, device.RowKey); // notifications turned off there, or the browser reset
                }
                catch (Exception e)
                {
                    _logger.LogWarning(e, "Push to a device of {UserId} failed", userId);
                }
            }
        }
        catch (RequestFailedException e) when (e.Status == 404) { } // no table yet: nobody has turned them on
        catch (Exception e)
        {
            _logger.LogWarning(e, "Push to {UserId} failed", userId);
        }
    }
}
