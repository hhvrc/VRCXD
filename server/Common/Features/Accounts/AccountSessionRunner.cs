using VRCX.Common.Problems;
using VRCX.Common.Errors;
using VRCX.Common.Services.Sessions;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Accounts;

/// <summary>
/// Runs what a feature does on VRChat with an account's own session, and turns the ways that can
/// fail into the problem to answer with, so a feature's actions class holds no session code of its
/// own. AccountForwardController's RunAsync, ReadLiveAsync and FetchAsync use it for the endpoints
/// that only forward to VRChat.
/// </summary>
public sealed class AccountSessionRunner(IAccountSessionManager sessions)
{
    /// <summary>
    /// Picks the VRChat session a read-through should use: the requested account when it has a
    /// live session, otherwise any live account, otherwise null (the caller answers with
    /// <see cref="AccountError.NoAccounts"/>).
    /// </summary>
    public string? PickAccount(string? requested) =>
        requested is not null && sessions.Get(requested) is not null ? requested : sessions.ActiveAccountIds.FirstOrDefault();

    /// <summary>Whether this server holds a live VRChat session for the account right now.</summary>
    public bool HasSession(string accountId) => sessions.Get(accountId) is not null;

    /// <summary>
    /// Null when the action ran. Otherwise the problem: no live session, a session VRChat no longer
    /// accepts (which is then marked invalid, and not retried), or VRChat's own refusal.
    /// </summary>
    public async Task<VrcxProblem?> RunAsync(string accountId, Func<VrchatApiClient, Task> action, CancellationToken ct)
    {
        var ran = await ReadAsync(accountId, async client =>
        {
            await action(client);
            return true;
        }, ct);
        return ran is VrcxProblem problem ? problem : null;
    }

    /// <summary>
    /// The same for work that is handed the account's id and finds the session itself, as the sync
    /// service's refreshes do. Pick the account with <see cref="PickAccount"/> first.
    /// </summary>
    public async Task<VrcxProblem?> RunAsAsync(string accountId, Func<Task> action, CancellationToken ct)
    {
        try
        {
            await action();
            return null;
        }
        catch (VrchatUnauthorizedException)
        {
            await sessions.InvalidateAsync(accountId, ct);
            return VrchatError.SessionExpired;
        }
        catch (VrchatApiException ex)
        {
            return VrchatError.Upstream(ex.Message);
        }
    }

    /// <summary>
    /// The same for something read live from VRChat: the value, or the problem it failed with. A
    /// read that may answer nothing (VRChat has no such thing) is one of a nullable type, and
    /// nothing is then its value, not a problem.
    /// </summary>
    public async Task<Result<T>> ReadAsync<T>(string accountId, Func<VrchatApiClient, Task<T>> read, CancellationToken ct)
    {
        var client = sessions.Get(accountId);
        if (client is null) return AccountError.NoLiveSession;
        try
        {
            return await read(client);
        }
        catch (VrchatUnauthorizedException)
        {
            await sessions.InvalidateAsync(accountId, ct);
            return VrchatError.SessionExpired;
        }
        catch (VrchatApiException ex)
        {
            return VrchatError.Upstream(ex.Message);
        }
    }
}
