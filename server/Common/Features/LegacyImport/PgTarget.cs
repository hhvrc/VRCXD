using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.LegacyImport;

/// <summary>A column of a staging table: its name and how COPY writes it.</summary>
public sealed record StageColumn(string Name, NpgsqlDbType Type)
{
    public string SqlType => Type switch
    {
        NpgsqlDbType.Text => "text",
        NpgsqlDbType.TimestampTz => "timestamptz",
        NpgsqlDbType.Interval => "interval",
        NpgsqlDbType.Bigint => "bigint",
        NpgsqlDbType.Integer => "integer",
        NpgsqlDbType.Boolean => "boolean",
        NpgsqlDbType.Jsonb => "jsonb",
        NpgsqlDbType.Array | NpgsqlDbType.Text => "text[]",
        _ => throw new NotSupportedException(Type.ToString()),
    };
}

/// <summary>
/// One destination connection per run. PostgreSQL uses binary COPY and SQLite uses
/// prepared inserts into a connection-local staging table. Each table's changes to
/// stored data commit together, so an interrupted import can be safely repeated.
/// </summary>
public sealed partial class PgTarget : IAsyncDisposable
{
    private IDbContextTransaction? _transaction;
    private SqliteTransaction? _comparison;

    private PgTarget(VrcxContext db)
    {
        Db = db;
    }

    public VrcxContext Db { get; }

    public bool Local => Db.Database.IsSqlite();
    public DbTransaction? CurrentTransaction => _comparison ?? _transaction?.GetDbTransaction();

    public DbConnection Connection => Db.Database.GetDbConnection();

    public static DateTimeOffset Timestamp(DbDataReader reader, int index) => reader is SqliteDataReader
        ? new DateTimeOffset(reader.GetInt64(index), TimeSpan.Zero) : reader.GetFieldValue<DateTimeOffset>(index);

    public static async Task<PgTarget> OpenAsync(string connectionString, CancellationToken ct, bool local = false)
    {
        var builder = new DbContextOptionsBuilder<VrcxContext>();
        if (local) builder.UseSqlite(connectionString).AddInterceptors(LocalSearch.Instance, LocalFunctions.Instance);
        else VrcxContext.ConfigureOptionsBuilder(builder, connectionString, debug: false);
        var db = new VrcxContext(builder.Options);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(30));
        await db.Database.OpenConnectionAsync(ct);
        if (local) SqliteImport.Register((SqliteConnection)db.Database.GetDbConnection());
        return new PgTarget(db);
    }

    public async Task BeginAsync(CancellationToken ct) => _transaction = await Db.Database.BeginTransactionAsync(ct);

    // A comparison writes only temporary tables. A deferred transaction leaves
    // the WAL writer free to record new events while we read the snapshot.
    public Task BeginComparisonAsync(CancellationToken ct)
    {
        if (Connection is not SqliteConnection sqlite) return BeginAsync(ct);
        ct.ThrowIfCancellationRequested();
        _comparison = sqlite.BeginTransaction(deferred: true);
        return Task.CompletedTask;
    }

    public async Task CommitAsync(CancellationToken ct)
    {
        if (_transaction is null) return;
        await _transaction.CommitAsync(ct);
        await _transaction.DisposeAsync();
        _transaction = null;
        Db.ChangeTracker.Clear();
    }

    public async Task RollbackAsync()
    {
        if (_comparison is not null)
        {
            await _comparison.DisposeAsync();
            _comparison = null;
        }
        if (_transaction is null) return;
        await _transaction.RollbackAsync();
        await _transaction.DisposeAsync();
        _transaction = null;
        Db.ChangeTracker.Clear();
    }

    /// <summary>Creates the temporary table and copies the rows into it. Returns how many were copied.</summary>
    public async Task<long> StageAsync(string stage, IReadOnlyList<StageColumn> columns, IEnumerable<object?[]> rows, CancellationToken ct)
    {
        if (Local) return SqliteImport.Stage(this, stage, columns, rows, ct);
        await ExecuteAsync($"DROP TABLE IF EXISTS {stage}; CREATE TEMP TABLE {stage} ({string.Join(", ", columns.Select(c => $"{c.Name} {c.SqlType}"))}) ON COMMIT DROP", ct);
        long count = 0;
        await using (var writer = await ((NpgsqlConnection)Connection).BeginBinaryImportAsync($"COPY {stage} ({string.Join(", ", columns.Select(c => c.Name))}) FROM STDIN (FORMAT BINARY)", ct))
        {
            foreach (var row in rows)
            {
                await writer.StartRowAsync(ct);
                for (var i = 0; i < columns.Count; i++)
                {
                    var value = row[i];
                    if (value is null) await writer.WriteNullAsync(ct);
                    else if (value is string s) await writer.WriteAsync(Clean(s), columns[i].Type, ct);
                    else if (value is string[] a) await writer.WriteAsync(a.Select(Clean).ToArray(), columns[i].Type, ct);
                    else await writer.WriteAsync(value, columns[i].Type, ct);
                }
                count++;
            }
            await writer.CompleteAsync(ct);
        }
        await ExecuteAsync($"ANALYZE {stage}", ct);
        return count;
    }

    internal DbCommand Command(string sql) => Command(sql, []);

    private DbCommand Command(string sql, DbParameter[] parameters)
    {
        var command = Connection.CreateCommand();
        command.CommandText = Local ? SqliteImport.LocalSql(sql) : sql;
        if (!Local) command.CommandTimeout = 1800;
        command.Transaction = CurrentTransaction;
        command.Parameters.AddRange(parameters);
        return command;
    }

    public Task<int> ExecuteAsync(string sql, CancellationToken ct) => ExecuteBoundAsync(sql, ct);

    private DbParameter Owner(string ownerId) => Local
        ? new SqliteParameter("@owner", Clean(ownerId))
        : new NpgsqlParameter("owner", NpgsqlDbType.Text) { Value = ownerId };

    private DbParameter Window(TimeSpan window) => Local
        ? new SqliteParameter("@w", window.Ticks)
        : new NpgsqlParameter("w", NpgsqlDbType.Interval) { Value = window };

    private async Task<int> ExecuteBoundAsync(string sql, CancellationToken ct, params DbParameter[] parameters)
    {
        await using var command = Command(sql, parameters);
        return await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<T>> QueryAsync<T>(string sql, Func<DbDataReader, T> map, CancellationToken ct, string[]? ids = null)
    {
        DbParameter[] parameters = ids is null ? [] : [TextArray("ids", ids)];
        await using var command = Command(sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<T>();
        while (await reader.ReadAsync(ct)) list.Add(map(reader));
        return list;
    }

    /// <summary>Postgres text cannot hold NUL; the model strips it on every string column, and so does the import.</summary>
    internal static string Clean(string value) => value.Contains('\0') ? value.Replace("\0", "") : value;

    public async ValueTask DisposeAsync()
    {
        if (CurrentTransaction is not null) await RollbackAsync();
        if (Db.Database.GetDbConnection().State == ConnectionState.Open) await Db.Database.CloseConnectionAsync();
        await Db.DisposeAsync();
    }
}
