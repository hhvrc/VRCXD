using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VRCX.Common;
using VRCX.Common.Authentication;
using VRCX.Common.Features.AgentUpdate;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.AgentUpdate;

/// <summary>
/// The agent builds this server carries, which the agent on the PC updates itself from while
/// VRChat is closed. The work is done by Common/Features/AgentUpdate.
/// </summary>
[ApiController]
[Tags("Agent")]
[ApiVersion("1")]
[Route("/{version:apiVersion}/agent/update")]
[Authorize(AuthenticationSchemes = VrcxAuthSchemes.ApiToken)]
public sealed class AgentUpdateController(AgentUpdates updates) : VrcxControllerBase
{
    /// <summary>
    /// The server's version and, per platform, the agent build of that version this server holds:
    /// its file, SHA-256 and ed25519 signature. No platforms when the server carries no builds.
    /// </summary>
    /// <response code="200">The manifest</response>
    [HttpGet]
    [ProducesResponseType<AgentUpdateManifest>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> Manifest(CancellationToken cancellationToken) =>
        Ok(await updates.ManifestAsync(cancellationToken));

    /// <summary>The agent build for a platform (windows-x64, linux-x64).</summary>
    /// <response code="200">The binary</response>
    /// <response code="404">This server holds no build for that platform</response>
    [HttpGet("{platform}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public IActionResult Download([FromRoute] string platform) =>
        Answer(updates.Download(platform), build => PhysicalFile(build.Path, MediaTypeNames.Application.Octet, build.FileName, enableRangeProcessing: false));
}
