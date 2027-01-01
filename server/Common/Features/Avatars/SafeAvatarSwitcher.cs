using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Avatars;

/// <summary>An account in an instance, as a running VRChat client's log says.</summary>
public readonly record struct AccountStay(string AccountId, string Location);

/// <summary>
/// Wears the account's safe avatar (<see cref="AccountSettings.SafeAvatarId"/>) when its own game enters
/// an instance that is not age gated. VRCXD's own; the original has nothing like it. The game log ingest
/// says who entered where and goes on at once: the swap runs beside it, so a slow or paused VRChat never
/// holds up a batch. An entry costs at most one request, which is never repeated, and none when the
/// avatar is on already. The avatar worn before is not put back.
/// </summary>
public sealed class SafeAvatarSwitcher : IHostedService
{
    /// <summary>
    /// How old an entry may be and still swap the avatar, and how long a swap may wait for VRChat (its
    /// Retry-After included): what comes later would change an avatar the user has since chosen.
    /// </summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SafeAvatarSwitcher> _logger;
    private readonly TimeProvider _time;
    private readonly DateTimeOffset _startedAt;
    private readonly Lock _gate = new();
    /// <summary>Each account's last entry, kept once it is done so that a resent batch does not repeat it.</summary>
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private bool _stopping;
    private readonly Dictionary<string, long> _gaps = new(StringComparer.Ordinal);
    private long _generation;

    // A lost pipeline can hide a manual avatar change. A read that began before a later
    // disconnect must not certify the cached avatar for that newer gap.
    public void Disconnected(string accountId)
    {
        lock (_gate) _gaps[accountId] = ++_generation;
    }

    public long Gap(string accountId)
    {
        lock (_gate) return _gaps.GetValueOrDefault(accountId);
    }

    public void CaughtUp(string accountId, long generation)
    {
        lock (_gate)
            if (_gaps.GetValueOrDefault(accountId) == generation) _gaps.Remove(accountId);
    }


    public SafeAvatarSwitcher(IServiceScopeFactory scopes, ILogger<SafeAvatarSwitcher> logger, TimeProvider time)
    {
        (_scopes, _logger, _time) = (scopes, logger, time);
        // VRChat's log has whole seconds, so a line of the second the server started in is not before it.
        var now = time.GetUtcNow();
        _startedAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
    }

    private sealed record Entry(string ClientId, string Location, DateTimeOffset EnteredAt)
    {
        // Not disposed: leaving may cancel it at any time, and its timer ends with MaxAge.
        public required CancellationTokenSource Cancel { get; init; }
        public Task Run { get; set; } = Task.CompletedTask;
    }

    /// <summary>
    /// The account's own join was logged in <paramref name="location"/> at <paramref name="joinedAt"/>.
    /// <paramref name="enteredAt"/> tells this stay from an earlier one in the same instance. A join from
    /// before the server started, or an old one read while catching up, is left alone.
    /// </summary>
    public void Entered(string clientId, string accountId, string location, DateTimeOffset enteredAt, DateTimeOffset joinedAt)
    {
        if (joinedAt < _startedAt || (_time.GetUtcNow() - joinedAt).Duration() > MaxAge) return;
        lock (_gate)
        {
            if (_stopping) return;
            var last = _entries.GetValueOrDefault(accountId);
            if (last is not null && last.Location == location && last.EnteredAt == enteredAt) return;
            last?.Cancel.Cancel();
            var entry = new Entry(clientId, location, enteredAt) { Cancel = new CancellationTokenSource(MaxAge, _time) };
            _entries[accountId] = entry;
            entry.Run = Task.Run(() => SwapAsync(accountId, location, entry.Cancel.Token));
        }
    }

    /// <summary>Where the PC's clients are now. A swap still waiting for an instance its account has left is given up.</summary>
    public void Playing(string clientId, IReadOnlyCollection<AccountStay> stays)
    {
        lock (_gate)
        {
            foreach (var (accountId, entry) in _entries)
                if (entry.ClientId == clientId && !stays.Contains(new AccountStay(accountId, entry.Location))) entry.Cancel.Cancel();
        }
    }

    /// <summary>Completes once every swap started so far is done or given up.</summary>
    public Task IdleAsync()
    {
        lock (_gate) return Task.WhenAll(_entries.Values.Select(e => e.Run));
    }

    /// <summary>
    /// Whether the instance is known not to be 18+. The log's tag carries ~ageGate; what VRChat's API said
    /// of the instance (<paramref name="storedAgeGate"/>) counts as well. A placeholder such as "private",
    /// or anything else that does not name a world's instance, says nothing, so it is not.
    /// </summary>
    public static bool IsOpenToAllAges(string? location, bool storedAgeGate)
    {
        var parsed = VrchatLocation.Parse(location);
        return parsed.IsRealInstance && parsed.WorldId.StartsWith("wrld_", StringComparison.Ordinal) && !parsed.AgeGate && !storedAgeGate;
    }

    private async Task SwapAsync(string accountId, string location, CancellationToken ct)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<VrcxContext>();
            var account = await db.Accounts.AsNoTracking().Where(a => a.UserId == accountId)
                .Select(a => new { a.Settings, a.CurrentAvatarId }).FirstOrDefaultAsync(ct);
            if (account?.Settings.SafeAvatarId is not { Length: > 0 } safe || (safe == account.CurrentAvatarId && Gap(accountId) == 0)) return;
            var ageGate = await db.Instances.AsNoTracking().Where(i => i.Location == location).Select(i => i.AgeGate).FirstOrDefaultAsync(ct);
            if (!IsOpenToAllAges(location, ageGate)) return;

            // The account's own session, through the client's pacing; without a session nothing is sent.
            if (await scope.ServiceProvider.GetRequiredService<OwnAvatars>().SelectAsync(accountId, safe, ct) is { } problem)
                _logger.LogWarning("The safe avatar of {Account} could not be put on: {Problem} {Detail}", accountId, problem.Title, problem.Detail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug("The safe avatar swap of {Account} was given up: it left the instance, or VRChat took too long", accountId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The safe avatar of {Account} could not be put on", accountId);
        }
    }

    // Hosted so that it exists from the server's start, which tells old joins from new ones.
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _stopping = true;
            foreach (var entry in _entries.Values) entry.Cancel.Cancel();
        }
        await IdleAsync().WaitAsync(cancellationToken);
    }
}
