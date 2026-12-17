using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The server's OpenAPI document is a contract the web client's hand-written REST types follow.
// It is committed as Common/Protos/openapi-v1.json, so a change to an endpoint, a DTO or a status
// code shows in the diff of the same commit, and the client can read it without a dotnet build.
public sealed class OpenApiSnapshotTests
{
    private const string Regenerate = "VRCX_UPDATE_OPENAPI";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static string? FindSnapshot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var protos = Path.Combine(dir.FullName, "Common", "Protos");
            if (Directory.Exists(protos)) return Path.Combine(protos, "openapi-v1.json");
        }
        return null;
    }

    [Test]
    public async Task The_live_openapi_document_matches_the_committed_snapshot()
    {
        await using var app = await VrcxScenario.StartAsync();
        var response = await app.CreateClient(authenticated: false).GetAsync("/openapi/1.json");
        response.EnsureSuccessStatusCode();
        using var live = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        // LF and a closing newline, as every .json in the repo is stored.
        // A doc comment's own line breaks are escaped inside the JSON strings, so a build that keeps a source file's
        // CRLF there reads differently from one that does not; they are one text.
        var current = JsonSerializer.Serialize(live.RootElement, Indented).ReplaceLineEndings("\n").Replace("\\r\\n", "\\n") + "\n";

        var path = FindSnapshot() ?? throw new InvalidOperationException("server/Common/Protos was not found above the test binaries.");
        if (Environment.GetEnvironmentVariable(Regenerate) == "1")
        {
            await File.WriteAllTextAsync(path, current);
            return;
        }

        var committed = File.Exists(path) ? (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n") : "";
        if (committed == current) return;
        committed = Comparable(committed);
        current = Comparable(current);
        if (committed != current)
            Assert.Fail($"{FirstDifference(committed, current)}\nThe OpenAPI document changed. If that is intended, regenerate the snapshot and commit it: from server/, run `{Regenerate}=1 dotnet test --project API.IntegrationTests --treenode-filter \"/*/*/OpenApiSnapshotTests/*\"` (PowerShell: `$env:{Regenerate}=\"1\"; ...`), then check the diff of Common/Protos/openapi-v1.json.");
    }

    // Controller discovery can put paths in different orders on Linux and Windows.
    // Sort object keys for both the comparison and the failure excerpt, preserving array order.
    private static string Comparable(string document)
    {
        if (document.Length == 0) return document;
        using var parsed = JsonDocument.Parse(document);
        return JsonSerializer.Serialize(Ordered(parsed.RootElement), Indented);

        static object Ordered(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(p => p.Name, p => Ordered(p.Value)),
            JsonValueKind.Array => value.EnumerateArray().Select(Ordered).ToArray(),
            _ => value,
        };
    }

    [Test]
    public async Task Route_order_is_immaterial_but_contract_changes_are_detected()
    {
        const string committed = """{"paths":{"/1/database/table-sizes":{},"/1/accounts/{accountId}/status-automation":{"get":{"responses":{"200":{}}}}},"tags":["Accounts","Status"]}""";
        const string reordered = """{"paths":{"/1/accounts/{accountId}/status-automation":{"get":{"responses":{"200":{}}}},"/1/database/table-sizes":{}},"tags":["Accounts","Status"]}""";

        await Assert.That(Comparable(reordered)).IsEqualTo(Comparable(committed));
        await Assert.That(Comparable(reordered.Replace("200", "404"))).IsNotEqualTo(Comparable(committed));
        await Assert.That(Comparable(reordered.Replace("table-sizes", "sizes"))).IsNotEqualTo(Comparable(committed));
        await Assert.That(Comparable(reordered.Replace("\"Accounts\",\"Status\"", "\"Status\",\"Accounts\""))).IsNotEqualTo(Comparable(committed));
    }

    /// <summary>Where the two documents first differ, with the lines around it, so a failure on another machine says what changed.</summary>
    private static string FirstDifference(string committed, string current)
    {
        var a = committed.Split('\n');
        var b = current.Split('\n');
        var at = Enumerable.Range(0, Math.Min(a.Length, b.Length)).FirstOrDefault(i => a[i] != b[i], Math.Min(a.Length, b.Length));
        string Around(string[] lines) => string.Join("\n", lines.Skip(Math.Max(0, at - 2)).Take(6));
        return $"First difference at line {at + 1}.\n--- committed\n{Around(a)}\n--- live\n{Around(b)}";
    }
}
