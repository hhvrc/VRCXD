using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using VRCX.Common.Features.Notifications.Webhooks;
using VRCX.Common.Problems;

namespace VRCX.API.Controller.Settings;

// The account's outbound webhook: where the server reports a lost session with no tab open.
// The address is a secret, so it goes in and never comes out: every answer carries it masked.
public sealed partial class AccountSettingsController
{
    /// <summary>The account's webhook: whether one is saved, its format and switch, the masked address and the last delivery.</summary>
    /// <response code="200">The webhook settings</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/webhook")]
    [ProducesResponseType<AccountWebhookView>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetWebhook([FromRoute] string accountId, [FromServices] AccountWebhooks webhooks, CancellationToken cancellationToken) =>
        Answer(await webhooks.GetAsync(accountId, cancellationToken));

    /// <summary>
    /// Saves the account's webhook. A null url keeps the saved address, an empty one removes it. The
    /// address must be https, without a user name or password, and not a loopback, private,
    /// link-local or metadata address (VRCX:Webhooks:AllowPrivateAddresses lets private ones in).
    /// </summary>
    /// <response code="200">The stored settings, the address masked</response>
    /// <response code="400">The address or the format was refused</response>
    /// <response code="404">No such account</response>
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [HttpPut("{accountId}/webhook")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<AccountWebhookView>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> PutWebhook([FromRoute] string accountId, [FromBody] AccountWebhookUpdate body, [FromServices] AccountWebhooks webhooks, CancellationToken cancellationToken) =>
        Answer(await webhooks.SaveAsync(accountId, body, cancellationToken));

    /// <summary>Sends a test message to the saved address, whether or not the switch is on, and answers what came of it.</summary>
    /// <response code="200">Sent or not; see delivered and result</response>
    /// <response code="404">No such account</response>
    /// <response code="409">No address is saved</response>
    [HttpPost("{accountId}/webhook/test")]
    [ProducesResponseType<WebhookDeliveryStatus>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> TestWebhook([FromRoute] string accountId, [FromServices] AccountWebhooks webhooks, CancellationToken cancellationToken) =>
        Answer(await webhooks.TestAsync(accountId, cancellationToken));

    /// <summary>List the account’s destinations with masked addresses and delivery results.</summary>
    [HttpGet("{accountId}/webhooks")]
    [ProducesResponseType<AccountWebhookView[]>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> ListWebhooks([FromRoute] string accountId, [FromServices] AccountWebhooks webhooks, CancellationToken cancellationToken) =>
        Answer(await webhooks.ListAsync(accountId, cancellationToken));

    /// <summary>Add a named destination. An omitted enabled switch leaves it off.</summary>
    [HttpPost("{accountId}/webhooks")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<AccountWebhookView>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> CreateWebhook([FromRoute] string accountId, [FromBody] AccountWebhookUpdate body, [FromServices] AccountWebhooks webhooks, CancellationToken cancellationToken) =>
        Answer(await webhooks.SaveAsync(accountId, body, cancellationToken, legacy: false));

    /// <summary>Update one destination. Omit its address to keep the saved credential. Null eventKinds follows all account filters.</summary>
    [HttpPut("{accountId}/webhooks/{id:guid}")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<AccountWebhookView>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> UpdateWebhook([FromRoute] string accountId, [FromRoute] Guid id, [FromBody] AccountWebhookUpdate body, [FromServices] AccountWebhooks webhooks, CancellationToken cancellationToken) =>
        Answer(await webhooks.SaveAsync(accountId, body, cancellationToken, id, legacy: false));

    /// <summary>Remove this destination and discard pending notifications.</summary>
    [HttpDelete("{accountId}/webhooks/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> RemoveWebhook([FromRoute] string accountId, [FromRoute] Guid id, [FromServices] AccountWebhooks webhooks, CancellationToken cancellationToken) =>
        Done(await webhooks.DeleteAsync(accountId, id, cancellationToken));

    /// <summary>Send a synthetic test only to this destination, even when disabled.</summary>
    [HttpPost("{accountId}/webhooks/{id:guid}/test")]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status409Conflict, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<WebhookDeliveryStatus>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> TestDestination([FromRoute] string accountId, [FromRoute] Guid id, [FromServices] AccountWebhooks webhooks, CancellationToken cancellationToken) =>
        Answer(await webhooks.TestAsync(accountId, cancellationToken, id));
}
