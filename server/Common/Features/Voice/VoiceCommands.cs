using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Features.Avatars;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Features.Notifications.Routing;
using VRCX.Common.Problems;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Voice;

/// <summary>What a command spoken at a PC would act on.</summary>
public sealed class VoiceContext
{
    /// <summary>The account the PC's one VRChat client is signed in to.</summary>
    public required string AccountId { get; init; }
    /// <summary>Names this PC connection, game, account and stay in an instance; a command must send it back, and it ends when any of them changes.</summary>
    public required string Session { get; init; }
    /// <summary>The avatar the account wears, as last stored. Null is written out, unlike elsewhere in the API: the reader is not a browser.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string? AvatarId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required string? SafeAvatarId { get; init; }
    /// <summary>Only the safe avatar may be worn here: one is set, and the instance is not age gated (18+).</summary>
    public required bool Restricted { get; init; }
}

public sealed class VoiceCommandRequest
{
    [Required]
    public required string AccountId { get; init; }
    /// <summary>The session of the context the command was spoken in.</summary>
    [Required]
    public required string Session { get; init; }
    /// <summary>A new id per spoken command; one received before is refused.</summary>
    public required Guid CommandId { get; init; }
    /// <summary>wear, whoJoined, dndOn or dndOff.</summary>
    [Required]
    public required string Action { get; init; }
    /// <summary>The avatar to wear; for wear only.</summary>
    public string? AvatarId { get; init; }
}

/// <summary>What to say back.</summary>
public sealed record VoiceCommandResponse(string Message);

