using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using FestiveGuestAPI.Configuration;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.IdentityModel.Tokens;

namespace FestiveGuestAPI.Services;

/// <summary>What a notification says, and where tapping it goes. Same Tag = the newer one replaces it.</summary>
public record PushNote(string Title, string Body, string Url, string Tag, string Kind);

public interface IPushService
{
    /// <summary>Browsers: the vault holds the VAPID key pair.</summary>
    bool IsConfigured { get; }
    /// <summary>Phones (the app): the vault holds the Firebase service account.</summary>
    bool PhonesConfigured { get; }
    string PublicKey { get; }
    Task<bool> SubscribeAsync(string userId, string endpoint, string p256dh, string auth, string device);
    Task UnsubscribeAsync(string userId, string endpoint);
    Task<bool> AddPhoneAsync(string userId, string token);
    Task RemovePhoneAsync(string userId, string token);
    Task SendAsync(string userId, PushNote note);
}

/// <summary>
/// Notifications with the site or app closed, so members hear about messages and new posts. Each browser or phone a
/// member allows is a row in PushSubscriptions (PartitionKey = member, RowKey = a hash of its push address or token).
/// A note goes to all their devices; ones the push service reports gone are removed. Browsers use Web Push and need
/// the VAPID key pair in the vault (vapid-public-key, vapid-private-key); phones use Firebase Cloud Messaging and need
/// the service account's JSON key (fcm-service-account). Either is off without its secret.
/// </summary>
public class PushService : IPushService
{
    // Only the browsers' own push services (Chrome, Firefox, Safari, Edge): a member can't make the server send
    // requests anywhere else.
    private static readonly string[] PushHosts =
        { "fcm.googleapis.com", "android.googleapis.com", "updates.push.services.mozilla.com", "push.services.mozilla.com", ".push.apple.com", ".notify.windows.com" };
    private const int MaxDevices = 10;
    private const string Phone = "phone";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private static readonly HttpClient SharedHttp = new();
    /// <summary>Google access tokens last an hour; one per service account, kept until five minutes before then.</summary>
    private static readonly ConcurrentDictionary<string, (string Token, DateTime Until)> AccessTokens = new();

    private readonly TableClient _table;
    private readonly PushServiceClient _client;
    private readonly AppSecrets _secrets;
    private readonly ILogger<PushService> _logger;
    private readonly FcmAccount? _fcm;
    private readonly HttpClient _http;

    /// <summary>
    /// [http] makes Firebase's client. Not an HttpClient from the container: notifications go out after the request
    /// that triggered them has ended (Task.Run in ChatHub/ChatController), and the request's scope disposes any
    /// HttpClient it handed out, so the send failed with "Cannot access a disposed object".
    /// </summary>
    public PushService(TableServiceClient tables, PushServiceClient client, AppSecrets secrets, ILogger<PushService> logger,
        IHttpClientFactory? http = null)
    {
        _table = tables.GetTableClient("PushSubscriptions");
        _client = client;
        _secrets = secrets;
        _logger = logger;
        _fcm = FcmAccount.Parse(secrets.FcmServiceAccount);
        _http = http?.CreateClient(nameof(PushService)) ?? SharedHttp;
    }

    public bool IsConfigured => !string.IsNullOrEmpty(_secrets.VapidPublicKey) && !string.IsNullOrEmpty(_secrets.VapidPrivateKey);
    public bool PhonesConfigured => _fcm != null;
    public string PublicKey => _secrets.VapidPublicKey;

    public static bool IsPushEndpoint(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && PushHosts.Any(h => h.StartsWith('.')
            ? uri.Host.EndsWith(h, StringComparison.OrdinalIgnoreCase)
            : uri.Host.Equals(h, StringComparison.OrdinalIgnoreCase));

    /// <summary>A Firebase registration token: letters, digits and - _ : only.</summary>
    public static bool IsPhoneToken(string? token) =>
        token is { Length: >= 20 and <= 4096 } && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':');

