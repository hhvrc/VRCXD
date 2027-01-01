using System.Net.Http.Json;
using System.Text.Json.Nodes;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The original's ModerationReportDialog: options from VRChat's config, and the report it posts.
public sealed class ModerationReportTests
{
    [Test]
    public async Task Report_options_list_each_types_categories_with_their_reasons_order_and_tooltips()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("config", """
            {"reportOptions":{"user":{"behavior":["harassment","spam"]}},
             "reportCategories":{"behavior":{"text":"Behavior","order":2,"tooltip":"How they act"}},
             "reportReasons":{"harassment":{"text":"Harassment","tooltip":"Targeting someone"},"spam":{"text":"Spam"}}}
            """);
        await app.LoginAsync();

        var options = await app.GetJsonAsync(app.AccountPath("moderation-reports/options"));

        var reasons = options.GetProperty("options").GetProperty("user").GetProperty("behavior");
        await Assert.That(reasons.GetArrayLength()).IsEqualTo(2);
        await Assert.That(options.GetProperty("categories").GetProperty("behavior").GetString()).IsEqualTo("Behavior");
        await Assert.That(options.GetProperty("categoryOrder").GetProperty("behavior").GetInt32()).IsEqualTo(2);
        await Assert.That(options.GetProperty("categoryTooltips").GetProperty("behavior").GetString()).IsEqualTo("How they act");
        await Assert.That(options.GetProperty("reasonTooltips").GetProperty("harassment").GetString()).IsEqualTo("Targeting someone");
    }

    [Test]
    public async Task A_report_posts_the_trimmed_description_and_leaves_out_an_empty_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("POST", "moderationReports", """{"id":"rpt_1"}""");
        await app.LoginAsync();

        var first = await app.Api.PostAsJsonAsync(app.AccountPath("moderation-reports"), new { type = "user", category = "behavior", reason = "spam", contentId = "usr_bad", description = "  sends links  " });
        await Assert.That(first.IsSuccessStatusCode).IsTrue();
        var sent = JsonNode.Parse(app.Vrchat.Bodies["POST moderationReports"])!;
        await Assert.That((string?)sent["contentId"]).IsEqualTo("usr_bad");
        await Assert.That((string?)sent["description"]).IsEqualTo("sends links");

        await app.Api.PostAsJsonAsync(app.AccountPath("moderation-reports"), new { type = "user", category = "behavior", reason = "spam", contentId = "usr_bad", description = "   " });
        var second = JsonNode.Parse(app.Vrchat.Bodies["POST moderationReports"])!;
        await Assert.That(second["description"]).IsNull();
    }

    // There was no way to see the reports one had sent once VRChat removed its own menu for it.
    [Test, Regressions.Issue(1270)]
    public async Task Issue_1270_the_accounts_own_reports_are_listed_a_page_at_a_time_and_by_type()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.On("GET", "moderationReports", _ => VRCX.Testing.FakeVrchat.FakeVrchatApi.Ok(JsonNode.Parse(
            """{"results":[{"id":"rpt_1","type":"world","contentId":"wrld_bad","contentName":"Bad","category":"behavior","reason":"spam","description":"links","created":"2026-11-01T10:00:00.000Z"}],"hasNext":true}""")!));
        await app.LoginAsync();

        var page = await app.GetJsonAsync(app.AccountPath("moderation-reports?type=world&n=25&offset=50"));

        await Assert.That(page.GetProperty("hasNext").GetBoolean()).IsTrue();
        var report = page.GetProperty("results").EnumerateArray().Single();
        await Assert.That((report.GetProperty("contentName").GetString(), report.GetProperty("reason").GetString())).IsEqualTo(("Bad", "spam"));
        var query = app.Vrchat.RequestsTo("GET", "moderationReports").Single().Query;
        foreach (var part in new[] { $"reportingUserId={app.AccountId}", "n=25", "offset=50", "type=world" })
            await Assert.That(query).Contains(part);
    }
}
