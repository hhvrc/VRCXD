using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace VRCX.Common.Features.LegacyImport;

// The original file stays on its own read-only connection. The target connection owns
// the temporary tables, so rolling back a comparison also removes its staging data.
internal static class SqliteImport
{
    public static void Register(SqliteConnection db)
    {
        db.CreateFunction("now", () => DateTimeOffset.UtcNow.UtcTicks);
        db.CreateFunction<string?, long?>("duration_ms", value => value == null ? null :
            TimeSpan.Parse(value, CultureInfo.InvariantCulture).Ticks / TimeSpan.TicksPerMillisecond, true);
        db.CreateFunction<long, TimeSpan>("as_duration", ms => TimeSpan.FromMilliseconds(ms), true);
        db.CreateFunction<string?, string, string?>("array_to_string", (value, separator) =>
            value == null ? null : string.Join(separator, JsonSerializer.Deserialize<string[]>(value)!), true);
        db.CreateFunction<string, string, string>("string_to_array", (value, separator) =>
            JsonSerializer.Serialize(value.Split(separator)), true);
    }

    private static object Value(object? value) => value switch
    {
        null => DBNull.Value,
        DateTimeOffset time => time.UtcTicks,
        DateTime time => time.ToUniversalTime().Ticks,
        string text => PgTarget.Clean(text),
        string[] strings => JsonSerializer.Serialize(strings.Select(s => s is null ? null : PgTarget.Clean(s))),
        _ => value,
    };

