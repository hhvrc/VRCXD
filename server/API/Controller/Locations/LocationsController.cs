using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VRCX.Common;
using VRCX.Common.Authentication;
using VRCX.Common.Features.Locations;

namespace VRCX.API.Controller.Locations;

[ApiController]
[Tags("Locations")]
[ApiVersion("1")]
[Route("/{version:apiVersion}/locations")]
[Authorize(AuthenticationSchemes = VrcxAuthSchemes.ApiToken)]
public sealed class LocationsController(LocationQueries locations) : VrcxControllerBase
{
    /// <summary>The stored names and pictures for comma-separated world and group IDs.</summary>
    [HttpGet("labels")]
    [MapToApiVersion("1")]
    public Task<List<LocationLabel>> Labels([FromQuery] string ids, CancellationToken ct) =>
        locations.LabelsAsync(ids, ct);
}
