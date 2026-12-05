using Azure.Data.Tables;
using FestiveGuestAPI.Models;
using Microsoft.Extensions.Configuration;

namespace FestiveGuestAPI.Services;

/// <summary>What came of using points: an Error to show the member, or Premium's new end date.</summary>
public record RedeemResult(string? Error, DateTime? PaidUntil = null, int RemainingPoints = 0);

public interface IReferralPointsService
{
    /// <summary>A member who joined with <paramref name="referralCode"/> now has a verified phone: their inviter earns points.</summary>
    Task RewardReferrerAsync(string referralCode, string friendId);
    Task<RedeemResult> RedeemPointsForSubscriptionAsync(string userId);
    Task AdjustPointsAsync(string userId, int points, string description, string adminEmail);
    Task<List<PointsTransactionEntity>> GetPointsHistoryAsync(string userId);
}

/// <summary>
/// Invite rewards (Terms, "Invite rewards"). Points are never cash: they only buy Premium time on the member's own
/// account, 500 points for 3 months, added to the end of a plan that's running. While Premium is free for everyone
/// (the launch: setting Premium:OnSale is false) points collect but can't be used. An inviter earns 100 points for each
/// friend who joins and verifies a phone, for up to 10 friends in 30 days. Points lapse after 12 months with no
/// points coming in or going out (UserEntity.UsablePoints).
/// </summary>
public class ReferralPointsService : IReferralPointsService
{
    public const int PointsPerFriend = 100;
    public const int PointsForPremium = 500;
    public const int PremiumMonths = 3;
    public const int FriendsPer30Days = 10;

    private readonly IUserRepository _userRepository;
    private readonly ISubscriptionRepository _subscriptionRepository;
    private readonly TableClient _transactionsTableClient;
    private readonly bool _premiumOnSale;

    public ReferralPointsService(
        IUserRepository userRepository,
        ISubscriptionRepository subscriptionRepository,
        TableServiceClient tableServiceClient,
        IConfiguration config)
    {
        _userRepository = userRepository;
        _subscriptionRepository = subscriptionRepository;
        _transactionsTableClient = tableServiceClient.GetTableClient("PointsTransactions");
        _transactionsTableClient.CreateIfNotExists();
        _premiumOnSale = config.GetValue<bool>("Premium:OnSale");
    }

    public async Task RewardReferrerAsync(string referralCode, string friendId)
    {
        if (string.IsNullOrWhiteSpace(referralCode)) return;
        var referrer = await _userRepository.GetUserByReferralCodeAsync(referralCode);
        if (referrer == null || referrer.RowKey == friendId) return;

        var now = DateTime.UtcNow;
        var since = now.AddDays(-30);
        var recent = 0;
        await foreach (var _ in _transactionsTableClient.QueryAsync<PointsTransactionEntity>(
            t => t.PartitionKey == referrer.RowKey && t.Type == "earned" && t.CreatedDate >= since))
        {
            recent++;
        }
        if (recent >= FriendsPer30Days)
        {
            await LogTransactionAsync(referrer.RowKey, 0, "limit",
                $"A friend you invited joined. No points this time: the limit is {FriendsPer30Days} friends in 30 days.");
            return;
        }

        var lapsed = Lapse(referrer, now);
        referrer.ReferralPoints += PointsPerFriend;
        referrer.PointsActiveAt = now;
        await _userRepository.UpdateUserAsync(referrer);
        await LogLapsedAsync(referrer.RowKey, lapsed);
        await LogTransactionAsync(referrer.RowKey, PointsPerFriend, "earned",
            $"Earned {PointsPerFriend} points: a friend you invited joined");
    }