/// <summary>
/// Commands spoken at a PC that runs VRChat. The speech is turned into one of a few actions
/// elsewhere; this decides whom it concerns and carries it out. Everything else that reaches for a
/// PC falls back to a likely one (<see cref="DesktopClients.SelectClient"/>). This never does: a
/// command that could be meant for another account or instance is refused.
/// </summary>
public sealed partial class VoiceCommands(
    VrcxContext db, DesktopClients desktops, OwnAvatars avatars, GameLogQueries gameLog, NotificationSettingsStore notifications, VoiceCommandIds commandIds)
{
    /// <summary>How many of the last to join are named: what is still bearable to listen to.</summary>
    private const int NamedJoins = 5;

    [GeneratedRegex(@"\Aavtr_[0-9A-Za-z_-]{1,64}\z")]
    private static partial Regex AvatarIdPattern();

    private sealed record Current(VoiceContext Context, string Location, DateTimeOffset EnteredAt);

    public async Task<Result<VoiceContext>> ContextAsync(string clientId, CancellationToken ct) =>
        await CurrentAsync(clientId, ct) is { } current ? current.Context : VoiceError.NoContext;

    public async Task<Result<VoiceCommandResponse>> RunAsync(string clientId, VoiceCommandRequest command, CancellationToken ct)
    {
        if (command.Action is not ("wear" or "whoJoined" or "dndOn" or "dndOff")) return VoiceError.UnknownAction;
        if (command.CommandId == Guid.Empty) return VoiceError.InvalidCommand("commandId must not be empty");
        if (command.Action == "wear" && (command.AvatarId is null || !AvatarIdPattern().IsMatch(command.AvatarId)))
            return VoiceError.InvalidCommand("wear needs an avatarId");

        if (await CurrentAsync(clientId, ct) is not { } current) return VoiceError.NoContext;
        var context = current.Context;
        if (context.AccountId != command.AccountId || context.Session != command.Session) return VoiceError.StaleSession;
        if (command.Action == "wear" && context.Restricted && command.AvatarId != context.SafeAvatarId) return VoiceError.AvatarRestricted;
        // Taken before it is carried out: one that fails halfway must not run again by a resend.
        if (!commandIds.TryTake(command.CommandId)) return VoiceError.DuplicateCommand;

        return command.Action switch
        {
            "wear" => await WearAsync(context.AccountId, command.AvatarId!, ct),
            "whoJoined" => await WhoJoinedAsync(current, ct),
            "dndOn" => await DoNotDisturbAsync(context.AccountId, "untilOff", "Do not disturb is on.", ct),
            _ => await DoNotDisturbAsync(context.AccountId, "off", "Do not disturb is off.", ct),
        };
    }

    private async Task<Result<VoiceCommandResponse>> WearAsync(string accountId, string avatarId, CancellationToken ct)
    {
        if (await avatars.SelectAsync(accountId, avatarId, ct) is { } problem) return problem;
        return new VoiceCommandResponse("Avatar changed.");
    }

    /// <summary>The last to join during this stay, newest first, by the account's own game log.</summary>
    private async Task<Result<VoiceCommandResponse>> WhoJoinedAsync(Current current, CancellationToken ct)
    {
        // The newest joins of all, so those of this stay come first. A few more than are named, as one player may come and go.
        var joins = await gameLog.ListAsync(current.Context.AccountId, "OnPlayerJoined", null, vip: false, NamedJoins * 4, ct);
        // Postgres keeps microseconds and the open log more, hence the slack.
        var since = current.EnteredAt.AddSeconds(-1);
        var names = joins.Where(j => j.Location == current.Location && j.CreatedAt >= since)
            .DistinctBy(j => j.UserId).Take(NamedJoins).Select(j => j.DisplayName).ToList();
        return new VoiceCommandResponse(names.Count == 0 ? "Nobody else has joined." : $"Last to join: {string.Join(", ", names)}.");
    }

    private async Task<Result<VoiceCommandResponse>> DoNotDisturbAsync(string accountId, string duration, string message, CancellationToken ct) =>
        await notifications.SetDoNotDisturbAsync(accountId, new DoNotDisturbRequest(duration), ct) switch
        {
            VrcxProblem problem => problem,
            NotificationSettingsView => new VoiceCommandResponse(message),
        };

    /// <summary>
    /// The PC's one game, when the live connection and the stored logs agree on it. The stored log
    /// says which file it writes and when it entered, which tells a restarted game or a second stay
    /// in the same instance apart. While a batch is between its save and the connection's update
    /// the two differ, and there is no context for that moment.
    /// </summary>
    private async Task<Current?> CurrentAsync(string clientId, CancellationToken ct)
    {
        if (desktops.SoleGameOn(clientId) is not { } game) return null;
        var logs = await db.GameLogClients.AsNoTracking().Where(c => c.ClientId == clientId).Select(c => c.OpenLogs).FirstOrDefaultAsync(ct);
        if (logs is not [{ EnteredAt: { } enteredAt } log] || log.AccountId != game.AccountId || log.Location != game.Location) return null;
        var account = await db.Accounts.AsNoTracking().Where(a => a.UserId == game.AccountId)
            .Select(a => new { a.CurrentAvatarId, a.Settings, StoredAgeGate = db.Instances.Any(i => i.Location == game.Location && i.AgeGate) })
            .FirstOrDefaultAsync(ct);
        // It may have changed during the reads.
        if (account is null || desktops.SoleGameOn(clientId) != game) return null;

        var safe = string.IsNullOrWhiteSpace(account.Settings.SafeAvatarId) ? null : account.Settings.SafeAvatarId;
        var context = new VoiceContext
        {
            AccountId = game.AccountId,
            Session = SessionOf(clientId, game, log.FileName, enteredAt),
            AvatarId = account.CurrentAvatarId,
            SafeAvatarId = safe,
            // 18+ as SafeAvatarSwitcher has it: by the tag, or by what VRChat's API said of the instance.
            Restricted = safe is not null && !account.StoredAgeGate && !VrchatLocation.Parse(game.Location).AgeGate,
        };
        return new Current(context, game.Location, enteredAt);
    }

    /// <summary>Opaque, as a location can hold an invite token; the run's random id keeps it from being guessed.</summary>
    private static string SessionOf(string clientId, SoleGame game, string fileName, DateTimeOffset enteredAt) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            game.Run.ToString("N"), clientId, game.AccountId, game.Location, fileName, enteredAt.UtcTicks.ToString(CultureInfo.InvariantCulture)))));
}
