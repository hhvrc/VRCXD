using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using VRCX.Vrchat;

namespace VRCX.Common.Profiling;

/// <summary>
/// Adds every SQL command an API request sends, and how long it took, to the request's
/// <see cref="RequestTimings"/>. Commands outside a request (syncs, the pipeline) are not counted.
/// The tests' <c>SqlCommandCounter</c> counts the same commands for a whole scenario; this one is
/// the production side and only adds up time, so the two stay apart.
/// </summary>
/// <remarks>
/// EF's duration for a reader is the time to execute it and get the first rows back, not to read
/// them all; for the queries the API sends that is nearly all of it.
/// </remarks>
public sealed class DbTimingInterceptor : DbCommandInterceptor
{
    private static void Add(CommandEndEventData eventData) => RequestTimings.Current?.AddDbCommand(eventData.Duration);

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        Add(eventData);
        return result;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        Add(eventData);
        return ValueTask.FromResult(result);
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Add(eventData);
        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Add(eventData);
        return ValueTask.FromResult(result);
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        Add(eventData);
        return result;
    }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        Add(eventData);
        return ValueTask.FromResult(result);
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData) => Add(eventData);

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Add(eventData);
        return Task.CompletedTask;
    }
}
