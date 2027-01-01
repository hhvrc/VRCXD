# Notification delivery parity

Source review of `13db0f73` and the bundled VRCX. The findings and tests
below are proposals. No live account, headset or webhook was used.
Server paths below start at `server/Common/Features/Notifications/`.

The three findings below have since been addressed. The queue compares a
fingerprint of the protected address before sending. Recovery alerts and
delivery results also stay with their original destination. See
[multiple webhooks](multiple-webhooks.md) for the proposed extension.

## 1. Keep queued notifications with their intended webhook

VRCXD adds webhook delivery to the original's notification channels.
Changing the destination can forward previously queued messages to the new
recipient. For example, send one event to A, queue an invite during the
three-second pause, then replace A with B while keeping feed notifications
enabled. The invite can reach B, including its sender and message.

`Routing/NotificationRouter.cs:621–631` queues by account.
`Routing/NotificationWebhookQueue.cs:34–86` retains the message but no
destination identifier. `Webhooks/AccountWebhooks.cs:139–161` checks the
current enabled and feed switches at send time, then uses the current URL.
Disabling delivery and leaving it disabled already suppresses the post.

Bind queued batches to a destination revision captured by the router's
existing bulk lookup. Discard a stale batch when the address changes or
is removed. Keep the switch checks and avoid putting URLs in the queue or
logs. Extend `NotificationRouterTests` with two fake destinations, advance
the clock through the pause and verify B receives only events routed after
the change. Cover URL removal, disabling feed notifications and an edit
that keeps the destination. Keep the existing burst and spacing tests.

## 2. Enable timeout editing for SteamVR alone

With OpenVR and SteamVR notifications on and XSOverlay off, VRCXD disables
the timeout input in `client/src/lib/components/settings/vr-tab.svelte:74`.
VRCX enables it in this configuration
(`legacy/src/views/Settings/components/Tabs/VrTab.vue:181–188`).
The choice matters because `agent/src/actions/notify.rs:191–199` uses the
timeout for the headset toast.

Enable the input when XSOverlay is on or both OpenVR and SteamVR
notifications are on. Test each alone, both off and OVR Toolkit alone.
Check that changing the value to five seconds saves 5000 milliseconds
and the agent receives five seconds. The original OVR Toolkit sender
accepts a timeout argument but omits it from both messages
(`legacy/Dotnet/AppApi/Common/OVRToolkit.cs:93–135`).

## 3. Explain what Send Test Notification actually tests

VRCX calls `playNoty` directly, bypassing the Event filter but respecting
busy status and friend-list readiness
(`legacy/src/stores/notification/index.js:832–837,1278–1285`).
VRCXD applies the Event scopes first, then skips Do Not Disturb and
readiness for a forced event (`Routing/NotificationDecider.cs:143–156,199–206`).
This means a configured webhook can receive a test during Do Not Disturb,
while a desktop channel with Event off can stay silent even on Always.
The Do Not Disturb override is deliberate and covered by
`NotificationDeciderTests.A_test_notification_plays_through_do_not_disturb`.

Keep that override documented. Show which channels the server selected,
including a clear empty result. The client currently discards the response
in `client/src/lib/notifications/noty.svelte.ts:290–296`. Describe channels
as queued or requested. Posting to the agent or enqueueing a webhook
does not prove an OS toast appeared or a receiver accepted a post.
Test Event off, busy status, a disconnected agent, an enabled webhook
and an empty result. Keep the alarm silent for tests.

## Conditions already aligned

The ordinary delivery rules in `Routing/NotificationDecider.cs:227–252`
match `legacy/src/stores/notification/index.js:865–888`. Inside and Outside
VR follow SteamVR, Game Running and Game Closed follow VRChat, and Desktop
Mode requires a running non-VR game. The headset AFK override applies only
to desktop toasts during a running VR game. The four overlay targets share
one display condition and have separate switches. VRCXD additionally
checks agent capabilities and limits OVR Toolkit to Windows.

Existing coverage includes `NotificationDeciderTests.Each_channel_follows_its_own_condition_and_switch`,
`NotificationRouterTests.Pr_1043_the_vr_overlay_notifies_under_the_chosen_condition`
and `NotificationRouterTests.A_notification_goes_to_the_webhook_when_the_webhook_carries_them`.
Webhooks use their own scope and opt-in without a game-running requirement.
