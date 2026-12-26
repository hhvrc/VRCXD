using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.HealthChecks;

/// <summary>The same release identity at runtime and in the offline installer preflight.</summary>
public sealed record DeploymentManifest(string Version, string? Revision, SchemaVersion Schema)
{
    public static DeploymentManifest Current { get; } = Read();

    private static DeploymentManifest Read()
    {
        var version = typeof(DeploymentManifest).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
        var revision = version.Split('+').Skip(1).SelectMany(s => s.Split('.')).LastOrDefault(s => s.Length == 40 && s.All(char.IsAsciiHexDigit));
        // The offline preflight and liveness probe must work without configuring a provider.
        var migrations = typeof(MigrationVrcxContext).Assembly.DefinedTypes
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(Migration))
                && t.GetCustomAttribute<DbContextAttribute>()?.ContextType == typeof(MigrationVrcxContext))
            .Select(t => t.GetCustomAttribute<MigrationAttribute>()!.Id);
        return new(version, revision, SchemaVersion.From(migrations));
    }
}

public sealed record SchemaVersion(int Count, string? Latest, string Fingerprint)
{
    public static SchemaVersion From(IEnumerable<string> migrations)
    {
        var ids = migrations.Order(StringComparer.Ordinal).ToArray();
        // Comparing the tip alone misses gaps and divergent histories.
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", ids));
        return new(ids.Length, ids.LastOrDefault(), Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }
}

public sealed class SchemaHealthCheck(IDbContextFactory<VrcxContext> factory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var applied = SchemaVersion.From(await db.Database.GetAppliedMigrationsAsync(cancellationToken));
        var matches = applied == DeploymentManifest.Current.Schema;
        var data = new Dictionary<string, object> { ["applied"] = applied, ["matchesBuild"] = matches };
        return matches ? HealthCheckResult.Healthy(data: data)
            : HealthCheckResult.Unhealthy("Applied migrations differ from this build. Check the migration history before deploying or rolling back.", data: data);
    }
}