    public async Task<RedeemResult> RedeemPointsForSubscriptionAsync(string userId)
    {
        if (!_premiumOnSale)
            return new("Premium is free for everyone during our launch. Keep your points: you can use them once Premium starts.");

        var user = await _userRepository.GetUserByIdAsync(userId);
        if (user == null) return new("User not found.");

        var now = DateTime.UtcNow;
        var lapsed = Lapse(user, now);
        if (lapsed > 0)
        {
            await _userRepository.UpdateUserAsync(user);
            await LogLapsedAsync(userId, lapsed);
        }
        if (user.ReferralPoints < PointsForPremium)
            return new($"You need {PointsForPremium} points for {PremiumMonths} months of Premium. You have {user.ReferralPoints}.",
                RemainingPoints: user.ReferralPoints);

        var plan = await _subscriptionRepository.GetSubscriptionByUserIdAsync(userId) ?? new SubscriptionEntity { UserId = userId };
        if (plan.SubscriptionStatus == "paid" && plan.PaidUntil == null)
            return new("Your Premium has no end date, so there's nothing to add your points to.", RemainingPoints: user.ReferralPoints);

        // A running plan gets the months added to its end (a renewal); otherwise they start today.
        var from = plan.IsPaidOn(now) ? plan.PaidUntil!.Value : now;
        plan.SubscriptionStatus = "paid";
        plan.PaidUntil = from.AddMonths(PremiumMonths);
        plan.PaymentVerifiedTimestamp = now;
        plan.UpdatedByAdmin = "System (Points Redemption)";
        plan.PaymentMethod = "points";
        // The plan is saved before the points come off: a failure in between never costs the member their points.
        await _subscriptionRepository.CreateOrUpdateSubscriptionAsync(plan);

        user.ReferralPoints -= PointsForPremium;
        user.PointsActiveAt = now;
        await _userRepository.UpdateUserAsync(user);
        await LogTransactionAsync(userId, -PointsForPremium, "redeemed",
            $"Used {PointsForPremium} points for {PremiumMonths} months of Premium, until {plan.PaidUntil:d MMM yyyy}");

        return new(null, plan.PaidUntil, user.ReferralPoints);
    }

    public async Task AdjustPointsAsync(string userId, int points, string description, string adminEmail)
    {
        var user = await _userRepository.GetUserByIdAsync(userId);
        if (user == null) return;

        user.ReferralPoints += points;
        if (user.ReferralPoints < 0) user.ReferralPoints = 0;
        user.PointsActiveAt = DateTime.UtcNow;

        await _userRepository.UpdateUserAsync(user);

        await LogTransactionAsync(userId, points, "admin_adjustment",
            $"{description} (by {adminEmail})");
    }

    public async Task<List<PointsTransactionEntity>> GetPointsHistoryAsync(string userId)
    {
        var transactions = new List<PointsTransactionEntity>();
        await foreach (var transaction in _transactionsTableClient.QueryAsync<PointsTransactionEntity>(
            t => t.PartitionKey == userId))
        {
            transactions.Add(transaction);
        }
        return transactions.OrderByDescending(t => t.CreatedDate).ToList();
    }

    /// <summary>Clears points that have lapsed (the caller saves the member); returns how many.</summary>
    private static int Lapse(UserEntity user, DateTime now)
    {
        if (user.ReferralPoints <= 0 || user.UsablePoints(now) > 0) return 0;
        var lapsed = user.ReferralPoints;
        user.ReferralPoints = 0;
        return lapsed;
    }

    private Task LogLapsedAsync(string userId, int lapsed) => lapsed <= 0
        ? Task.CompletedTask
        : LogTransactionAsync(userId, -lapsed, "lapsed",
            $"{lapsed} points lapsed after {UserEntity.PointsLapseMonths} months with no points activity");

    private async Task LogTransactionAsync(string userId, int points, string type, string description)
    {
        var transaction = new PointsTransactionEntity
        {
            PartitionKey = userId,
            RowKey = Guid.NewGuid().ToString(),
            UserId = userId,
            Points = points,
            Type = type,
            Description = description,
            CreatedDate = DateTime.UtcNow
        };

        await _transactionsTableClient.AddEntityAsync(transaction);
    }
}
