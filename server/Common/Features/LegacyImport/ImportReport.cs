using System.Text;

namespace VRCX.Common.Features.LegacyImport;

/// <summary>What happened to one source table (or one derived set of rows).</summary>
public sealed class TableReport(string source, string target)
{
    public string Source { get; } = source;
    public string Target { get; } = target;
    /// <summary>Rows read from the source table.</summary>
    public long Read { get; set; }
    /// <summary>Rows built for the target (after skips; several source rows can make one, a join and its leave make one visit).</summary>
    public long Candidates { get; set; }
    /// <summary>Rows actually added. Null in a dry run, which does not look at Postgres.</summary>
    public long? Inserted { get; set; }
    /// <summary>Existing rows completed or corrected (a stay's missing leave time, a friendship's start).</summary>
    public long Updated { get; set; }
    public Dictionary<string, long> Skipped { get; } = [];

    /// <summary>Candidates that were already there (imported before, or recorded by this server itself).</summary>
    public long? AlreadyPresent => Inserted is { } i ? Candidates - i : null;

    public void Skip(string reason, long count = 1)
    {
        if (count <= 0) return;
        Skipped[reason] = Skipped.GetValueOrDefault(reason) + count;
    }
}

/// <summary>One value an overwrite changed on the server.</summary>
public sealed record OverwrittenValue(string Table, string RowId, string UserId, DateTimeOffset At, string Column, string? Old, string New);

public sealed class ImportReport
{
    public bool DryRun { get; init; }
    /// <summary>The run only compared the file with the server and wrote nothing.</summary>
    public bool Compare { get; init; }
    public List<TableComparison> Comparisons { get; } = [];
    public List<TableComparison> LiveComparisons { get; } = [];
    /// <summary>Every value an overwrite replaced, with what it was: the way back.</summary>
    public List<OverwrittenValue> Overwritten { get; } = [];
    public List<TableReport> Tables { get; } = [];
    public List<string> Notes { get; } = [];
    public TimeSpan Elapsed { get; set; }

    public TableReport Table(string source, string target)
    {
        var existing = Tables.FirstOrDefault(t => t.Source == source && t.Target == target);
        if (existing is not null) return existing;
        var report = new TableReport(source, target);
        Tables.Add(report);
        return report;
    }

    public string ToText()
    {
        var sb = new StringBuilder();
        sb.AppendLine(DryRun ? "VRCX legacy import: DRY RUN (source read only, Postgres not contacted)" : "VRCX legacy import");
        foreach (var t in Tables)
        {
            sb.Append($"{t.Source} -> {t.Target}: read {t.Read}, ");
            sb.Append(DryRun ? $"would import {t.Candidates}" : $"candidates {t.Candidates}, inserted {t.Inserted}, already present {t.AlreadyPresent}");
            if (t.Updated > 0) sb.Append($", updated {t.Updated}");
            if (t.Skipped.Count > 0)
                sb.Append(", skipped ").Append(string.Join("; ", t.Skipped.OrderByDescending(s => s.Value).Select(s => $"{s.Value} {s.Key}")));
            sb.AppendLine();
        }
        foreach (var c in Comparisons.Concat(LiveComparisons))
        {
            if (LiveComparisons.Contains(c)) sb.Append("Live estimate: ");
            sb.Append($"{c.Source} vs {c.Target}: {c.Matched} matched, {c.Differs} differ, {c.OnlyInFile} only in the file, {c.OnlyOnServer} only on the server");
            if (c.WindowFrom is { } from && c.WindowTo is { } to) sb.Append($" (window {from:u} to {to:u})");
            if (c.ClockOffsetMs is { } offset) sb.Append($", clock offset {offset / 1000:0.0}s");
            sb.AppendLine();
            if (c.MatchedByContent > 0) sb.AppendLine($"    {c.MatchedByContent} matched by transition content outside the time tolerance");
            foreach (var (kind, counts) in c.PresenceByKind.Concat(c.NotificationByType))
                sb.AppendLine($"    {kind}: {counts.Matched} matched, {counts.Differs} differ, {counts.OnlyInFile} only in the file, {counts.OnlyOnServer} only on the server");
            foreach (var column in c.Columns.OrderByDescending(x => x.Value)) sb.AppendLine($"    {column.Key} differs in {column.Value}");
            foreach (var note in c.Notes) sb.AppendLine("    " + note);
        }
        if (Overwritten.Count > 0) sb.AppendLine($"overwrote {Overwritten.Count} values (the old ones are in the report)");
        foreach (var note in Notes) sb.AppendLine("note: " + note);
        sb.AppendLine($"took {Elapsed.TotalSeconds:0.0}s");
        return sb.ToString();
    }
}
