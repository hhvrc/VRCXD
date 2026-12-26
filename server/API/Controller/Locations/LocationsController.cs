using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VRCX.API.Attributes;
using VRCX.Common;
using VRCX.Common.Authentication;
using VRCX.Common.Features.Locations;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.Locations;

[ApiController]
[Tags("Locations")]
[ApiVersion("1")]
[Route("/{version:apiVersion}/locations")]
[Authorize(AuthenticationSchemes = VrcxAuthSchemes.ApiToken)]
public sealed class LocationsController(LocationQueries locations, LocationLabelRefresh fetch) : VrcxControllerBase
{
    /// <summary>
    /// The stored names and pictures for comma-separated world and group IDs. With refresh=true, the
    /// ones never fetched (among the first 50) are read from VRChat first; an ID it does not have is left out.
    /// </summary>
    /// <response code="200">The labels, in no particular order</response>
    /// <response code="409">refresh=true but no account is logged in</response>
    /// <response code="502">VRChat refused</response>
    [HttpGet("labels")]
    [ProducesResponseType<List<LocationLabel>>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesVrchatProblems]
    [MapToApiVersion("1")]
    public async Task<IActionResult> Labels([FromQuery] string ids, [FromQuery] bool refresh, [FromQuery] string? account, CancellationToken ct) =>
        refresh ? Answer(await fetch.LabelsAsync(account, ids, ct)) : Ok(await locations.LabelsAsync(ids, ct));
}
