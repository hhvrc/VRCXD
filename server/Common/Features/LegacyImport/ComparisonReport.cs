using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VRCX.Common.Features.LegacyImport;

/// <summary>
/// The check's result as a file: JSON for tools (every number and every kept sample row) and Markdown
/// to read or to hand over (the summary, then the samples). Both hold real names and ids, so they are
/// only ever a download or written to a folder git ignores, never into the repository.
/// </summary>
public static class ComparisonReport
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    public static string ToJson(ImportReport report) =>
        JsonSerializer.Serialize(new { generatedAt = DateTimeOffset.UtcNow, comparisons = report.Comparisons, liveComparisons = report.LiveComparisons, notes = report.Notes }, JsonOptions);

    public static string ToMarkdown(ImportReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# VRCX database against VRCXD");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Made {DateTimeOffset.UtcNow:u}. Rows are paired one to one by user, kind and time. Unpaired bio changes can also match by identical content. This file holds real names and ids: do not commit or post it.");
        sb.AppendLine();
        foreach (var note in report.Notes) sb.AppendLine("- " + note);
        if (report.LiveComparisons.Count > 0) Tables(sb, "Estimated live overlap", report.LiveComparisons);
        Tables(sb, "Import history", report.Comparisons);
        return sb.ToString();
    }

    private static void Tables(StringBuilder sb, string title, List<TableComparison> comparisons)
    {
        sb.AppendLine();
        sb.AppendLine("## " + title);
        sb.AppendLine();
        sb.AppendLine("| Table | In file | On server | Matched | Differ | Only in file | Only on server | Outside window | Clock offset |");
        sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach (var c in comparisons)
        {
            var offset = c.ClockOffsetMs is { } ms ? $"{ms / 1000:0.0} s" : "";
            sb.AppendLine(CultureInfo.InvariantCulture, $"| `{c.Target}` | {c.FileRows} | {c.ServerRows} | {c.Matched} | {c.Differs} | {c.OnlyInFile} | {c.OnlyOnServer} | {c.FileOutsideWindow} + {c.ServerOutsideWindow} | {offset} |");
        }
        foreach (var c in comparisons)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"### {c.Source} and `{c.Target}`");
            sb.AppendLine();
            if (c.WindowFrom is { } from && c.WindowTo is { } to) sb.AppendLine(CultureInfo.InvariantCulture, $"Window {from:u} to {to:u}. {c.Folded} copies folded.");
            if (!c.Windowless && c.OnlyInFile > 0)
                sb.AppendLine(CultureInfo.InvariantCulture, $"\nOf the {c.OnlyInFile} rows only in the file, {c.OnlyInFileWhileDown} fell while the server was not running, {c.OnlyInFileWhileUp} while it was (look at these), and {c.OnlyInFileBeforeRecords} before it recorded when it ran.");
            foreach (var note in c.Notes) sb.AppendLine("- " + note);
            if (c.MatchedByContent > 0)
                sb.AppendLine(CultureInfo.InvariantCulture, $"{c.MatchedByContent} {c.Source.Replace("feed_", "")} changes matched by content outside the time tolerance. These pairs are excluded from the clock offset.");
            var breakdown = c.Target == "notifications" ? c.NotificationByType : c.PresenceByKind;
            if (breakdown.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(c.Target == "notifications"
                    ? "| Notification type | Matched | Differ | Only in file | Only on server |"
                    : "| Presence | Matched | Differ | Only in file | Only on server |");
                sb.AppendLine("| --- | ---: | ---: | ---: | ---: |");
                foreach (var (kind, counts) in breakdown.OrderBy(x => x.Key, StringComparer.Ordinal))
                    sb.AppendLine(CultureInfo.InvariantCulture, $"| {kind} | {counts.Matched} | {counts.Differs} | {counts.OnlyInFile} | {counts.OnlyOnServer} |");
                sb.AppendLine();
            }
            if (c.Columns.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Fields that differ: " + string.Join(", ", c.Columns.OrderByDescending(x => x.Value).Select(x => $"`{x.Key}` {x.Value}")));
            }
            Samples(sb, "Differ", c.SampleDiffers, c.Differs);
            Samples(sb, "Only in the file", c.SampleOnlyInFile, c.OnlyInFile);
            Samples(sb, "Only on the server", c.SampleOnlyOnServer, c.OnlyOnServer);
        }
    }

    private static void Samples(StringBuilder sb, string title, List<ComparedRow> rows, long total)
    {
        if (rows.Count == 0) return;
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"#### {title} ({rows.Count} of {total})");
        sb.AppendLine();
        foreach (var row in rows)
        {
            sb.Append("- ");
            if (row.At != DateTimeOffset.UnixEpoch) sb.Append(CultureInfo.InvariantCulture, $"{row.At:u} ");
            sb.Append(CultureInfo.InvariantCulture, $"`{row.UserId}` {row.Group.Replace("\u001f", " / ")}");
            if (row.Differing.Count > 0)
                sb.Append(": ").Append(string.Join("; ", row.Differing.Select(d => $"{d} file `{row.File.GetValueOrDefault(d)}` server `{row.Server.GetValueOrDefault(d)}`")));
            else
            {
                var values = (row.File.Count > 0 ? row.File : row.Server).Where(v => v.Value is not null);
                sb.Append(": ").Append(string.Join("; ", values.Select(v => $"{v.Key} `{v.Value}`")));
                if (row.ServerWas is { } was) sb.Append($" (server {was.ToString().ToLowerInvariant()})");
            }
            sb.AppendLine();
        }
    }
}
