using System.ComponentModel;
using ModelContextProtocol.Server;
using ModelContextProtocol;
using VRCX.Common.Features.Activity;
using VRCX.Common.Features.Locations;
using VRCX.Common.Features.Charts;
using VRCX.Common.Features.Feed;
using VRCX.Common.VrcxDb;

namespace VRCX.API.Mcp;

/// <summary>A feed row. Which fields are set depends on Type.</summary>
public sealed record McpFeedRow(
    string Type, DateTimeOffset At, string UserId, string DisplayName,
    McpLocation? Location = null, McpLocation? PreviousLocation = null, long? TimeMs = null,
    string? Status = null, string? StatusDescription = null, string? PreviousStatus = null, string? PreviousStatusDescription = null,
    string? Bio = null, string? PreviousBio = null, string? AvatarName = null, string? PreviousAvatarName = null);

/// <summary>
/// One page of the feed. More rows exist when <see cref="Truncated"/>: ask again with the same
/// arguments and <c>cursor</c> = <see cref="NextCursor"/>, which costs the same however deep the
/// page is; <c>offset</c> = <see cref="NextOffset"/> still works for a search begun with offset.
/// </summary>
public sealed record McpFeedPage(
    McpAccount Account, IReadOnlyList<McpFeedRow> Items, int Offset, bool Truncated, int? NextOffset, string? NextCursor,
    McpResolvedUser? ResolvedUser = null, McpDisambiguation? NeedsDisambiguation = null);

public sealed record McpHotWorld(string WorldId, string WorldName, int UniqueFriends, int VisitCount, DateTimeOffset LastVisited, string Trend);

public sealed record McpHotWorlds(McpAccount Account, int Days, IReadOnlyList<McpHotWorld> Worlds);

