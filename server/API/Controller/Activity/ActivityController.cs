using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VRCX.Common;
using VRCX.Common.Authentication;
using VRCX.Common.Errors;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Features.Activity;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.Activity;

/// <summary>The period a social aggregate covers, as every endpoint here takes it in the query string.</summary>
public sealed class ActivityPeriod
{
    /// <summary>A named period: 7d, 30d, this week, last month, 2026, 2026-10, all. Default 30d.</summary>
    public string? Window { get; set; }
    /// <summary>The start as an instant, instead of a named period.</summary>
    public DateTimeOffset? From { get; set; }
    /// <summary>The end as an instant; now when only the start is given.</summary>
    public DateTimeOffset? To { get; set; }
    /// <summary>The caller's offset from UTC in minutes (local = UTC + offset), for calendar periods and local hours, weekdays and days.</summary>
    public int UtcOffsetMinutes { get; set; }
}

/// <summary>
/// The social aggregates behind the Activity page: who the account spent its time with, who it
/// sees less of, when its friends are online, and its own playtime. Everything is worked out by
/// Common/Features/Activity from what is stored; nothing here asks VRChat. The MCP tools call the
/// same queries.
/// </summary>
[ApiController]
[Tags("Accounts")]
[ApiVersion("1")]
[Route("/{version:apiVersion}/accounts")]
[Authorize(AuthenticationSchemes = VrcxAuthSchemes.ApiToken)]
public sealed class ActivityController(AccountQueries accounts, ActivityQueries queries) : VrcxControllerBase
{
    private async Task<Result<TimeWindow>> WindowAsync(string accountId, ActivityPeriod period, CancellationToken cancellationToken, string fallback = "30d")
    {
        if (!await accounts.ExistsAsync(accountId, cancellationToken)) return AccountError.AccountNotFound;
        return queries.Window(period.Window, period.From, period.To, null, period.UtcOffsetMinutes, fallback);
    }

