using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using NpgsqlTypes;

namespace VRCX.Common.Features.LegacyImport;

public sealed partial class PgTarget
{
    // Identifiers and assignment expressions come from the import specs. File values
    // always travel as parameters, including the arrays joined to the target rows.
    internal string IdFilter => Local ? "IN (SELECT value FROM json_each(@ids))" : "= ANY(@ids)";

    private DbParameter TextArray(string name, string?[] values) => Local
        ? new SqliteParameter("@" + name, JsonSerializer.Serialize(values.Select(v => v is null ? null : Clean(v))))
        : new NpgsqlParameter(name, NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = values };

    private DbParameter Timestamp(string name, DateTimeOffset value) => Local
        ? new SqliteParameter("@" + name, value.UtcTicks)
        : new NpgsqlParameter(name, NpgsqlDbType.TimestampTz) { Value = value.UtcDateTime };

    private static NpgsqlParameter Times(DateTimeOffset[] times) =>
        new("ats", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = times };

    // A single json_each scan avoids a quadratic join between parallel arrays.
    private static SqliteParameter Rows<T>(IEnumerable<T> rows) =>
        new("@rows", JsonSerializer.Serialize(rows));

    internal async Task<HashSet<string>> ExistingIdsAsync(string table, string column, string[] ids, CancellationToken ct)
    {
        var rows = await QueryAsync($"SELECT {column} FROM {table} WHERE {column} {IdFilter}", r => r.GetString(0), ct, ids);
        return rows.ToHashSet(StringComparer.Ordinal);
    }

    internal Task<int> UpdateInstanceTimesAsync(string[] ids, DateTimeOffset[] times, CancellationToken ct) =>
        Local
            ? ExecuteBoundAsync("""
                UPDATE instances AS i SET first_seen_at = s.at
                FROM (SELECT value ->> 'id' AS id, value ->> 'at' AS at FROM json_each(@rows)) AS s
                WHERE i.location = s.id AND i.first_seen_at > s.at
                """, ct, Rows(ids.Select((id, i) => new { id, at = times[i].UtcTicks })))
            : ExecuteBoundAsync("""
                UPDATE instances i SET first_seen_at = s.at
                FROM unnest(@ids, @ats) AS s(id, at)
                WHERE i.location = s.id AND i.first_seen_at > s.at
                """, ct, TextArray("ids", ids), Times(times));

    internal Task<int> UpdateReferencesAsync(string table, string nameColumn, string[] ids, string?[] names, DateTimeOffset[] times, CancellationToken ct)
    {
        var source = Local
            ? "(SELECT value ->> 'id' AS id, value ->> 'name' AS name, value ->> 'at' AS at FROM json_each(@rows)) AS s"
            : "unnest(@ids, @names, @ats) AS s(id, name, at)";
        DbParameter[] parameters = Local
            ? [Rows(ids.Select((id, i) => new { id, name = names[i], at = times[i].UtcTicks }))]
            : [TextArray("ids", ids), TextArray("names", names), Times(times)];
        return ExecuteBoundAsync($"""
            UPDATE {table} AS t SET
                {nameColumn} = CASE WHEN t.is_stub AND t.{nameColumn} = t.id AND s.name IS NOT NULL THEN s.name ELSE t.{nameColumn} END,
                first_seen_at = LEAST(t.first_seen_at, s.at)
            FROM {source}
            WHERE t.id = s.id AND (t.first_seen_at > s.at OR (t.is_stub AND t.{nameColumn} = t.id AND s.name IS NOT NULL))
            """, ct, parameters);
    }

    internal Task<int> OverwriteColumnAsync(string table, string set, string? key, string[] ids, string[] values, CancellationToken ct)
    {
        var match = key ?? "t.id";
        var numeric = key is null ? ids.Select(id => long.Parse(id, CultureInfo.InvariantCulture)).ToArray() : null;
        if (Local)
            return ExecuteBoundAsync($"""
                UPDATE {table} AS t SET {set}
                FROM (SELECT value ->> 'id' AS id, value ->> 'v' AS v FROM json_each(@rows)) AS u
                WHERE {match} = u.id
                """, ct, Rows(ids.Select((id, i) => new { id = numeric is null ? (object)id : numeric[i], v = Clean(values[i]) })));

        var keys = numeric is null ? TextArray("ids", ids)
            : new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = numeric };
        return ExecuteBoundAsync($"UPDATE {table} t SET {set} FROM unnest(@ids, @vals) AS u(id, v) WHERE {match} = u.id",
            ct, keys, TextArray("vals", values));
    }

    internal Task<int> DeleteHistoryAsync(string table, string column, string? condition, DateTimeOffset since,
        DateTimeOffset until, string? owner, string[]? users, CancellationToken ct)
    {
        var where = condition is null ? "" : $" AND {condition}";
        List<DbParameter> parameters = [Timestamp("since", since), Timestamp("until", until)];
        if (owner is not null) parameters.Add(Owner(owner));
        if (users is not null)
        {
            where += Local ? " AND user_id IN (SELECT value FROM json_each(@users))" : " AND user_id = ANY(@users)";
            parameters.Add(TextArray("users", users));
        }
        return ExecuteBoundAsync($"DELETE FROM {table} WHERE {column} BETWEEN @since AND @until{where}", ct, parameters.ToArray());
    }
}
