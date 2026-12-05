using Azure.Security.KeyVault.Secrets;
using FestiveGuestAPI.Configuration;

namespace FestiveGuestAPI.Services;

public class SecretService
{
    private readonly SecretClient _secretClient;

    public SecretService(SecretClient secretClient)
    {
        _secretClient = secretClient;
    }

    public async Task<AppSecrets> LoadSecretsAsync()
    {
        var secrets = new AppSecrets();

        secrets.TableStorageConnectionString = (await _secretClient.GetSecretAsync("storage-connection-string")).Value.Value;
        secrets.BlobStorageConnectionString = (await _secretClient.GetSecretAsync("storage-connection-string")).Value.Value;
        secrets.JwtSecretKey = (await _secretClient.GetSecretAsync("jwt-secret")).Value.Value;
        secrets.JwtIssuer = "FestiveGuestAPI";
        secrets.JwtAudience = "FestiveGuestApp";
        
        // Optional blob container names - use defaults if not in Key Vault
        try { secrets.BlobContainerName = (await _secretClient.GetSecretAsync("BlobContainerName")).Value.Value; }
        catch { secrets.BlobContainerName = "profile-images"; }
        
        try { secrets.BlobLogoContainerName = (await _secretClient.GetSecretAsync("BlobLogoContainerName")).Value.Value; }
        catch { secrets.BlobLogoContainerName = "logos"; }
        
        secrets.SmtpHost = (await _secretClient.GetSecretAsync("smtp-host")).Value.Value;
        secrets.SmtpPort = (await _secretClient.GetSecretAsync("smtp-port")).Value.Value;
        secrets.SmtpUsername = (await _secretClient.GetSecretAsync("smtp-username")).Value.Value;
        secrets.SmtpPassword = (await _secretClient.GetSecretAsync("smtp-password")).Value.Value;
        secrets.FromEmailAddress = (await _secretClient.GetSecretAsync("from-email")).Value.Value;

        try { secrets.AppBaseUrl = (await _secretClient.GetSecretAsync("app-base-url")).Value.Value; }
        catch { secrets.AppBaseUrl = "https://festiveguest.com"; }

        // Not in Key Vault yet — phone OTP stays disabled (SmsOtpService no-ops) until it's added
        try { secrets.TwoFactorApiKey = (await _secretClient.GetSecretAsync("twofactor-api-key")).Value.Value; }
        catch { secrets.TwoFactorApiKey = string.Empty; }

        // Browser notifications stay off (PushService) until both VAPID keys are in Key Vault
        try
        {
            secrets.VapidPublicKey = (await _secretClient.GetSecretAsync("vapid-public-key")).Value.Value;
            secrets.VapidPrivateKey = (await _secretClient.GetSecretAsync("vapid-private-key")).Value.Value;
        }
        catch { secrets.VapidPublicKey = secrets.VapidPrivateKey = string.Empty; }

        // Phone notifications stay off (PushService) until the Firebase service account's key is in Key Vault
        try { secrets.FcmServiceAccount = (await _secretClient.GetSecretAsync("fcm-service-account")).Value.Value; }
        catch { secrets.FcmServiceAccount = string.Empty; }

        return secrets;
    }
}