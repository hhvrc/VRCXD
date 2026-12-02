using VRCX.Common.Problems;
using VRCX.Common.Errors;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Services;
using VRCX.Common.Services.Sync;

namespace VRCX.Common.Features.Content;

/// <summary>
/// The refresh=true half of the get-by-id endpoints: fetch a user, world, avatar, group or
/// instance from VRChat and store it, before the stored row is read. The fetch goes through the
/// asked-for account's session when it has one, else any live one. Users, worlds, groups and
/// instances are fetched at most once per <see cref="VrchatReadCache.RefreshMinAge"/> per account
/// and target; a refresh asked for sooner does nothing and still succeeds. A method returns null
/// when it worked (or was not due), else the problem to answer with; a session VRChat no longer
/// accepts is marked invalid on the way, as for everything else the runner runs.
/// </summary>
public sealed class ContentRefresh(AccountSessionRunner runner, IAccountSyncService sync, VrchatReadCache cache)
{
    public Task<VrcxProblem?> UserAsync(string? account, string userId, CancellationToken ct) =>
        RefreshAsync(account, "refresh-user", userId, async via =>
        {
            // The dialog's refresh reads its tabs again too. Forgotten first: the refresh keeps the
            // profile it fetches for the profile tab (AccountSyncService.RefreshProfileAsync).
            cache.ForgetUserDialog(via, userId);
            await sync.RefreshUserAsync(via, userId, ct);
        }, ct);

    public Task<VrcxProblem?> WorldAsync(string? account, string worldId, CancellationToken ct) =>
        RefreshAsync(account, "refresh-world", worldId, via => sync.RefreshWorldAsync(via, worldId, ct), ct);

    /// <summary>An avatar is fetched every time it is asked for: its endpoint has no minimum gap.</summary>
    public Task<VrcxProblem?> AvatarAsync(string? account, string avatarId, CancellationToken ct) =>
        RefreshAsync(account, null, avatarId, via => sync.RefreshAvatarAsync(via, avatarId, ct), ct);

    public Task<VrcxProblem?> GroupAsync(string? account, string groupId, CancellationToken ct) =>
        RefreshAsync(account, "refresh-group", groupId, via => sync.RefreshGroupAsync(via, groupId, ct), ct);

    /// <param name="account">The account to fetch with, when it has a session.</param>
    /// <param name="location">The instance's own location tag (VrchatLocation.InstanceLocation).</param>
    /// <param name="ct"></param>
    public Task<VrcxProblem?> InstanceAsync(string? account, string location, CancellationToken ct) =>
        RefreshAsync(account, "refresh-instance", location, via => sync.RefreshInstanceAsync(via, location, ct), ct);

    private async Task<VrcxProblem?> RefreshAsync(string? account, string? throttle, string target, Func<string, Task> refresh, CancellationToken ct)
    {
        var via = runner.PickAccount(account);
        if (via is null) return AccountError.NoAccounts;
        return await runner.RunAsAsync(via, async () =>
        {
            if (throttle is null) await refresh(via);
            else await cache.ThrottleAsync(VrchatReadCache.Key(via, throttle, target), VrchatReadCache.RefreshMinAge, () => refresh(via));
        }, ct);
    }
}
