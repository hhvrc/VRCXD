using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Groups;

/// <summary>Storing groups the endpoints come across on VRChat, so they are fetched once.</summary>
public sealed class GroupStore(VrcxContext db, VrchatStore store)
{
    /// <summary>How many unknown groups are read from VRChat at once.</summary>
    public const int FetchConcurrency = 3;

    /// <summary>
    /// The stored groups with these ids. One this server has never seen, or knows only by its id, is
    /// read through <paramref name="fetch"/> once and kept, as the original does; one VRChat does not
    /// have is left out.
    /// </summary>
    public async Task<Dictionary<string, Group>> KnownOrFetchAsync(
        IReadOnlyCollection<string> groupIds, Func<string, Task<VRCX.Vrchat.Models.Group?>> fetch, CancellationToken cancellationToken)
    {
        var groups = await db.Groups.AsNoTracking().Where(g => groupIds.Contains(g.Id) && !g.IsStub).ToDictionaryAsync(g => g.Id, cancellationToken);
        var missing = groupIds.Where(id => !groups.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToList();
        if (missing.Count == 0) return groups;

        // Still one GET groups/{id} for each, but a few at a time instead of one after another: the
        // reads are not paced (VrchatRatePolicy.Upstream). Only the VRChat reads overlap; the context
        // is not thread-safe, so the rows are written after, in the order asked for.
        var fetched = new VRCX.Vrchat.Models.Group?[missing.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, missing.Count),
            new ParallelOptions { MaxDegreeOfParallelism = FetchConcurrency, CancellationToken = cancellationToken },
            async (i, _) => fetched[i] = await fetch(missing[i]));

        var now = DateTimeOffset.UtcNow;
        await VrchatStore.PreloadGroupsAsync(db, missing, cancellationToken);
        await VrchatStore.PreloadUsersAsync(db, fetched.Select(g => g?.OwnerId), cancellationToken);
        foreach (var member in fetched.Select(g => g?.MyMember?.UserId).OfType<string>().Distinct(StringComparer.Ordinal))
            await VrchatStore.PreloadMembershipsAsync(db, member, missing, cancellationToken);
        for (var i = 0; i < missing.Count; i++)
        {
            if (fetched[i] is not { } api) continue;
            groups[missing[i]] = await store.UpsertGroupAsync(db, api, now, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        return groups;
    }
}
