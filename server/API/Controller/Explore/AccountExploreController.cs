using System.Net.Mime;
using System.Text.Json;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VRCX.Common.Authentication;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.Explore;

/// <summary>
/// The Explore Instances page: VRChat's discover shelves and what each holds, read live with the
/// account's own session and handed back as VRChat sent them, the way the original's
/// <c>useExploreInstances</c> reads them. Nothing is kept here, and no instance, world or friend
/// is asked about on the side: a shelf's page already carries what a card shows.
/// </summary>
[ApiController]
[Tags("Accounts")]
[ApiVersion("1")]
[Route("/{version:apiVersion}/accounts")]
[Authorize(AuthenticationSchemes = VrcxAuthSchemes.ApiToken)]
public sealed class AccountExploreController(AccountSessionRunner runner) : AccountForwardController(runner)
{
    // The original's getInfoPushContent asks for 5 results in English unless told otherwise, and
    // nothing there ever names another language.
    private const int DefaultPageSize = 5;
    private const string LanguageCode = "en";

    /// <summary>VRChat's discover shelves: info push items of every kind, enabled or not, in VRChat's order.</summary>
    /// <param name="accountId">The account</param>
    /// <param name="cancellationToken">Cancelled with the request</param>
    /// <response code="200">The items as VRChat sent them</response>
    /// <response code="409">No live session</response>
    [HttpGet("{accountId}/explore/shelves")]
    [ProducesResponseType<JsonElement>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status502BadGateway, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public Task<IActionResult> ListShelves([FromRoute] string accountId, CancellationToken cancellationToken) =>
        ReadLiveAsync(accountId, client => client.GetDiscoverShelvesAsync(cancellationToken));

    /// <summary>One page of a shelf: its instances or calendar events, and the cursor of the next page when there is one.</summary>
    /// <param name="accountId">The account</param>
    /// <param name="shelfId">The shelf's info push id</param>
    /// <param name="n">How many results; 5 when left out, as the original asks</param>
    /// <param name="nextCursor">The cursor the page before gave, for the page after it</param>
    /// <param name="cancellationToken">Cancelled with the request</param>
    /// <response code="200">The page as VRChat sent it</response>
    /// <response code="409">No live session</response>
    [HttpGet("{accountId}/explore/shelves/{shelfId}/content")]
    [ProducesResponseType<JsonElement>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status502BadGateway, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public Task<IActionResult> GetShelfContent([FromRoute] string accountId, [FromRoute] string shelfId, [FromQuery] int? n, [FromQuery] string? nextCursor, CancellationToken cancellationToken) =>
        ReadLiveAsync(accountId, client => client.GetInfoPushContentAsync(shelfId, n is > 0 ? n.Value : DefaultPageSize, LanguageCode, nextCursor, cancellationToken));
}