    /// <summary>Who the account spent the most time with in instances, by time or by days.</summary>
    /// <param name="accountId"></param>
    /// <param name="period"></param>
    /// <param name="audience">friends, nonFriends or everyone (default)</param>
    /// <param name="worldId">Only time in this world</param>
    /// <param name="orderBy">time (default) or days</param>
    /// <param name="limit">Default 20, at most 200</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The ranking</response>
    /// <response code="400">The period or an argument is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/copresence")]
    [ProducesResponseType<CoPresenceResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetCoPresence([FromRoute] string accountId, [FromQuery] ActivityPeriod period, [FromQuery] string? audience = null,
        [FromQuery] string? worldId = null, [FromQuery] string? orderBy = null, [FromQuery] int limit = 0, CancellationToken cancellationToken = default)
    {
        if (ActivityQueries.ParseAudience(audience) is not { } whom) return Problem(ActivityError.BadArgument("`audience` must be friends, nonFriends or everyone."));
        return await WindowAsync(accountId, period, cancellationToken) switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.CoPresenceAsync(accountId, window, whom, worldId, string.Equals(orderBy, "days", StringComparison.OrdinalIgnoreCase), limit, cancellationToken)),
        };
    }

    /// <summary>Friends whose time together dropped against the window of the same length before.</summary>
    /// <param name="accountId"></param>
    /// <param name="period"></param>
    /// <param name="minimumPreviousMinutes">The least time together the earlier window must hold; default 60</param>
    /// <param name="limit">Default 20, at most 200</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The friends, largest drop first</response>
    /// <response code="400">The period is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/fading-friends")]
    [ProducesResponseType<FadingFriendsResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetFadingFriends([FromRoute] string accountId, [FromQuery] ActivityPeriod period,
        [FromQuery] int minimumPreviousMinutes = ActivityQueries.DefaultMinimumPreviousMinutes, [FromQuery] int limit = 0, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken) switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.FadingFriendsAsync(accountId, window, minimumPreviousMinutes, limit, cancellationToken)),
        };

    /// <summary>For each hour of the caller's week, how many friends were online in it.</summary>
    /// <param name="accountId"></param>
    /// <param name="period"></param>
    /// <param name="userIds">Only these friends, comma separated; default every friend</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The 168 hours of the week</response>
    /// <response code="400">The period is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/best-time")]
    [ProducesResponseType<BestTimeResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetBestTime([FromRoute] string accountId, [FromQuery] ActivityPeriod period, [FromQuery] string? userIds = null, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken) switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.BestTimeAsync(accountId, window,
                (userIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), cancellationToken)),
        };

    /// <summary>One friend's time online by hour and weekday of the caller's clock.</summary>
    /// <response code="200">The pattern</response>
    /// <response code="400">The period is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/users/{userId}/pattern")]
    [ProducesResponseType<FriendPatternResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetFriendPattern([FromRoute] string accountId, [FromRoute] string userId, [FromQuery] ActivityPeriod period, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken) switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.FriendPatternAsync(accountId, window, userId, cancellationToken)),
        };

    /// <summary>Who a user is most often seen with in the instances the account was in.</summary>
    /// <response code="200">The companions</response>
    /// <response code="400">The period is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/users/{userId}/companions")]
    [ProducesResponseType<CompanionsResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetCompanions([FromRoute] string accountId, [FromRoute] string userId, [FromQuery] ActivityPeriod period, [FromQuery] int limit = 0, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken, "all") switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.CompanionsAsync(accountId, window, userId, limit, cancellationToken)),
        };

    /// <summary>The account's own playtime: totals, streaks, top worlds, and time by year, month, week, weekday and hour.</summary>
    /// <param name="accountId"></param>
    /// <param name="period"></param>
    /// <param name="topWorlds">How many worlds to list; default 10</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The activity</response>
    /// <response code="400">The period is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/me")]
    [ProducesResponseType<OwnActivityResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetOwnActivity([FromRoute] string accountId, [FromQuery] ActivityPeriod period, [FromQuery] int topWorlds = 0, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken) switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.OwnActivityAsync(accountId, window, topWorlds, cancellationToken)),
        };

    /// <summary>The account's playtime per day, week, month or year.</summary>
    /// <param name="accountId"></param>
    /// <param name="period"></param>
    /// <param name="bucket">day (default), week, month or year</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The buckets with playtime, oldest first</response>
    /// <response code="400">The period or the bucket is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/me/timeline")]
    [ProducesResponseType<ActivityTimelineResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetTimeline([FromRoute] string accountId, [FromQuery] ActivityPeriod period, [FromQuery] string? bucket = null, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken) switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Answer(await queries.TimelineAsync(accountId, window, bucket, cancellationToken)),
        };

    /// <summary>The account's streaks of active days.</summary>
    /// <response code="200">The streaks</response>
    /// <response code="400">The period is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/me/streaks")]
    [ProducesResponseType<ActivityStreaksResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetStreaks([FromRoute] string accountId, [FromQuery] ActivityPeriod period, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken, "all") switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.StreaksAsync(accountId, window, cancellationToken)),
        };

    /// <summary>Invites and invite requests per user.</summary>
    /// <response code="200">The counts, most first</response>
    /// <response code="400">The period is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/invites")]
    [ProducesResponseType<InviteCountsResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetInviteCounts([FromRoute] string accountId, [FromQuery] ActivityPeriod period, [FromQuery] int limit = 0, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken) switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.InviteCountsAsync(accountId, window, limit, cancellationToken)),
        };

    /// <summary>How often each friend changed status, avatar, bio or name.</summary>
    /// <param name="accountId"></param>
    /// <param name="period"></param>
    /// <param name="userId">Only this friend</param>
    /// <param name="limit">Default 20, at most 200</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The counts, most first</response>
    /// <response code="400">The period is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/friend-changes")]
    [ProducesResponseType<FriendChangesResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetFriendChanges([FromRoute] string accountId, [FromQuery] ActivityPeriod period, [FromQuery] string? userId = null, [FromQuery] int limit = 0, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken) switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.FriendChangesAsync(accountId, window, userId, limit, cancellationToken)),
        };

    /// <summary>Finds people the account was in an instance with, by name, world, period and who else was there.</summary>
    /// <param name="accountId"></param>
    /// <param name="period">Default all time</param>
    /// <param name="name">Part of a display name, current or earlier</param>
    /// <param name="world">A wrld_ id or part of a world's name</param>
    /// <param name="withUserId">Someone who was there at the same time</param>
    /// <param name="limit">Default 20, at most 200</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The people, newest meeting first</response>
    /// <response code="400">The period is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/recall")]
    [ProducesResponseType<RecallResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetRecall([FromRoute] string accountId, [FromQuery] ActivityPeriod period, [FromQuery] string? name = null, [FromQuery] string? world = null,
        [FromQuery] string? withUserId = null, [FromQuery] int limit = 0, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken, "all") switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.RecallAsync(accountId, window, name, world, withUserId, limit, cancellationToken)),
        };

    /// <summary>Groups of friends who know each other, from the stored mutual-friend links.</summary>
    /// <response code="200">The circles, largest first</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/circles")]
    [ProducesResponseType<FriendCirclesResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetFriendCircles([FromRoute] string accountId, [FromQuery] int limit = 0, CancellationToken cancellationToken = default)
    {
        if (!await accounts.ExistsAsync(accountId, cancellationToken)) return Problem(AccountError.AccountNotFound);
        return Ok(await queries.FriendCirclesAsync(accountId, limit, cancellationToken));
    }

    /// <summary>A period in one answer: own activity, most time with, people often met, fading friends and invites.</summary>
    /// <param name="accountId"></param>
    /// <param name="period"></param>
    /// <param name="limit">Rows per list; default 10, at most 50</param>
    /// <param name="cancellationToken"></param>
    /// <response code="200">The summary</response>
    /// <response code="400">The period is not understood</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/social/summary")]
    [ProducesResponseType<PeriodSummaryResult>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetPeriodSummary([FromRoute] string accountId, [FromQuery] ActivityPeriod period, [FromQuery] int limit = 0, CancellationToken cancellationToken = default) =>
        await WindowAsync(accountId, period, cancellationToken) switch
        {
            VrcxProblem problem => Problem(problem),
            TimeWindow window => Ok(await queries.PeriodSummaryAsync(accountId, window, limit, cancellationToken)),
        };
}
