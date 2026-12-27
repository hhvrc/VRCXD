using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Options;
using VRCX.Common.Problems;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.McpTokens;

/// <summary>A token as the settings list it. The secret is not in it, since the server does not have it. CreatedAt is when the current secret was made: a rotation moves it.</summary>
public sealed record McpTokenView(Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>An account's tokens. Enabled is whether this server serves /1/mcp at all (VRCX:Mcp:Enabled).</summary>
public sealed record McpTokenList(bool Enabled, McpTokenView[] Tokens);

/// <summary>A new or rotated token with its secret, which is shown this once.</summary>
public sealed record McpTokenIssued(McpTokenView Token, string Secret);

public sealed class McpTokenCreate
{
    /// <summary>What the token is for, such as the program that holds it.</summary>
    [Required, StringLength(64, MinimumLength = 1)]
    public required string Name { get; init; }
    [Range(1, 365)]
    public int ExpiresInDays { get; init; } = McpTokenStore.DefaultDays;
}

public sealed class McpTokenRotate
{
    /// <summary>How long the new secret lasts, counted from now.</summary>
    [Range(1, 365)]
    public int ExpiresInDays { get; init; } = McpTokenStore.DefaultDays;
}

/// <summary>
/// The tokens that let an assistant read one account over MCP and nothing else. Only a digest of
/// each secret is stored. A secret is 256 random bits, so a plain SHA-256 is enough: there is
/// nothing to guess that a slow hash would protect. Every request asks the database, so a revoked,
/// rotated or expired secret stops at once.
/// </summary>
public sealed class McpTokenStore(VrcxContext db, McpOptions options, TimeProvider time)
{
    /// <summary>What every secret starts with, so a request says which kind of credential it carries.</summary>
    public const string Prefix = "vrcxd_mcp_";
    public const int DefaultDays = 90;
    public const int MaxPerAccount = 20;
    private const int SecretBytes = 32;

    /// <summary>The account a secret reads, or null when it is unknown, revoked or expired.</summary>
    public async Task<string?> AccountOfAsync(string secret, CancellationToken ct)
    {
        if (secret.Length != Prefix.Length + SecretBytes * 2 || !secret.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var digest = Digest(secret);
        var now = time.GetUtcNow();
        return await db.McpTokens.AsNoTracking().Where(t => t.SecretDigest == digest && t.ExpiresAt > now)
            .Select(t => t.AccountId).SingleOrDefaultAsync(ct);
    }

    public async Task<McpTokenList> ListAsync(string accountId, CancellationToken ct)
    {
        var tokens = await db.McpTokens.AsNoTracking().Where(t => t.AccountId == accountId)
            .OrderByDescending(t => t.CreatedAt).ThenBy(t => t.Id)
            .Select(t => new McpTokenView(t.Id, t.Name, t.CreatedAt, t.ExpiresAt)).ToArrayAsync(ct);
        return new McpTokenList(options.Enabled, tokens);
    }

    public async Task<Result<McpTokenIssued>> CreateAsync(string accountId, McpTokenCreate body, CancellationToken ct)
    {
        // Counted under the account's lock, so two requests at once cannot both take the last place.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await db.AccountForUpdate(accountId).Select(a => a.UserId).SingleOrDefaultAsync(ct) is null) return AccountError.AccountNotFound;
        if (await db.McpTokens.CountAsync(t => t.AccountId == accountId, ct) >= MaxPerAccount) return McpTokenError.LimitReached;
        var secret = NewSecret();
        var now = time.GetUtcNow();
        var token = new McpToken
        {
            Id = Guid.NewGuid(),
            AccountId = accountId,
            Name = body.Name.Trim(),
            SecretDigest = Digest(secret),
            CreatedAt = now,
            ExpiresAt = now.AddDays(body.ExpiresInDays),
        };
        db.McpTokens.Add(token);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new McpTokenIssued(new McpTokenView(token.Id, token.Name, token.CreatedAt, token.ExpiresAt), secret);
    }

    /// <summary>Gives the token a new secret and expiry. The old secret stops working at once.</summary>
    public async Task<Result<McpTokenIssued>> RotateAsync(string accountId, Guid id, McpTokenRotate body, CancellationToken ct)
    {
        var name = await db.McpTokens.Where(t => t.Id == id && t.AccountId == accountId).Select(t => t.Name).SingleOrDefaultAsync(ct);
        if (name is null) return McpTokenError.NotFound;
        var secret = NewSecret();
        var digest = Digest(secret);
        var now = time.GetUtcNow();
        var expires = now.AddDays(body.ExpiresInDays);
        // One statement that only touches a row still there, so it cannot bring back a token revoked meanwhile.
        var changed = await db.McpTokens.Where(t => t.Id == id && t.AccountId == accountId).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.SecretDigest, digest)
            .SetProperty(t => t.CreatedAt, now)
            .SetProperty(t => t.ExpiresAt, expires), ct);
        if (changed == 0) return McpTokenError.NotFound;
        return new McpTokenIssued(new McpTokenView(id, name, now, expires), secret);
    }

    public async Task<VrcxProblem?> RevokeAsync(string accountId, Guid id, CancellationToken ct) =>
        await db.McpTokens.Where(t => t.Id == id && t.AccountId == accountId).ExecuteDeleteAsync(ct) == 0 ? McpTokenError.NotFound : null;

    private static string NewSecret() => Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(SecretBytes));

    private static byte[] Digest(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));
}
