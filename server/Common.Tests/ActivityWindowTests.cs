using VRCX.Common.Features.Activity;
using VRCX.Common.Problems;

namespace VRCX.Common.Tests;

// The period every social aggregate and MCP tool takes, and the grouping of friends into circles:
// the two pieces of Common/Features/Activity that are plain logic with no database behind them.
public class ActivityWindowTests
{
    // A Wednesday.
    private static readonly DateTimeOffset Now = new(2026, 10, 14, 9, 30, 0, TimeSpan.Zero);

    private static TimeWindow Window(string? text, int offset = 0, DateTimeOffset? from = null, DateTimeOffset? to = null, int? days = null) =>
        TimeWindow.Parse(text, from, to, days, offset, Now) switch
        {
            VrcxProblem problem => throw new InvalidOperationException(problem.Detail),
            TimeWindow window => window,
        };

    private static string? Refused(string? text, DateTimeOffset? from = null, DateTimeOffset? to = null) =>
        TimeWindow.Parse(text, from, to, null, 0, Now) switch
        {
            VrcxProblem problem => problem.Type,
            TimeWindow => null,
        };

    private static DateTimeOffset Utc(int year, int month, int day, int hour = 0) => new(year, month, day, hour, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Rolling_periods_end_now()
    {
        await Assert.That(Window("7d").From).IsEqualTo(Now.AddDays(-7));
        await Assert.That(Window("7d").To).IsEqualTo(Now);
        await Assert.That(Window("24h").From).IsEqualTo(Now.AddHours(-24));
        await Assert.That(Window("2w").From).IsEqualTo(Now.AddDays(-14));
        await Assert.That(Window("6m").From).IsEqualTo(Now.AddMonths(-6));
        await Assert.That(Window("1y").From).IsEqualTo(Now.AddYears(-1));
        // Written out, and with the words an assistant is likely to use.
        await Assert.That(Window("last 30 days").From).IsEqualTo(Now.AddDays(-30));
        await Assert.That(Window("90 Days").From).IsEqualTo(Now.AddDays(-90));
        await Assert.That(Window("all").From).IsEqualTo(DateTimeOffset.UnixEpoch);
        // Nothing given is the fallback, and the older `days` argument still counts back from now.
        await Assert.That(Window(null).From).IsEqualTo(Now.AddDays(-30));
        await Assert.That(Window(null, days: 14).From).IsEqualTo(Now.AddDays(-14));
    }

    [Test]
    public async Task Calendar_periods_begin_at_the_callers_midnight()
    {
        // Two hours east of UTC, the day began at 22:00 UTC the evening before.
        await Assert.That(Window("today", 120).From).IsEqualTo(Utc(2026, 10, 13, 22));
        await Assert.That(Window("yesterday", 120).From).IsEqualTo(Utc(2026, 10, 12, 22));
        await Assert.That(Window("yesterday", 120).To).IsEqualTo(Utc(2026, 10, 13, 22));
        // Weeks begin on Monday.
        await Assert.That(Window("this week").From).IsEqualTo(Utc(2026, 10, 12));
        await Assert.That(Window("this week").To).IsEqualTo(Now);
        await Assert.That(Window("last week").From).IsEqualTo(Utc(2026, 10, 5));
        await Assert.That(Window("last week").To).IsEqualTo(Utc(2026, 10, 12));
        await Assert.That(Window("this month").From).IsEqualTo(Utc(2026, 10, 1));
        await Assert.That(Window("last month").From).IsEqualTo(Utc(2026, 9, 1));
        await Assert.That(Window("last month").To).IsEqualTo(Utc(2026, 10, 1));
        await Assert.That(Window("last_month", -300).From).IsEqualTo(Utc(2026, 9, 1, 5));
        await Assert.That(Window("this year").From).IsEqualTo(Utc(2026, 1, 1));
        await Assert.That(Window("last year").To).IsEqualTo(Utc(2026, 1, 1));
        await Assert.That(Window("2025").From).IsEqualTo(Utc(2025, 1, 1));
        await Assert.That(Window("2025").To).IsEqualTo(Utc(2026, 1, 1));
        await Assert.That(Window("2026-02").To).IsEqualTo(Utc(2026, 3, 1));
        await Assert.That(Window("2026-10-05", 60).From).IsEqualTo(Utc(2026, 10, 4, 23));
        await Assert.That(Window("2026-10-05", 60).To).IsEqualTo(Utc(2026, 10, 5, 23));
    }

    [Test]
    public async Task The_offset_moves_the_day_the_week_starts_on_near_midnight()
    {
        // 09:30 UTC on Wednesday is still Tuesday evening eleven hours west, and Monday began later there.
        await Assert.That(Window("today", -660).From).IsEqualTo(Utc(2026, 10, 13, 11));
        await Assert.That(Window("this week", -660).From).IsEqualTo(Utc(2026, 10, 12, 11));
        // An offset no time zone has is held to the widest one there is.
        await Assert.That(Window("7d", 100_000).UtcOffsetMinutes).IsEqualTo(840);
    }

    [Test]
    public async Task Instants_are_taken_as_given_and_a_missing_end_is_now()
    {
        var both = Window(null, from: Utc(2026, 3, 1), to: Utc(2026, 3, 8));
        var open = Window(null, from: Utc(2026, 10, 1));
        var interval = Window("2026-03-01T00:00:00Z/2026-03-08T00:00:00Z");
        var range = Window("2026-03-01T00:00:00+02:00..2026-03-08T00:00:00+02:00");

        await Assert.That(both.From).IsEqualTo(Utc(2026, 3, 1));
        await Assert.That(both.To).IsEqualTo(Utc(2026, 3, 8));
        await Assert.That(open.To).IsEqualTo(Now);
        await Assert.That(interval.Length).IsEqualTo(TimeSpan.FromDays(7));
        await Assert.That(range.From).IsEqualTo(Utc(2026, 2, 28, 22));
        await Assert.That(both.Previous().From).IsEqualTo(Utc(2026, 2, 22));
        await Assert.That(both.Previous().To).IsEqualTo(Utc(2026, 3, 1));
    }

    [Test]
    public async Task What_is_not_a_period_is_refused_rather_than_guessed_at()
    {
        await Assert.That(Refused("whenever")).IsEqualTo("Activity.BadTimeWindow");
        await Assert.That(Refused("0d")).IsEqualTo("Activity.BadTimeWindow");
        await Assert.That(Refused("2026-13")).IsEqualTo("Activity.BadTimeWindow");
        await Assert.That(Refused("7d", from: Utc(2026, 1, 1))).IsEqualTo("Activity.BadTimeWindow");
        await Assert.That(Refused(null, from: Utc(2026, 2, 1), to: Utc(2026, 1, 1))).IsEqualTo("Activity.BadTimeWindow");
        await Assert.That(Refused("30d")).IsNull();
    }

    [Test]
    public async Task No_period_at_all_is_told_apart_from_a_default()
    {
        var none = TimeWindow.Given(null, null, null, null, 0, Now) switch { VrcxProblem => "problem", TimeWindow => "window", null => "none" };
        var upTo = TimeWindow.Given(null, null, Utc(2026, 1, 1), null, 0, Now) switch { VrcxProblem => null, TimeWindow window => window, null => null };

        await Assert.That(none).IsEqualTo("none");
        // An end alone reaches back to the beginning.
        await Assert.That(upTo!.From).IsEqualTo(DateTimeOffset.UnixEpoch);
    }

    [Test]
    public async Task Friends_who_know_each_other_form_a_circle_and_the_same_links_always_give_the_same_circles()
    {
        string[] friends = ["usr_a", "usr_b", "usr_c", "usr_d", "usr_e", "usr_f", "usr_g", "usr_alone"];
        (string, string)[] links =
        [
            ("usr_a", "usr_b"), ("usr_b", "usr_c"), ("usr_c", "usr_a"),
            ("usr_d", "usr_e"), ("usr_e", "usr_f"), ("usr_f", "usr_d"), ("usr_g", "usr_d"),
            // One acquaintance between the two groups does not merge them.
            ("usr_c", "usr_d"),
            // Stored from both sides, a link to oneself, and one to somebody who is not a friend.
            ("usr_b", "usr_a"), ("usr_a", "usr_a"), ("usr_a", "usr_stranger"),
        ];

        var circles = FriendCircles.Group(friends, links);
        var again = FriendCircles.Group(friends.Reverse(), links.Reverse());

        var members = circles.Select(c => string.Join(",", c.Members.Select(m => m.UserId).Order())).ToList();
        await Assert.That(members).IsEquivalentTo(["usr_d,usr_e,usr_f,usr_g", "usr_a,usr_b,usr_c"]);
        // Every pair of the three knows each other; of the four, four of six pairs do.
        await Assert.That(circles[1].Density).IsEqualTo(1);
        await Assert.That(circles[0].Density).IsEqualTo(0.667);
        // The best connected member comes first.
        await Assert.That(circles[0].Members[0].UserId).IsEqualTo("usr_d");
        await Assert.That(circles[0].Members[0].LinksInside).IsEqualTo(3);
        await Assert.That(string.Join("|", again.Select(c => string.Join(",", c.Members.Select(m => m.UserId))))).IsEqualTo(string.Join("|", circles.Select(c => string.Join(",", c.Members.Select(m => m.UserId)))));
        await Assert.That(FriendCircles.Group(friends, [])).IsEmpty();
    }
}
