using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using VRCX.API.Attributes;
using VRCX.Common.Features.Voice;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.Voice;

/// <summary>The switches and sliders of the avatar an account wears in its running game, as its PC reports them.</summary>
[Tags("Voice")]
[ApiVersion("1")]
public sealed class VoiceControlsController(VoiceControls controls) : AccountControllerBase
{
    /// <summary>The live controls. There is no avatar and no control when no PC reports any.</summary>
    [HttpGet("{accountId}/voice-controls")]
    [ExistingAccount]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<VoiceControlsSnapshot>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetVoiceControls([FromRoute] string accountId, CancellationToken cancellationToken) =>
        Ok(await controls.ReadForPageAsync(accountId, cancellationToken));

    /// <summary>Asks the PC to set controls of the avatar it reported. A later report shows whether it did.</summary>
    /// <response code="204">The change waits for the PC, for five seconds</response>
    /// <response code="400">The avatar has no such control, or it does not take the value</response>
    /// <response code="409">No PC reports controls, or another avatar is worn</response>
    [HttpPost("{accountId}/voice-controls")]
    [ExistingAccount]
    [RequestSizeLimit(65536)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> SetVoiceControls([FromRoute] string accountId, [FromBody] VoiceControlsCommand command, CancellationToken cancellationToken) =>
        Done(await controls.SendAsync(accountId, command, cancellationToken));
}
