using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Extensions;
using VRCX.Common.Options;

namespace VRCX.Common.Tests;

// What each VRCX:<Name> section becomes at start-up: the options Program.cs is handed, the same
// instance registered for the services, and a refusal to start on a value that cannot work.
public class ConfigurationExtensionsTests
{
    private static WebApplicationBuilder Builder(params (string Key, string Value)[] settings)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Configuration.AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)));
        return builder;
    }

    private static T Registered<T>(WebApplicationBuilder builder) where T : class =>
        builder.Services.Single(d => d.ServiceType == typeof(T)).ImplementationInstance as T ?? throw new InvalidOperationException(typeof(T).Name);

    [Test]
    public async Task A_section_is_read_and_its_options_are_registered()
    {
        var builder = Builder(
            ("VRCX:DB:Conn", "Host=db"), ("VRCX:DB:SkipMigration", "true"), ("VRCX:Redis:Conn", "redis:6379"),
            ("VRCX:Auth:Token", "0123456789abcdef"), ("VRCX:Images:Dir", "img"), ("VRCX:LegacyImport:MaxSize", "42"),
            ("VRCX:Vrchat:EndpointHosts:0", "dev.example"), ("VRCX:Keys:Dir", Path.Combine(Path.GetTempPath(), "vrcxd-config-test-keys")),
            ("VRCX:ErrorReporting:Dsn", "https://dsn"), ("VRCX:AgentUpdate:Dir", "builds"), ("VRCX:Webhooks:AllowPrivateAddresses", "true"),
            ("VRCX:Mcp:Enabled", "true"), ("VRCX:Profiling:SlowRequestMs", "5"), ("VRCX:Metrics:AllowedNetworks:0", "10.1.0.0/16"));

        var db = builder.RegisterDatabaseOptions();
        var redis = builder.RegisterRedisOptions();
        var auth = builder.RegisterAuthOptions();
        var images = builder.RegisterImageOptions();
        var import = builder.RegisterLegacyImportOptions();
        var vrchat = builder.RegisterVrchatOptions();
        var keys = builder.RegisterKeyOptions();
        var errors = builder.RegisterErrorReportingOptions();
        var agent = builder.RegisterAgentUpdateOptions();
        var webhooks = builder.RegisterWebhookOptions();
        var mcp = builder.RegisterMcpOptions();
        var profiling = builder.RegisterProfilingOptions();
        var metrics = builder.RegisterMetricsOptions();

        await Assert.That((db.Conn, db.SkipMigration, redis.Conn, auth.Token)).IsEqualTo(("Host=db", true, "redis:6379", "0123456789abcdef"));
        await Assert.That((images.Dir, import.MaxSize, vrchat.EndpointHosts.Single(), errors.Dsn, agent.Dir)).IsEqualTo(("img", 42L, "dev.example", "https://dsn", "builds"));
        await Assert.That((webhooks.AllowPrivateAddresses, mcp.Enabled, profiling.SlowRequestMs, metrics.AllowedNetworks.Single())).IsEqualTo((true, true, 5, "10.1.0.0/16"));
        await Assert.That(keys.Dir).EndsWith("vrcxd-config-test-keys");
        await Assert.That(Registered<DatabaseOptions>(builder)).IsSameReferenceAs(db);
        await Assert.That(Registered<RedisOptions>(builder)).IsSameReferenceAs(redis);
        await Assert.That(Registered<AuthOptions>(builder)).IsSameReferenceAs(auth);
        await Assert.That(Registered<ImageOptions>(builder)).IsSameReferenceAs(images);
        await Assert.That(Registered<LegacyImportUploadOptions>(builder)).IsSameReferenceAs(import);
        await Assert.That(Registered<VrchatOptions>(builder)).IsSameReferenceAs(vrchat);
        await Assert.That(Registered<KeyOptions>(builder)).IsSameReferenceAs(keys);
        await Assert.That(Registered<ErrorReportingOptions>(builder)).IsSameReferenceAs(errors);
        await Assert.That(Registered<AgentUpdateOptions>(builder)).IsSameReferenceAs(agent);
        await Assert.That(Registered<WebhookOptions>(builder)).IsSameReferenceAs(webhooks);
        await Assert.That(Registered<McpOptions>(builder)).IsSameReferenceAs(mcp);
        await Assert.That(Registered<ProfilingOptions>(builder)).IsSameReferenceAs(profiling);
        await Assert.That(Registered<MetricsOptions>(builder)).IsSameReferenceAs(metrics);
        await Assert.That(builder.Services.Any(d => d.ServiceType == typeof(Authentication.MediaCookie))).IsTrue();
    }

    [Test]
    public async Task A_section_left_out_gives_the_defaults()
    {
        var builder = Builder();

        var images = builder.RegisterImageOptions();
        var import = builder.RegisterLegacyImportOptions();
        var mcp = builder.RegisterMcpOptions();
        var profiling = builder.RegisterProfilingOptions();
        var metrics = builder.RegisterMetricsOptions();

        await Assert.That((images.Dir, import.MaxSize, mcp.Enabled, profiling.ServerTiming)).IsEqualTo(("image-cache", 8L * 1024 * 1024 * 1024, false, true));
        await Assert.That(metrics.AllowedNetworks).IsEquivalentTo(MetricsOptions.PrivateNetworks);
        await Assert.That(Registered<ImageOptions>(builder)).IsSameReferenceAs(images);
    }

    [Test]
    [Arguments("VRCX:DB:Conn", "", "db")]
    [Arguments("VRCX:Redis:Conn", "", "redis")]
    [Arguments("VRCX:Auth:Token", "", "auth")]
    [Arguments("VRCX:Auth:Token", "too-short", "auth")]
    [Arguments("VRCX:LegacyImport:MaxSize", "0", "import")]
    [Arguments("VRCX:Other", "x", "db")]
    [Arguments("VRCX:Other", "x", "redis")]
    [Arguments("VRCX:Other", "x", "auth")]
    public async Task A_value_that_cannot_work_stops_the_start(string key, string value, string section)
    {
        var builder = Builder((key, value));
        Action register = section switch
        {
            "db" => () => builder.RegisterDatabaseOptions(),
            "redis" => () => builder.RegisterRedisOptions(),
            "auth" => () => builder.RegisterAuthOptions(),
            _ => () => builder.RegisterLegacyImportOptions(),
        };

        await Assert.That(register).Throws<InvalidOperationException>();
    }
}
