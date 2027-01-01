namespace VRCX.Common.Authentication;

public static class VrcxAuthSchemes
{
    public const string ApiToken = "ApiToken";
    /// <summary>An assistant's token, bound to one account. Only <see cref="Mcp"/> hands requests to it.</summary>
    public const string McpToken = "McpToken";
    /// <summary>What the MCP endpoint asks for: one of the two above, by what the request carries.</summary>
    public const string Mcp = "Mcp";
}

public static class VrcxAuthClaims
{
    public const string Subject = "vrcx:subject";
    /// <summary>The usr_ id of the one account an MCP token reads.</summary>
    public const string McpAccount = "vrcx:mcp-account";
}
