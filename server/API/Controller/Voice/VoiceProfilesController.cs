using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using VRCX.API.Attributes;
using VRCX.Common.Features.Voice;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.Voice;

/// <summary>Portable voice commands for one account. The PC chooses whether to listen.</summary>
[Tags("Voice")]
[ApiVersion("1")]
public sealed class VoiceProfilesController(VoiceProfiles profiles) : AccountControllerBase
{
    /// <summary>Read the current profile. Revision zero means no profile has been saved.</summary>
    [HttpGet("{accountId}/voice-profile")]
    [ExistingAccount]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<VoiceProfile>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetVoiceProfile([FromRoute] string accountId, [FromQuery] bool includeMatches, [FromQuery] bool includeControls, CancellationToken ct) =>
        Answer(await profiles.ReadAsync(accountId, includeMatches, includeControls, ct));

    /// <summary>Save commands against the last revision read. Reopen after a conflict.</summary>
    [HttpPost("{accountId}/voice-profile")]
    [ExistingAccount]
    [RequestSizeLimit(524288)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<VoiceProfile>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> SaveVoiceProfile([FromRoute] string accountId, [FromBody] VoiceProfile profile, CancellationToken ct) =>
        Answer(await profiles.SaveAsync(accountId, profile, ct));
}
