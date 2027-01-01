using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Problems;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Voice;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record VoiceOutfit(string AvatarId, Dictionary<string, JsonElement> Values);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record VoiceMatch(string Phrase, string AvatarId, string? Parameter, int Confirmations);

/// <summary>
/// What the account changed about one control of an avatar. Links are the bools that get the same
/// value of the parameter itself, whichever way either of them is inverted.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record VoiceControlEdit(
    string AvatarId, string Key, string[] Aliases, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? Inverted, string[] Links);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record VoiceProfile
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VoiceControlEdit[]? Controls { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VoiceMatch[]? Matches { get; init; }
    public required int Revision { get; init; }
    public required Dictionary<string, string> Avatars { get; init; }
    public required Dictionary<string, VoiceOutfit> Presets { get; init; }
    public required Dictionary<string, string> Phrases { get; init; }
    public Dictionary<string, Dictionary<string, uint>> Preferences { get; init; } = [];
}

/// <summary>Account vocabulary shared by the account's PCs. Microphone and command consent stay local.</summary>
public sealed class VoiceProfiles(VrcxContext db)
{
    public async Task<Result<VoiceProfile>> ReadAsync(string accountId, bool includeMatches, bool includeControls, CancellationToken ct)
    {
        var settings = await db.Accounts.AsNoTracking().Where(a => a.UserId == accountId).Select(a => a.Settings).SingleOrDefaultAsync(ct);
        if (settings is null) return AccountError.AccountNotFound;
        var profile = settings.Voice ?? new VoiceProfile { Revision = 0, Avatars = [], Presets = [], Phrases = [] };
        // Older agents reject unknown fields, and there are ones that know the matches but not the control edits.
        return profile with { Matches = includeMatches ? profile.Matches ?? [] : null, Controls = includeControls ? profile.Controls ?? [] : null };
    }

    public async Task<Result<VoiceProfile>> SaveAsync(string accountId, VoiceProfile body, CancellationToken ct)
    {
        if (!Valid(body)) return VoiceError.InvalidCommand("Invalid voice profile");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var account = await db.AccountForUpdate(accountId).SingleOrDefaultAsync(ct);
        if (account is null) return AccountError.AccountNotFound;
        if ((account.Settings.Voice?.Revision ?? 0) != body.Revision) return VoiceError.ProfileChanged;
        var saved = body with
        {
            Revision = checked(body.Revision + 1),
            Matches = body.Matches ?? account.Settings.Voice?.Matches,
            Controls = body.Controls ?? account.Settings.Voice?.Controls,
        };
        if (!Valid(saved)) return VoiceError.InvalidCommand("Voice profile too large");
        account.Settings = account.Settings with { Voice = saved };
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return saved with { Matches = body.Matches, Controls = body.Controls };
    }

    internal static bool IsAvatar(string? s) => s is { Length: 41 } && s.StartsWith("avtr_", StringComparison.Ordinal) && Guid.TryParseExact(s.AsSpan(5), "D", out _);

    /// <summary>What may follow /avatar/parameters/: no empty part, and nothing OSC reads as a pattern.</summary>
    internal static bool IsParameter(string? s) => s is { Length: <= 256 } && !s.Split('/').Any(string.IsNullOrWhiteSpace) &&
        !s.Any(c => char.IsControl(c) || "*?[]{}".Contains(c));

    private static bool Valid(VoiceProfile p)
    {
        static bool Name(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 64 && !s.Any(char.IsControl);
        static bool Value(JsonElement v) => v.ValueKind is JsonValueKind.True or JsonValueKind.False ||
            v.ValueKind == JsonValueKind.Number && (v.TryGetByte(out _) || (v.TryGetDouble(out var number) && number is >= -1 and <= 1));
        if (p.Revision < 0 || p.Avatars is null || p.Presets is null || p.Phrases is null || p.Preferences is null ||
            p.Avatars.Count + 2 * p.Presets.Count + p.Phrases.Count > 250 || JsonSerializer.SerializeToUtf8Bytes(p).Length > 262144) return false;
        var seen = new HashSet<(string? Avatar, string Phrase)>();
        if (p.Matches is { Length: > 256 }) return false;
        foreach (var match in p.Matches ?? [])
        {
            if (match is null || !Name(match.Phrase) || !IsAvatar(match.AvatarId) || match.Confirmations is < 1 or > 2 ||
                !seen.Add((match.Parameter is null ? null : match.AvatarId, match.Phrase))) return false;
            if (match.Parameter is { } key && !IsParameter(key)) return false;
        }
        var edited = new HashSet<(string Avatar, string Key)>();
        if (p.Controls is { Length: > 1024 }) return false;
        foreach (var control in p.Controls ?? [])
        {
            if (control is null || !IsAvatar(control.AvatarId) || !IsParameter(control.Key) || !edited.Add((control.AvatarId, control.Key)) ||
                control.Aliases is not { Length: <= 32 } || !control.Aliases.All(Name) ||
                control.Aliases.Distinct(StringComparer.OrdinalIgnoreCase).Count() != control.Aliases.Length ||
                control.Links is not { Length: <= 64 } || !control.Links.All(IsParameter) || control.Links.Contains(control.Key) ||
                control.Links.Distinct(StringComparer.Ordinal).Count() != control.Links.Length) return false;
        }
        var choices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "who joined", "do not disturb", "turn off do not disturb", "undo that", "confirm save", "cancel" };
        foreach (var (name, avatar) in p.Avatars)
            if (!Name(name) || !IsAvatar(avatar) || !choices.Add($"wear {name}")) return false;
        foreach (var (name, preset) in p.Presets)
        {
            if (!Name(name) || preset is null || !IsAvatar(preset.AvatarId) || preset.Values is not { Count: > 0 and <= 64 } ||
                !choices.Add($"load {name}") || !choices.Add($"save as {name}")) return false;
            foreach (var (parameter, value) in preset.Values)
                if (!IsParameter(parameter) || !Value(value)) return false;
        }
        return p.Phrases.All(x => Name(x.Key) && !choices.Contains(x.Key) && choices.Contains(x.Value)) &&
            p.Preferences.All(x => x.Key is "Cozy" or "Sleep" or "Different" or "Quiet" or "Social" or "Explore" or "Where" or "Yesterday"
                && x.Value is { Count: <= 256 } && x.Value.Keys.All(k => IsAvatar(k) || k.StartsWith("preset:", StringComparison.Ordinal) && Name(k[7..])));
    }
}
