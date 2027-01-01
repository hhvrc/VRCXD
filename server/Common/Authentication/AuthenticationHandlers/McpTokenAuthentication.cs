using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using VRCX.Common.Errors;
using VRCX.Common.Features.McpTokens;
using VRCX.Common.JsonSerialization;

namespace VRCX.Common.Authentication.AuthenticationHandlers;

/// <summary>
/// The tokens an assistant holds (<see cref="McpTokenStore"/>), taken only as <c>Authorization:
/// Bearer …</c>. Only the MCP endpoint names this scheme, so nothing else on the server accepts
/// one. The account it is bound to is a claim, read by the MCP side.
/// </summary>
public sealed class McpTokenAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, McpTokenStore tokens)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    /// <summary>Whether the request carries such a token, valid or not.</summary>
    public static bool IsOn(HttpRequest request) => Read(request) is not null;

    private static string? Read(HttpRequest request)
    {
        const string bearer = "Bearer ";
        var authorization = request.Headers.Authorization.ToString();
        if (!authorization.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)) return null;
        var secret = authorization[bearer.Length..].Trim();
        return secret.StartsWith(McpTokenStore.Prefix, StringComparison.Ordinal) ? secret : null;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Read(Request) is not { } secret) return AuthenticateResult.NoResult();
        if (await tokens.AccountOfAsync(secret, Context.RequestAborted) is not { } accountId)
            return AuthenticateResult.Fail(AuthResultError.TokenInvalid.Title!);
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.AuthenticationMethod, VrcxAuthSchemes.McpToken),
            new Claim(VrcxAuthClaims.Subject, "mcp-token"),
            new Claim(VrcxAuthClaims.McpAccount, accountId),
        ], VrcxAuthSchemes.McpToken);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    // Unknown, revoked and expired read alike.
    protected override Task HandleChallengeAsync(AuthenticationProperties properties) =>
        AuthResultError.TokenInvalid.WriteAsJsonAsync(Context, JsonOptions.Default, Context.RequestAborted);
}
