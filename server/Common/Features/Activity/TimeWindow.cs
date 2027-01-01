using System.Globalization;
using System.Text.RegularExpressions;
using VRCX.Common.Errors;
using VRCX.Common.Problems;

namespace VRCX.Common.Features.Activity;

/// <summary>
/// A period a read covers, from <see cref="From"/> up to but not including <see cref="To"/>, and the
/// caller's offset from UTC in minutes (local time is UTC plus the offset; Berlin in winter is 60).
/// The offset decides where a calendar period begins and which local hour, weekday or day a moment
/// falls into. One parser serves the REST endpoints and the MCP tools, so both take the same forms.
/// </summary>
public sealed partial record TimeWindow(DateTimeOffset From, DateTimeOffset To, int UtcOffsetMinutes, string Label)
{
    /// <summary>The forms <see cref="Parse"/> takes, for error messages and tool descriptions.</summary>
    public const string Forms = "7d, 24h, 2w, 6m, 1y, today, yesterday, this week, last week, this month, last month, this year, last year, 2026, 2026-10, 2026-10-05, all, or two ISO 8601 instants as from/to";

    private const int MaxOffsetMinutes = 14 * 60;

    [System.Text.Json.Serialization.JsonIgnore]
    public TimeSpan Length => To - From;

    /// <summary>The window of the same length that ends where this one begins.</summary>
    public TimeWindow Previous() => new(From - Length, From, UtcOffsetMinutes, $"the period before {Label}");

    /// <summary>A day of the caller's calendar as text, for sentences about the window.</summary>
    public string LocalDate(DateTimeOffset at) => at.ToOffset(TimeSpan.FromMinutes(UtcOffsetMinutes)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static int ClampOffset(int utcOffsetMinutes) => Math.Clamp(utcOffsetMinutes, -MaxOffsetMinutes, MaxOffsetMinutes);

    /// <summary>
    /// The window a caller asked for: <paramref name="text"/> in one of <see cref="Forms"/>, or
    /// explicit instants, or the older <paramref name="days"/> back from now. With none of them it
    /// is <paramref name="fallback"/>. Text together with instants is refused rather than guessed at.
    /// </summary>
    public static Result<TimeWindow> Parse(string? text, DateTimeOffset? from, DateTimeOffset? to, int? days, int utcOffsetMinutes, DateTimeOffset now, string fallback = "30d")
    {
        var given = Given(text, from, to, days, utcOffsetMinutes, now);
        if (given is VrcxProblem problem) return problem;
        if (given is TimeWindow window) return window;
        return Named(fallback, ClampOffset(utcOffsetMinutes), now.ToUniversalTime())!;
    }

    /// <summary>The same, but null when the caller gave no period at all: for reads where no period means everything.</summary>
    public static Result<TimeWindow?> Given(string? text, DateTimeOffset? from, DateTimeOffset? to, int? days, int utcOffsetMinutes, DateTimeOffset now)
    {
        var offset = ClampOffset(utcOffsetMinutes);
        now = now.ToUniversalTime();
        text = text?.Trim();
        if (!string.IsNullOrEmpty(text))
        {
            if (from is not null || to is not null) return ActivityError.BadTimeWindow("Give either a named period or from/to instants, not both.");
            return Named(text, offset, now) is { } named ? named : ActivityError.BadTimeWindow($"\"{text}\" is not a period. Use one of: {Forms}.");
        }
        if (from is not null || to is not null)
        {
            var start = (from ?? DateTimeOffset.UnixEpoch).ToUniversalTime();
            var end = (to ?? now).ToUniversalTime();
            if (end <= start) return ActivityError.BadTimeWindow("`to` must be after `from`.");
            return new TimeWindow(start, end, offset, from is null ? $"up to {Iso(end)}" : $"{Iso(start)} to {Iso(end)}");
        }
        if (days is > 0) return Named($"{Math.Min(days.Value, 36500)}d", offset, now);
        return (TimeWindow?)null;
    }

    private static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);

