using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Notifications.Webhooks;
using VRCX.Common.Services;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Accounts;

/// <summary>
/// Whether an account is still collected and, when not, what the server is doing about it: when
/// VRChat ended the session, why it is not back (<see cref="SessionLostReason"/>, null while the
/// first automatic login has not answered), how many automatic logins went to VRChat, when the next
/// is due (null when none will be made), and the last message sent to the account's webhook.
/// <see cref="LostAt"/> is null for a session that is fine and for an account that was logged out.
/// </summary>
public sealed record AccountSessionStatus(
    DateTimeOffset? LostAt, string? LostReason, int AutoLoginAttempts, DateTimeOffset? NextAutoLoginAt, WebhookDeliveryStatus? LastWebhookDelivery, int FailedWebhooks);

/// <summary>An account as the account list shows it: its session and sync state, its picture, and whether a password is saved for it.</summary>
public sealed record AccountDetails(
    string UserId, string DisplayName, string? Username, bool SessionValid, string? ApiEndpoint, string? PipelineEndpoint,
    DateTimeOffset LoggedInAt, DateTimeOffset? LastFriendSyncAt, DateTimeOffset? LastFullSyncAt, string? HomeLocation,
    string? ThumbnailImageUrl, string? IconFrame, bool HasSavedCredentials, bool SavedCredentialsNeedPrimaryPassword, AccountSessionStatus Session);

/// <summary>An account logged into this server, with how fresh its stored friends and lists are.</summary>
public sealed record AccountSummary(
    string UserId, string DisplayName, bool SessionValid, DateTimeOffset LoggedInAt, DateTimeOffset? LastFriendSyncAt, DateTimeOffset? LastFullSyncAt, AccountSessionStatus Session);

/// <summary>
/// What the feature controllers and the MCP tools ask about the accounts logged into this server.
/// The accounts endpoints themselves have not moved here yet.
/// </summary>
public sealed class AccountQueries(VrcxContext db)
{
    /// <summary>Whether the account is logged into this server: what an account-scoped endpoint answers 404 on.</summary>
    public Task<bool> ExistsAsync(string accountId, CancellationToken cancellationToken) =>
        db.Accounts.AnyAsync(a => a.UserId == accountId, cancellationToken);

    /// <summary>One account's display name, or null when it is not logged into this server.</summary>
    public Task<string?> DisplayNameAsync(string accountId, CancellationToken cancellationToken) =>
        db.Accounts.Where(a => a.UserId == accountId).Select(a => (string?)a.User.DisplayName).FirstOrDefaultAsync(cancellationToken);

    /// <summary>The accounts logged into this server, by display name and then id.</summary>
    public async Task<List<AccountSummary>> ListAsync(CancellationToken cancellationToken) =>
        (await ListDetailsAsync(cancellationToken))
            .OrderBy(a => a.DisplayName, StringComparer.Ordinal).ThenBy(a => a.UserId, StringComparer.Ordinal)
            .Select(a => new AccountSummary(a.UserId, a.DisplayName, a.SessionValid, a.LoggedInAt, a.LastFriendSyncAt, a.LastFullSyncAt, a.Session))
            .ToList();

    /// <summary>
    /// Every VRChat account that has logged into this server, with its session and sync state. The
    /// one read behind the accounts endpoint and the MCP account list.
    /// </summary>
    public async Task<List<AccountDetails>> ListDetailsAsync(CancellationToken cancellationToken)
    {
        var accounts = await db.Accounts.AsNoTracking()
            .Select(a => new
            {
                a.UserId, a.User.DisplayName, a.Username, a.SessionValid, a.ApiEndpoint, a.PipelineEndpoint, a.LoggedInAt, a.LastFriendSyncAt, a.LastFullSyncAt, a.HomeLocation,
                a.User.IconUrl, a.User.CurrentAvatarThumbnailImageUrl, a.User.CurrentAvatarImageUrl, a.User.IconFrame,
                a.SessionLostAt, a.SessionLostReason, a.AutoLoginAttempts, a.NextAutoLoginAt,
                Legacy = a.Webhooks.Where(w => w.Legacy).Select(w => new { w.LastDeliveryAt, w.LastDeliveryEvent, w.LastDeliveryOk, w.LastDeliveryResult }).FirstOrDefault(),
                Failed = a.Webhooks.Count(w => w.LastDeliveryAt != null && !w.LastDeliveryOk),
            })
            .ToListAsync(cancellationToken);
        var saved = await db.SavedCredentials.AsNoTracking().Select(c => new { c.AccountId, c.Protection }).ToDictionaryAsync(c => c.AccountId, c => c.Protection, cancellationToken);
        return accounts.Select(a => new AccountDetails(
            a.UserId, a.DisplayName, a.Username, a.SessionValid, a.ApiEndpoint, a.PipelineEndpoint, a.LoggedInAt, a.LastFriendSyncAt, a.LastFullSyncAt, a.HomeLocation,
            UserImage.Pick(a.IconUrl, a.CurrentAvatarThumbnailImageUrl, a.CurrentAvatarImageUrl), a.IconFrame,
            saved.ContainsKey(a.UserId), saved.GetValueOrDefault(a.UserId) == CredentialProtection.PrimaryPassword,
            new AccountSessionStatus(a.SessionLostAt, a.SessionLostReason, a.AutoLoginAttempts, a.NextAutoLoginAt,
                AccountWebhooks.LastDelivery(a.Legacy?.LastDeliveryAt, a.Legacy?.LastDeliveryEvent, a.Legacy?.LastDeliveryOk, a.Legacy?.LastDeliveryResult), a.Failed))).ToList();
    }
}
