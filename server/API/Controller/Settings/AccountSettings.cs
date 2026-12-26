using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Problems;
using VRCX.Common.Features.Feed;
using VRCX.Common.VrcxDb;

namespace VRCX.API.Controller.Settings;

// The per-account app settings the original kept in its config: what the server should ask
// the desktop app to do with screenshots and a quitting game, and what to log.
public sealed record YouTubeKeyTestBody(string? ApiKey);
public sealed record YouTubeKeyTestResponse(bool Valid);

public sealed record StatusPresetBody(string Status, string StatusDescription, bool Remove = false) : IValidatableObject
{
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Status is not ("active" or "join me" or "ask me" or "busy" or "offline"))
            yield return new ValidationResult("Choose a valid status.", [nameof(Status)]);
        if (StatusDescription is null || StatusDescription.Length > 32 || StatusDescription.Any(char.IsControl))
            yield return new ValidationResult("Use up to 32 characters.", [nameof(StatusDescription)]);
    }
}

public sealed partial class AccountSettingsController
{
    /// <summary>The account's saved status and description pairs.</summary>
    [HttpGet("{accountId}/settings/status-presets")]
    [ProducesResponseType<StatusPreset[]>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetPresets([FromRoute] string accountId, CancellationToken ct) =>
        Answer(await settings.PresetsAsync(accountId, ct));

    /// <summary>Add or remove one preset without changing the account's live status.</summary>
    [HttpPut("{accountId}/settings/status-presets")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<PresetChange>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> ChangePreset([FromRoute] string accountId, [FromBody] StatusPresetBody body, CancellationToken ct) =>
        Answer(await settings.ChangePresetAsync(accountId, new StatusPreset(body.Status, body.StatusDescription), body.Remove, ct));

    /// <summary>The account's app settings.</summary>
    /// <response code="200">The settings</response>
    /// <response code="404">No such account</response>
    [HttpGet("{accountId}/settings")]
    [ProducesResponseType<AccountSettings>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetSettings([FromRoute] string accountId, CancellationToken cancellationToken) =>
        Answer(await settings.GetAsync(accountId, cancellationToken));

    /// <summary>Whether YouTube accepts a key, as the original's YouTube API dialog test (upstream PR 1450). Nothing is stored.</summary>
    /// <response code="200">Whether YouTube accepted the key</response>
    [HttpPost("{accountId}/settings/youtube-key-test")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType<YouTubeKeyTestResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> TestYouTubeKey([FromRoute] string accountId, [FromBody] YouTubeKeyTestBody body, CancellationToken cancellationToken) =>
        Ok(new YouTubeKeyTestResponse(await settings.YouTubeKeyWorksAsync(body.ApiKey, cancellationToken)));

    /// <summary>Replaces the account's app settings. Takes effect on the next log line the desktop app ships.</summary>
    /// <response code="200">The stored settings</response>
    /// <response code="400">The safe avatar is not an avatar id</response>
    /// <response code="404">No such account</response>
    [HttpPut("{accountId}/settings")]
    [ProducesResponseType<AccountSettings>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status404NotFound, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> PutSettings([FromRoute] string accountId, [FromBody] AccountSettings body, CancellationToken cancellationToken) =>
        Answer(await settings.SaveAsync(accountId, body, cancellationToken));
}
