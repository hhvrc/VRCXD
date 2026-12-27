using System.Net;
using VRCX.Common.Problems;

namespace VRCX.Common.Errors;

// One static class per domain; every API failure is one of these, serialized as
// application/problem+json by VrcxProblem. Type strings are stable contract.

public static class AuthResultError
{
    public static VrcxProblem UnknownError => new("Authentication.UnknownError", "An unknown error occurred.", HttpStatusCode.InternalServerError);
    public static VrcxProblem HeaderMissingOrInvalid => new("Authentication.HeaderMissingOrInvalid", "Missing or invalid authentication header.", HttpStatusCode.Unauthorized);
    public static VrcxProblem TokenInvalid => new("Authentication.TokenInvalid", "The token is invalid", HttpStatusCode.Unauthorized);
}

public static class LoginError
{
    public static VrcxProblem InvalidCredentials(string? detail) => new("Login.InvalidCredentials", "VRChat rejected the username or password", HttpStatusCode.Unauthorized, detail);
    public static VrcxProblem UnknownAttempt => new("Login.UnknownAttempt", "Unknown or expired login attempt", HttpStatusCode.NotFound);
    public static VrcxProblem CodeRejected => new("Login.CodeRejected", "VRChat did not accept the two-factor code", HttpStatusCode.Unauthorized);
    public static VrcxProblem UnknownMethod => new("Login.UnknownMethod", "The two-factor method must be totp, otp or emailOtp", HttpStatusCode.BadRequest);
    public static VrcxProblem VrchatUnavailable(string? detail) => new("Login.VrchatUnavailable", "VRChat could not be reached", HttpStatusCode.BadGateway, detail);
    public static VrcxProblem InvalidEndpoint(string? detail) => new("Login.InvalidEndpoint", "The custom endpoint is not allowed", HttpStatusCode.BadRequest, detail);
}

public static class AccountError
{
    public static VrcxProblem AccountNotFound => new("Account.NotFound", "No such account is logged into this server", HttpStatusCode.NotFound);
    public static VrcxProblem NotificationNotFound => new("Notification.NotFound", "No such notification", HttpStatusCode.NotFound);
    public static VrcxProblem NoLiveSession => new("Account.NoLiveSession", "The account has no live VRChat session; log in again", HttpStatusCode.Conflict);
    public static VrcxProblem FetchAlreadyRunning => new("Account.FetchAlreadyRunning", "A fetch is already running for this account", HttpStatusCode.Conflict);
    public static VrcxProblem NoAccounts => new("Account.NoAccounts", "No VRChat account is logged into this server", HttpStatusCode.Conflict);
}

public static class WebhookError
{
    public static VrcxProblem NotFound => new("Webhook.NotFound", "Webhook not found", HttpStatusCode.NotFound);
    public static VrcxProblem Duplicate => new("Webhook.Duplicate", "This address is already saved for the account", HttpStatusCode.Conflict);
    public static VrcxProblem InvalidSettings => new("Webhook.InvalidSettings", "Supply a webhook name and valid notification kinds", HttpStatusCode.BadRequest);
    public static VrcxProblem InvalidUrl(string detail) => new("Webhook.InvalidUrl", "The webhook address is not one the server will post to", HttpStatusCode.BadRequest, detail);
    public static VrcxProblem UnknownFormat => new("Webhook.UnknownFormat", "The webhook format must be discord or plain", HttpStatusCode.BadRequest);
    public static VrcxProblem NotConfigured => new("Webhook.NotConfigured", "No webhook address is saved for this account", HttpStatusCode.Conflict);
    public static VrcxProblem Unreadable => new("Webhook.Unreadable", "The saved webhook address cannot be decrypted with the server's current keys; enter it again", HttpStatusCode.Conflict);
}

public static class McpTokenError
{
    public static VrcxProblem NotFound => new("McpToken.NotFound", "No such assistant token", HttpStatusCode.NotFound);
    public static VrcxProblem LimitReached => new("McpToken.LimitReached", "This account has as many assistant tokens as it may; revoke one first", HttpStatusCode.Conflict);
}

public static class UserError
{
    public static VrcxProblem UserNotFound => new("User.NotFound", "User not found", HttpStatusCode.NotFound);
}

public static class WorldError
{
    public static VrcxProblem WorldNotFound => new("World.NotFound", "World not found", HttpStatusCode.NotFound);
}

public static class AvatarError
{
    public static VrcxProblem AvatarNotFound => new("Avatar.NotFound", "Avatar not found", HttpStatusCode.NotFound);
}

public static class GroupError
{
    public static VrcxProblem GroupNotFound => new("Group.NotFound", "Group not found", HttpStatusCode.NotFound);
    public static VrcxProblem OverLimits(string detail) => new("Group.OverLimits", "The group has more links or languages than VRChat allows", HttpStatusCode.BadRequest, detail);
}

public static class InstanceError
{
    public static VrcxProblem InstanceNotFound => new("Instance.NotFound", "Instance not found", HttpStatusCode.NotFound);
    public static VrcxProblem NotAnInstance => new("Instance.NotALocation", "That is not an instance location tag", HttpStatusCode.BadRequest);
}

