using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using VRCX.API.Attributes;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// Every action that carries [ExistingAccount] answers Account.NotFound for an account the server
// does not know, before the action runs. The filter took over the check each action made itself;
// this asks each of them, so one that loses the attribute or gets it without an accountId fails.
public sealed partial class ExistingAccountTests
{
    [Test]
    public async Task Every_guarded_action_answers_account_not_found_for_an_unknown_account()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        var guarded = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<ControllerActionDescriptor>()?.MethodInfo.IsDefined(typeof(ExistingAccountAttribute), false) == true)
            .ToList();
        var failures = new List<string>();
        foreach (var endpoint in guarded)
        {
            var method = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0];
            var path = "/" + RouteParameter().Replace(endpoint.RoutePattern.RawText!.TrimStart('/'), m => m.Groups[1].Value switch { "accountId" => "usr_nobody", "version" => "1", _ => "x" });
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            // The filter runs after model binding and validation, as the check in each action did, so a
            // body the action would refuse is still refused first: give the actions that need one a valid one.
            if (method is "POST" or "PUT" or "PATCH") request.Content = new StringContent(Bodies.GetValueOrDefault(endpoint.RoutePattern.RawText!.Split("{accountId}")[^1], "{}"), Encoding.UTF8, "application/json");
            var response = await app.Api.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (response.StatusCode != HttpStatusCode.NotFound || !body.Contains("\"Account.NotFound\""))
                failures.Add($"{method} {path}: {(int)response.StatusCode}");
        }

        await Assert.That(string.Join("; ", failures)).IsEqualTo("");
        // The thirty actions the filter took over (two share one route); fewer means one lost it.
        await Assert.That(guarded.Count).IsGreaterThanOrEqualTo(29);
    }

    private static readonly Dictionary<string, string> Bodies = new()
    {
        ["/voice-profile"] = """{"revision":0,"avatars":{},"presets":{},"phrases":{}}""",
        ["/voice-controls"] = """{"avatarId":"avtr_x","values":{}}""",
        ["/user-notes/copy-to-memos"] = """{"userIds":["usr_example"]}""",
        ["/favorites/tags"] = """{"type":"world","targetId":"wrld_x","tags":["Dance"]}""",
        ["/favorites/local"] = """{"type":"avatar","targetId":"avtr_x","group":"Nice"}""",
        ["/favorites/local/groups"] = """{"type":"avatar","name":"Nice"}""",
    };

    [GeneratedRegex(@"\{([A-Za-z]+)(?::[^}]*)?\??\}")]
    private static partial Regex RouteParameter();
}
