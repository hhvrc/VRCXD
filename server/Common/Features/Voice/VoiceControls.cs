using System.Text.Json;
using VRCX.Common.Errors;
using VRCX.Common.Problems;

namespace VRCX.Common.Features.Voice;

/// <summary>
/// The controls of the avatar an account wears right now, between the agent that reads and sets them
/// and the pages and assistants that show them. Every step asks again which game the PC runs, so a
/// report or a command never outlives its account, game, instance or avatar.
/// </summary>
public sealed class VoiceControls(VoiceCommands voice, LiveVoiceControls live)
{
    private static readonly VoiceControlsSnapshot Nothing = new() { Controls = [], Diagnostics = [] };

    public async Task<Result<VoiceControlsPickup>> ReportAsync(string clientId, VoiceControlsReport report, CancellationToken ct)
    {
        if (!Valid(report)) return VoiceError.InvalidCommand("Invalid avatar controls");
        return await voice.ContextAsync(clientId, ct) switch
        {
            VrcxProblem problem => problem,
            VoiceContext context when context.AccountId != report.AccountId || context.Session != report.Session => VoiceError.StaleSession,
            VoiceContext => new VoiceControlsPickup(live.Report(clientId, report), live.IsActive(report.AccountId)),
        };
    }

    public async Task<VoiceControlsSnapshot> ReadAsync(string accountId, CancellationToken ct) =>
        (await CurrentAsync(accountId, ct))?.Snapshot ?? Nothing;

    /// <summary>The same for the page that edits them, which has the agent report more often. An assistant's read does not.</summary>
    public Task<VoiceControlsSnapshot> ReadForPageAsync(string accountId, CancellationToken ct)
    {
        live.Open(accountId);
        return ReadAsync(accountId, ct);
    }

    /// <summary>Leaves a change for the agent. That it was taken does not say the game has it.</summary>
    public async Task<VrcxProblem?> SendAsync(string accountId, VoiceControlsCommand command, CancellationToken ct)
    {
        live.Open(accountId);
        if (command.Values.Count is 0 or > LiveVoiceControls.MaxValues) return VoiceError.InvalidCommand($"Send 1 to {LiveVoiceControls.MaxValues} values");
        if (await CurrentAsync(accountId, ct) is not { } current) return VoiceError.NoControls;
        if (current.Snapshot.AvatarId != command.AvatarId) return VoiceError.AvatarChanged;
        var kinds = current.Snapshot.Controls.ToDictionary(c => c.Key, c => c.Kind, StringComparer.Ordinal);
        foreach (var (key, value) in command.Values)
            if (!kinds.TryGetValue(key, out var kind) || !Settable(kind, value)) return VoiceError.InvalidCommand("The avatar has no such control, or it does not take this value");
        return live.TryQueue(accountId, current, command.Values) ? null : VoiceError.ControlsBusy;
    }

    private async Task<LiveVoiceControls.Live?> CurrentAsync(string accountId, CancellationToken ct)
    {
        if (live.Read(accountId) is not { } current) return null;
        return await voice.ContextAsync(current.ClientId, ct) switch
        {
            VoiceContext context when context.AccountId == accountId && context.Session == current.Session => current,
            _ => null,
        };
    }

    // What a VRChat expression parameter holds: 0 to 255, or -1 to 1.
    private static bool Settable(string kind, JsonElement value) => kind switch
    {
        "bool" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "int" => value.ValueKind == JsonValueKind.Number && value.TryGetByte(out _),
        _ => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number is >= -1 and <= 1,
    };

    // An animator can hold a value the menu cannot set, so what is read has wider bounds than what is sent.
    private static bool Readable(string kind, JsonElement value) => kind switch
    {
        "bool" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "int" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
        "float" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number),
        _ => false,
    };

    private static bool Valid(VoiceControlsReport report)
    {
        static bool Text(string? text, int longest) => text is not null && text.Length <= longest;
        if (!VoiceProfiles.IsAvatar(report.AvatarId) || report.Controls.Length > 2048 || report.Diagnostics.Length > 100) return false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var control in report.Controls)
        {
            if (control is null || !VoiceProfiles.IsParameter(control.Key) || !keys.Add(control.Key) || !Text(control.Label, 256) ||
                control.Menu is { Length: > 512 } || control.Aliases is not { Length: <= 32 } || !control.Aliases.All(a => Text(a, 64)) ||
                !Readable(control.Kind, control.Value)) return false;
        }
        return report.Diagnostics.All(d => d is not null && Text(d.At, 64) && Text(d.Stage, 64) && Text(d.Message, 1024));
    }
}
