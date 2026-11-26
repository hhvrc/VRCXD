---
kind: changed
---
Decide notifications on the server instead of in an open browser tab

## Release Note
Notifications no longer need a tab open
The server now decides which notifications are raised and shows them itself: the desktop toast, XSOverlay, OVR Toolkit, the SteamVR overlay and the wrist feed on the PC that runs the agent all work with the web client closed. Notification settings now live on the server, per VRChat account, so every browser sees the same ones. The first time you open the web client after this update, the settings that browser kept are imported, once, and only if the account has none on the server yet; after that, changing them in one browser changes them everywhere.
- Each channel has its own filter column: open Notification Filters and pick Desktop, XSOverlay, OVR Toolkit, SteamVR Overlay, Text-to-Speech, Browser or Webhook. An import copies your one old column to all of them.
- Toasts in the browser are a channel of their own with their own "when to display" (Settings, Notifications, Browser Notifications); it starts at Never, also after an import.
- Text-to-speech is decided on the server but still spoken by an open tab; the voice stays a per-browser choice.
- The wrist feed is kept by the server and starts empty after a server restart.
- The wrist overlay's labels are in English.

## Notices
- warning: **Browser toasts are off until you turn them on.** A browser that showed desktop notifications itself, because no agent was connected, no longer does after the import. Set Settings, Notifications, Browser Notifications to when you want them.
- note: **Settings are imported from the first browser that opens the client.** If you used different notification settings in different browsers, the first one to load after the update wins; check Settings, Notifications afterwards.
