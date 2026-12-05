using FestiveGuestAPI.DTOs;
using FestiveGuestAPI.Models;
using FestiveGuestAPI.Configuration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BC = BCrypt.Net.BCrypt;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;

namespace FestiveGuestAPI.Services;

public interface IAuthService
{
    Task<AuthResponse> RegisterAsync(RegisterRequest request);
    Task<AuthResponse> LoginAsync(LoginRequest request);
    Task<AuthResponse> GoogleLoginAsync(string accessToken);
    Task<GoogleVerifyResponse> GoogleVerifyAsync(string accessToken);
    Task<AuthResponse> UpdateUserAsync(UpdateUserRequest request);
    Task<AuthResponse> ResetPasswordAsync(ResetPasswordRequest request);
    Task<AuthResponse> ResetPasswordWithPhoneAsync(ResetPasswordPhoneRequest request);
    Task<AuthResponse> ChangePasswordAsync(ChangePasswordRequest request, string userId);
    Task<AuthResponse> LoginWithPhoneAsync(PhoneLoginRequest request);
}

public class AuthService : IAuthService
{
    private readonly IUserRepository _userRepository;
    private readonly IEmailService _emailService;
    private readonly ISubscriptionRepository _subscriptionRepository;
    private readonly IReferralPointsService _referralPointsService;
    private readonly ISmsOtpService _smsOtpService;
    private readonly AppSecrets _secrets;
    private readonly IHttpClientFactory _httpClientFactory;

    public AuthService(
        IUserRepository userRepository,
        IEmailService emailService,
        ISubscriptionRepository subscriptionRepository,
        IReferralPointsService referralPointsService,
        ISmsOtpService smsOtpService,
        AppSecrets secrets,
        IHttpClientFactory httpClientFactory)
    {
        _userRepository = userRepository;
        _emailService = emailService;
        _subscriptionRepository = subscriptionRepository;
        _referralPointsService = referralPointsService;
        _smsOtpService = smsOtpService;
        _secrets = secrets;
        _httpClientFactory = httpClientFactory;
    }

    // The "Last Updated" date on the website's Terms of Service and Privacy Policy; change it when they change.
    public const string TermsVersion = "2026-11-27";

