using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using VRCX.Common.Features.Notifications.Routing;
using VRCX.Common.Problems;
using VRCX.Common.VrcxDb;

namespace VRCX.API.Controller.Settings;

// What the account is notified about and where. The server decides with these (the notification
// router), so they are stored here and not in a browser; a browser that still holds the settings
// it kept before offers them once through the import.
public sealed partial class AccountSettingsController
{
    /// <summary>
    /// The account's notification settings: a scope per channel and event kind, when each channel
    /// shows, and Do Not Disturb. <c>stored</c> is false while the account has none of its own and
    /// these are the original's defaults.
    /// </summary>
    /// <response code="200">The settings</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/notification-settings")]
    [ProducesResponseType<NotificationSettingsView>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetNotificationSettings([FromRoute] string accountId, [FromServices] NotificationSettingsStore store, CancellationToken cancellationToken) =>
        Answer(await store.GetAsync(accountId, cancellationToken));

    /// <summary>
    /// Replaces the account's notification settings. A channel or kind left out takes its default.
    /// Whether Do Not Disturb is on is changed with the do-not-disturb route, not here.
    /// </summary>
    /// <response code="200">The stored settings</response>
    /// <response code="400">An unknown channel, kind, scope or condition; the detail says which</response>
    /// <response code="404">No such account</response>
    [HttpPut("{accountId}/notification-settings")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<NotificationSettingsView>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> PutNotificationSettings([FromRoute] string accountId, [FromBody] NotificationSettings body, [FromServices] NotificationSettingsStore store, CancellationToken cancellationToken) =>
        Answer(await store.SaveAsync(accountId, body, cancellationToken));

    /// <summary>
    /// Takes the settings a browser kept in its localStorage, once: they are stored only when the
    /// account has none of its own, and the answer is what is stored either way.
    /// </summary>
    /// <response code="200">The stored settings: the imported ones, or the ones that were there</response>
    /// <response code="404">No such account</response>
    [HttpPost("{accountId}/notification-settings/import")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<NotificationSettingsView>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> ImportNotificationSettings([FromRoute] string accountId, [FromBody] NotificationSettingsImport body, [FromServices] NotificationSettingsStore store, CancellationToken cancellationToken) =>
        Answer(await store.ImportAsync(accountId, body, cancellationToken));

    /// <summary>Turns Do Not Disturb on for an hour (<c>1h</c>), three (<c>3h</c>) or until turned off (<c>untilOff</c>), or off (<c>off</c>).</summary>
    /// <response code="200">The stored settings</response>
    /// <response code="400">An unknown duration</response>
    /// <response code="404">No such account</response>
    [HttpPost("{accountId}/notification-settings/do-not-disturb")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<NotificationSettingsView>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> SetDoNotDisturb([FromRoute] string accountId, [FromBody] DoNotDisturbRequest body, [FromServices] NotificationSettingsStore store, CancellationToken cancellationToken) =>
        Answer(await store.SetDoNotDisturbAsync(accountId, body, cancellationToken));

    /// <summary>Preview the named and masked recipients of a general notification test.</summary>
    [HttpGet("{accountId}/notification-settings/test-webhooks")]
    [ProducesResponseType<NotificationRouter.TestRecipients>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> PreviewTestWebhooks([FromRoute] string accountId, [FromServices] NotificationRouter router, CancellationToken cancellationToken) =>
        Answer(await router.PreviewTestAsync(accountId, cancellationToken));

    /// <summary>
    /// The original's Send Test Notification: one notification through the account's channels as
    /// its settings have them, also while Do Not Disturb is on. The answer names the channels it went to.
    /// </summary>
    /// <response code="200">The channels it was delivered to; none when no channel's condition holds right now</response>
    /// <response code="404">No such account</response>
    [HttpPost("{accountId}/notification-settings/test")]
    [ProducesResponseType<RoutedNotification>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> TestNotification([FromRoute] string accountId, [FromServices] NotificationRouter router, CancellationToken cancellationToken, [FromQuery] string? selection = null) =>
        Answer(await router.TestAsync(accountId, cancellationToken, selection));
}
