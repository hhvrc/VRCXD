using VRCX.Common.Features.Notifications.Routing;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Tests;

public class DesktopNotificationIndependenceTests
{
    // Desktop notifications could not be turned on while the SteamVR overlay was off.
    [Test, Issue(138)]
    public async Task Issue_138_desktop_notifications_follow_their_own_condition_with_every_overlay_off()
    {
        var now = new DateTimeOffset(2026, 10, 14, 9, 30, 0, TimeSpan.Zero);
        var notice = new NotificationEvent { Kind = "Online", CreatedAt = now, UserId = "usr_alice", DisplayName = "Alice" };

        foreach (var (condition, playing, shown) in new[]
                 {
                     ("Always", false, true), ("Always", true, true), ("Game Closed", false, true), ("Game Closed", true, false),
                     ("Game Running", false, false), ("Game Running", true, true), ("Outside VR", false, true), ("Never", true, false),
                 })
        {
            var settings = NotificationKinds.Defaults() with
            {
                DesktopToast = condition, OverlayToast = "Never", OverlayNotifications = false,
                XsNotifications = false, OvrtHudNotifications = false, OvrtWristNotifications = false,
            };
            foreach (var column in settings.Channels.Values) column["Online"] = "Friends";
            var context = new NotificationContext { Now = now, AccountId = "usr_me", AccountDisplayName = "Me", AccountStatus = "active", IsFriend = true, GameRunning = playing };

            var decision = NotificationDecider.Decide(notice, settings, context);

            await Assert.That(decision.Goes(NotificationChannels.Desktop)).IsEqualTo(shown).Because($"{condition}, playing {playing}");
            await Assert.That(decision.Goes(NotificationChannels.Overlay)).IsFalse();
        }
    }
}