    public async Task<AuthResponse> RegisterAsync(RegisterRequest request)
    {
        try
        {
            // Validate user type
            if (request.UserType != "Guest" && request.UserType != "Host")
            {
                return new AuthResponse { Success = false, Message = "Invalid user type. Must be 'Guest' or 'Host'." };
            }

            // Members must be adults who agreed to the Terms and Privacy Policy; the account records both (below).
            if (!request.AgeConfirmed)
            {
                return new AuthResponse { Success = false, Message = "Please confirm you are 18 or older to join." };
            }
            if (!request.TermsAccepted)
            {
                return new AuthResponse { Success = false, Message = "Please accept the Terms of Service and Privacy Policy to join." };
            }

            // The email must be proved, not just typed: by a code sent to it, or by Google (see EmailProof).
            var emailProvedVia = EmailProof.Validate(_secrets.JwtSecretKey, request.EmailVerificationToken, request.Email);
            if (emailProvedVia == null)
            {
                return new AuthResponse { Success = false, Message = "Please verify your email address again to finish signing up." };
            }
            // Google members sign in with Google, so they get a random password nobody knows ("Forgot password" sets one).
            var password = emailProvedVia == EmailProof.ViaGoogle
                ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
                : request.Password ?? string.Empty;
            if (password.Length < 6)
            {
                return new AuthResponse { Success = false, Message = "Password must be at least 6 characters." };
            }

            // Check if email already exists
            var existingUser = await _userRepository.GetUserByEmailAsync(request.Email);
            if (existingUser != null)
            {
                return new AuthResponse { Success = false, Message = "Email already registered." };
            }

            // Validate phone format (basic validation)
            if (!IsValidPhone(request.Phone))
            {
                return new AuthResponse { Success = false, Message = "Invalid phone number format." };
            }

            // Validate referral code if provided
            if (!string.IsNullOrWhiteSpace(request.ReferredBy))
            {
                var referrer = await _userRepository.GetUserByReferralCodeAsync(request.ReferredBy);
                if (referrer == null)
                {
                    return new AuthResponse { Success = false, Message = "Invalid referral code." };
                }
            }

            // Every member verifies their phone to join (the home page promises it). The one exception is a
            // server with no SMS provider set up, where nobody could verify; they verify later from their profile.
            bool phoneVerified = false;
            if (!string.IsNullOrWhiteSpace(request.PhoneVerificationToken))
            {
                if (_smsOtpService.ValidateVerificationToken(request.PhoneVerificationToken, request.Phone, "register") == null)
                {
                    return new AuthResponse { Success = false, Message = "Your phone code has expired. Please verify your number again." };
                }
                phoneVerified = true;
            }
            else if (_smsOtpService.IsConfigured)
            {
                return new AuthResponse { Success = false, Message = "Please verify your phone number to finish signing up." };
            }

            // A number someone has already verified can't be claimed by another account.
            if (await _userRepository.GetVerifiedUserByPhoneAsync(request.Phone) != null)
            {
                return new AuthResponse { Success = false, Message = "This phone number is already registered." };
            }

            // Create user entity
            var user = new UserEntity
            {
                Name = request.Name,
                Email = request.Email.ToLower(),
                Phone = request.Phone,
                Password = HashPassword(password),
                UserType = request.UserType,
                Location = request.Location,
                Bio = request.Bio,
                ReferredBy = request.ReferredBy ?? string.Empty,
                // No verified phone yet: their inviter's points wait until they verify one (UserController.VerifyPhone).
                ReferralPending = !string.IsNullOrEmpty(request.ReferredBy) && !phoneVerified,
                HostingAreas = request.HostingAreas ?? string.Empty,
                IsVerified = phoneVerified,
                AgeConfirmedAt = DateTime.UtcNow,
                TermsAcceptedAt = DateTime.UtcNow,
                TermsVersion = TermsVersion
            };

            Console.WriteLine($"DEBUG: User entity ReferredBy before save: '{user.ReferredBy}'");

            var createdUser = await _userRepository.CreateUserAsync(user);

            // Their inviter earns points now if the phone is verified (otherwise once it is). A failure here must not
            // report a sign-up that worked as failed.
            if (phoneVerified && !string.IsNullOrEmpty(createdUser.ReferredBy))
            {
                try
                {
                    await _referralPointsService.RewardReferrerAsync(createdUser.ReferredBy, createdUser.RowKey);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Referral reward failed for {createdUser.RowKey}: {ex.Message}");
                }
            }

            // Send registration confirmation email
            try
            {
                await _emailService.SendRegistrationConfirmationAsync(createdUser.Email, createdUser.Name);
            }
            catch
            {
                // Log error but don't fail registration
            }

            return new AuthResponse
            {
                Success = true,
                Message = "User registered successfully.",
                User = MapToUserDto(createdUser),
                Token = GenerateToken(createdUser.RowKey, createdUser.Name, createdUser.Email, createdUser.UserType)
            };
        }
        catch (Exception ex)
        {
            return new AuthResponse { Success = false, Message = $"Registration failed: {ex.Message}" };
        }
    }

    public async Task<AuthResponse> LoginAsync(LoginRequest request)
    {
        var user = await _userRepository.GetUserByEmailAsync(request.Email.ToLower());
        if (user == null)
        {
            return new AuthResponse { Success = false, Message = "Invalid email or password." };
        }

        bool isLegacyHash = !user.Password.StartsWith("$2");
        if (!VerifyPassword(request.Password, user.Password))
        {
            return new AuthResponse { Success = false, Message = "Invalid email or password." };
        }

        // Migrate legacy SHA256 hash to bcrypt on successful login
        if (isLegacyHash)
        {
            user.Password = HashPassword(request.Password);
            await _userRepository.UpdateUserAsync(user);
        }

        if (user.Status != "Active")
        {
            return new AuthResponse { Success = false, Message = InactiveMessage };
        }

        return new AuthResponse
        {
            Success = true,
            Message = "Login successful.",
            User = MapToUserDto(user),
            Token = GenerateToken(user.RowKey, user.Name, user.Email, user.UserType)
        };
    }

    private const string InactiveMessage = "This account isn't active. If you think this is a mistake, email customer-support@festiveguest.com.";

