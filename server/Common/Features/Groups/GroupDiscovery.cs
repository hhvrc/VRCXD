using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;
using Vrc = VRCX.Vrchat.Models;

namespace VRCX.Common.Features.Groups;

/// <summary>
/// The group reads somebody asked for, whose answers also say who is in a group. What they say about
/// people this server knows is stored, for Hot Worlds' Groups view and the Player List's shared
/// groups, and so is what the moderation tool did to a member. It asks VRChat for nothing of its own:
/// each is the one call the page made anyway.
/// </summary>
public sealed class GroupDiscovery(
    IDbContextFactory<VrcxContext> dbFactory, VrchatStore store, CurrentInstanceWriter instance, TimeProvider time, ILogger<GroupDiscovery> logger)
{
    /// <summary>The group as the pop-up opens it, or null when VRChat has none.</summary>
    public async Task<Vrc.Group?> GroupAsync(VrchatApiClient client, string groupId, CancellationToken cancellationToken)
    {
        var at = time.GetUtcNow();
        var group = await client.GetGroupAsync(groupId, true, cancellationToken);
        if (group is not null) await StoreAsync(groupId, db => store.StoreGroupSummaryAsync(db, group, at, CancellationToken.None));
        return group;
    }

    /// <summary>A page of the group's members.</summary>
    public async Task<IReadOnlyList<Vrc.GroupMember>> MembersAsync(
        VrchatApiClient client, string accountId, string groupId, int n, int offset, string? sort, string? roleId, CancellationToken cancellationToken)
    {
        var at = time.GetUtcNow();
        var members = await client.GetGroupMembersAsync(groupId, n, offset, sort, roleId, cancellationToken);
        await StoreMembersAsync(accountId, groupId, members, at);
        return members;
    }

    /// <summary>The group's members a name matches.</summary>
    public async Task<Vrc.GroupMemberSearchResult> SearchMembersAsync(
        VrchatApiClient client, string accountId, string groupId, string query, int n, int offset, CancellationToken cancellationToken)
    {
        var at = time.GetUtcNow();
        var found = await client.SearchGroupMembersAsync(groupId, query, n, offset, cancellationToken);
        await StoreMembersAsync(accountId, groupId, found.Results, at);
        return found;
    }

    /// <summary>One member, or null when the user is not one.</summary>
    public async Task<Vrc.GroupMember?> MemberAsync(VrchatApiClient client, string accountId, string groupId, string userId, CancellationToken cancellationToken)
    {
        var at = time.GetUtcNow();
        var member = await client.GetGroupMemberAsync(groupId, userId, cancellationToken);
        if (member is not null) await StoreMembersAsync(accountId, groupId, [member], at);
        else await StoreEndAsync(groupId, userId, db => store.EndMissingMembershipsAsync(db, accountId, userId, groupId, at, CancellationToken.None));
        return member;
    }

    /// <summary>A page of the group's bans. Nobody on it is a member any more.</summary>
    public async Task<IReadOnlyList<Vrc.GroupMember>> BansAsync(
        VrchatApiClient client, string accountId, string groupId, int n, int offset, CancellationToken cancellationToken)
    {
        var at = time.GetUtcNow();
        var bans = await client.GetGroupBansAsync(groupId, n, offset, cancellationToken);
        await StoreMembersAsync(accountId, groupId, bans.Select(Banned).ToList(), at);
        return bans;
    }

    /// <summary>Bans a user from the group.</summary>
    public async Task<Vrc.GroupMember> BanAsync(VrchatApiClient client, string accountId, string groupId, string userId, CancellationToken cancellationToken)
    {
        var banned = await client.BanGroupMemberAsync(groupId, userId, cancellationToken);
        // The time after the ban, so a member page asked for before it does not bring them back.
        await StoreMembersAsync(accountId, groupId, [Banned(banned)], time.GetUtcNow());
        return banned;
    }

    /// <summary>Removes a member from the group.</summary>
    public async Task RemoveAsync(VrchatApiClient client, string groupId, string userId, CancellationToken cancellationToken)
    {
        await client.RemoveGroupMemberAsync(groupId, userId, cancellationToken);
        var at = time.GetUtcNow();
        await StoreEndAsync(groupId, userId, db => store.EndRemovedMembershipAsync(db, groupId, userId, at, CancellationToken.None));
    }

    // SyncGroupMembersAsync reads a missing status as a member.
    private static Vrc.GroupMember Banned(Vrc.GroupMember member) => member with { MembershipStatus = Vrc.GroupMemberStatusValues.Banned };

    private Task StoreEndAsync(string groupId, string userId, Func<VrcxContext, Task<int>> end) => StoreAsync(groupId, async db =>
    {
        if (await end(db) > 0) instance.MembershipsChanged(userId);
    });

    private Task StoreMembersAsync(string accountId, string groupId, IReadOnlyList<Vrc.GroupMember> members, DateTimeOffset at) =>
        members.Count == 0 ? Task.CompletedTask : StoreAsync(groupId, async db =>
        {
            // The statement is outside the change tracker, so the open Player Lists are told here.
            if (await store.SyncGroupMembersAsync(db, accountId, groupId, members, at, CancellationToken.None) > 0)
                instance.MembershipsChanged(members.Select(m => m.UserId));
        });

    // The page shows VRChat's answer whether or not it could be stored, and closing the page does not stop it.
    private async Task StoreAsync(string groupId, Func<VrcxContext, Task> write)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            await write(db);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "What VRChat said of {Group} could not be stored", groupId);
        }
    }
}
