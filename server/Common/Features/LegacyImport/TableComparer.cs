using Npgsql;

namespace VRCX.Common.Features.LegacyImport;

/// <summary>A field both sides hold. Compared as text, or as milliseconds within <paramref name="ToleranceMs"/>. One the server refills from VRChat (a name) is marked, since an overwrite of it can be undone by the next sync.</summary>
/// <summary>
/// <paramref name="Db"/> is the column's name in the real table when it differs, and <paramref name="Cast"/> the SQL that turns the compared
/// text (<c>v</c>) back into the column's type for an overwrite (milliseconds to an interval, joined lines to an array); without one the text is written as it is.
/// </summary>
public sealed record CompareColumn(string Name, double? ToleranceMs = null, bool FilledFromVrchat = false, bool Overwritable = true, [property: System.Text.Json.Serialization.JsonIgnore] string? Db = null, [property: System.Text.Json.Serialization.JsonIgnore] string? Cast = null);

/// <summary>
/// How one table is compared. Both selects give <c>user_id, grp, at, note, key, v0 .. vN</c> (text except
/// <c>at</c>; <c>key</c> is the server row's id, null on the file side): <c>grp</c> is what must be equal for two rows to be the same event (the kind, and for a
/// location its tag), <c>note</c> marks a server row that is only ever a partner, never a finding.
/// The file select reads the staging table; the server select reads the real one.
/// <paramref name="ContentWindow"/> allows a report to match complete feed transitions left over after time pairing.
/// <paramref name="Stage"/> is the staging table the import fills, <paramref name="Table"/> the real table an overwrite changes (the target's
/// name without its note), and <paramref name="KeyExpr"/> what a server row's <c>key</c> is when it is not the table's bigint id
/// (a SQL expression over <c>t</c>, equal to the key text). A table that is state and not events (a memo, a favorite) has no
/// window: <paramref name="Windowed"/> false compares every row, whatever its time.
/// </summary>
public sealed record CompareSpec(string Source, string Target, string FileSelect, string ServerSelect, CompareColumn[] Columns, string? IgnoreUnpairedServerNote = null, TimeSpan? PairWindow = null, bool Choosable = true, string? Stage = null, string? Table = null, string? KeyExpr = null, bool Windowed = true, TimeSpan? ContentWindow = null);

/// <summary>
/// Pairs the rows of the file with the rows of the server in one pass over both, sorted by user, kind
/// and time: the next file row and server row of a group are one event when they are less than the
/// window apart, otherwise the earlier is alone. Nothing is held but one group at a time, so a feed of
/// millions of rows costs no more memory than its busiest friend.
/// </summary>
public static partial class TableComparer
{
    /// <summary>A row still being written is not missing: the window ends this long before the newest row of the older side.</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromMinutes(10);

    private sealed record Row(string UserId, string Group, DateTimeOffset At, string? Note, string? Key, string?[] Values);

    /// <summary>A pair that differs, handed to whoever asked to act on it: the server row, and the file's and the server's value of each column that differs.</summary>
    public sealed record DifferingPair(string ServerKey, string UserId, DateTimeOffset At, IReadOnlyList<(string Column, string? File, string? Server)> Columns);

    public static async Task<TableComparison> CompareAsync(PgTarget pg, CompareSpec spec, TimeSpan window, DateTimeOffset? from, DateTimeOffset? to, int samples, CancellationToken ct, Action<DifferingPair>? onDiffering = null, ServerUptime? uptime = null, LiveComparisonWindow? live = null)
    {
        var result = new TableComparison(spec.Source, spec.Target) { Compared = [.. spec.Columns], Choosable = spec.Choosable, Windowless = !spec.Windowed };
        var names = string.Concat(Enumerable.Range(0, spec.Columns.Length).Select(i => $", v{i}"));
        var shape = $"AS t(user_id, grp, at, note, key{names})";
        var (fileMin, fileMax, fileCount) = await BoundsAsync(pg, $"({spec.FileSelect}) {shape}", ct);
        var (serverMin, serverMax, serverCount) = await BoundsAsync(pg, $"({spec.ServerSelect}) {shape}", ct);
        result.FileRows = fileCount;
        result.ServerRows = serverCount;
        if (spec.Windowed && live is null && (fileCount == 0 || serverCount == 0))
        {
            result.Notes.Add(serverCount == 0 ? "this server has no rows of this kind, so there is nothing to compare with" : "the file has no rows of this kind");
            result.FileOutsideWindow = fileCount;
            result.ServerOutsideWindow = serverCount;
            return result;
        }
        // A file row stamped a moment before the server's first is the same event, so the window starts one match window early.
        var lo = DateTimeOffset.MinValue;
        var hi = DateTimeOffset.MaxValue;
        if (spec.Windowed)
        {
            result.WindowFrom = lo = from ?? serverMin - window ?? lo;
            result.WindowTo = hi = to ?? (fileMax < serverMax ? fileMax : serverMax) - Margin ?? hi;
        }
        if (hi < lo)
        {
            result.Notes.Add("the window is empty: the two sides do not overlap in time");
            result.FileOutsideWindow = fileCount;
            result.ServerOutsideWindow = serverCount;
            return result;
        }

        var sql = $"""
            SELECT side, user_id, grp, at, note, key{names} FROM (
                SELECT 0 AS side, * FROM ({spec.FileSelect}) {shape}
                UNION ALL
                SELECT 1 AS side, * FROM ({spec.ServerSelect}) {shape}) x
            ORDER BY user_id, grp, at, side
            """;
        var sampling = new Sampling(samples);
        var offsets = new List<int>();
        var file = new List<Row>();
        var server = new List<Row>();
        string? userId = null, group = null;
        await using var command = pg.Connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 1800;
        command.Transaction = pg.CurrentTransaction;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var side = reader.GetInt32(0);
            var row = new Row(reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                Enumerable.Range(0, spec.Columns.Length).Select(i => reader.IsDBNull(6 + i) ? null : reader.GetString(6 + i)).ToArray());
            if (row.At < lo || row.At > hi || (live is not null && !live.Contains(row.At)))
            {
                if (side == 0) result.FileOutsideWindow++;
                else result.ServerOutsideWindow++;
                continue;
            }
            if (row.UserId != userId || row.Group != group)
            {
                Flush(spec, result, file, server, spec.PairWindow ?? window, offsets, sampling, onDiffering, uptime ?? ServerUptime.None);
                userId = row.UserId;
                group = row.Group;
            }
            (side == 0 ? file : server).Add(row);
        }
        Flush(spec, result, file, server, spec.PairWindow ?? window, offsets, sampling, onDiffering, uptime ?? ServerUptime.None);
        sampling.Finish(result);
        if (result.DurationOnly > 0)
            result.Notes.Add($"{result.DurationOnly} of {result.Differs} differing presence pairs differ only in duration. VRCX starts timing existing visits again when it starts. The server can remember an earlier arrival.");

