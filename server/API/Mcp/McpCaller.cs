using System.Security.Claims;
using VRCX.Common.Authentication;

namespace VRCX.API.Mcp;

/// <summary>
/// Who an MCP request comes from: a holder of the server's API token, who may use every tool on
/// every account, or of an MCP token, who may use the tools of <see cref="McpSetup.ScopedTools"/>
/// on one account.
/// </summary>
public sealed class McpCaller(IHttpContextAccessor http)
{
    private ClaimsPrincipal User => http.HttpContext?.User ?? throw new InvalidOperationException("An MCP caller is only known during its request.");

    /// <summary>Anyone not known to hold the API token is scoped.</summary>
    public bool IsScoped => !HasFullAccess(User);

    /// <summary>The usr_ id an MCP token is bound to; null for the API token.</summary>
    public string? BoundAccountId => IsScoped
        ? User.FindFirstValue(VrcxAuthClaims.McpAccount) ?? throw new InvalidOperationException("A scoped MCP caller has no account.")
        : null;

    internal static bool HasFullAccess(ClaimsPrincipal user) =>
        user.HasClaim(ClaimTypes.AuthenticationMethod, VrcxAuthSchemes.ApiToken) && !user.HasClaim(c => c.Type == VrcxAuthClaims.McpAccount);
}
