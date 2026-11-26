using VRCX.Common.Features.StatusAutomation;
using VRCX.Common.Services.Sessions;

namespace VRCX.API.Services;

/// <summary>
/// Evaluates the status rules of the accounts something asked about (an instance change, a player
/// coming or going, the game starting or stopping, a save of the rules), once a second. An account
/// nobody asked about costs nothing here; the minute's tick is StatusAutomationTickJob.
/// </summary>
public sealed class StatusAutomationService(StatusAutomationRunner runner, IAccountSessionManager sessions, ILogger<StatusAutomationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // After a start nothing is known of any account: each is looked at once.
        foreach (var accountId in sessions.ActiveAccountIds) runner.Request(accountId);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await runner.RunPendingAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Evaluating the status rules failed");
            }
        }
    }
}
