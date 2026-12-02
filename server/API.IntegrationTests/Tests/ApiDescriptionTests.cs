using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using VRCX.API.Attributes;
using VRCX.API.Controller;
using VRCX.Common.Authentication;
using VRCX.Common.Problems;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// What the API description says an action answers, as ApiExplorer (and so the OpenAPI document)
// reads it.
public sealed class ApiDescriptionTests
{
    // [ProducesVrchatProblems] stands for the 409 (no live session) and 502 (VRChat refused) pair
    // each action that runs a VRChat call used to write out; the description must list both.
    [Test]
    public async Task Every_action_with_the_vrchat_problems_lists_409_and_502_as_problem_json()
    {
        await using var app = await VrcxScenario.StartAsync();

        var actions = app.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items
            .SelectMany(g => g.Items)
            .Where(d => (d.ActionDescriptor as ControllerActionDescriptor)?.MethodInfo.IsDefined(typeof(ProducesVrchatProblemsAttribute), false) == true)
            .ToList();
        var missing = new List<string>();
        foreach (var action in actions)
            foreach (var status in new[] { 409, 502 })
            {
                var response = action.SupportedResponseTypes.SingleOrDefault(r => r.StatusCode == status);
                if (response is null || response.Type != typeof(VrcxProblem) || response.ApiResponseFormats.All(f => f.MediaType != "application/problem+json"))
                    missing.Add($"{action.HttpMethod} {action.RelativePath} {status}");
            }

        await Assert.That(string.Join("; ", missing)).IsEqualTo("");
        await Assert.That(actions.Count).IsGreaterThanOrEqualTo(169);
    }

    // The controllers under /1/accounts take their route, the API token and the ApiController
    // behaviour from AccountControllerBase rather than writing them out; every action they have must
    // still sit under /{version}/accounts and ask for the token.
    [Test]
    public async Task Every_account_controller_action_is_under_accounts_and_needs_the_api_token()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var anonymous = app.CreateClient(authenticated: false);

        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.IsSubclassOf(typeof(AccountControllerBase)) == true)
            .ToList();
        var wrong = new List<string>();
        foreach (var endpoint in endpoints)
        {
            var template = endpoint.RoutePattern.RawText!.TrimStart('/');
            var name = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>()!.DisplayName;
            if (!template.StartsWith("{version:apiVersion}/accounts", StringComparison.Ordinal)) wrong.Add($"{name}: route {template}");
            if (!endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.AuthenticationSchemes == VrcxAuthSchemes.ApiToken)) wrong.Add($"{name}: no API token");
            if (endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.Infrastructure.IApiBehaviorMetadata>() is null) wrong.Add($"{name}: not an ApiController");
            if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null) wrong.Add($"{name}: allows anonymous");
        }

        await Assert.That(string.Join("; ", wrong)).IsEqualTo("");
        await Assert.That(endpoints.Count).IsGreaterThan(100);
        // The metadata is what the authorization middleware reads; one request shows it does.
        await Assert.That((await anonymous.GetAsync("/1/accounts/usr_anyone/feed")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }
}
