using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.HealthChecks;

internal sealed class LocalDatabaseHealth(IDbContextFactory<VrcxContext> factory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await db.Accounts.AnyAsync(cancellationToken);
        return HealthCheckResult.Healthy();
    }
}
