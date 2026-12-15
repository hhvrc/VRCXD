using VRCX.Common.Services.Presence;

namespace VRCX.Common.Features.Users;

/// <summary>
/// Where a user is right now, from the presence cache. Controllers and MCP tools ask this and do
/// not take the cache themselves.
/// </summary>
public sealed class UserPresenceQueries(IPresenceCache presence)
{
    public Task<UserPresence> GetAsync(string userId, CancellationToken cancellationToken) => presence.GetAsync(userId, cancellationToken);
}
