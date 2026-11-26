using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace VRCX.Common.Services.Live;

/// <summary>
/// Runs what the save interceptors do "once it committed" when that is true. A SaveChanges with no
/// transaction of its own commits as it returns, so SavedChanges is after the commit. Inside an
/// explicit transaction (BeginTransaction) it is not: the rows are written but another connection
/// cannot read them yet, and they are gone if the transaction rolls back. A topic told then would
/// read the old rows, send nothing, and never be told again; and a rollback would have announced a
/// change that never happened. So inside a transaction the step waits here until that transaction
/// commits, and is dropped when it rolls back or fails.
/// </summary>
public sealed class AfterCommit : DbTransactionInterceptor
{
    private sealed class Waiting
    {
        public Guid TransactionId;
        public readonly List<Func<CancellationToken, ValueTask>> Steps = [];
    }

    private readonly ConditionalWeakTable<DbContext, Waiting> _waiting = new();

    /// <summary>Runs the step now, or when the context's open transaction commits.</summary>
    public ValueTask RunAsync(DbContext context, Func<CancellationToken, ValueTask> step, CancellationToken ct)
    {
        if (context.Database.CurrentTransaction is not { } transaction) return step(ct);
        var waiting = _waiting.GetOrCreateValue(context);
        lock (waiting)
        {
            // Left by a transaction that was disposed without a commit or a rollback (the context is
            // pooled and comes back): those steps belong to nothing that will ever commit.
            if (waiting.TransactionId != transaction.TransactionId)
            {
                waiting.Steps.Clear();
                waiting.TransactionId = transaction.TransactionId;
            }
            waiting.Steps.Add(step);
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>The same, where there may be no gate (a context built by hand with one interceptor): now.</summary>
    public static ValueTask RunAsync(AfterCommit? gate, DbContext context, Func<CancellationToken, ValueTask> step, CancellationToken ct) =>
        gate is null ? step(ct) : gate.RunAsync(context, step, ct);

    private List<Func<CancellationToken, ValueTask>> Take(TransactionEndEventData eventData)
    {
        if (eventData.Context is not { } context || !_waiting.TryGetValue(context, out var waiting)) return [];
        _waiting.Remove(context);
        lock (waiting) return waiting.TransactionId == eventData.TransactionId ? [.. waiting.Steps] : [];
    }

    public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        foreach (var step in Take(eventData)) await step(cancellationToken);
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        foreach (var step in Take(eventData)) step(CancellationToken.None).AsTask().GetAwaiter().GetResult();
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) => Take(eventData);

    public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Take(eventData);
        return Task.CompletedTask;
    }

    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData)
    {
        if (eventData.Context is { } context) _waiting.Remove(context);
    }

    public override Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        TransactionFailed(transaction, eventData);
        return Task.CompletedTask;
    }
}
