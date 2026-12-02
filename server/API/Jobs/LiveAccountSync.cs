using VRCX.Common.Services.Sessions;
using VRCX.Vrchat;

namespace VRCX.API.Jobs;

/// <summary>
/// The loop the sync jobs share. Each job still declares its own Execute: Hangfire builds the job
/// from the type that declares the method, so it cannot sit on a base class.
/// </summary>
internal static class LiveAccountSync
{
    /// <summary>
    /// Resumes the saved sessions, then runs <paramref name="sync"/> for every live account. A 401
    /// ends that account's session, any other failure is logged and the next account goes on.
    /// Returns how many accounts were synced.
    /// </summary>
    public static async Task<int> EachAsync(IAccountSessionManager sessions, Func<string, CancellationToken, Task> sync,
        Action<Exception, string> logFailure, CancellationToken cancellationToken)
    {
        await sessions.ResumeAllAsync(cancellationToken);

        var synced = 0;
        foreach (var accountId in sessions.ActiveAccountIds)
        {
            try
            {
                await sync(accountId, cancellationToken);
                synced++;
            }
            catch (VrchatUnauthorizedException)
            {
                await sessions.InvalidateAsync(accountId, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logFailure(ex, accountId);
            }
        }
        return synced;
    }
}
