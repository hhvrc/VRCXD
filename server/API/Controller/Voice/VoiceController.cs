using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VRCX.Common;
using VRCX.Common.Authentication;
using VRCX.Common.Features.Voice;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.Voice;

/// <summary>
/// Commands spoken at a PC that runs VRChat. No audio reaches this server: it is told the action.
/// The work is done by Common/Features/Voice.
/// </summary>
[ApiController]
[Tags("Voice")]
[ApiVersion("1")]
[Route("/{version:apiVersion}/voice/{clientId}")]
[Authorize(AuthenticationSchemes = VrcxAuthSchemes.ApiToken)]
public sealed class VoiceController(VoiceCommands voice, VoiceControls controls) : VrcxControllerBase
{
    /// <summary>
    /// What a command spoken at this PC would act on. Read it when the command is spoken and send its
    /// session back with the command.
    /// </summary>
    /// <response code="200">The account, its avatars and the session</response>
    /// <response code="409">The PC is not connected, or does not run exactly one VRChat client that is signed in and in an instance</response>
    [HttpGet("context")]
    [ProducesResponseType<VoiceContext>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetContext([FromRoute] string clientId, CancellationToken cancellationToken) =>
        Answer(await voice.ContextAsync(clientId, cancellationToken));

    /// <summary>
    /// Carries out one spoken command: <c>wear</c> an avatar, say <c>whoJoined</c> the instance last,
    /// or turn VRCXD's own Do Not Disturb on (<c>dndOn</c>) or off (<c>dndOff</c>).
    /// </summary>
    /// <response code="200">What to say back</response>
    /// <response code="400">An unknown action, or wear without an avatar</response>
    /// <response code="403">Only the safe avatar may be worn in this instance</response>
    /// <response code="409">The session is no longer the PC's, the command id was used before, or the account has no live VRChat session</response>
    /// <response code="502">VRChat refused</response>
    [HttpPost("command")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<VoiceCommandResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status403Forbidden, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status502BadGateway, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> RunCommand([FromRoute] string clientId, [FromBody] VoiceCommandRequest body, CancellationToken cancellationToken) =>
        Answer(await voice.RunAsync(clientId, body, cancellationToken));

    /// <summary>
    /// Reports the worn avatar's controls and takes the change a page asked for, if one waits. The agent
    /// sends this while it lets VRCXD show and change them: about once a second while <c>active</c> says a
    /// page asked for them in the last 15 seconds, else every four seconds. Nothing is stored.
    /// </summary>
    /// <response code="200">The change to make, given out only this once, or a null command</response>
    /// <response code="400">The report is malformed or too long</response>
    /// <response code="409">The session is no longer the PC's, or the PC has none</response>
    [HttpPost("controls")]
    [RequestSizeLimit(1048576)]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<VoiceControlsPickup>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> ReportControls([FromRoute] string clientId, [FromBody] VoiceControlsReport body, CancellationToken cancellationToken) =>
        Answer(await controls.ReportAsync(clientId, body, cancellationToken));
}
