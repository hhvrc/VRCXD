namespace VRCX.Common.Features.LegacyImport;

/// <summary>One row the check found, in one of its classes. Values are the fields the table compares, as text.</summary>
public sealed record ComparedRow(string UserId, DateTimeOffset At, string Group, Dictionary<string, string?> File, Dictionary<string, string?> Server, List<string> Differing, Uptime? ServerWas = null);

/// <summary>Pairs and gaps for one presence kind or notification type.</summary>
public sealed class ComparisonCounts
{
    public long Matched { get; set; }
    public long Differs { get; set; }
    public long OnlyInFile { get; set; }
    public long OnlyOnServer { get; set; }
}

/// <summary>
/// What the check found for one pair of tables: the file's rows and the server's, paired one to one
/// (the same user, the same kind of event, at most the match window apart). The window it looked in
/// is part of the answer, since a row at its edge may only not have been written yet.
/// </summary>
public sealed class TableComparison(string source, string target)
{
    public string Source { get; } = source;
    public string Target { get; } = target;
    /// <summary>The window both sides were compared in: the server's first row up to the older of the two newest rows, less a margin.</summary>
    /// <summary>Whether the import takes a choice (skip, overwrite) for this table yet. The check reads others too.</summary>
    public bool Choosable { get; set; }
    /// <summary>The table is state, not events (a memo, a favorite): every row was compared, whatever its time, so there is no window.</summary>
    public bool Windowless { get; set; }
    public DateTimeOffset? WindowFrom { get; set; }
    public DateTimeOffset? WindowTo { get; set; }
    /// <summary>File rows that were copies of one another (every account kept one) and were folded into one.</summary>
    public long Folded { get; set; }
    public long FileRows { get; set; }
    public long ServerRows { get; set; }
    /// <summary>Rows outside the window: not judged either way.</summary>
    public long FileOutsideWindow { get; set; }
    public long ServerOutsideWindow { get; set; }
    /// <summary>Paired, and every field both sides hold is the same.</summary>
    public long Matched { get; set; }
    /// <summary>Of the matches, feed changes paired by identical content outside the time window.</summary>
    public long MatchedByContent { get; set; }
    internal long DurationOnly { get; set; }
    public Dictionary<string, ComparisonCounts> PresenceByKind { get; } = [];
    public Dictionary<string, ComparisonCounts> NotificationByType { get; } = [];
    /// <summary>Paired, and at least one field differs (<see cref="Columns"/> says which and how often).</summary>
    public long Differs { get; set; }
    public long OnlyInFile { get; set; }
    /// <summary>Of the rows only in the file: how many the server could not have recorded because it was not running, how many fell while it was (a gap to look into), and how many are older than its uptime record.</summary>
    public long OnlyInFileWhileDown { get; set; }
    public long OnlyInFileWhileUp { get; set; }
    public long OnlyInFileBeforeRecords { get; set; }
    public long OnlyOnServer { get; set; }
    /// <summary>Median of server time minus file time over the pairs, in milliseconds: how far apart the two apps stamp the same moment.</summary>
    public double? ClockOffsetMs { get; set; }
    /// <summary>The fields this table is compared on, and which the server refills from VRChat or the import cannot overwrite.</summary>
    public List<CompareColumn> Compared { get; set; } = [];
    public Dictionary<string, long> Columns { get; } = [];
    public List<ComparedRow> SampleDiffers { get; } = [];
    public List<ComparedRow> SampleOnlyInFile { get; } = [];
    public List<ComparedRow> SampleOnlyOnServer { get; } = [];
    public List<string> Notes { get; } = [];
}