[McpServerToolType]
public sealed class FeedTools(McpAccountResolver accounts, McpUserResolver resolver, IFeedService feed, IChartsService charts, LocationQueries locations, ActivityQueries activity)
{
    [McpServerTool(Name = "search_feed", Title = "Search the feed", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        The account's friend feed, newest first: GPS (a friend moved to another instance; timeMs is
        how long they were in the previous one), Online, Offline (timeMs: how long they were at the
        last location), Status, Bio and Avatar changes. Answers "where was X last night", "when did X
        come online", "who changed status". search matches names, world and group names, status
        and bio text and avatar names; a wrld_ or grp_ id searches locations. Only covers what the
        server observed while it was running and connected to VRChat: a gap means nothing was
        observed, not that nothing happened. Friends whose location VRChat hides show as private.
        A search has to be bounded: give `user`, or a lower time bound (`timeWindow` such as 7d, or
        `from`), or allHistory=true to read the whole history on purpose. For more rows pass the
        same arguments with cursor = nextCursor. For counts over a period (who changed avatar the
        most, who was online when) use get_friend_changes or get_best_time_to_play instead of
        paging through this.
        """)]
    public async Task<McpFeedPage> SearchFeed(
        [Description("usr_ id or display name of the logged-in account; optional when only one account exists.")] string? account = null,
        [Description("Only these types, comma separated: GPS, Online, Offline, Status, Bio, Avatar. Default all.")] string? types = null,
        [Description("Text to search for (case-insensitive), or a wrld_/grp_ id.")] string? search = null,
        [Description("Only the account's favorite friends.")] bool favoritesOnly = false,
        [Description("Only rows at or after this instant (ISO 8601).")] DateTimeOffset? from = null,
        [Description("Only rows at or before this instant (ISO 8601).")] DateTimeOffset? to = null,
        [Description("Rows to return, 1-200 (default 50).")] int limit = McpPaging.DefaultLimit,
        [Description("Rows to skip, from a previous result's nextOffset. Prefer cursor: every page by offset re-reads the pages before it.")] int offset = 0,
        [Description("Only this friend's rows. " + McpArgs.User)] string? user = null,
        [Description(McpArgs.TimeWindow)] string? timeWindow = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        [Description("Continue after the last row of a previous result: its nextCursor. Pass the other arguments unchanged.")] string? cursor = null,
        [Description("Search the whole history with no user and no lower time bound. Say so on purpose; the default is false.")] bool allHistory = false,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        offset = McpPaging.Offset(offset);
        limit = McpPaging.Limit(limit);
        var window = McpArgs.GivenWindow(activity, timeWindow, from, to, utcOffsetMinutes);
        // A window made of `to` alone has no lower bound; neither has no window at all.
        var bounded = from is not null || !string.IsNullOrWhiteSpace(timeWindow);
        if (!bounded && string.IsNullOrWhiteSpace(user) && !allHistory)
            throw new McpException("This search has no bound and would read the whole feed history. Give `user`, or a lower time bound (`timeWindow` such as 7d or last month, or `from`), or allHistory=true to search everything on purpose.");
        FeedCursor? after = null;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            after = FeedCursor.Parse(cursor) ?? throw new McpException("`cursor` must be the nextCursor of a previous search_feed result.");
            if (offset > 0) throw new McpException("Give `cursor` or `offset`, not both.");
        }
        McpResolvedUser? only = null;
        if (!string.IsNullOrWhiteSpace(user))
        {
            var target = await resolver.ResolveAsync(who.Id, user, "user", cancellationToken);
            if (target.User is null) return new McpFeedPage(who, [], offset, false, null, null, NeedsDisambiguation: target.NeedsDisambiguation);
            only = target.User;
        }
        var typeList = (types ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => FeedService.AllTypes.FirstOrDefault(a => string.Equals(a, t, StringComparison.OrdinalIgnoreCase)))
            .OfType<string>().ToArray();
        // The feed reads its newest rows per source. After a cursor one page and a row is enough; by
        // offset every row up to the end of this page has to be read again.
        var rows = await feed.QueryAsync(who.Id, new FeedQuery
        {
            Types = typeList, Search = search ?? "", Vip = favoritesOnly, From = window?.From ?? from, To = window?.To ?? to,
            UserId = only?.UserId, After = after, Limit = offset + limit + 1,
        }, cancellationToken);
        var page = McpPaging.Page(who, rows, offset, limit);
        var name = await McpLocations.NamerAsync(locations, page.Items.SelectMany(r => new[] { r.Location, r.PreviousLocation }), cancellationToken);
        return new McpFeedPage(who, page.Items.Select(r => new McpFeedRow(
            r.Type, r.CreatedAt, r.UserId, r.DisplayName,
            Location: name(r.Location) is { } l ? l with { WorldName = l.WorldName ?? r.WorldName, GroupName = l.GroupName ?? r.GroupName } : null,
            PreviousLocation: name(r.PreviousLocation) is { } p ? p with { WorldName = p.WorldName ?? r.PreviousWorldName } : null,
            TimeMs: r.Time,
            Status: r.Status, StatusDescription: r.StatusDescription, PreviousStatus: r.PreviousStatus, PreviousStatusDescription: r.PreviousStatusDescription,
            Bio: r.Bio, PreviousBio: r.PreviousBio, AvatarName: r.AvatarName, PreviousAvatarName: r.PreviousAvatarName)).ToList(),
            page.Offset, page.Truncated, after is null ? page.NextOffset : null, page.Truncated ? FeedCursor.Of(page.Items[^1]).Text : null, only);
    }

    [McpServerTool(Name = "get_hot_worlds", Title = "Hot worlds", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("""
        Worlds the account's friends moved into most over the last days, ranked by how many
        different friends went there, then by visits. trend compares unique friends in the second
        half of the period with the first: rising, cooling or stable. Counted from the friend moves
        the server observed while it was running.
        """)]
    public async Task<McpHotWorlds> GetHotWorlds(
        [Description("usr_ id or display name of the logged-in account; optional when only one account exists.")] string? account = null,
        [Description("How many days back to look, 1-365 (default 30).")] int days = 30,
        [Description("Worlds to return, 1-200 (default 20).")] int limit = 20,
        [Description("The period instead of days, when it ends now: 7d, 30d, 2w, today, this week, this month, this year. Calendar periods follow utcOffsetMinutes.")] string? timeWindow = null,
        [Description(McpArgs.UtcOffset)] int utcOffsetMinutes = 0,
        CancellationToken cancellationToken = default)
    {
        var who = await accounts.ResolveAsync(account, cancellationToken);
        if (McpArgs.GivenWindow(activity, timeWindow, null, null, utcOffsetMinutes) is { } window)
        {
            // Hot worlds are counted back from now; a period that ended in the past has no answer here.
            if (window.To < activity.Now.AddMinutes(-1))
                throw new McpException("get_hot_worlds counts back from now: give a period that ends now (7d, 30d, this week, this month), or `days`.");
            days = (int)Math.Ceiling(window.Length.TotalDays);
        }
        days = Math.Clamp(days, 1, 365);
        var worlds = await charts.GetHotWorldsAsync(who.Id, days, McpPaging.Limit(limit), cancellationToken);
        return new McpHotWorlds(who, days, worlds.Select(w => new McpHotWorld(w.WorldId, w.WorldName, w.UniqueFriends, w.VisitCount, w.LastVisited, w.Trend)).ToList());
    }
}
