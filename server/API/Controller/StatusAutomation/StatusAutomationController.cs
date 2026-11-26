using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using VRCX.Common;
using VRCX.Common.Authentication;
using VRCX.Common.Features.StatusAutomation;
using VRCX.Common.Problems;
using VRCX.Common.VrcxDb;

namespace VRCX.API.Controller.StatusAutomation;

/// <summary>
/// The account's status rules: read, save and preview. Everything is done by
/// Common/Features/StatusAutomation; the rules themselves are applied by the server on its own,
/// with no page open.
/// </summary>
[ApiController]
[Tags("Accounts")]
[ApiVersion("1")]
[Route("/{version:apiVersion}/accounts")]
[Authorize(AuthenticationSchemes = VrcxAuthSchemes.ApiToken)]
public sealed class StatusAutomationController(StatusAutomationStore rules) : VrcxControllerBase
{
    /// <summary>The account's status rules, their order and the time zone they are read in.</summary>
    /// <response code="200">The rules</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/status-automation")]
    [ProducesResponseType<StatusAutomationSettings>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetStatusAutomation([FromRoute] string accountId, CancellationToken cancellationToken) =>
        Answer(await rules.GetAsync(accountId, cancellationToken));

    /// <summary>Replaces the account's status rules. They are applied at once, and from then on whenever something they ask about changes.</summary>
    /// <response code="200">The stored rules</response>
    /// <response code="400">A rule the server does not accept; the detail says which and why</response>
    /// <response code="404">No such account</response>
    [HttpPut("{accountId}/status-automation")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<StatusAutomationSettings>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> PutStatusAutomation([FromRoute] string accountId, [FromBody] StatusAutomationSettings body, CancellationToken cancellationToken) =>
        Answer(await rules.SaveAsync(accountId, body, cancellationToken));

    /// <summary>
    /// What would apply right now and why: which rule claims which field, and what became of every
    /// other rule. With a body the rules in it are tried, unsaved; without one, the stored rules.
    /// Nothing is written and VRChat is not asked.
    /// </summary>
    /// <response code="200">The preview</response>
    /// <response code="400">A rule the server does not accept</response>
    /// <response code="404">No such account</response>
    [HttpPost("{accountId}/status-automation/preview")]
    [ProducesResponseType<StatusAutomationPreview>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> PreviewStatusAutomation([FromRoute] string accountId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] StatusAutomationSettings? body, CancellationToken cancellationToken) =>
        Answer(await rules.PreviewAsync(accountId, body, cancellationToken));
}
