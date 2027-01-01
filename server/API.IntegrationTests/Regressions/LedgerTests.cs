using System.Reflection;
using System.Text.Json;

namespace VRCX.API.IntegrationTests.Regressions;

/// <summary>
/// The bookkeeping around the regression tests stays consistent. The ledger of upstream items is
/// upstream/ at the repository root (upstream/README.md); upstream/coverage.py checks it across
/// all three parts, and these tests hold this project's tags to it.
/// </summary>
public sealed class LedgerTests
{
    private static IEnumerable<(MethodInfo Method, int Number)> Tagged() =>
        typeof(LedgerTests).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods())
            .SelectMany(m => m.GetCustomAttributes<PropertyAttribute>()
                .Where(a => a.Name == "Upstream")
                .Select(a => (m, int.Parse(a.Value.Split('#')[1]))));

    private static JsonElement Ledger() =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "not-applicable.json"))).RootElement;

    [Test]
    public async Task Nothing_is_both_tested_and_marked_not_applicable()
    {
        var skipped = Ledger().GetProperty("items").EnumerateArray().Select(i => i.GetProperty("number").GetInt32()).ToHashSet();
        var both = Tagged().Select(t => t.Number).Where(skipped.Contains).Distinct().ToList();
        await Assert.That(both).IsEmpty();
    }

    [Test]
    public async Task Regression_test_names_start_with_the_item_they_cover()
    {
        var wrong = Tagged()
            .GroupBy(t => t.Method)
            .Where(g => !g.Any(t => g.Key.Name.StartsWith($"Issue_{t.Number}_", StringComparison.Ordinal) || g.Key.Name.StartsWith($"Pr_{t.Number}_", StringComparison.Ordinal)))
            .Select(g => g.Key.DeclaringType!.Name + "." + g.Key.Name)
            .ToList();
        await Assert.That(wrong).IsEmpty();
    }

    [Test]
    public async Task Every_not_applicable_item_names_its_part_its_kind_and_why()
    {
        var ledger = Ledger();
        var parts = ledger.GetProperty("parts").EnumerateArray().Select(p => p.GetString()).ToHashSet();
        var kinds = ledger.GetProperty("kinds").EnumerateObject().Select(k => k.Name).ToHashSet();
        var wrong = ledger.GetProperty("items").EnumerateArray()
            .Where(i => !parts.Contains(i.GetProperty("part").GetString() ?? "")
                || !kinds.Contains(i.GetProperty("kind").GetString() ?? "")
                || string.IsNullOrWhiteSpace(i.GetProperty("note").GetString()))
            .Select(i => i.GetProperty("number").GetInt32())
            .ToList();
        await Assert.That(wrong).IsEmpty();
    }
}
