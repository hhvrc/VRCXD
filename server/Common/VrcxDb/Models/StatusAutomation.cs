namespace VRCX.Common.VrcxDb;

/// <summary>Which of the two rule lists is asked first; see <see cref="StatusAutomationSettings.Order"/>.</summary>
public static class StatusRuleOrder
{
    public const string ContextFirst = "contextFirst";
    public const string TimeFirst = "timeFirst";
}

/// <summary>
/// Status automation by rules (a jsonb column on accounts). VRCXD's own: the original only has the
/// alone/company switch, which stays in <see cref="AccountSettings"/> and keeps running until
/// <see cref="Enabled"/> turns the rules on in its place.
/// </summary>
public sealed record StatusAutomationSettings
{
    /// <summary>The rules decide the status. While false the alone/company settings do, as before.</summary>
    public bool Enabled { get; init; }
    /// <summary>The IANA zone the time windows are read in ("Europe/Oslo"). Empty until the rules are first saved; UTC then.</summary>
    public string TimeZone { get; init; } = "";
    /// <summary>
    /// <see cref="StatusRuleOrder"/>. Context rules come first unless the user says otherwise: where
    /// the account is and who is there is the more specific fact, so "in a private instance with
    /// friends" beats "evenings", and the time rules fill in what no context rule claimed.
    /// </summary>
    public string Order { get; init; } = StatusRuleOrder.ContextFirst;
    public StatusRule[] TimeRules { get; init; } = [];
    public StatusRule[] ContextRules { get; init; } = [];
}

/// <summary>One rule: when every condition holds it claims the fields it sets that no earlier rule claimed.</summary>
public sealed record StatusRule
{
    /// <summary>The editor's key for the rule, unique within the account.</summary>
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Enabled { get; init; } = true;
    /// <summary>Lower runs first within its list; equal priorities keep the list's order.</summary>
    public int Priority { get; init; }
    /// <summary>When this rule matches, no rule after it is asked, in either list.</summary>
    public bool StopProcessing { get; init; }
    public StatusRuleConditions Conditions { get; init; } = new();
    /// <summary>join me, active, ask me or busy; null leaves the status alone.</summary>
    public string? Status { get; init; }
    /// <summary>Null leaves the description alone; empty clears it.</summary>
    public string? StatusDescription { get; init; }
    /// <summary>Answer invite requests (true) or not (false) while the rule holds; null leaves the account's setting.</summary>
    public bool? InviteAutoReply { get; init; }
}

/// <summary>A rule's conditions. All that are given must hold; one left out is not asked.</summary>
public sealed record StatusRuleConditions
{
    /// <summary>The local time window, "HH:mm" each. End before start crosses midnight; both missing or equal is the whole day.</summary>
    public string? TimeStart { get; init; }
    public string? TimeEnd { get; init; }
    /// <summary>0 (Sunday) to 6 (Saturday); empty is every day. A window that crosses midnight belongs to the day it starts on.</summary>
    public int[] Weekdays { get; init; } = [];
    public bool? GameRunning { get; init; }
    public bool? InInstance { get; init; }
    /// <summary>The keys of the original's Auto Status dialog: public, friends+, friends, invite+, invite, groupPublic, groupPlus, groupOnly.</summary>
    public string[] InstanceTypes { get; init; } = [];
    /// <summary>The instance belongs to one of these groups (grp_...).</summary>
    public string[] GroupIds { get; init; } = [];
    /// <summary>Players in the instance, the account included.</summary>
    public int? MinPlayers { get; init; }
    public int? MaxPlayers { get; init; }
    /// <summary>Friends of the account in the instance.</summary>
    public int? MinFriends { get; init; }
    public int? MaxFriends { get; init; }
    /// <summary>One of these users is in the instance.</summary>
    public string[] FriendIds { get; init; } = [];
    /// <summary>A friend from one of these favorite groups is in the instance: "friend:group_N" or "local:Name".</summary>
    public string[] FriendGroups { get; init; } = [];
    /// <summary>The world is in one of these favorite groups: "world:worlds1" or "local:Name".</summary>
    public string[] WorldGroups { get; init; } = [];
}

/// <summary>
/// What the rules hold on the account right now, kept by the server (a jsonb column on accounts)
/// so a restart neither forgets what to put back nor writes again what it already wrote.
/// </summary>
public sealed record StatusAutomationState
{
    public StatusHeldField? Status { get; init; }
    public StatusHeldField? Description { get; init; }
    /// <summary>
    /// The outcome the user overrode by hand. While the rules still ask for exactly this, nothing is
    /// written; any other outcome, or none, clears it.
    /// </summary>
    public string? Yielded { get; init; }
    /// <summary>The last automated write, for the spacing between writes.</summary>
    public DateTimeOffset? LastWriteAt { get; init; }
}

/// <summary>A field a rule claims: what was sent, what VRChat showed after, and what to put back.</summary>
public sealed record StatusHeldField
{
    /// <summary>The value the rule asked for.</summary>
    public required string Sent { get; init; }
    /// <summary>The value the current user had after that; another value later means the user changed it by hand.</summary>
    public required string Seen { get; init; }
    /// <summary>The value before the rules first claimed the field.</summary>
    public required string Baseline { get; init; }
}
