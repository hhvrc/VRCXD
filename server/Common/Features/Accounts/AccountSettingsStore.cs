using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Features.Desktop;
using VRCX.Common.Features.Feed;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Live.Photon;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat.Models;

namespace VRCX.Common.Features.Accounts;

public sealed record PresetChange(StatusPreset[] Presets, string Outcome);

/// <summary>
/// The per-account app settings the original kept in its config: what the server should ask the
/// desktop app to do with screenshots and a quitting game, and what to log. A save reaches what
/// follows them: the agent on the account's PC, and the Discord presence and Photon services,
/// which keep a copy.
/// </summary>
public sealed class AccountSettingsStore(
    VrcxContext db, AccountDesktop desktop, AgentSettingsPush agentSettings, DiscordPresenceService discordPresence, PhotonService photon,
    VRCX.Common.Features.GameLog.CurrentInstanceWriter currentInstance, YouTubeLookup youTube,
    DesktopClients desktops)
{
    /// <summary>
    /// The original's YouTube API dialog test: looks up one known video with the key, whether or not
    /// the YouTube API is turned on (upstream PR 1450). Nothing is stored.
    /// </summary>
    public async Task<bool> YouTubeKeyWorksAsync(string? apiKey, CancellationToken cancellationToken) =>
        !string.IsNullOrWhiteSpace(apiKey) && await youTube.LookupAsync("dQw4w9WgXcQ", apiKey.Trim(), cancellationToken) is not null;

    public async Task<Result<StatusPreset[]>> PresetsAsync(string accountId, CancellationToken ct)
    {
        var row = await db.Accounts.Where(a => a.UserId == accountId).Select(a => new { a.StatusPresets }).SingleOrDefaultAsync(ct);
        return row is null ? AccountError.AccountNotFound : row.StatusPresets ?? Array.Empty<StatusPreset>();
    }

    public async Task<Result<PresetChange>> ChangePresetAsync(string accountId, StatusPreset preset, bool remove, CancellationToken ct)
    {
        // Two browsers may edit different presets at once. Read the latest list under the account lock.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var account = await db.AccountForUpdate(accountId).SingleOrDefaultAsync(ct);
        if (account is null) return AccountError.AccountNotFound;
        var presets = account.StatusPresets ?? [];
        if (remove) presets = presets.Where(p => p != preset).ToArray();
        else if (presets.Contains(preset)) return new PresetChange(presets, "exists");
        else if (presets.Length >= 10) return new PresetChange(presets, "limit");
        else presets = [.. presets, preset];
        account.StatusPresets = presets;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new PresetChange(presets, "ok");
    }

    /// <summary>The account's app settings.</summary>
    public async Task<Result<AccountSettings>> GetAsync(string accountId, CancellationToken cancellationToken) =>
        await db.SettingsOfAsync(accountId, cancellationToken) is { } settings ? settings with { Voice = null } : AccountError.AccountNotFound;

    /// <summary>
    /// Replaces the account's app settings with <paramref name="body"/>, brought within what the
    /// server accepts, and answers them as stored. The agent on the account's PC is sent them, and
    /// the services that keep a copy drop it.
    /// </summary>
    public async Task<Result<AccountSettings>> SaveAsync(string accountId, AccountSettings body, CancellationToken cancellationToken)
    {
        // Serialize replacement with voice edits so an older settings editor cannot erase a newer profile.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var account = await db.AccountForUpdate(accountId).SingleOrDefaultAsync(cancellationToken);
        if (account is null) return AccountError.AccountNotFound;
        if (!TrySafeAvatar(body.SafeAvatarSupplied ? body.SafeAvatarId : account.Settings.SafeAvatarId, out var safeAvatarId)) return SettingsError.InvalidSafeAvatar;
        var pc = await desktop.FindAsync(accountId, cancellationToken);
        // As the original: the game log is not turned off while VRChat runs, a second client on
        // another account's PC included.
        if (body.GameLogDisabled && !account.Settings.GameLogDisabled && (pc is { GameRunning: true } || desktops.IsPlaying(account.UserId))) return SettingsError.GameRunning;
        var gameLogChanged = body.GameLogDisabled != account.Settings.GameLogDisabled;
        account.Settings = body with
        {
            AutoDeclineVisitMinutes = Math.Clamp(body.AutoDeclineVisitMinutes, 1, 1440),
            AutoDeclineMinAccountAgeDays = Math.Clamp(body.AutoDeclineMinAccountAgeDays, 0, 3650),
            // Nobody ranks below a visitor, so that and anything unknown is off.
            AutoDeclineMinTrustLevel = TrustLevel.Rank(body.AutoDeclineMinTrustLevel) > 0 ? body.AutoDeclineMinTrustLevel : "Off",
            AutoDeclineKeywords = Keywords(body.AutoDeclineKeywords),
            YoutubeApiKey = body.YoutubeApiKey?.Trim() ?? "",
            // VRChat's limit, which the original's inputs enforce too.
            AutoStateChangeAloneDesc = Clip(body.AutoStateChangeAloneDesc),
            AutoStateChangeCompanyDesc = Clip(body.AutoStateChangeCompanyDesc),
            AvatarAutoCleanup = AvatarFeedCleanup.Normalize(body.AvatarAutoCleanup),
            // The server's own record of the last run; the client cannot move it.
            LastAvatarCleanupAt = account.Settings.LastAvatarCleanupAt,
            // The original's setAutoLoginDelaySeconds keeps it within 0 to 10.
            AutoLoginDelaySeconds = Math.Clamp(body.AutoLoginDelaySeconds, 0, 10),
            UgcFolderPath = body.UgcFolderPath?.Trim() ?? "",
            SafeAvatarId = safeAvatarId,
            Voice = account.Settings.Voice,
        };
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await agentSettings.SendAsync(pc, account.Settings, cancellationToken);
        // The game now counts as running or not (CurrentLocations, the status rules).
        if (gameLogChanged) currentInstance.GameStateChanged(accountId);
        discordPresence.AccountChanged(accountId);
        photon.SettingsChanged(accountId);
        return account.Settings with { Voice = null };

        // Refused, not dropped: an id that quietly became "off" would leave the user unprotected.
        static bool TrySafeAvatar(string? given, out string? id)
        {
            id = null;
            if (string.IsNullOrWhiteSpace(given)) return true;
            given = given.Trim();
            if (!given.StartsWith("avtr_", StringComparison.Ordinal) || !Guid.TryParseExact(given["avtr_".Length..], "D", out var uuid)) return false;
            // As VRChat writes it, since it is compared with the avatar VRChat says is worn.
            id = $"avtr_{uuid:D}";
            return true;
        }

        // A keyword longer than a bio (512) can never match. It is dropped, not cut, since the cut one would match more.
        static string[] Keywords(string?[]? keywords) => (keywords ?? []).Select(k => k?.Trim() ?? "")
            .Where(k => k.Length is > 0 and <= 512).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToArray();

        static string Clip(string? text) => text is { Length: > 32 } ? text[..32] : text ?? "";
    }
}

public static class AccountSettingsReads
{
    // Call inside a write transaction. SQLite already holds the writer lock.
    internal static IQueryable<Account> AccountForUpdate(this VrcxContext db, string accountId) =>
        db.Database.IsSqlite()
            ? db.Accounts.Where(a => a.UserId == accountId)
            : db.Accounts.FromSql($"SELECT * FROM accounts WHERE user_id = {accountId} FOR UPDATE");

    /// <summary>An account's app settings, read alone; null when there is no such account.</summary>
    public static Task<AccountSettings?> SettingsOfAsync(this VrcxContext db, string accountId, CancellationToken ct) =>
        db.Accounts.AsNoTracking().Where(a => a.UserId == accountId).Select(a => (AccountSettings?)a.Settings).FirstOrDefaultAsync(ct);
}
