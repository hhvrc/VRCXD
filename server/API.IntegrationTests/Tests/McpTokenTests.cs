using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using VRCX.API.Mcp;
using VRCX.Common.Features.McpTokens;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The tokens an assistant holds: one account, a few read-only tools, the MCP endpoint and nothing else.
public sealed class McpTokenTests
{
    private static readonly ScenarioOptions Enabled = new() { EnableMcp = true };

    private sealed record Issued(Guid Id, string Secret, DateTimeOffset ExpiresAt);

    private static async Task<Issued> IssuedAsync(HttpResponseMessage response)
    {
        await VrcxScenario.EnsureSuccessAsync(response, "token");
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var token = body.GetProperty("token");
        return new Issued(token.GetProperty("id").GetGuid(), body.GetProperty("secret").GetString()!, token.GetProperty("expiresAt").GetDateTimeOffset());
    }

    private static async Task<Issued> CreateAsync(VrcxScenario app, int days = 90) =>
        await IssuedAsync(await app.Api.PostAsJsonAsync(app.AccountPath("mcp-tokens"), new { name = "Voice", expiresInDays = days }));

    private static async Task<HttpResponseMessage> PostAsync(
        VrcxScenario app, string? bearer, string method = "ping", string path = "/1/mcp", string parameters = "{}", Action<HttpRequestHeaders>? headers = null)
    {
        using var client = app.CreateClient(authenticated: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent($$"""{"jsonrpc":"2.0","id":1,"method":"{{method}}","params":{{parameters}}}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        headers?.Invoke(request.Headers);
        return await client.SendAsync(request);
    }

    private static async Task<HttpStatusCode> StatusAsync(VrcxScenario app, string? bearer, string path = "/1/mcp", Action<HttpRequestHeaders>? headers = null)
    {
        using var response = await PostAsync(app, bearer, path: path, headers: headers);
        return response.StatusCode;
    }

    private static async Task<string> RefusedAsync(McpClient mcp, string tool)
    {
        var refused = await Assert.ThrowsAsync<McpException>(async () => await mcp.CallToolAsync(tool, new Dictionary<string, object?>()));
        return refused!.Message.Replace(tool, "TOOL");
    }

    [Test]
    public async Task A_token_sees_and_calls_only_the_scoped_tools()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        var token = await CreateAsync(app);
        await using var admin = await app.ConnectMcpAsync();
        var every = (await admin.ListToolsAsync()).Select(t => t.Name).ToList();
        await using var mcp = await app.ConnectMcpAsync(token.Secret);

        var tools = (await mcp.ListToolsAsync()).ToList();

        await Assert.That(McpSetup.ScopedTools.Order(StringComparer.Ordinal)).IsEquivalentTo(["get_avatar_controls", "get_my_avatars", "get_social_context", "get_voice_context"]);
        await Assert.That(tools.Select(t => t.Name).Order(StringComparer.Ordinal)).IsEquivalentTo(McpSetup.ScopedTools.Order(StringComparer.Ordinal));
        await Assert.That(tools.All(t => t.ProtocolTool.Annotations?.ReadOnlyHint == true)).IsTrue();
        await Assert.That(mcp.ServerInstructions ?? "").DoesNotContain("list_accounts");
        // Every other tool, called by a guessed name, answers as one that does not exist.
        var unknown = await RefusedAsync(mcp, "no_such_tool");
        foreach (var tool in every.Except(McpSetup.ScopedTools))
            await Assert.That(await RefusedAsync(mcp, tool)).IsEqualTo(unknown).Because(tool);
        // What one request may do is not left behind for the next caller.
        await Assert.That((await admin.ListToolsAsync()).Select(t => t.Name).ToList()).IsEquivalentTo(every);
        await McpTests.CallAsync(admin, "list_accounts");
    }

    [Test]
    public async Task A_token_reads_its_own_account_and_never_names_another()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        app.Vrchat.SetMe("usr_other", "Other Account");
        await app.LoginAsync();
        app.Vrchat.SetMe("usr_bound", "Bound Account");
        await app.LoginAsync();
        await using var mcp = await app.ConnectMcpAsync((await CreateAsync(app)).Secret);
        Dictionary<string, object?> Ask(string? account) => new() { ["kind"] = "activity", ["account"] = account };

        foreach (var own in new[] { null, "", "usr_bound", "bound account" })
        {
            var answer = await McpTests.CallAsync(mcp, "get_social_context", Ask(own));
            await Assert.That(answer.GetProperty("account").GetProperty("id").GetString()).IsEqualTo("usr_bound");
        }
        var refusals = new List<string>();
        foreach (var other in new[] { "usr_other", "Other Account", "usr_nobody" })
            refusals.Add(await McpTests.CallFailingAsync(mcp, "get_social_context", Ask(other)));

        await Assert.That(refusals.Distinct().Count()).IsEqualTo(1);
        await Assert.That(refusals[0]).DoesNotContain("usr_").And.DoesNotContain("Other Account");
    }

    [Test]
    public async Task A_token_may_not_use_other_methods()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        var token = await CreateAsync(app);
        await using var mcp = await app.ConnectMcpAsync(token.Secret);

        using var allowed = await PostAsync(app, token.Secret);
        await Assert.That(await allowed.Content.ReadAsStringAsync()).Contains("\"result\"");
        foreach (var method in new[] { "resources/list", "resources/templates/list", "prompts/list", "logging/setLevel", "completion/complete", "subscriptions/listen", "tasks/list", "made/up" })
        {
            // As the client writes it in the newest protocol, where the answer is also a 404, and as an older or handmade one does.
            var client = (await Assert.ThrowsAsync(async () => await mcp.SendRequestAsync(new JsonRpcRequest { Method = method, Params = new JsonObject() })))!.Message;
            using var response = await PostAsync(app, token.Secret, method);
            var raw = await response.Content.ReadAsStringAsync();
            await Assert.That(client).Contains("-32601").Because(method);
            await Assert.That(raw).Contains("-32601").And.DoesNotContain("\"result\"").Because(method);
            // The SDK itself refuses a few of them in one protocol or the other; the rest is this server's refusal.
            await Assert.That(client + raw).Contains("This token does not allow that method").Because(method);
        }
    }

    [Test]
    public async Task A_token_opens_the_mcp_endpoint_only_and_only_as_a_bearer_header()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        var secret = (await CreateAsync(app)).Secret;
        using var bearer = app.CreateClient(authenticated: false);
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        using var header = app.CreateClient(authenticated: false);
        header.DefaultRequestHeaders.Add("VrcxToken", secret);
        using var none = app.CreateClient(authenticated: false);

        await Assert.That(await StatusAsync(app, secret)).IsEqualTo(HttpStatusCode.OK);
        foreach (var path in new[] { "/1/accounts", app.AccountPath("friends"), app.AccountPath("mcp-tokens"), "/1/images?url=x", "/1/ws", "/hangfire" })
        {
            await Assert.That((await bearer.GetAsync(path)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized).Because(path);
            await Assert.That((await header.GetAsync(path)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized).Because(path);
            var query = path + (path.Contains('?') ? "&" : "?") + "token=" + secret;
            await Assert.That((await none.GetAsync(query)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized).Because(query);
        }
        await Assert.That((await bearer.PostAsJsonAsync(app.AccountPath("mcp-tokens"), new { name = "More" })).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

        await Assert.That(await StatusAsync(app, null, "/1/mcp?token=" + secret)).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await StatusAsync(app, null, headers: h => h.Add("VrcxToken", secret))).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await StatusAsync(app, secret[..^1] + (secret[^1] == '0' ? '1' : '0'))).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(await StatusAsync(app, McpTokenStore.Prefix)).IsEqualTo(HttpStatusCode.Unauthorized);
        // Beside the API token the narrower one decides, and a bad one is not rescued by it.
        using var both = await PostAsync(app, secret, "tools/call", parameters: """{"name":"list_accounts","arguments":{}}""", headers: h => h.Add("VrcxToken", VrcxScenario.ApiToken));
        await Assert.That(await both.Content.ReadAsStringAsync()).Contains("Unknown tool");
        await Assert.That(await StatusAsync(app, McpTokenStore.Prefix + "wrong", headers: h => h.Add("VrcxToken", VrcxScenario.ApiToken))).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Revoking_rotating_and_expiry_stop_a_secret_at_once(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { EnableMcp = true, Local = local });
        await app.LoginAsync();
        var voice = await CreateAsync(app);
        var hermes = await CreateAsync(app, days: 2);
        await using var connected = await app.ConnectMcpAsync(voice.Secret);
        await connected.ListToolsAsync();

        var rotated = await IssuedAsync(await app.Api.PostAsJsonAsync(app.AccountPath($"mcp-tokens/{voice.Id}/rotate"), new { expiresInDays = 1 }));

        await Assert.That(rotated.Id).IsEqualTo(voice.Id);
        await Assert.That(rotated.Secret).IsNotEqualTo(voice.Secret);
        // A client that was connected is asked again on its next request.
        await Assert.ThrowsAsync(async () => await connected.ListToolsAsync());
        await Assert.That(await StatusAsync(app, voice.Secret)).IsEqualTo(HttpStatusCode.Unauthorized);

        await app.RestartAsync();
        await Assert.That(await StatusAsync(app, rotated.Secret)).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await StatusAsync(app, hermes.Secret)).IsEqualTo(HttpStatusCode.OK);

        app.Time.Advance(TimeSpan.FromHours(25));
        await Assert.That(await StatusAsync(app, rotated.Secret)).IsEqualTo(HttpStatusCode.Unauthorized);
        // Expired is still listed, so it can be rotated; the other token is not touched by any of it.
        await Assert.That((await app.GetJsonAsync(app.AccountPath("mcp-tokens"))).GetProperty("tokens").GetArrayLength()).IsEqualTo(2);
        await Assert.That(await StatusAsync(app, hermes.Secret)).IsEqualTo(HttpStatusCode.OK);

        await Assert.That((await app.Api.DeleteAsync(app.AccountPath($"mcp-tokens/{hermes.Id}"))).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(await StatusAsync(app, hermes.Secret)).IsEqualTo(HttpStatusCode.Unauthorized);
        var again = await VrcxScenario.ProblemAsync(app.Api.PostAsJsonAsync(app.AccountPath($"mcp-tokens/{hermes.Id}/rotate"), new { }));
        await Assert.That(again).IsEqualTo((HttpStatusCode.NotFound, "McpToken.NotFound"));
    }

    [Test]
    public async Task The_secret_is_answered_once_and_only_its_digest_is_stored()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        var response = await app.Api.PostAsJsonAsync(app.AccountPath("mcp-tokens"), new { name = "  Voice  " });
        var token = await IssuedAsync(response);

        await Assert.That(response.Headers.CacheControl?.NoStore).IsTrue();
        await Assert.That((token.ExpiresAt - app.Time.GetUtcNow()).TotalDays).IsBetween(89.9, 90);
        var list = await app.GetJsonAsync(app.AccountPath("mcp-tokens"));
        await Assert.That(list.GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(list.GetProperty("tokens")[0].EnumerateObject().Select(p => p.Name)).IsEquivalentTo(["id", "name", "createdAt", "expiresAt"]);
        await Assert.That(list.GetProperty("tokens")[0].GetProperty("name").GetString()).IsEqualTo("Voice");
        await using var db = app.CreateDbContext();
        var row = await db.McpTokens.SingleAsync();
        await Assert.That(row.SecretDigest).IsEquivalentTo(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(token.Secret)));
    }

    [Test]
    public async Task Tokens_are_managed_within_their_account_and_its_limits()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe("usr_first", "First");
        await app.LoginAsync();
        var first = await CreateAsync(app);
        app.Vrchat.SetMe("usr_second", "Second");
        await app.LoginAsync();

        await Assert.That((await app.GetJsonAsync(app.AccountPath("mcp-tokens"))).GetProperty("tokens").GetArrayLength()).IsEqualTo(0);
        var notFound = (HttpStatusCode.NotFound, "McpToken.NotFound");
        await Assert.That(await VrcxScenario.ProblemAsync(app.Api.DeleteAsync(app.AccountPath($"mcp-tokens/{first.Id}")))).IsEqualTo(notFound);
        await Assert.That(await VrcxScenario.ProblemAsync(app.Api.PostAsJsonAsync(app.AccountPath($"mcp-tokens/{first.Id}/rotate"), new { }))).IsEqualTo(notFound);
        var noAccount = (HttpStatusCode.NotFound, "Account.NotFound");
        await Assert.That(await VrcxScenario.ProblemAsync(app.Api.GetAsync("/1/accounts/usr_nobody/mcp-tokens"))).IsEqualTo(noAccount);
        await Assert.That(await VrcxScenario.ProblemAsync(app.Api.PostAsJsonAsync("/1/accounts/usr_nobody/mcp-tokens", new { name = "x" }))).IsEqualTo(noAccount);

        foreach (var bad in new object[] { new { name = "   " }, new { name = new string('x', 65) }, new { name = "x", expiresInDays = 0 }, new { name = "x", expiresInDays = 366 } })
            await Assert.That((await app.Api.PostAsJsonAsync(app.AccountPath("mcp-tokens"), bad)).StatusCode).IsEqualTo(HttpStatusCode.BadRequest).Because(bad.ToString()!);

        for (var i = 0; i < McpTokenStore.MaxPerAccount - 1; i++) await CreateAsync(app);
        // Two at once for the last place.
        var last = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => app.Api.PostAsJsonAsync(app.AccountPath("mcp-tokens"), new { name = "Last" })));
        await Assert.That(last.Select(r => r.StatusCode)).IsEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
    }
}
