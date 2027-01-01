using VRCX.API.Attributes;
using VRCX.Common.Features.StatusAutomation;

namespace VRCX.API.Jobs;

/// <summary>
/// The clock's part in the status rules: once a minute, the grain of a time window, every live
/// account whose rules are on is evaluated, so a window's start and end are noticed. Everything
/// else that can change an outcome asks for an evaluation itself (StatusAutomationRunner).
/// </summary>
[CronJob("* * * * *")]
public sealed class StatusAutomationTickJob(StatusAutomationRunner runner, IHostApplicationLifetime lifetime)
{
    /// <summary>Returns how many accounts had their status written.</summary>
    public async Task<int> Execute() =>
        (await runner.TickAsync(lifetime.ApplicationStopping)).Count(r => r.Outcome == StatusRunOutcome.Written);
}