    public async Task<AuthResponse> LoginWithPhoneAsync(PhoneLoginRequest request)
    {
        var verified = _smsOtpService.ValidateVerificationToken(request.VerificationToken, request.Phone, "login");
        if (verified == null)
        {
            return new AuthResponse { Success = false, Message = "Invalid or expired phone verification." };
        }

        // Only verified numbers can sign in — otherwise whoever owns a mistyped number could.
        var user = await _userRepository.GetVerifiedUserByPhoneAsync(request.Phone);
        if (user == null)
        {
            return new AuthResponse { Success = false, Message = "No account with this verified phone number. Sign in with your email, then verify your phone from your profile." };
        }

        if (user.Status != "Active")
        {
            return new AuthResponse { Success = false, Message = InactiveMessage };
        }

        return new AuthResponse
        {
            Success = true,
            Message = "Login successful.",
            User = MapToUserDto(user),
            Token = GenerateToken(user.RowKey, user.Name, user.Email, user.UserType)
        };
    }

    public async Task<AuthResponse> UpdateUserAsync(UpdateUserRequest request)
    {
        var user = await _userRepository.GetUserByIdAsync(request.UserId);
        if (user == null)
        {
            return new AuthResponse { Success = false, Message = "User not found." };
        }

        if (!string.IsNullOrEmpty(request.Name))
            user.Name = request.Name;

        // The API hands out masked numbers (98******10), so anything that isn't
        // plain digits is ignored rather than saved over the real one. A new number has to be
        // verified again — otherwise its owner could use phone sign-in on this account.
        var newPhone = request.Phone?.Trim();
        if (!string.IsNullOrEmpty(newPhone) && newPhone.All(char.IsDigit) && newPhone != user.Phone)
        {
            user.Phone = newPhone;
            user.IsVerified = false;
        }

        if (!string.IsNullOrEmpty(request.Location))
            user.Location = request.Location;

        if (!string.IsNullOrEmpty(request.Bio))
            user.Bio = request.Bio;
        
        if (request.HostingAreas != null)
            user.HostingAreas = request.HostingAreas;

        if (request.NotificationPreferences != null)
            user.NotificationPreferences = JsonSerializer.Serialize(request.NotificationPreferences);

        var updatedUser = await _userRepository.UpdateUserAsync(user);

        return new AuthResponse
        {
            Success = true,
            Message = "User updated successfully.",
            User = MapToUserDto(updatedUser)
        };
    }

    public async Task<AuthResponse> GoogleLoginAsync(string idToken)
    {
        try
        {
            var profile = await FetchGoogleProfileAsync(idToken);
            if (profile == null)
                return new AuthResponse { Success = false, Message = "Invalid Google token." };

            var existing = await _userRepository.GetUserByEmailAsync(profile.Value.Email);
            if (existing == null)
                return new AuthResponse { Success = false, Message = "No account found with this Google account. Please register first." };

            if (existing.Status != "Active")
                return new AuthResponse { Success = false, Message = InactiveMessage };

            return new AuthResponse
            {
                Success = true,
                Message = "Login successful.",
                User = MapToUserDto(existing),
                Token = GenerateToken(existing.RowKey, existing.Name, existing.Email, existing.UserType)
            };
        }
        catch (Exception ex)
        {
            return new AuthResponse { Success = false, Message = $"Google login failed: {ex.Message}" };
        }
    }

    public async Task<GoogleVerifyResponse> GoogleVerifyAsync(string idToken)
    {
        try
        {
            var profile = await FetchGoogleProfileAsync(idToken);
            if (profile == null)
                return new GoogleVerifyResponse { Success = false, Message = "Invalid Google token." };

            // This endpoint is the Google sign-up step; a taken email should
            // fail here, not at the final register call.
            if (await _userRepository.GetUserByEmailAsync(profile.Value.Email) != null)
                return new GoogleVerifyResponse
                {
                    Success = false,
                    AlreadyRegistered = true,
                    Message = "An account with this email already exists. Please sign in instead."
                };

            return new GoogleVerifyResponse
            {
                Success = true,
                Email = profile.Value.Email,
                Name = profile.Value.Name,
                VerificationToken = EmailProof.Issue(_secrets.JwtSecretKey, profile.Value.Email, EmailProof.ViaGoogle)
            };
        }
        catch (Exception ex)
        {
            return new GoogleVerifyResponse { Success = false, Message = $"Google verification failed: {ex.Message}" };
        }
    }

