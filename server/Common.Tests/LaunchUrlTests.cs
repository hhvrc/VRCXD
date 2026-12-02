using System.Text.Json;
using VRCX.Common.Features.Desktop;

namespace VRCX.Common.Tests;

// LaunchUrl.IsValid against the table the agent's is_valid_launch_url is held to as well:
// Common/Protos/launch-url-cases.json. The project copies the file next to the tests.
public class LaunchUrlTests
{
    private static readonly string TablePath = Path.Combine(AppContext.BaseDirectory, "launch-url-cases.json");

    [Test]
    public async Task Every_case_of_the_shared_table_is_judged_as_the_agent_judges_it()
    {
        using var table = JsonDocument.Parse(await File.ReadAllTextAsync(TablePath));
        var cases = table.RootElement.GetProperty("cases").EnumerateArray().ToList();
        await Assert.That(cases.Count).IsGreaterThan(10);
        foreach (var c in cases)
        {
            var url = c.GetProperty("url").GetString()!;
            await Assert.That(LaunchUrl.IsValid(url)).IsEqualTo(c.GetProperty("valid").GetBoolean()).Because(url);
        }
    }
}
