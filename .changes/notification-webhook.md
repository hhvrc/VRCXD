---
kind: added
---
Post notifications to the account's webhook

## Release Note
Notifications on your webhook
The account's webhook (Settings, System) can now carry notifications as well as session alerts, each with its own switch. Turn Notifications on there and pick what is posted in Notification Filters, under Webhook: the same kinds and scopes as the desktop notifications. A busy instance cannot flood the receiver: the server posts at most once every three seconds per account and combines what gathered into one message.
- A burst is one message of up to 20 lines, with the rest counted ("and 60 more").
- Do Not Disturb silences the webhook too.