    public static long Stage(PgTarget target, string stage, IReadOnlyList<StageColumn> columns, IEnumerable<object?[]> rows, CancellationToken ct)
    {
        using var staging = target.CurrentTransaction is null
            ? ((SqliteConnection)target.Connection).BeginTransaction(deferred: true) : null;
        using var command = target.Connection.CreateCommand();
        command.Transaction = staging ?? target.CurrentTransaction;
        // No type affinity here. Values already have their destination representation.
        var names = string.Join(", ", columns.Select(c => c.Name));
        command.CommandText = $"DROP TABLE IF EXISTS temp.{stage}; CREATE TEMP TABLE {stage} ({names})";
        command.ExecuteNonQuery();
        var parameters = columns.Select(c => new SqliteParameter("@" + c.Name, DBNull.Value)).ToArray();
        command.CommandText = $"INSERT INTO {stage} VALUES ({string.Join(", ", parameters.Select(p => p.ParameterName))})";
        command.Parameters.AddRange(parameters);
        command.Prepare();
        long count = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < columns.Count; i++) parameters[i].Value = Value(row[i]);
            command.ExecuteNonQuery();
            count++;
        }
        staging?.Commit();
        return count;
    }

    public static DbCommand Command(PgTarget target, string sql, NpgsqlParameter[] parameters)
    {
        var command = target.Connection.CreateCommand();
        command.Transaction = target.CurrentTransaction;
        // Zip the parallel arrays once. Joining two json_each virtual tables by
        // index would scan the entire second array for every id on a large import.
        if (sql.Contains("FROM unnest(", StringComparison.Ordinal))
        {
            var arrays = parameters.ToDictionary(p => p.ParameterName, p => (Array)p.Value!);
            var ids = arrays["ids"];
            var updates = arrays.TryGetValue("vals", out var values);
            arrays.TryGetValue("names", out var names);
            var rows = Enumerable.Range(0, ids.Length).Select(i => new
            {
                id = ids.GetValue(i),
                name = names?.GetValue(i),
                value = Value((values ?? arrays["ats"]).GetValue(i)),
            });
            command.Parameters.Add(new SqliteParameter("@rows", JsonSerializer.Serialize(rows)));
            var source = updates
                ? "(SELECT value ->> 'id' AS id, value ->> 'value' AS v FROM json_each(@rows)) AS u"
                : "(SELECT value ->> 'id' AS id, value ->> 'name' AS name, value ->> 'value' AS at FROM json_each(@rows)) AS s";
            sql = Regex.Replace(sql, @"unnest\([@\w, ]+\) AS [us]\([\w, ]+\)", source);
            parameters = [];
        }
        command.CommandText = LocalSql(sql);
        foreach (var p in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@" + p.ParameterName;
            parameter.Value = p.Value is TimeSpan window ? window.Ticks : Value(p.Value);
            command.Parameters.Add(parameter);
        }
        return command;
    }

    // These are the importer's own fixed SQL templates. Neither file contents nor
    // user-supplied values enter this translation. Keep both providers on the same
    // matching predicates, selection of writable fields and conflict rules.
    private static string LocalSql(string sql)
    {
        sql = DistinctRows(sql);
        sql = Regex.Replace(sql, @"UPDATE (\w+) (\w+) SET\b", "UPDATE $1 AS $2 SET");
        sql = Regex.Replace(sql, @"FROM (stage_\w+) s\s+ON CONFLICT", "FROM $1 s WHERE true ON CONFLICT");
        sql = Regex.Replace(sql, @"interval '(\d+) seconds'", m =>
            (long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * TimeSpan.TicksPerSecond).ToString(CultureInfo.InvariantCulture));
        sql = Regex.Replace(sql, @"\(extract\(epoch FROM (\w+)\)\s*\*\s*1000\)::bigint::text", m =>
            m.Groups[1].Value is "duration" or "duration_at_previous" or "time_spent"
                ? $"duration_ms({m.Groups[1].Value})" : $"(({m.Groups[1].Value} - 621355968000000000) / 10000)");
        if (sql.Contains("FROM local_favorite", StringComparison.Ordinal))
            sql = sql.Replace("type::text", "CASE type WHEN 0 THEN 'friend' WHEN 1 THEN 'world' WHEN 2 THEN 'avatar' END");
        return sql
            .Replace(" = ANY(@ids)", " IN (SELECT value FROM json_each(@ids))")
            .Replace(" = ANY(@users)", " IN (SELECT value FROM json_each(@users))")
            .Replace("s.ctid", "s.rowid")
            .Replace("s.kind::presence_kind", "CASE s.kind WHEN 'online' THEN 0 WHEN 'active' THEN 1 WHEN 'offline' THEN 2 WHEN 'location' THEN 3 END")
            .Replace("s.previous_state::user_state", "CASE s.previous_state WHEN 'offline' THEN 0 WHEN 'active' THEN 1 WHEN 'online' THEN 2 END")
            .Replace("kind::text", "CASE kind WHEN 0 THEN 'online' WHEN 1 THEN 'active' WHEN 2 THEN 'offline' WHEN 3 THEN 'location' END")
            .Replace("t.kind = 'active'", "t.kind = 1")
            .Replace("kind = 'location' AND previous_state", "kind = 3 AND previous_state")
            .Replace("kind IN ('offline', 'active')", "kind IN (2, 1)")
            .Replace("kind = 'online' AND previous_state", "kind = 0 AND previous_state")
            .Replace("previous_state = 'online'", "previous_state = 2")
            .Replace("previous_state <> 'online'", "previous_state <> 2")
            .Replace("s.type::favorite_type", "CASE s.type WHEN 'friend' THEN 0 WHEN 'world' THEN 1 WHEN 'avatar' THEN 2 END")
            .Replace("'game_log'::visit_source", "1").Replace("source = 'game_log'", "source = 1")
            .Replace("ARRAY[]::text[]", "'[]'").Replace("to_json(bio_links)", "bio_links")
            .Replace("json_build_array(", "json_array(").Replace("position('.' in type)", "instr(type, '.')")
            .Replace("chr(31)", "char(31)").Replace("E'\\n'", "char(10)").Replace("E'\n'", "char(10)")
            .Replace("timestamptz 'epoch'", "621355968000000000").Replace("'epoch'", "621355968000000000")
            .Replace("u.v::bigint * interval '1 millisecond'", "CAST(u.v AS INTEGER) * 10000")
            .Replace("duration_at_previous = (CAST(u.v AS INTEGER) * 10000)", "duration_at_previous = as_duration(CAST(u.v AS INTEGER))")
            .Replace("u.v::integer", "CAST(u.v AS INTEGER)").Replace("u.v::boolean", "(u.v = 'true')")
            .Replace("block::text", "CASE WHEN block THEN 'true' ELSE 'false' END")
            .Replace("mute::text", "CASE WHEN mute THEN 'true' ELSE 'false' END")
            .Replace("opted_out::text", "CASE WHEN opted_out THEN 'true' ELSE 'false' END")
            .Replace("::text", "")
            .Replace("GREATEST(t.time_spent, s.time)", "CASE WHEN duration_ms(t.time_spent) < duration_ms(s.time) THEN s.time ELSE t.time_spent END")
            .Replace("t.time_spent < s.time", "duration_ms(t.time_spent) < duration_ms(s.time)")
            .Replace("LEAST(", "min(").Replace("GREATEST(", "max(");
    }

    // Compare selects order the file rows, for example newest memo first. Inserts
    // use the first staged row per key and keep their own NOT EXISTS predicate.
    private static string DistinctRows(string sql)
    {
        if (!sql.Contains("DISTINCT ON", StringComparison.Ordinal)) return sql;
        sql = Regex.Replace(sql, @"SELECT DISTINCT ON \(([\w, ]+)\) \* FROM (stage_\w+)(.*?) ORDER BY ([\w, ]+)\) f",
            "SELECT * FROM (SELECT *, row_number() OVER (PARTITION BY $1 ORDER BY $4, rowid) AS rn FROM $2$3) WHERE rn = 1) f",
            RegexOptions.Singleline);
        var insert = Regex.Match(sql, @"SELECT DISTINCT ON \((s\.[\w., ]+)\)");
        if (!insert.Success) return sql;
        // Apply NOT EXISTS before choosing one row per key. Two transitions can
        // share a timestamp even when only one was already recorded on the server.
        var keys = insert.Groups[1].Value;
        sql = sql.Replace(insert.Value, "SELECT");
        return Regex.Replace(sql, @"FROM (stage_\w+) s\b(.*?)(?=\s+ON CONFLICT|$)",
            $"FROM (SELECT s.*, row_number() OVER (PARTITION BY {keys} ORDER BY s.rowid) AS rn FROM $1 s$2) s WHERE rn = 1",
            RegexOptions.Singleline);
    }
}