    private static string RowKey(string endpoint) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));

    public async Task<bool> SubscribeAsync(string userId, string endpoint, string p256dh, string auth, string device)
    {
        if (!IsPushEndpoint(endpoint) || string.IsNullOrWhiteSpace(p256dh) || string.IsNullOrWhiteSpace(auth)) return false;
        await SaveAsync(userId, RowKey(endpoint), new TableEntity { ["Endpoint"] = endpoint, ["P256dh"] = p256dh, ["Auth"] = auth, ["Device"] = device });
        return true;
    }

    public async Task<bool> AddPhoneAsync(string userId, string token)
    {
        if (!IsPhoneToken(token)) return false;
        await SaveAsync(userId, RowKey($"{Phone}:{token}"), new TableEntity { ["Kind"] = Phone, ["Token"] = token, ["Device"] = "FestiveGuest app" });
        return true;
    }

    public Task UnsubscribeAsync(string userId, string endpoint) => ForgetAsync(userId, RowKey(endpoint));
    public Task RemovePhoneAsync(string userId, string token) => ForgetAsync(userId, RowKey($"{Phone}:{token}"));

    private async Task SaveAsync(string userId, string key, TableEntity device)
    {
        await _table.CreateIfNotExistsAsync();
        // One member per device: whoever is signed in on this browser or phone now gets its notifications, not someone before.
        await foreach (var other in _table.QueryAsync<TableEntity>(e => e.RowKey == key))
            if (other.PartitionKey != userId) await _table.DeleteEntityAsync(other.PartitionKey, other.RowKey);
        device.PartitionKey = userId;
        device.RowKey = key;
        device["CreatedAt"] = DateTime.UtcNow;
        await _table.UpsertEntityAsync(device);
        var mine = new List<TableEntity>();
        await foreach (var e in _table.QueryAsync<TableEntity>(e => e.PartitionKey == userId)) mine.Add(e);
        foreach (var old in mine.OrderByDescending(e => e.GetDateTime("CreatedAt")).Skip(MaxDevices))
            await _table.DeleteEntityAsync(old.PartitionKey, old.RowKey);
    }

    private async Task ForgetAsync(string userId, string key)
    {
        try { await _table.DeleteEntityAsync(userId, key); }
        catch (RequestFailedException e) when (e.Status == 404) { } // already gone, or nobody has turned them on yet
    }

    /// <summary>Never throws: a notification that can't go out must not break what triggered it.</summary>
    public async Task SendAsync(string userId, PushNote note)
    {
        if (!IsConfigured && _fcm == null) return;
        try
        {
            var devices = new List<TableEntity>();
            await foreach (var e in _table.QueryAsync<TableEntity>(e => e.PartitionKey == userId)) devices.Add(e);
            if (devices.Count == 0) return;

            var vapid = IsConfigured
                ? new VapidAuthentication(_secrets.VapidPublicKey, _secrets.VapidPrivateKey) { Subject = "mailto:customer-support@festiveguest.com" }
                : null;
            var payload = JsonSerializer.Serialize(new { title = note.Title, body = note.Body, url = note.Url, tag = note.Tag, kind = note.Kind });
            foreach (var device in devices)
            {
                try
                {
                    if (device.GetString("Kind") == Phone)
                    {
                        if (_fcm != null) await SendToPhoneAsync(_fcm, device, note);
                        continue;
                    }
                    if (vapid == null) continue;
                    var subscription = new PushSubscription { Endpoint = device.GetString("Endpoint") };
                    subscription.SetKey(PushEncryptionKeyName.P256DH, device.GetString("P256dh"));
                    subscription.SetKey(PushEncryptionKeyName.Auth, device.GetString("Auth"));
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

    /// <summary>
    /// One Firebase message. Android shows it in the Messages or New posts channel (the app makes both), and a newer
    /// note with the same tag replaces the older one. The app reads kind and tag to open the chat or post when tapped.
    /// </summary>
    private async Task SendToPhoneAsync(FcmAccount fcm, TableEntity device, PushNote note)
    {
        var message = new
        {
            message = new
            {
                token = device.GetString("Token"),
                notification = new { title = note.Title, body = note.Body },
                data = new Dictionary<string, string> { ["kind"] = note.Kind, ["tag"] = note.Tag, ["url"] = note.Url },
                android = new
                {
                    priority = "high",
                    ttl = "86400s",
                    notification = new { tag = note.Tag, channel_id = note.Kind == "message" ? "messages" : "posts" },
                },
                apns = new { headers = new Dictionary<string, string> { ["apns-collapse-id"] = note.Tag } },
            },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://fcm.googleapis.com/v1/projects/{fcm.ProjectId}/messages:send")
        {
            Content = JsonContent.Create(message),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(fcm));
        using var response = await _http.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NotFound)
            await _table.DeleteEntityAsync(device.PartitionKey, device.RowKey); // the app was removed, or its token replaced
        else if (!response.IsSuccessStatusCode)
            _logger.LogWarning("Push to a phone of {UserId} failed: {Status} {Body}", device.PartitionKey, (int)response.StatusCode,
                await response.Content.ReadAsStringAsync());
    }

    /// <summary>An access token for Firebase: a JWT signed with the service account's key, swapped at Google for a token.</summary>
    private async Task<string> AccessTokenAsync(FcmAccount fcm)
    {
        if (AccessTokens.TryGetValue(fcm.ClientEmail, out var kept) && kept.Until > DateTime.UtcNow) return kept.Token;
        using var rsa = RSA.Create();
        rsa.ImportFromPem(fcm.PrivateKey);
        var now = DateTime.UtcNow;
        var key = new RsaSecurityKey(rsa) { KeyId = fcm.KeyId, CryptoProviderFactory = new CryptoProviderFactory { CacheSignatureProviders = false } };
        var assertion = new JwtSecurityTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateEncodedJwt(new SecurityTokenDescriptor
        {
            Issuer = fcm.ClientEmail,
            Audience = TokenUrl,
            IssuedAt = now,
            Expires = now.AddHours(1),
            Claims = new Dictionary<string, object> { ["scope"] = "https://www.googleapis.com/auth/firebase.messaging" },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
        });
        using var response = await _http.PostAsync(TokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
            ["assertion"] = assertion,
        }));
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var token = body.RootElement.GetProperty("access_token").GetString()!;
        var seconds = body.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600;
        AccessTokens[fcm.ClientEmail] = (token, DateTime.UtcNow.AddSeconds(seconds - 300));
        return token;
    }

    /// <summary>The parts of a Firebase service account's JSON key the server uses. Null when missing or unreadable.</summary>
    private sealed record FcmAccount(string ProjectId, string ClientEmail, string PrivateKey, string KeyId)
    {
        public static FcmAccount? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                var root = JsonDocument.Parse(json).RootElement;
                string Field(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                var account = new FcmAccount(Field("project_id"), Field("client_email"), Field("private_key"), Field("private_key_id"));
                return account.ProjectId == "" || account.ClientEmail == "" || account.PrivateKey == "" ? null : account;
            }
            catch (JsonException) { return null; }
        }
    }
}
