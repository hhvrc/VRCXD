using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using VRCX.API.Controller.Friends;
using VRCX.Common.Services.Sessions;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.API.IntegrationTests.Tests;

/// <summary>
/// The ratchet for the target architecture (AGENTS.md): controllers and MCP tools call
/// Common/Features and do not take the database, a VRChat client or the session manager
/// themselves. Everything that did so has moved, so <see cref="NotYetMoved"/> is empty and stays
/// that way: nothing may join it. The second rule, below it, is the allow-list: a controller or tool
/// may take what <c>Common/Features</c> offers plus plain infrastructure, and nothing from the
/// ingest and runtime services (<c>VRCX.Common.Services</c>) or a context factory.
/// </summary>
public sealed class ArchitectureTests
{
    private static readonly Type[] Banned = [typeof(VrcxContext), typeof(VrchatApiClient), typeof(IAccountSessionManager)];

    /// <summary>
    /// Violations that predate the rule, as "Type: what it takes". There are none left. Never add a
    /// line to make a change pass: move the code into its feature instead, or derive a controller
    /// that only forwards to VRChat from AccountForwardController.
    /// </summary>
    private static readonly string[] NotYetMoved =
    [
    ];

    /// <summary>
    /// Types from <c>VRCX.Common.Services</c> a controller or tool may still take: infrastructure
    /// without domain rules. Empty on purpose; add one only when the type is plain infrastructure.
    /// </summary>
    private static readonly HashSet<Type> InfrastructureAllowed = [];

    /// <summary>
    /// Violations of the allow-list rule that predate it, as "Type: what it takes". The list only
    /// shrinks: when one stops violating, the test below fails until it is removed. Fix an entry by
    /// moving the call into a method of its feature, never by adding to this list.
    /// </summary>
    private static readonly string[] NotYetAllowed =
    [
        "AccountAvatarsController: IAccountSyncService",
        "AccountDesktopController: AccountAutomation",
        "AccountDesktopController: PhotonService",
        "AccountDesktopController: RegistryBackups",
        "AccountInstancesController: AccountAutomation",
        "AccountInstancesController: CurrentUserCache",
        "AccountInstancesController: InstanceQueues",
        "AccountInstancesController: VrchatReadCache",
        "AccountProfileController: CurrentUserCache",
        "AccountProfileController: VrchatReadCache",
        "AccountSettingsController: YouTubeLookup",
        "AccountUsersController: VrchatReadCache",
        "AccountWorldsController: IAccountSyncService",
        "AccountsController: IAccountSyncService",
        "ImagesController: ImageCache",
        "VrchatStatusController: VrchatStatus",
    ];

    private static IEnumerable<Type> ControllerAndToolTypes() =>
        typeof(FriendsController).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && (typeof(ControllerBase).IsAssignableFrom(t) || t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null));

    private static IEnumerable<Type> Flatten(Type type)
    {
        yield return type;
        if (type.HasElementType) foreach (var inner in Flatten(type.GetElementType()!)) yield return inner;
        if (type.IsGenericType)
            foreach (var arg in type.GetGenericArguments()) foreach (var inner in Flatten(arg)) yield return inner;
    }

    private static bool OffLimits(Type t) =>
        t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IDbContextFactory<>)
        || t.Namespace is { } ns && (ns == "VRCX.Common.Services" || ns.StartsWith("VRCX.Common.Services.", StringComparison.Ordinal))
            && !InfrastructureAllowed.Contains(t);

    private static List<string> AllowListViolations() =>
        ControllerAndToolTypes()
            .SelectMany(t => t.GetConstructors().SelectMany(c => c.GetParameters())
                .Concat(t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).SelectMany(m => m.GetParameters()))
                .SelectMany(p => Flatten(p.ParameterType))
                .Where(OffLimits)
                .Select(p => $"{t.Name}: {(p.IsGenericType ? p.GetGenericTypeDefinition().Name : p.Name)}"))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

    private static List<string> Violations() =>
        ControllerAndToolTypes()
            .SelectMany(t => t.GetConstructors().SelectMany(c => c.GetParameters())
                .Concat(t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).SelectMany(m => m.GetParameters()))
                .Select(p => p.ParameterType)
                .Where(Banned.Contains)
                .Select(p => $"{t.Name}: {p.Name}"))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();

    [Test]
    public async Task No_controller_or_mcp_tool_newly_takes_the_database_or_a_vrchat_session()
    {
        // Failed by hand, so the message names every new violation rather than the first few.
        var added = Violations().Except(NotYetMoved).ToList();
        if (added.Count > 0) Assert.Fail("Takes what only Common/Features may: " + string.Join(", ", added));
        await Assert.That(added).IsEmpty();
    }

    [Test]
    public async Task The_allow_list_holds_only_what_still_violates()
    {
        var moved = NotYetMoved.Except(Violations()).ToList();
        if (moved.Count > 0) Assert.Fail("No longer violates; remove from NotYetMoved: " + string.Join(", ", moved));
        await Assert.That(moved).IsEmpty();
    }

    [Test]
    public async Task No_controller_or_mcp_tool_newly_takes_an_ingest_or_runtime_service()
    {
        var added = AllowListViolations().Except(NotYetAllowed).ToList();
        if (added.Count > 0) Assert.Fail("Takes what only Common/Features may (move the call into a feature method): " + string.Join(", ", added));
        await Assert.That(added).IsEmpty();
    }

    [Test]
    public async Task The_allow_list_rule_list_holds_only_what_still_violates()
    {
        var moved = NotYetAllowed.Except(AllowListViolations()).ToList();
        if (moved.Count > 0) Assert.Fail("No longer violates; remove from NotYetAllowed: " + string.Join(", ", moved));
        await Assert.That(moved).IsEmpty();
    }
}
