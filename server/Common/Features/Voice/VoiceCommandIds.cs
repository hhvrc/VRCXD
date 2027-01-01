using System.Collections.Concurrent;

namespace VRCX.Common.Features.Voice;

/// <summary>
/// The command ids already taken, so a request sent twice acts once. They are kept in memory: a
/// restart also ends every session a command can name, since those hang on the PC's connection.
/// </summary>
public sealed class VoiceCommandIds(TimeProvider time)
{
    public static readonly TimeSpan Kept = TimeSpan.FromHours(24);

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _taken = new();

    /// <summary>Takes the id; false when it was taken before.</summary>
    public bool TryTake(Guid id)
    {
        var now = time.GetUtcNow();
        foreach (var old in _taken)
            if (now - old.Value > Kept) _taken.TryRemove(old);
        return _taken.TryAdd(id, now);
    }
}
