using System.Collections.Concurrent;
using VRCX.Common.Services.Automation;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.Services.Sessions;
using VRCX.Common.Services.Sync;
using VRCX.Vrchat;
using VRCX.Vrchat.Pipeline;

namespace VRCX.API.Services;

/// <summary>
/// Keeps one pipeline websocket open per live account, reconnecting with backoff. Also the
/// place new logins (made through the API host) get picked up: every tick resumes any account
/// row this process has no client for yet.
/// </summary>
public sealed class PipelineService(IAccountSessionManager sessions, IPipelineIngestor ingestor, AccountAutomation automation, ILogger<PipelineService> logger, IAccountSyncService? sync = null) : BackgroundService
{
    private readonly ConcurrentDictionary<string, Task> _connections = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                await sessions.ResumeAllAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not load account sessions from the database");
            }

            foreach (var accountId in sessions.ActiveAccountIds)
            {
                if (_connections.TryGetValue(accountId, out var existing) && !existing.IsCompleted) continue;
                _connections[accountId] = RunAsync(accountId, stoppingToken);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task RunAsync(string accountId, CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        // Whether a connection that worked has closed: what the next one missed has to be read again.
        var missedEvents = false;
        while (!ct.IsCancellationRequested)
        {
            var client = sessions.Get(accountId);
            if (client is null) return;
            // The connection lives as long as this session: the session manager disposes the client
            // when the account logs out, when VRChat ended the session, and when it logs in anew.
            // Without this the socket stayed open, and its frames were stored, until VRChat closed it.
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct, client.Disposed);
            try
            {
                var token = await client.GetPipelineTokenAsync(session.Token);
                logger.LogInformation("Pipeline connecting for {Account}", accountId);
                await DeleteOldPrintsAsync(accountId, session.Token);
                PipelineErrorEvent? error = null;
                var resync = missedEvents;
                var opened = false;
                await foreach (var e in PipelineConnection.ReadAsync(token, logger, client.Endpoint.Pipeline, session.Token, onConnected: () =>
                {
                    opened = true;
                    if (resync) _ = ResyncAfterReconnectAsync(accountId, ct);
                }))
                {
                    // An error frame is no sign of a good connection: keep backing off.
                    if (e is PipelineErrorEvent err)
                    {
                        error = err;
                        logger.LogWarning("Pipeline for {Account} answered an error: {Error}", accountId, err.Message);
                        continue;
                    }
                    backoff = TimeSpan.FromSeconds(1);
                    // The frames behind this one do not wait for VRChat to answer about a friend.
                    await DispatchAsync(accountId, e, session.Token, awaitRefetch: false);
                }
                // A token VRChat says has no session: ask whether the session itself is gone, so a dead
                // login is invalidated instead of asking for a new token forever.
                if (error is { IsAuthError: true }) await client.GetCurrentUserAsync(session.Token);
                // A connection VRChat only answered with an error told nothing, so it missed nothing.
                missedEvents = opened ? error is null : missedEvents;
                logger.LogInformation("Pipeline closed for {Account}; reconnecting", accountId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception) when (client.Disposed.IsCancellationRequested)
            {
                // The session ended under the connection (or its disposed client threw). Logged out:
                // the top of the loop finds no client and stops. Logged in anew: it connects with the
                // new client at once.
                logger.LogInformation("Pipeline for {Account} closed: its session ended", accountId);
                continue;
            }
            catch (VrchatUnauthorizedException)
            {
                await sessions.InvalidateAsync(accountId, CancellationToken.None);
                return;
            }
            catch (Exception ex)
            {
                missedEvents = true;
                logger.LogWarning(ex, "Pipeline for {Account} failed; retrying in {Backoff}", accountId, backoff);
            }
            await Task.Delay(backoff, ct);
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
        }
    }

    /// <summary>
    /// The original's socket.onopen after an unexpected close: whatever the pipeline said while it
    /// was down is gone, so the notifications and the friend list are read again. Public so the
    /// integration tests can run exactly what a reconnect runs.
    /// </summary>
    public async Task ResyncAfterReconnectAsync(string accountId, CancellationToken ct)
    {
        if (sync is null) return;
        // A socket that keeps dropping reconnects every few seconds, and the friend list takes
        // longer than that to read: while one read is under way a reconnect only asks for one more
        // after it, however many reconnects there are.
        if (!_resyncs.TryAdd(accountId, false))
        {
            _resyncs[accountId] = true;
            return;
        }
        try
        {
            do
            {
                _resyncs[accountId] = false;
                logger.LogInformation("Pipeline reconnected for {Account}; reading notifications and friends again", accountId);
                await sync.SyncNotificationsAsync(accountId, ct);
                await sync.SyncFriendsAsync(accountId, ct);
            } while (_resyncs.TryGetValue(accountId, out var again) && again && !ct.IsCancellationRequested);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not VrchatUnauthorizedException)
        {
            logger.LogWarning(ex, "Could not read notifications and friends again for {Account} after the pipeline reconnected", accountId);
        }
        catch (VrchatUnauthorizedException)
        {
            await sessions.InvalidateAsync(accountId, CancellationToken.None);
        }
        finally
        {
            _resyncs.TryRemove(accountId, out _);
        }
    }

    // Per account with a resync under way: whether another reconnect asked for one more after it.
    private readonly ConcurrentDictionary<string, bool> _resyncs = new();

    /// <summary>
    /// The original's getUser for a friend whose presence contradicts itself. It is not awaited
    /// there either: VRChat may take its time, or be pausing every request.
    /// </summary>
    private async Task RefetchFriendAsync(string accountId, string userId, CancellationToken ct)
    {
        if (sync is null) return;
        try
        {
            await sync.RefetchFriendAsync(accountId, userId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not ask VRChat where {User} is for {Account}", userId, accountId);
        }
    }

    /// <summary>
    /// What happens to one decoded frame: stored, then answered when it is an invite request.
    /// Public so the integration tests can push frames through exactly this path.
    /// </summary>
    public async Task DispatchAsync(string accountId, PipelineEvent e, CancellationToken ct, bool awaitRefetch = true)
    {
        // A frame that was already on its way when the account logged out (or its session ended) is
        // not the server's to store any more, and what follows a frame (answering an invite
        // request, declining a friend request) needs the session it no longer has.
        if (sessions.Get(accountId) is null)
        {
            logger.LogDebug("Pipeline {Type} for {Account} dropped: the account has no session", e.Type, accountId);
            return;
        }
        try
        {
            if (await ingestor.HandleAsync(accountId, e, ct) is { } contradictory)
            {
                var refetch = RefetchFriendAsync(accountId, contradictory, ct);
                if (awaitRefetch) await refetch;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Failed to store pipeline {Type} for {Account}: {Content}", e.Type, accountId, e.Content);
        }
        if (e is NotificationEvent { Notification.Type: "requestInvite" } request)
        {
            try
            {
                await automation.AnswerInviteRequestAsync(accountId, request.Notification, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not VrchatUnauthorizedException)
            {
                logger.LogWarning(ex, "Could not answer an invite request for {Account}", accountId);
            }
        }
        if (e is ContentRefreshEvent { Payload: { ContentType: "print", ActionType: "created" } })
            await DeleteOldPrintsAsync(accountId, ct);
        if (e is NotificationEvent { Notification.Type: "friendRequest" } friendRequest)
        {
            try
            {
                await automation.DeclineFriendRequestAsync(accountId, friendRequest.Notification, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not VrchatUnauthorizedException)
            {
                logger.LogWarning(ex, "Could not auto decline a friend request for {Account}", accountId);
            }
        }
    }

    private async Task DeleteOldPrintsAsync(string accountId, CancellationToken ct)
    {
        try
        {
            await automation.DeleteOldPrintsAsync(accountId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not VrchatUnauthorizedException)
        {
            logger.LogWarning(ex, "Could not delete old prints for {Account}", accountId);
        }
    }
}
