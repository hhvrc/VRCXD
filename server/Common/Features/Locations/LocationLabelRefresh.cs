using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Locations;

/// <summary>
/// The refresh=true half of the labels endpoint: the worlds and groups of a page this server has
/// never seen, read from VRChat and stored together. Each used to be a refresh of its own from the
/// browser, which queued behind the browser's few connections and answered a name with everything
/// stored about the group, its whole roster included.
/// </summary>
public sealed class LocationLabelRefresh(
    LocationQueries locations,
    AccountSessionRunner runner,
    IDbContextFactory<VrcxContext> dbFactory,
    VrchatStore store,
    TimeProvider time)
{
    /// <summary>The most ids one request reads from VRChat: the page the web client asks for.</summary>
    public const int MaxIds = 50;

    /// <summary>
    /// How many VRChat reads are under way at once: as many as the browser had when it asked for each
    /// id itself (six connections to one server), so VRChat is asked no faster than before.
    /// </summary>
    public const int FetchConcurrency = 6;

    /// <summary>
    /// The labels, after one GET worlds/{id} or groups/{id} for each id with no full row. An id VRChat
    /// refuses or does not have is left out and does not fail the others.
    /// </summary>
    public async Task<Result<List<LocationLabel>>> LabelsAsync(string? account, string ids, CancellationToken ct)
    {
        var keys = LocationQueries.Ids(ids).Distinct(StringComparer.Ordinal).Take(MaxIds).ToList();
        List<string> missing;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var known = await db.Worlds.Where(w => keys.Contains(w.Id) && !w.IsStub).Select(w => w.Id)
                .Concat(db.Groups.Where(g => keys.Contains(g.Id) && !g.IsStub).Select(g => g.Id))
                .ToListAsync(ct);
            missing = keys.Except(known, StringComparer.Ordinal).ToList();
        }
        if (missing.Count > 0)
        {
            var via = runner.PickAccount(account);
            if (via is null) return AccountError.NoAccounts;
            if (await runner.RunAsync(via, client => FetchAsync(client, missing, ct), ct) is { } problem) return problem;
        }
        return await locations.LabelsAsync(ids, ct);
    }

    private async Task FetchAsync(VrchatApiClient client, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var worlds = new VRCX.Vrchat.Models.World?[ids.Count];
        var groups = new VRCX.Vrchat.Models.Group?[ids.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, ids.Count),
            new ParallelOptions { MaxDegreeOfParallelism = FetchConcurrency, CancellationToken = ct },
            async (i, _) =>
            {
                try
                {
                    if (ids[i].StartsWith("grp_", StringComparison.Ordinal)) groups[i] = await client.GetGroupAsync(ids[i], true, ct);
                    else worlds[i] = await client.GetWorldAsync(ids[i], ct);
                }
                catch (VrchatApiException ex) when (ex is not VrchatUnauthorizedException)
                {
                    // Refused for this id alone (a private group): the page keeps showing its id.
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    // No answer for this one; the names that did come are still stored and shown.
                }
            });

        var foundWorlds = worlds.OfType<VRCX.Vrchat.Models.World>().ToList();
        var foundGroups = groups.OfType<VRCX.Vrchat.Models.Group>().ToList();
        if (foundWorlds.Count == 0 && foundGroups.Count == 0) return;
        try
        {
            await StoreAsync(foundWorlds, foundGroups, ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is
            Npgsql.PostgresException { SqlState: "23505" } or
            Microsoft.Data.Sqlite.SqliteException { SqliteExtendedErrorCode: 1555 or 2067 })
        {
            // Another page or the pipeline stored one of them meanwhile. Read again, the rows are
            // there and are updated, so one id does not cost the others their names.
            await StoreAsync(foundWorlds, foundGroups, ct);
        }
    }

    private async Task StoreAsync(IReadOnlyList<VRCX.Vrchat.Models.World> worlds, IReadOnlyList<VRCX.Vrchat.Models.Group> groups, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Loaded first, so the upserts need no query each however many ids there are.
        await VrchatStore.PreloadWorldsAsync(db, worlds.Select(w => w.Id), ct);
        await VrchatStore.PreloadGroupsAsync(db, groups.Select(g => g.Id), ct);
        await VrchatStore.PreloadUsersAsync(db, worlds.Select(w => w.AuthorId).Concat(groups.Select(g => g.OwnerId)).Concat(groups.Select(g => g.MyMember?.UserId)), ct);
        await VrchatStore.PreloadGroupRolesAsync(db, groups.SelectMany(g => (g.Roles?.Select(r => r.Id) ?? []).Concat(g.MyMember?.RoleIds ?? [])), ct);
        // myMember is the asking account's own, so this is one user.
        foreach (var member in groups.Where(g => g.MyMember?.UserId is not null).GroupBy(g => g.MyMember!.UserId!, StringComparer.Ordinal))
            await VrchatStore.PreloadMembershipsAsync(db, member.Key, member.Select(g => g.Id), ct);
        foreach (var world in worlds) await store.UpsertWorldAsync(db, world, now, ct);
        foreach (var group in groups) await store.UpsertGroupAsync(db, group, now, ct);
        await db.SaveChangesAsync(ct);
    }
}
