using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using VRCX.Common.Features.StatusAutomation;

namespace VRCX.API.IntegrationTests.Tests;

// The limits the request bodies and the status rules hold against the table the web client's inputs
// are held to as well: Common/Protos/vrchat-limits.json. The two sides used to agree by hand; a limit
// changed on one side only lets the page offer what the server refuses, or refuse what it takes. The
// project copies the file next to the tests.
public sealed class VrchatLimitsTableTests
{
    private static readonly string TablePath = Path.Combine(AppContext.BaseDirectory, "vrchat-limits.json");

    private static readonly Assembly[] Assemblies = [typeof(VRCX.API.Controller.Groups.CreateGroupBody).Assembly, typeof(StatusAutomationStore).Assembly];

    private sealed record Limit(string Name, string Kind, int? Min, int Max, string[] Server);

    private static async Task<List<Limit>> TableAsync()
    {
        using var table = JsonDocument.Parse(await File.ReadAllTextAsync(TablePath));
        return table.RootElement.GetProperty("limits").EnumerateArray().Select(l => new Limit(
            l.GetProperty("name").GetString()!,
            l.GetProperty("kind").GetString()!,
            l.TryGetProperty("min", out var min) ? min.GetInt32() : null,
            l.GetProperty("max").GetInt32(),
            l.GetProperty("server").EnumerateArray().Select(s => s.GetString()!).ToArray())).ToList();
    }

    private static MemberInfo Member(string path)
    {
        var dot = path.LastIndexOf('.');
        var type = Assemblies.Select(a => a.GetType(path[..dot])).OfType<Type>().SingleOrDefault()
            ?? throw new InvalidOperationException($"No type {path[..dot]}");
        return (MemberInfo?)type.GetProperty(path[(dot + 1)..]) ?? type.GetField(path[(dot + 1)..])
            ?? throw new InvalidOperationException($"No member {path}");
    }

    /// <summary>What a member holds, written as the table writes a limit: "kind min..max".</summary>
    private static string Holds(MemberInfo member, string kind)
    {
        if (member is FieldInfo { IsLiteral: true } constant) return $"{kind} ..{constant.GetRawConstantValue()}";
        if (member.GetCustomAttribute<StringLengthAttribute>() is { } length) return $"length {(length.MinimumLength > 0 ? length.MinimumLength : "")}..{length.MaximumLength}";
        if (member.GetCustomAttribute<MaxLengthAttribute>() is { } count) return $"count ..{count.Length}";
        if (member.GetCustomAttribute<RangeAttribute>() is { } range) return $"range {range.Minimum}..{range.Maximum}";
        return "nothing";
    }

    private static string Expected(Limit limit, MemberInfo member) => member is FieldInfo
        ? $"{limit.Kind} ..{limit.Max}"
        : $"{limit.Kind} {(limit.Min is > 0 || limit.Kind == "range" ? limit.Min : "")}..{limit.Max}";

    [Test]
    public async Task Every_server_site_holds_its_limit_from_the_table()
    {
        var wrong = new List<string>();
        foreach (var limit in await TableAsync())
            foreach (var path in limit.Server)
            {
                var member = Member(path);
                var holds = Holds(member, limit.Kind);
                if (holds != Expected(limit, member)) wrong.Add($"{limit.Name}: {path} holds {holds}, the table says {Expected(limit, member)}");
            }

        await Assert.That(wrong).IsEmpty();
    }

    // A limit added to a request body is added to the table too, so the client's input can be held to it.
    [Test]
    public async Task Every_limit_on_a_request_property_is_in_the_table()
    {
        var listed = (await TableAsync()).SelectMany(l => l.Server).ToHashSet(StringComparer.Ordinal);
        var unlisted = Assemblies.SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(p => (Type: t, Property: p)))
            .Where(x => x.Property.IsDefined(typeof(StringLengthAttribute)) || x.Property.IsDefined(typeof(MaxLengthAttribute)) || x.Property.IsDefined(typeof(RangeAttribute)))
            .Select(x => $"{x.Type.FullName}.{x.Property.Name}")
            .Where(path => !listed.Contains(path))
            .ToList();

        await Assert.That(unlisted).IsEmpty();
    }

    // The status rules' limits are constants the editor repeats (status-rules.ts).
    [Test]
    public async Task The_status_rule_limits_are_in_the_table()
    {
        var listed = (await TableAsync()).SelectMany(l => l.Server).ToHashSet(StringComparer.Ordinal);
        var constants = typeof(StatusAutomationStore).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(int))
            .Select(f => $"{typeof(StatusAutomationStore).FullName}.{f.Name}");

        await Assert.That(constants.Where(c => !listed.Contains(c))).IsEmpty();
    }
}
