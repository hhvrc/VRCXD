using System.ComponentModel.DataAnnotations;
using System.Net.Mime;
using Asp.Versioning;
using Microsoft.AspNetCore.Mvc;
using VRCX.API.Attributes;
using VRCX.Common.Problems;
using VRCX.API.Models.Response;
using VRCX.Common.Errors;
using VRCX.Common.Features.Desktop;
using VRCX.Common.Live;
using VRCX.Common.Services.Live;

namespace VRCX.API.Controller.Desktop;

public sealed record LaunchGameBody(string Url, bool DesktopMode, bool AllowSecondInstance)
{
    /// <summary>The VRChat profile to start in (<c>--profile</c>); left out, the PC's own launch arguments decide.</summary>
    [Range(0, int.MaxValue)] public int? Profile { get; init; }
}

public sealed record OpenInGameBody(string Url);

/// <summary>The instance the account's game is in by its game log, and who is there (the original's lastLocation.friendList).</summary>
public sealed record GameInstanceResponse(string? Location, IReadOnlyList<string> PlayerIds, DateTimeOffset? JoinedAt = null);

// The original's launchGame and tryOpenInstanceInVrc. The game runs where the desktop app runs,
// so these ask that app to do it over its live socket.
public sealed partial class AccountDesktopController
{
    /// <summary>
    /// The game's current instance by the desktop app's game log, and everyone in it. The sidebar puts
    /// friends whose location VRChat hides under Same Instance with it, as the original does (upstream PR 1138).
    /// </summary>
    /// <response code="200">The instance, or a null location when the game is not in one</response>
    [HttpGet("{accountId}/game/instance")]
    [ProducesResponseType<GameInstanceResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetGameInstance([FromRoute] string accountId, CancellationToken cancellationToken)
    {
        var location = await desktop.GameLocationAsync(accountId, cancellationToken);
        if (location is null) return Ok(new GameInstanceResponse(null, []));
        // JoinedAt is the original's lastLocation.date: when the game joined, for the wrist overlay's timer.
        var players = await desktop.PlayersInAsync(accountId, location, cancellationToken);
        return Ok(new GameInstanceResponse(location, players.PlayerIds, players.JoinedAt));
    }

    /// <summary>Whether a desktop app for this account is connected, and whether VRChat is running there.</summary>
    /// <response code="200">The state</response>
    [HttpGet("{accountId}/desktop")]
    [ProducesResponseType<DesktopStatusResponse>(StatusCodes.Status200OK, MediaTypeNames.Application.Json)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> GetDesktopStatus([FromRoute] string accountId, CancellationToken cancellationToken)
    {
        return Ok(await desktop.StatusAsync(accountId, cancellationToken));
    }

    /// <summary>Starts VRChat on this account's PC.</summary>
    /// <response code="204">Started</response>
    /// <response code="400">Not a launch link, or not a profile number</response>
    /// <response code="409">No desktop app is connected or it does not launch the game, or the game is running and a second copy was not asked for</response>
    /// <response code="502">The desktop app could not start it</response>
    /// <response code="504">The desktop app did not answer</response>
    [HttpPost("{accountId}/game/launch")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesVrchatProblems]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status504GatewayTimeout, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> LaunchGame([FromRoute] string accountId, [FromBody] LaunchGameBody body, CancellationToken cancellationToken) =>
        !LaunchUrl.IsValid(body.Url) ? Problem(DesktopError.InvalidLaunchUrl)
        // An agent that does not know the profile would start another account's, so it is not asked.
        : Desktop(await desktop.RequestAsync(accountId, body.Profile is null ? Capability.Launch : Capability.LaunchProfile,
            new ClientAction { LaunchVrchat = LaunchAction(body) }, cancellationToken));

    private static LaunchVrchat LaunchAction(LaunchGameBody body)
    {
        var launch = new LaunchVrchat { LaunchUrl = body.Url, DesktopMode = body.DesktopMode, AllowSecondInstance = body.AllowSecondInstance };
        if (body.Profile is { } profile) launch.Profile = (uint)profile;
        return launch;
    }

    /// <summary>Opens an instance in the VRChat already running on this account's PC.</summary>
    /// <response code="204">VRChat took it</response>
    /// <response code="409">No desktop app is connected, or it does not open instances</response>
    /// <response code="502">VRChat did not take it</response>
    /// <response code="504">The desktop app did not answer</response>
    [HttpPost("{accountId}/game/open")]
    [Consumes(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status400BadRequest, MediaTypeNames.Application.ProblemJson)]
    [ProducesVrchatProblems]
    [ProducesResponseType<VrcxProblem>(StatusCodes.Status504GatewayTimeout, MediaTypeNames.Application.ProblemJson)]
    [MapToApiVersion("1")]
    public async Task<IActionResult> OpenInGame([FromRoute] string accountId, [FromBody] OpenInGameBody body, CancellationToken cancellationToken) =>
        !LaunchUrl.IsValid(body.Url) ? Problem(DesktopError.InvalidLaunchUrl)
        : Desktop(await desktop.RequestAsync(accountId, Capability.OpenInstance, new ClientAction { OpenInstance = new OpenInstanceInGame { LaunchUrl = body.Url } }, cancellationToken));
}
