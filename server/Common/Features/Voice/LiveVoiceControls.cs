using System.Text.Json;
using System.Text.Json.Serialization;

namespace VRCX.Common.Features.Voice;

/// <summary>One parameter of the worn avatar, as the agent reads it over OSC.</summary>
public sealed record VoiceControl
{
    /// <summary>What follows /avatar/parameters/ in its OSC address.</summary>
    public required string Key { get; init; }
    public required string Label { get; init; }
    /// <summary>Where the avatar's menu has it; absent when it is in none or that is not known.</summary>
    public string? Menu { get; init; }
    /// <summary>bool, int or float.</summary>
    public required string Kind { get; init; }
    public string[] Aliases { get; init; } = [];
    /// <summary>The parameter's own value, also for an inverted control.</summary>
    public required JsonElement Value { get; init; }
    /// <summary>Whether false is what a person calls on; absent when not known.</summary>
    public bool? Inverted { get; init; }
}

/// <summary>What the agent's voice commands did last, for the person setting them up.</summary>
public sealed record VoiceDiagnostic(string At, string Stage, string Message);

/// <summary>The controls of the avatar worn in the running game. The avatar is absent when no PC reports any.</summary>
public sealed record VoiceControlsSnapshot
{
    public string? AvatarId { get; init; }
    public required VoiceControl[] Controls { get; init; }
    public required VoiceDiagnostic[] Diagnostics { get; init; }
}

/// <summary>What the agent sends about once a second while its controls may be seen and changed from VRCXD.</summary>
public sealed record VoiceControlsReport
{
    public required string AccountId { get; init; }
    /// <summary>The session of the PC's voice context.</summary>
    public required string Session { get; init; }
    public required string AvatarId { get; init; }
    public required VoiceControl[] Controls { get; init; }
    public VoiceDiagnostic[] Diagnostics { get; init; } = [];
}

/// <summary>Parameter values to set on an avatar while it is the one worn.</summary>
public sealed record VoiceControlsCommand(string AvatarId, Dictionary<string, JsonElement> Values);

/// <summary>
/// The command waiting for the agent, handed out once. Null is written out, as the reader is not a browser.
/// Active says that a page has the controls open, so the agent reports less often while it is false.
/// </summary>
public sealed record VoiceControlsPickup([property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] VoiceControlsCommand? Command, bool Active);

/// <summary>
/// The controls each account's PC reported last, and what a page asked to change. They are only true
/// of this moment, so they are kept in memory and never stored; the agent sends them again after a restart.
/// </summary>
public sealed class LiveVoiceControls(TimeProvider time)
{
    /// <summary>Several missed reports, so one slow request does not empty the page.</summary>
    public static readonly TimeSpan SnapshotKept = TimeSpan.FromSeconds(10);
    /// <summary>A switch that moves long after it was clicked is worse than one that does not move.</summary>
    public static readonly TimeSpan CommandKept = TimeSpan.FromSeconds(5);
    /// <summary>How long after its last request a page counts as open.</summary>
    public static readonly TimeSpan ActiveKept = TimeSpan.FromSeconds(15);
    public const int MaxValues = 64;

    public sealed record Live(string ClientId, string Session, VoiceControlsSnapshot Snapshot, DateTimeOffset At);

    private sealed record Pending(JsonElement Value, DateTimeOffset At);

    private sealed record Entry(Live Live, Dictionary<string, Pending> Waiting);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _opened = new(StringComparer.Ordinal);

    /// <summary>Notes that a page of the account asked for the controls or changed one.</summary>
    public void Open(string accountId)
    {
        lock (_lock) _opened[accountId] = time.GetUtcNow();
    }

    public bool IsActive(string accountId)
    {
        lock (_lock) return _opened.TryGetValue(accountId, out var at) && time.GetUtcNow() - at <= ActiveKept;
    }

    /// <summary>Takes a report and gives back what waits for exactly this PC, session and avatar. Anything else that waited is dropped.</summary>
    public VoiceControlsCommand? Report(string clientId, VoiceControlsReport report)
    {
        var now = time.GetUtcNow();
        var snapshot = new VoiceControlsSnapshot { AvatarId = report.AvatarId, Controls = report.Controls, Diagnostics = report.Diagnostics };
        lock (_lock)
        {
            foreach (var (account, old) in _accounts)
                if (account != report.AccountId && now - old.Live.At > SnapshotKept) _accounts.Remove(account);

            _accounts.TryGetValue(report.AccountId, out var before);
            _accounts[report.AccountId] = new Entry(new Live(clientId, report.Session, snapshot, now), []);
            if (before is null || !Same(before.Live, clientId, report.Session, report.AvatarId)) return null;
            var values = before.Waiting.Where(w => now - w.Value.At <= CommandKept).ToDictionary(w => w.Key, w => w.Value.Value);
            return values.Count == 0 ? null : new VoiceControlsCommand(report.AvatarId, values);
        }
    }

    public Live? Read(string accountId)
    {
        lock (_lock)
            return _accounts.TryGetValue(accountId, out var entry) && time.GetUtcNow() - entry.Live.At <= SnapshotKept ? entry.Live : null;
    }

    /// <summary>
    /// Leaves values for the agent's next report. Two quick clicks both count, the later one where they
    /// name the same control. False when the PC, session or avatar is no longer the one that was read,
    /// or too many values wait.
    /// </summary>
    public bool TryQueue(string accountId, Live read, IReadOnlyDictionary<string, JsonElement> values)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (!_accounts.TryGetValue(accountId, out var entry) || !Same(entry.Live, read.ClientId, read.Session, read.Snapshot.AvatarId)) return false;
            foreach (var (key, old) in entry.Waiting)
                if (now - old.At > CommandKept) entry.Waiting.Remove(key);
            if (entry.Waiting.Keys.Union(values.Keys).Count() > MaxValues) return false;
            foreach (var (key, value) in values) entry.Waiting[key] = new Pending(value, now);
            return true;
        }
    }

    private static bool Same(Live live, string clientId, string session, string? avatarId) =>
        live.ClientId == clientId && live.Session == session && live.Snapshot.AvatarId == avatarId;
}