    private static TimeWindow? Named(string text, int offset, DateTimeOffset now)
    {
        var span = TimeSpan.FromMinutes(offset);
        var local = now.ToOffset(span);
        var today = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, span);
        // Weeks begin on Monday, as ISO 8601 has them and as the weekday numbers of the results do.
        var monday = today.AddDays(-(((int)local.DayOfWeek + 6) % 7));
        var month = new DateTimeOffset(local.Year, local.Month, 1, 0, 0, 0, span);
        var year = new DateTimeOffset(local.Year, 1, 1, 0, 0, 0, span);
        TimeWindow Of(DateTimeOffset start, DateTimeOffset end, string label) => new(start.ToUniversalTime(), end.ToUniversalTime(), offset, label);

        var name = Spaces().Replace(text.ToLowerInvariant().Replace('_', ' ').Replace('-', ' '), " ").Trim();
        switch (name)
        {
            case "all" or "all time" or "ever" or "everything": return Of(DateTimeOffset.UnixEpoch, now, "all time");
            case "today": return Of(today, now, "today");
            case "yesterday": return Of(today.AddDays(-1), today, "yesterday");
            case "this week": return Of(monday, now, "this week");
            case "last week": return Of(monday.AddDays(-7), monday, "last week");
            case "this month": return Of(month, now, "this month");
            case "last month": return Of(month.AddMonths(-1), month, "last month");
            case "this year": return Of(year, now, "this year");
            case "last year": return Of(year.AddYears(-1), year, "last year");
        }

        if (Rolling().Match(name) is { Success: true } rolling && int.TryParse(rolling.Groups[1].Value, CultureInfo.InvariantCulture, out var count) && count > 0)
        {
            count = Math.Min(count, 100_000);
            return rolling.Groups[2].Value[0] switch
            {
                'h' => Of(now.AddHours(-count), now, $"the last {count} hours"),
                'd' => Of(now.AddDays(-count), now, $"the last {count} days"),
                'w' => Of(now.AddDays(-7.0 * count), now, $"the last {count} weeks"),
                'm' => Of(now.AddMonths(-Math.Min(count, 1200)), now, $"the last {count} months"),
                _ => Of(now.AddYears(-Math.Min(count, 100)), now, $"the last {count} years"),
            };
        }

        // Calendar periods are written with dashes, which the name above lost; read them from the text itself.
        var calendar = text.Trim();
        if (Year().IsMatch(calendar) && int.Parse(calendar, CultureInfo.InvariantCulture) is >= 1970 and <= 9000 and var y)
        {
            var start = new DateTimeOffset(y, 1, 1, 0, 0, 0, span);
            return Of(start, start.AddYears(1), calendar);
        }
        if (DateTime.TryParseExact(calendar, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ym) && ym.Year >= 1970)
        {
            var start = new DateTimeOffset(ym.Year, ym.Month, 1, 0, 0, 0, span);
            return Of(start, start.AddMonths(1), calendar);
        }
        if (DateTime.TryParseExact(calendar, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ymd) && ymd.Year >= 1970)
        {
            var start = new DateTimeOffset(ymd.Year, ymd.Month, ymd.Day, 0, 0, 0, span);
            return Of(start, start.AddDays(1), calendar);
        }

        // Two instants in one argument, as ISO 8601 writes an interval ("a/b") or as a range ("a..b").
        var parts = calendar.Split(calendar.Contains("..", StringComparison.Ordinal) ? ".." : "/", 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 2
            && DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var a)
            && DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var b)
            && b > a)
            return Of(a, b, $"{Iso(a.ToUniversalTime())} to {Iso(b.ToUniversalTime())}");

        return null;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^(?:last |past )?(\d{1,6}) ?(h|hours?|d|days?|w|weeks?|m|months?|y|years?)$")]
    private static partial Regex Rolling();

    [GeneratedRegex(@"^\d{4}$")]
    private static partial Regex Year();
}
