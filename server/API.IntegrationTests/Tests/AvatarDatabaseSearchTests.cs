using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Search;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The Search page's Avatar tab asks a remote avatar database (the original's lookupAvatars), not
// VRChat. A fake database answers here and records what it was asked.
public sealed class AvatarDatabaseSearchTests
{
    private sealed class FakeDatabase : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Body { get; set; } = "[]";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body) });
        }
    }

    private static async Task<(VrcxScenario App, FakeDatabase Database)> StartAsync()
    {
        var database = new FakeDatabase();
        var app = await VrcxScenario.StartAsync(new ScenarioOptions
        {
            ConfigureServices = services => services.AddHttpClient(AvatarDatabaseSearch.ClientName).ConfigurePrimaryHttpMessageHandler(() => database),
        });
        await app.LoginAsync();
        return (app, database);
    }

    [Test]
    public async Task A_name_search_asks_the_database_as_the_original_does_and_answers_its_avatars()
    {
        var (app, database) = await StartAsync();
        await using var _ = app;
        database.Body = """[{"id":"avtr_found","name":"Found"}]""";

        var found = await app.GetJsonAsync(app.AccountPath($"search/avatars?provider={Uri.EscapeDataString("https://avatars.test/search?key=1")}&search={Uri.EscapeDataString("a b")}"));

        await Assert.That(found.EnumerateArray().Single().GetProperty("id").GetString()).IsEqualTo("avtr_found");
        var request = database.Requests.Single();
        await Assert.That(request.RequestUri!.AbsoluteUri).IsEqualTo("https://avatars.test/search?key=1&search=a%20b&n=5000");
        await Assert.That(request.Headers.Referrer!.ToString()).IsEqualTo("https://vrcx.app/");
        await Assert.That(request.Headers.GetValues("VRCX-ID").Single()).IsNotEmpty();
        await Assert.That(request.Headers.UserAgent.ToString()).StartsWith("VRCX ");
        await Assert.That(app.Vrchat.Calls.Any(c => c.Contains("avatars.test"))).IsFalse();
    }

    [Test]
    public async Task An_authors_avatars_are_asked_for_by_author_alone_and_a_non_array_reads_as_none()
    {
        var (app, database) = await StartAsync();
        await using var _ = app;
        database.Body = """{"error":"nothing"}""";

        var found = await app.GetJsonAsync(app.AccountPath("search/avatars?provider=https://avatars.test/&authorId=usr_author"));

        await Assert.That(found.GetArrayLength()).IsEqualTo(0);
        await Assert.That(database.Requests.Single().RequestUri!.AbsoluteUri).IsEqualTo("https://avatars.test/?authorId=usr_author");
    }

    [Test]
    public async Task A_failing_database_is_a_502_and_a_bad_address_a_400()
    {
        var (app, database) = await StartAsync();
        await using var _ = app;
        database.Status = HttpStatusCode.InternalServerError;
        database.Body = "down";

        var failed = await app.Api.GetAsync(app.AccountPath("search/avatars?provider=https://avatars.test/&search=x"));
        var bad = await app.Api.GetAsync(app.AccountPath("search/avatars?provider=ftp://avatars.test/&search=x"));

        await Assert.That(failed.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await Assert.That((await failed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("Search.ProviderFailed");
        await Assert.That(bad.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("Search.BadProvider");
        await Assert.That(database.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_file_lookup_reads_a_single_object_and_ignores_search_lists()
    {
        var (app, database) = await StartAsync();
        await using var _ = app;
        database.Body = """{"id":"avtr_hit","imageUrl":"https://img.test/file_example/1"}""";
        var path = app.AccountPath("search/avatars?provider=https://avatars.test/&fileId=file_example");

        var result = await app.GetJsonAsync(path);

        await Assert.That(database.Requests.Single().RequestUri!.Query).IsEqualTo("?fileId=file_example");
        await Assert.That(result.EnumerateArray().Single().GetProperty("id").GetString()).IsEqualTo("avtr_hit");
        database.Body = """[{"id":"avtr_wrong"}]""";
        await Assert.That((await app.GetJsonAsync(path)).GetArrayLength()).IsEqualTo(0);
    }
}
