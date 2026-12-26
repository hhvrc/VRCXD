using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Live;
using VRCX.Common.Live.Topics;
using VRCX.Common.Services.Live;

namespace VRCX.Common.Features.Desktop;

// One replaceable row per account. Share the read across tabs and coalesce
// bursts from the PC using the same ordered feed as the other account topics.
public sealed class DesktopTopic : AccountRowsTopic<DesktopState>
{
    private readonly IServiceScopeFactory _scopes;

    public DesktopTopic(IServiceScopeFactory scopes, DesktopClients desktops, ILogger<DesktopTopic> logger) : base(logger)
    {
        _scopes = scopes;
        desktops.StatusChanged += account =>
        {
            if (account is null) AllChanged();
            else Changed(account, null);
        };
    }

    public override string Name => "desktop";
    protected override string KeyOf(DesktopState row) => Name;

    protected override async Task<List<DesktopState>> ReadAsync(string accountId, IReadOnlyCollection<string>? keys, CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var status = await scope.ServiceProvider.GetRequiredService<AccountDesktop>().StatusAsync(accountId, ct);
        var row = new DesktopState
        {
            Connected = status.Connected,
            GameRunning = status.GameRunning,
            GameNoVr = status.GameNoVr,
            SteamVrRunning = status.SteamVrRunning,
            HmdAfk = status.HmdAfk,
            LastLaunchArguments = status.LastLaunchArguments,
        };
        if (status.ClientId is { } id) row.ClientId = id;
        if (status.ClientName is { } name) row.ClientName = name;
        if (status.Os is { } os) row.Os = os;
        if (status.GameStartedAt is { } started) row.GameStartedAt = started.ToString("O");
        if (status.LastGameStartedAt is { } last) row.LastGameStartedAt = last.ToString("O");
        if (status.LastGameStoppedAt is { } stopped) row.LastGameStoppedAt = stopped.ToString("O");
        row.Capabilities.AddRange(status.Capabilities);
        if (status.Folders is { } f)
            row.Folders = new AgentFolders
            {
                AppData = f.AppData, Photos = f.Photos, Screenshots = f.Screenshots,
                Cache = f.Cache, UgcPhotos = f.UgcPhotos, CrashDumps = f.CrashDumps,
            };
        return [row];
    }

    protected override TopicSnapshot ToSnapshot(IReadOnlyCollection<DesktopState> rows) => new() { Desktop = rows.Single() };

    protected override TopicDelta ToDelta(IReadOnlyCollection<DesktopState> upserts, IReadOnlyCollection<string> removedKeys) =>
        new() { Desktop = upserts.Single() };
}