    /// <summary>
    /// The Google sign-in client IDs whose tokens we accept (not secret: each ships in the web app's code). A Google
    /// token issued to any other app is refused, or a site you once signed in to with Google could replay it here.
    /// When Google sign-in moves to a new Google Cloud project, add its client ID here.
    /// </summary>
    public static readonly string[] GoogleClientIds = { "115871226572-suvhobkbns1jaon7ge44s9097qsh9rgh.apps.googleusercontent.com" }; // FestiveGuestProd (festiveguest-production)

    private async Task<(string Email, string Name)?> FetchGoogleProfileAsync(string idToken)
    {
        using var http = _httpClientFactory.CreateClient();
        // OpenID Connect: tokeninfo verifies the JWT signature and returns identity claims
        var response = await http.GetAsync(
            $"https://oauth2.googleapis.com/tokeninfo?id_token={Uri.EscapeDataString(idToken)}");
        if (!response.IsSuccessStatusCode) return null;

        var content = await response.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(content);
        var root = doc.RootElement;

        // tokeninfo proves the token is Google's and unexpired, not that it was issued to us: check the audience.
        if (!root.TryGetProperty("aud", out var aud) || aud.ValueKind != JsonValueKind.String
            || !GoogleClientIds.Contains(aud.GetString())) return null;
        // and that Google has verified the address (tokeninfo sends "true" as a string)
        if (!root.TryGetProperty("email_verified", out var verified)
            || !(verified.ValueKind == JsonValueKind.True
                 || (verified.ValueKind == JsonValueKind.String && verified.GetString() == "true"))) return null;
        if (!root.TryGetProperty("email", out var emailProp)) return null;
        var email = emailProp.GetString()!.ToLower();
        var name = root.TryGetProperty("name", out var nameProp) ? (nameProp.GetString() ?? email) : email;
        return (email, name);
    }

    public async Task<AuthResponse> ResetPasswordAsync(ResetPasswordRequest request)
    {
        try
        {
            // Validate OTP
            var otpValid = await _emailService.ValidateOTPAsync(new ValidateOTPRequest 
            { 
                Email = request.Email, 
                OTPCode = request.OtpCode 
            });
            
            if (!otpValid.Success)
            {
                return new AuthResponse { Success = false, Message = "Invalid or expired OTP." };
            }

            // Get user by email
            var user = await _userRepository.GetUserByEmailAsync(request.Email.ToLower());
            if (user == null)
            {
                return new AuthResponse { Success = false, Message = "User not found." };
            }

            // Update password
            user.Password = HashPassword(request.NewPassword);
            await _userRepository.UpdateUserAsync(user);

            return new AuthResponse
            {
                Success = true,
                Message = "Password reset successfully."
            };
        }
        catch (Exception ex)
        {
            return new AuthResponse { Success = false, Message = $"Password reset failed: {ex.Message}" };
        }
    }

    public async Task<AuthResponse> ResetPasswordWithPhoneAsync(ResetPasswordPhoneRequest request)
    {
        try
        {
            var verified = _smsOtpService.ValidateVerificationToken(request.VerificationToken, request.Phone, "reset");
            if (verified == null)
            {
                return new AuthResponse { Success = false, Message = "Invalid or expired phone verification." };
            }

            var user = await _userRepository.GetVerifiedUserByPhoneAsync(request.Phone);
            if (user == null)
            {
                return new AuthResponse { Success = false, Message = "No account with this verified phone number. Reset your password by email instead." };
            }

            user.Password = HashPassword(request.NewPassword);
            await _userRepository.UpdateUserAsync(user);

            return new AuthResponse
            {
                Success = true,
                Message = "Password reset successfully."
            };
        }
        catch (Exception ex)
        {
            return new AuthResponse { Success = false, Message = $"Password reset failed: {ex.Message}" };
        }
    }

