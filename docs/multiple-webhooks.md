# Multiple webhooks per account

This is a proposal. The current API still supports one destination per account.

## Recommended first version

Give each destination a name, an independent enabled switch, Discord or
plain JSON format, session alerts, feed notifications, a test button and
its own last delivery. Start new destinations disabled with feed off. Show
which messages a destination will receive before enabling it. For example,
an owner can send session failures to a private operations channel and
friend notifications to a different receiver.

Keep the existing Webhook column of the notification filters as the
account-wide ceiling. Let a destination optionally narrow that set by
event kind. This matters when two receivers both want feed events but
only one should get private invites. Never let a destination expand the
account's scopes or bypass Do Not Disturb. A test on a destination sends
one synthetic message to that destination only. The general notification
test should identify all selected destinations before sending.

## Migration and compatibility

1. Replace the account-only primary key of `account_webhooks` in
   `VrcxContext` with a destination ID and index the account foreign key.
   Retain cascading account deletion. Add a unique partial index allowing
   one legacy slot per account. Migrate each existing row into that slot
   in place, preserving its protected bytes, hint, switches, last result
   and recovery flag. No decryption or second subscription is needed.
2. Add list, create, edit, remove and test operations under
   `/1/accounts/{id}/webhooks`. Scope every lookup by both account and
   destination. Keep the singular routes bound only to the legacy slot.
   Removing that slot must leave old clients seeing an empty configuration.
   Never silently promote another recipient to it.
3. Replace the one-to-one `Account.Webhook` navigation. Keep
   `AccountQueries`'s existing singular status tied to the legacy slot.
   Show per-destination results in the settings list and a failure summary
   for all receivers on the account page. Batch those reads. Update the
   OpenAPI baseline and the client settings types together.
4. Reuse address parsing, encryption, masking and send-time address
   checks. Keep URLs out of logs, queues and API responses. A null URL
   preserves a saved credential. Replacing it invalidates pending work,
   clears delivery history and cancels recovery owed to the old recipient.

## Delivery and isolation

- Load eligible destinations for all accounts in one query in
  `AccountWebhooks.CarryingFeedNotificationsAsync`. Group by account and
  intersect event kinds in `NotificationRouter` after its existing
  decision. Count a routed channel once even if it fans out.
- Key `NotificationWebhookQueue` by account and destination ID. Keep the
  address revision check from the single-destination implementation.
  Recheck switches and event eligibility at dispatch, including after a
  filter edit. Keep the 20-line cap and three-second spacing per receiver.
  Reject duplicate normalized URLs within one account to prevent duplicate
  messages. Use bounded concurrency across receivers so retries on one
  cannot stall the others. Evict idle queues after their spacing expires.
- Keep the loss grace period and loss claim in `SessionAlerts` per account.
  Record recovery owed only for each destination and revision that
  accepted the loss. Claim those same recipients on recovery. Today the
  receipt and recovery flag are written together for the saved address.
  Retain the revision checks and add the destination ID to both writes and
  sends, including in-flight completions.

## Acceptance tests

Migrate a configured account and verify exactly one delivery. Exercise
old clients after adding and deleting destinations. Test cross-account
access, masked secrets, independent switches, two different formats,
disjoint feed filters, destination-only tests, replacement during a burst,
and a slow receiver beside a healthy one. Simulate one failed loss post
and check that only the successful recipient receives recovery, including
across a restart. Pin routing query counts across many accounts and
destinations and verify that fan-out makes no VRChat requests.
