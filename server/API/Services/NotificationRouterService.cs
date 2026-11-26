using VRCX.Common.Features.Notifications.Routing;

namespace VRCX.API.Services;

/// <summary>
/// Runs the notification router: every committed event is decided and delivered as it comes, with
/// no page open. The router holds its place in the event stream from the moment it is built, which
/// is when this service is, at startup.
/// </summary>
public sealed class NotificationRouterService(NotificationRouter router) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => router.RunAsync(stoppingToken);
}