    public async Task<AuthResponse> ChangePasswordAsync(ChangePasswordRequest request, string userId)
    {
        try
        {
            var user = await _userRepository.GetUserByIdAsync(userId);
            if (user == null)
            {
                return new AuthResponse { Success = false, Message = "User not found." };
            }

            // Verify current password
            if (!VerifyPassword(request.CurrentPassword, user.Password))
            {
                return new AuthResponse { Success = false, Message = "Current password is incorrect." };
            }

            // Update password
            user.Password = HashPassword(request.NewPassword);
            await _userRepository.UpdateUserAsync(user);

            return new AuthResponse
            {
                Success = true,
                Message = "Password changed successfully."
            };
        }
        catch (Exception ex)
        {
            return new AuthResponse { Success = false, Message = $"Password change failed: {ex.Message}" };
        }
    }

    private string HashPassword(string password) =>
        BC.HashPassword(password, workFactor: 12);

    private bool VerifyPassword(string password, string storedHash)
    {
        if (storedHash.StartsWith("$2"))
            return BC.Verify(password, storedHash);
        // Legacy SHA256 path — rehash on next login
        using var sha256 = SHA256.Create();
        var legacyHash = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(password + "FestiveGuest2024")));
        return legacyHash == storedHash;
    }

    private bool IsValidPhone(string phone)
    {
        return phone.Length >= 10 && phone.All(char.IsDigit);
    }

    private string GenerateToken(string userId, string userName = "", string email = "", string userType = "")
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        var key = Encoding.ASCII.GetBytes(_secrets.JwtSecretKey);
        
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim("userId", userId)
        };

        if (!string.IsNullOrEmpty(userName))
        {
            claims.Add(new Claim("name", userName));
        }

        if (!string.IsNullOrEmpty(email))
        {
            claims.Add(new Claim("email", email));
        }

        if (!string.IsNullOrEmpty(userType))
        {
            claims.Add(new Claim("userType", userType));
        }
        
        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            // Admin sessions are short: a stolen admin login stops working the same day.
            Expires = userType == "Admin" ? DateTime.UtcNow.AddHours(12) : DateTime.UtcNow.AddDays(30),
            Issuer = _secrets.JwtIssuer,
            Audience = _secrets.JwtAudience,
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        };
        
        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }

    private UserDto MapToUserDto(UserEntity user)
    {
        List<HostingAreaDto>? hostingAreas = null;
        if (!string.IsNullOrEmpty(user.HostingAreas))
        {
            try
            {
                var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                hostingAreas = System.Text.Json.JsonSerializer.Deserialize<List<HostingAreaDto>>(user.HostingAreas, options);
                hostingAreas = hostingAreas?.Where(h => !string.IsNullOrEmpty(h.State) || h.Cities.Any()).ToList();
                if (hostingAreas?.Count == 0) hostingAreas = null;
            }
            catch
            {
                // Suppress parse errors — return null hosting areas
            }
        }

        var subscription = _subscriptionRepository.GetSubscriptionByUserIdAsync(user.RowKey).Result;

        // Calculate successful referrals
        int successfulReferrals = 0;
        if (!string.IsNullOrEmpty(user.ReferralCode))
        {
            var allUsers = _userRepository.GetAllUsersAsync().Result;
            successfulReferrals = allUsers.Count(u => 
                !string.IsNullOrEmpty(u.ReferredBy) && 
                u.ReferredBy.Equals(user.ReferralCode, StringComparison.OrdinalIgnoreCase) &&
                u.Status == "Active"
            );
        }

        return new UserDto
        {
            UserId = user.RowKey,
            Name = user.Name,
            Email = user.Email,
            Phone = PhoneMask.Apply(user.Phone),
            UserType = user.UserType,
            Status = user.Status,
            Location = user.Location,
            Bio = user.Bio,
            ProfileImageUrl = user.ProfileImageUrl,
            IsVerified = user.IsVerified,
            AdminVerified = user.AdminVerified,
            CreatedDate = user.CreatedDate,
            ReferralCode = user.ReferralCode,
            ReferredBy = user.ReferredBy,
            HostingAreas = hostingAreas,
            SubscriptionStatus = subscription?.IsPaidOn(DateTime.UtcNow) == true ? "paid" : "free", // "free" once PaidUntil passes
            SuccessfulReferrals = successfulReferrals,
            ReferralPoints = user.UsablePoints(DateTime.UtcNow), // lapsed points show as gone
            NotificationPreferences = NotificationPreferencesDto.Parse(user.NotificationPreferences)
        };
    }
}