namespace VRCX.API.IntegrationTests.Regressions;

/// <summary>
/// Closed upstream issues and PRs that have no server-port test, and why. Every closed item
/// ends up either with an [Issue(n)]/[Pr(n)] test or here (server/Testing/upstream-coverage.py
/// lists the ones that have neither). Keep the reason short and say which part owns it.
/// </summary>
public static class NotApplicable
{
    public const string Desktop = "the PC's agent (agent/), tested there if at all: ";
    public const string Overlay = "the agent's VR overlay (agent/src/vr), no server behaviour: ";
    public const string Packaging = "the original's Electron/CEF packaging: ";
    public const string ClientOnly = "client only, no server behaviour; a Playwright test (client/e2e) if anything: ";
    public const string Question = "a question or support request, nothing to test: ";
    public const string Obsolete = "VRChat API or behaviour that no longer exists: ";

    public static readonly IReadOnlyDictionary<int, string> Items = new Dictionary<int, string>
    {
        [3] = Packaging + "white screen after building the CEF app for x64",
        [5] = Packaging + "the desktop app's icon",
        [7] = Overlay + "join and leave overlay notifications for everyone",
        [8] = Overlay + "an overlay warning before an instance timeout",
        [9] = Overlay + "notification time and position",
        [11] = Overlay + "moderation and friend log in the SteamVR overlay",
        [16] = Desktop + "starting VRChat in desktop mode is the launcher's job",
        [18] = Packaging + "HiDPI scaling of the CEF window",
        [20] = Overlay + "SteamVR base station power control",
        [21] = Packaging + "where the html folder goes",
        [22] = Obsolete + "VRChat's message endpoint answered 501; it was removed",
        [24] = Obsolete + "VRChat's message endpoint answered 501; it was removed",
        [28] = Packaging + "the desktop app crashing on start",
        [30] = Packaging + "fading the updater's notification",
        [31] = Packaging + "the updater offering an update that does not exist",
        [34] = Packaging + "starting minimised to the tray",
        [36] = Obsolete + "a 2020 VRChat change to the active friends endpoint",
        [41] = Packaging + "the 2020 desktop app lagging on a large account",
        [42] = Packaging + "automatic login when Windows starts the desktop app",
        [49] = Packaging + "minified code in upstream's repository",
        [50] = Overlay + "the Ask Me badge colour in the overlay",
        [51] = Overlay + "battery indicators in the overlay",
        [58] = Packaging + "moving the desktop app to Electron",
        [60] = Desktop + "VRChat launch options are the agent's launch",
        [61] = Obsolete + "a 2020 VRChat favourites outage",
        [62] = Packaging + "the desktop app not starting",
        [63] = Packaging + "an Android build",
        [64] = Obsolete + "a 2020 change to the avatar API's authentication",
        [65] = Packaging + "the desktop app not loading",
        [66] = Packaging + "the CEF window's layout in one release",
        [67] = Overlay + "the Steam overlay not starting in one release",
        [69] = Packaging + "the desktop app not launching",
        [70] = Packaging + "incremental in-app updates",
        [71] = Packaging + "icons missing when the desktop app starts with Windows",
        [75] = Packaging + "running the desktop app under Wine or Proton",
        [76] = Packaging + "the desktop app not opening",
        [78] = Packaging + "a macOS build",
        [82] = Packaging + "building the desktop app from source",
        [83] = Overlay + "not starting the Steam overlay when VRChat runs with --no-vr",
        [89] = Desktop + "controller bindings after VRCX launches VRChat in VR",
        [90] = Overlay + "the overlay notification's position",
        [91] = Packaging + "updating the desktop app without losing its data",
        [92] = Obsolete + "VRChat's 2020 login answering missing credentials",
        [93] = Question + "several questions in one issue",
        [95] = Overlay + "a dark mode for overlay notifications",
        [96] = Overlay + "smaller wrist feed icons",
    };
}