        if (offsets.Count > 0)
        {
            offsets.Sort();
            result.ClockOffsetMs = offsets.Count % 2 == 1 ? offsets[offsets.Count / 2] : (offsets[offsets.Count / 2 - 1] + offsets[offsets.Count / 2]) / 2.0;
        }
        return result;
    }

    private static async Task<(DateTimeOffset? Min, DateTimeOffset? Max, long Count)> BoundsAsync(PgTarget pg, string from, CancellationToken ct)
    {
        var rows = await pg.QueryAsync($"SELECT min(at), max(at), count(*) FROM {from}",
            r => (r.IsDBNull(0) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(0), r.IsDBNull(1) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(1), r.GetInt64(2)), ct);
        return rows[0];
    }

    private static void Flush(CompareSpec spec, TableComparison result, List<Row> file, List<Row> server, TimeSpan window, List<int> offsets, Sampling sampling, Action<DifferingPair>? onDiffering, ServerUptime uptime)
    {
        if (spec.Target == "notifications")
        {
            CompareNotifications(result, file, server, window, sampling, onDiffering, uptime, spec, offsets);
            file.Clear();
            server.Clear();
            return;
        }
        if (spec.Target == "user_avatar_changes" && file.Count > 0 && server.Count > 0)
            PairAvatarTransitions(file, server, window, (f, s) => Pair(spec, result, f, s, offsets, sampling, onDiffering));

        var delayed = onDiffering is null && spec.ContentWindow is { } limit ? new DelayedTransitions(limit) : null;
        void Unpaired(Row row, bool onServer)
        {
            if (delayed is null) Alone(spec, result, row, onServer, sampling, uptime);
            else delayed.Add(row, onServer);
        }

        int i = 0, j = 0;
        while (i < file.Count && j < server.Count)
        {
            var delta = server[j].At - file[i].At;
            if (delta.Duration() <= window)
            {
                Pair(spec, result, file[i], server[j], offsets, sampling, onDiffering);
                i++;
                j++;
            }
            else if (delta < TimeSpan.Zero) Unpaired(server[j++], true);
            else Unpaired(file[i++], false);
        }
        while (i < file.Count) Unpaired(file[i++], false);
        while (j < server.Count) Unpaired(server[j++], true);
        delayed?.Finish(result, (row, onServer) => Alone(spec, result, row, onServer, sampling, uptime));
        file.Clear();
        server.Clear();
    }

    private static void Pair(CompareSpec spec, TableComparison result, Row f, Row s, List<int> offsets, Sampling sampling, Action<DifferingPair>? onDiffering)
    {
        if (spec.Windowed) offsets.Add((int)(s.At - f.At).TotalMilliseconds);
        var differing = new List<string>();
        var values = new List<(string, string?, string?)>();
        for (var c = 0; c < spec.Columns.Length; c++)
        {
            // A field one side does not hold is not a difference: the original and the server keep
            // different columns, and a missing value says nothing about the other's.
            if (f.Values[c] is not { } a || s.Values[c] is not { } b) continue;
            var column = spec.Columns[c];
            var same = column.ToleranceMs is { } tolerance && double.TryParse(a, out var x) && double.TryParse(b, out var y)
                ? Math.Abs(x - y) <= tolerance
                : a == b;
            if (same) continue;
            differing.Add(column.Name);
            values.Add((column.Name, a, b));
            result.Columns[column.Name] = result.Columns.GetValueOrDefault(column.Name) + 1;
        }
        var kind = CountsFor(result, f);
        if (differing.Count == 0)
        {
            result.Matched++;
            if (kind is not null) kind.Matched++;
            return;
        }
        if (result.Target == "presence_events" && differing is ["duration"]) result.DurationOnly++;
        result.Differs++;
        if (kind is not null) kind.Differs++;
        if (s.Key is { } key) onDiffering?.Invoke(new DifferingPair(key, f.UserId, f.At, values));
        sampling.Differs.Keep(spec, f, s, differing);
    }

    private static void Alone(CompareSpec spec, TableComparison result, Row row, bool onServer, Sampling sampling, ServerUptime uptime)
    {
        if (onServer)
        {
            // A partner row (an "active" that closes an original "offline") that found no partner is not a finding.
            if (spec.IgnoreUnpairedServerNote is { } note && row.Note == note) return;
            result.OnlyOnServer++;
            if (CountsFor(result, row) is { } kind) kind.OnlyOnServer++;
            sampling.Server.Keep(spec, null, row);
        }
        else
        {
            result.OnlyInFile++;
            if (!spec.Windowed)
            {
                sampling.File.Keep(spec, row, null);
                return;
            }
            var was = uptime.At(row.At);
            if (was == Uptime.Down) result.OnlyInFileWhileDown++;
            else if (was == Uptime.Up) result.OnlyInFileWhileUp++;
            else result.OnlyInFileBeforeRecords++;
            if (CountsFor(result, row) is { } kind) kind.OnlyInFile++;
            // Historical imports can otherwise crowd every gap during known uptime
            // out of the samples, even when only a handful need investigation.
            var reservoir = was == Uptime.Up ? sampling.WhileUp : sampling.File;
            reservoir.Keep(spec, row, null, was: was);
        }
    }

    private static ComparisonCounts? CountsFor(TableComparison result, Row row)
    {
        var breakdown = result.Target switch
        {
            "presence_events" => result.PresenceByKind,
            "notifications" => result.NotificationByType,
            _ => null,
        };
        if (breakdown is null) return null;
        var kind = result.Target == "notifications" ? row.Values[0] ?? "unknown"
            : row.Group.StartsWith("location:", StringComparison.Ordinal) ? "location" : row.Group;
        if (!breakdown.TryGetValue(kind, out var counts))
            breakdown[kind] = counts = new ComparisonCounts();
        return counts;
    }

    private sealed class Sampling(int limit)
    {
        public Reservoir Differs { get; } = new(limit);
        public Reservoir File { get; } = new(limit);
        public Reservoir WhileUp { get; } = new(limit);
        public Reservoir Server { get; } = new(limit);

        public void Finish(TableComparison result)
        {
            Differs.CopyTo(result.SampleDiffers);
            WhileUp.CopyTo(result.SampleOnlyInFile);
            File.CopyTo(result.SampleOnlyInFile);
            Server.CopyTo(result.SampleOnlyOnServer);
        }
    }

    // Rows arrive in user order. Keep a random row for each sampled user so one busy friend
    // cannot crowd out everyone else. A second reservoir across all dates fills any spare slots.
    private sealed class Reservoir(int limit)
    {
        private readonly Random _random = new(42);
        private readonly List<ComparedRow> _users = [];
        private readonly List<ComparedRow> _rows = [];
        private string? _user;
        private long _usersSeen, _rowsSeen, _forUser, _userSlot;

        public void Keep(CompareSpec spec, Row? file, Row? server, List<string>? differing = null, Uptime? was = null)
        {
            if (limit <= 0) return;
            var any = (file ?? server)!;
            if (any.UserId != _user)
            {
                _user = any.UserId;
                _userSlot = Slot(++_usersSeen);
                _forUser = 0;
            }
            var replaceUser = _userSlot < limit && _random.NextInt64(++_forUser) == 0;
            var rowSlot = Slot(++_rowsSeen);
            if (!replaceUser && rowSlot >= limit) return;

            Dictionary<string, string?> Values(Row? row) => row is null ? [] : spec.Columns.Select((c, i) => (c.Name, row.Values[i])).ToDictionary(x => x.Name, x => x.Item2);
            var sample = new ComparedRow(any.UserId, any.At, any.Group, Values(file), Values(server), differing ?? [], was);
            if (replaceUser) Put(_users, (int)_userSlot, sample);
            if (rowSlot < limit) Put(_rows, (int)rowSlot, sample);
        }

        private long Slot(long seen) => seen <= limit ? seen - 1 : _random.NextInt64(seen);

        private static void Put(List<ComparedRow> rows, int slot, ComparedRow sample)
        {
            if (slot == rows.Count) rows.Add(sample);
            else rows[slot] = sample;
        }

        public void CopyTo(List<ComparedRow> target)
        {
            var rows = _rowsSeen <= limit ? _rows : _users.Union<ComparedRow>(_rows, ReferenceEqualityComparer.Instance);
            target.AddRange(rows.Take(limit - target.Count));
        }
    }
}
