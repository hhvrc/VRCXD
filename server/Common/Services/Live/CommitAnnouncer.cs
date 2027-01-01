using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Services.Live;

/// <summary>
/// The commit step the topic writers share: reads what a SaveChanges is about to write, and
/// announces it once it committed. Inside an explicit transaction that is when the transaction
/// commits, not the save (<see cref="AfterCommit"/>); a save that fails announces nothing. A writer
/// derives its hook from this and says what a unit of work changed.
/// </summary>
public abstract class CommitAnnouncer(AfterCommit afterCommit) : SaveChangesInterceptor
{
    private readonly ConditionalWeakTable<DbContext, Action> _pending = new();

    /// <summary>
    /// What the save about to run changes that the writer's topic shows, read from the change
    /// tracker before the save clears it, as the announcement to make once it is committed. Null
    /// when it changes nothing of the kind.
    /// </summary>
    protected abstract Action? Collect(VrcxContext db);

    private void Read(DbContext? context)
    {
        if (context is not VrcxContext db) return;
        if (Collect(db) is { } announce) _pending.AddOrUpdate(db, announce);
        else _pending.Remove(db);
    }

    /// <summary>What the save that just ran has to announce, as a step to run once it is committed; null when nothing.</summary>
    private Func<CancellationToken, ValueTask>? Take(DbContext context)
    {
        if (!_pending.TryGetValue(context, out var announce)) return null;
        _pending.Remove(context);
        return _ =>
        {
            announce();
            return ValueTask.CompletedTask;
        };
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Read(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Read(eventData.Context);
        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context && Take(context) is { } announce)
            await afterCommit.RunAsync(context, announce, cancellationToken);
        return result;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (eventData.Context is { } context && Take(context) is { } announce)
            afterCommit.RunAsync(context, announce, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        if (eventData.Context is { } context) _pending.Remove(context);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        SaveChangesFailed(eventData);
        return Task.CompletedTask;
    }
}
