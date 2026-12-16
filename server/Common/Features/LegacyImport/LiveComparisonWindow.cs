namespace VRCX.Common.Features.LegacyImport;

/// <summary>
/// VRCX records observations but no process heartbeat. Estimate activity near each observation,
/// keeping only moments also covered by a server run. Quiet periods remain unjudged.
/// </summary>
public sealed class LiveComparisonWindow
{
    private readonly ServerUptime _uptime;
    private readonly List<(DateTimeOffset Start, DateTimeOffset End)> _intervals = [];

    private LiveComparisonWindow(ServerUptime uptime) => _uptime = uptime;

    public DateTimeOffset From => _intervals[0].Start;
    public DateTimeOffset To => _intervals[^1].End;

    public bool Contains(DateTimeOffset at)
    {
        var lo = 0;
        var hi = _intervals.Count;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (_intervals[mid].End < at) lo = mid + 1;
            else hi = mid;
        }
        return lo < _intervals.Count && _intervals[lo].Start <= at && _uptime.At(at) == Uptime.Up;
    }

    internal static LiveComparisonWindow? Create(ServerUptime uptime, IEnumerable<DateTimeOffset> observations, LegacyImportOptions options)
    {
        if (uptime.FirstStart is not { } first) return null;
        var times = observations.Where(at => uptime.At(at) == Uptime.Up).ToList();
        if (times.Count == 0) return null;
        times.Sort();
        var window = new LiveComparisonWindow(uptime);
        var intervals = window._intervals;
        var from = options.CompareFrom is { } lower && lower > first ? lower : first;
        var to = options.CompareTo ?? times[^1] - TableComparer.Margin;
        foreach (var at in times)
        {
            var start = at - from <= options.MatchWindow ? from : at - options.MatchWindow;
            var end = to - at <= options.MatchWindow ? to : at + options.MatchWindow;
            if (end < start) continue;
            if (intervals.Count > 0 && intervals[^1].End >= start)
                intervals[^1] = (intervals[^1].Start, end);
            else intervals.Add((start, end));
        }
        return intervals.Count == 0 ? null : window;
    }
}
