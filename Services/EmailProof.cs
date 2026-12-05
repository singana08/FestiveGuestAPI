using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace FestiveGuestAPI.Services;

/// <summary>
/// Proof that someone controls an email address, for signing up. A correct email code (email/validate-otp) or a
/// checked Google sign-in (auth/google-verify) earns a 30-minute signed token naming the address, and auth/register
/// accepts an email only with one: checks done in the browser alone can be skipped by calling the API directly.
/// It has its own issuer and audience, so neither a phone token nor a sign-in token passes for it.
/// </summary>
public static class EmailProof
{
    public const string ViaCode = "code";
    public const string ViaGoogle = "google";
    private const string Issuer = "FestiveGuestAPI.EmailProof";
    private const string Audience = "FestiveGuestApp.EmailProof";
    // Not "email": the token handler renames that claim type when reading it back.
    private const string EmailClaim = "proved_email";

    public static string Issue(string signingKey, string email, string via)
    {
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[] { new Claim(EmailClaim, email.Trim().ToLowerInvariant()), new Claim("via", via) }),
            Expires = DateTime.UtcNow.AddMinutes(30),
            Issuer = Issuer,
            Audience = Audience,
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.ASCII.GetBytes(signingKey)), SecurityAlgorithms.HmacSha256Signature)
        }));
    }

    /// <returns>How the address was proved (<see cref="ViaCode"/> or <see cref="ViaGoogle"/>), or null when the token
    /// is missing, expired, forged, of another kind, or for another address.</returns>
    public static string? Validate(string signingKey, string? token, string email)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            var principal = new JwtSecurityTokenHandler().ValidateToken(token, new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.ASCII.GetBytes(signingKey)),
                ValidIssuer = Issuer,
                ValidAudience = Audience,
                ClockSkew = TimeSpan.Zero
            }, out _);
            return principal.FindFirst(EmailClaim)?.Value == email.Trim().ToLowerInvariant() ? principal.FindFirst("via")?.Value : null;
        }
        catch
        {
            return null;
        }
    }
}
