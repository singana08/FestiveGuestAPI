using System.Linq.Expressions;
using Azure;
using Azure.Data.Tables;
using FestiveGuestAPI.Controllers;
using FestiveGuestAPI.Models;

namespace FestiveGuestAPI.Services;

/// <summary>
/// "Delete my account" (DELETE api/user/account).
/// Gone: profile details and photos, posts (any status) and their activity, saved lists both ways, blocks both ways,
/// reviews about them, points, subscription and feedback rows.
/// Kept for the other person, shown as "Deleted member": messages and reviews they wrote, and stays.
/// Kept for safety: reports by or about them.
/// The user row stays as a nameless tombstone (Status "Deleted") so old ids still resolve; its email and phone are
/// cleared, so the person can join again. Each step is safe to repeat, so a failed run can simply be retried.
/// </summary>
public static class AccountDeletion
{
    public const string Deleted = "Deleted";
    public const string DeletedName = "Deleted member";

    public static async Task DeleteAsync(IServiceProvider services, string userId)
    {
        var tables = services.GetRequiredService<TableServiceClient>();
        var users = services.GetRequiredService<IUserRepository>();
        var user = await users.GetUserByIdAsync(userId) ?? throw new InvalidOperationException("User not found");
        TableClient T(string name) => tables.GetTableClient(name);

        // Their posts, whatever their status, and the activity counted on their trips.
        foreach (var trip in await Rows<GuestPostEntity>(T("GuestPosts"), p => p.UserId == userId))
        {
            await Remove<PostActivityEntity>(T("PostActivity"), a => a.RowKey == trip.RowKey);
            await T("GuestPosts").DeleteEntityAsync(trip.PartitionKey, trip.RowKey);
        }
        await Remove<HostPostEntity>(T("HostPosts"), p => p.UserId == userId);

        await Remove<SavedMemberEntity>(T("SavedMembers"), s => s.PartitionKey == userId || s.RowKey == userId);
        await Remove<UserBlockEntity>(T("UserBlocks"), b => b.PartitionKey == userId || b.RowKey == userId);
        await Remove<ReviewEntity>(T("Reviews"), r => r.PartitionKey == userId);
        await Remove<PointsTransactionEntity>(T("PointsTransactions"), p => p.UserId == userId);
        await Remove<SubscriptionEntity>(T("Subscriptions"), s => s.UserId == userId);
        await Remove<FeedbackEntity>(T("Feedback"), f => f.UserId == userId);
        await Remove<TableEntity>(T("PushSubscriptions"), d => d.PartitionKey == userId); // their phones and browsers

        // Open requests and upcoming stays are called off the usual way, so the other person is told (chat and email).
        // A stay already under way can't be cancelled; it stays on their record.
        var stays = services.GetRequiredService<IStayService>();
        foreach (var stay in await stays.MineAsync(userId))
            if (stay.Status is StayService.Pending or StayService.Confirmed) await stays.CancelAsync(userId, stay.Id);

        // What the other person keeps, with the name taken off.
        await Rename<ChatMessageEntity>(T("ChatMessages"), m => m.SenderId == userId, m => m.SenderName = DeletedName);
        await Rename<ReviewEntity>(T("Reviews"), r => r.ReviewerId == userId, r => r.ReviewerName = DeletedName);
        await Rename<StayEntity>(T("Stays"), s => s.RequesterId == userId || s.PartnerId == userId, s =>
        {
            if (s.RequesterId == userId) s.RequesterName = DeletedName;
            if (s.PartnerId == userId) s.PartnerName = DeletedName;
        });

        // Photos.
        var gallery = services.GetRequiredService<IGalleryService>();
        foreach (var photo in gallery.View(user)) await gallery.RemoveAsync(userId, photo.Id);
        const string profileFolder = "/profile-images/";
        if (user.ProfileImageUrl.Contains(profileFolder))
            await services.GetRequiredService<IFileUploadService>().DeleteProfileImageAsync(
                Uri.UnescapeDataString(new Uri(user.ProfileImageUrl).AbsolutePath.Split(profileFolder).Last()));

        // Last, the tombstone (re-read: removing photos saved the user).
        user = await users.GetUserByIdAsync(userId) ?? user;
        user.Name = DeletedName;
        user.Email = user.Phone = user.Password = user.Bio = user.Location = user.ProfileImageUrl = user.AcsUserId = "";
        user.ReferralCode = user.ReferredBy = user.HostingAreas = user.Gallery = "";
        user.ReferralPoints = 0;
        user.NotificationPreferences = System.Text.Json.JsonSerializer.Serialize(DTOs.NotificationPreferencesDto.None);
        user.IsVerified = user.AdminVerified = false;
        user.AdminVerifiedHow = user.AdminVerifiedNote = user.AdminVerifiedBy = "";
        user.AdminVerifiedAt = null;
        user.Status = Deleted;
        await users.UpdateUserAsync(user);
        AccountStatus.Forget(services, userId);
    }

    private static async Task<List<T>> Rows<T>(TableClient table, Expression<Func<T, bool>> where) where T : class, ITableEntity, new()
    {
        var rows = new List<T>();
        try
        {
            // ponytail: filters on non-key columns scan the table; fine at this size, index by member if tables grow large.
            await foreach (var row in table.QueryAsync(where)) rows.Add(row);
        }
        catch (RequestFailedException ex) when (ex.Status == 404) { } // the table was never created: nothing to do
        return rows;
    }

    private static async Task Remove<T>(TableClient table, Expression<Func<T, bool>> where) where T : class, ITableEntity, new()
    {
        foreach (var row in await Rows(table, where)) await table.DeleteEntityAsync(row.PartitionKey, row.RowKey);
    }

    private static async Task Rename<T>(TableClient table, Expression<Func<T, bool>> where, Action<T> change) where T : class, ITableEntity, new()
    {
        foreach (var row in await Rows(table, where))
        {
            change(row);
            await table.UpsertEntityAsync(row, TableUpdateMode.Replace);
        }
    }
}