public static class ImageError
{
    public static VrcxProblem NotAllowed => new("Image.NotAllowed", "Not an image URL on one of VRChat's hosts", HttpStatusCode.BadRequest);
}

public static class DesktopError
{
    public static VrcxProblem NotConnected => new("Desktop.NotConnected", "No desktop app for this account is connected", HttpStatusCode.Conflict);
    public static VrcxProblem GameRunning => new("Desktop.GameRunning", "VRChat is already running on that PC", HttpStatusCode.Conflict);
    public static VrcxProblem OtherAccountRunning => new("Desktop.OtherAccountRunning", "VRChat also runs in another account on that PC, which might open the instance instead", HttpStatusCode.Conflict);
    public static VrcxProblem NoAnswer => new("Desktop.NoAnswer", "The desktop app did not answer; it may need updating", HttpStatusCode.GatewayTimeout);
    public static VrcxProblem ActionFailed(string? detail) => new("Desktop.ActionFailed", "The desktop app could not do that", HttpStatusCode.BadGateway, detail);
    public static VrcxProblem InvalidLaunchUrl => new("Desktop.InvalidLaunchUrl", "That is not a VRChat launch link", HttpStatusCode.BadRequest);
}

public static class SettingsError
{
    /// <summary>The original refuses to turn the game log off while VRChat runs ("VRChat must be closed").</summary>
    public static VrcxProblem GameRunning => new("Settings.GameRunning", "VRChat must be closed to turn off the game log", HttpStatusCode.Conflict);
    public static VrcxProblem InvalidSafeAvatar => new("Settings.InvalidSafeAvatar", "The safe avatar must be an avatar id (avtr_ and a UUID)", HttpStatusCode.BadRequest);
}

public static class SearchError
{
    public static VrcxProblem BadProvider => new("Search.BadProvider", "The avatar database address must be http or https", HttpStatusCode.BadRequest);
    public static VrcxProblem ProviderFailed(string? detail) => new("Search.ProviderFailed", "The avatar database failed", HttpStatusCode.BadGateway, detail);
}

public static class VrchatError
{
    public static VrcxProblem Upstream(string? detail) => new("Vrchat.Upstream", "VRChat returned an error", HttpStatusCode.BadGateway, detail);
    public static VrcxProblem SessionExpired => new("Vrchat.SessionExpired", "VRChat no longer accepts this account's session; log in again", HttpStatusCode.Conflict);
}

public static class LegacyImportError
{
    public static VrcxProblem Busy => new("LegacyImport.Busy", "A check or an import of the uploaded file is running", HttpStatusCode.Conflict);
    public static VrcxProblem UnknownUpload => new("LegacyImport.UnknownUpload", "No such upload; start the upload again", HttpStatusCode.NotFound);
    public static VrcxProblem NotUploaded => new("LegacyImport.NotUploaded", "The file has not been uploaded completely", HttpStatusCode.Conflict);
    public static VrcxProblem WrongOffset(long expected) => new("LegacyImport.WrongOffset", "That part of the file does not follow what was received", HttpStatusCode.Conflict, $"The upload continues at byte {expected}");
    public static VrcxProblem TooLarge(long max) => new("LegacyImport.TooLarge", "The file is larger than this server takes", HttpStatusCode.RequestEntityTooLarge, $"At most {max} bytes");
    public static VrcxProblem Empty => new("LegacyImport.Empty", "The file is empty", HttpStatusCode.BadRequest);
    public static VrcxProblem NoSpace(long free) => new("LegacyImport.NoSpace", "There is not enough free disk space on the server for the file", HttpStatusCode.InsufficientStorage, $"{free} bytes are free");
    public static VrcxProblem NotSqlite => new("LegacyImport.NotSqlite", "That is not an SQLite database; pick VRCX.sqlite3", HttpStatusCode.UnsupportedMediaType);
    public static VrcxProblem InvalidChoice(string detail) => new("LegacyImport.InvalidChoice", "The choices for the import are not safe to run", HttpStatusCode.BadRequest, detail);
    public static VrcxProblem PastTheEnd => new("LegacyImport.PastTheEnd", "More was sent than the file's size", HttpStatusCode.BadRequest);
}

public static class ActivityError
{
    public static VrcxProblem BadTimeWindow(string detail) => new("Activity.BadTimeWindow", "That is not a period the server understands", HttpStatusCode.BadRequest, detail);
    public static VrcxProblem BadArgument(string detail) => new("Activity.BadArgument", "An argument has a value the server does not take", HttpStatusCode.BadRequest, detail);
}

public static class NotificationSettingsError
{
    public static VrcxProblem Invalid(string detail) => new("NotificationSettings.Invalid", "The notification settings cannot be saved as they are", HttpStatusCode.BadRequest, detail);
}

public static class DatabaseError
{
    public static VrcxProblem PurgeNothingChosen => new("Database.PurgeNothingChosen", "Give olderThanDays or all", HttpStatusCode.BadRequest);
}

public static class StatusAutomationError
{
    public static VrcxProblem Invalid(string detail) => new("StatusAutomation.Invalid", "The status rules cannot be saved as they are", HttpStatusCode.BadRequest, detail);
}
