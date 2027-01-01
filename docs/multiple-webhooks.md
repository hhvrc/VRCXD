# Multiple webhooks per account

In **Settings → System → Webhooks**, choose **Add webhook**. Enter a name
and HTTPS address, choose Discord or Plain JSON, then select what to send.
New destinations start disabled, with session alerts selected and feed
notifications off. Save the destination and use **Send test** to check just
that address. A test works even while delivery is disabled.

For example, send session alerts to an operations channel. For a separate
friends channel, turn off session alerts, turn on notifications, enable
**Only send selected event kinds** and select the kinds you want. Check
the summary above **Save** before enabling delivery.

## Which events reach each receiver

The Webhook column under **Settings → Notifications → Notification Filters**
applies first. Each destination can narrow that set. A selected event
still has to pass the account's scope and Do Not Disturb rules. Leaving
the selection empty with the limit on blocks all feed events. Turning
the limit off follows the account filters, including future event kinds.

**Send Test Notification** in Notifications uses the Event filters, skips
Do Not Disturb and leaves the alarm silent. The page lists eligible
webhooks by name and masked address before sending. If the recipient list
changes before confirmation, the server skips the webhook channel for
that test. Other channels still work. The resulting message reports
which channels were requested. Check each webhook's last result in System
to see whether the receiver accepted a post.

Each destination has its own queue and delivery result. Feed posts start
at least three seconds apart per destination. A burst lists up to 20
events and counts the rest. Up to eight outbound deliveries run at once.
Replacing or removing an address discards pending batches. Changing
either set of feed filters also discards waiting batches with outdated
filters. A post already in progress can finish at the original receiver.
Only a receiver that accepted a session loss gets its recovery, including
after a server restart.

## API

All paths below are relative to `/1/accounts/{accountId}`. Responses
contain masked addresses. A saved address never needs to be sent back.

| Request | Result |
| --- | --- |
| `GET /webhooks` | Destinations, IDs, filters and last results |
| `POST /webhooks` | Create a named destination |
| `PUT /webhooks/{id}` | Save this destination's settings |
| `DELETE /webhooks/{id}` | Remove this destination |
| `POST /webhooks/{id}/test` | Send one synthetic message only to this receiver |
| `GET /notification-settings/test-webhooks` | Preview names and masked addresses for the general test |
| `POST /notification-settings/test?selection={selection}` | Run the general test with the preview's recipient check |

Example creation body for a plain JSON receiver that only accepts
online and offline events once enabled.

```json
{
  "name": "Friends",
  "url": "https://receiver.example/events",
  "format": "plain",
  "enabled": false,
  "sessionAlerts": false,
  "feedNotifications": true,
  "eventKinds": ["Online", "Offline"]
}
```

Use a name of 1 to 100 characters. A normalized URL may appear only once
per account. On update, omit `url` or pass null to retain the credential.
Include the selected event kinds on every update. Omitting `eventKinds`
or setting it to null follows all account filters. An empty array blocks
feed events. Older callers that omit `selection` on the general test
use the eligible destinations at send time.

## Existing accounts

The MultipleWebhooks migration keeps the previous destination in place
as **Default**, including its encrypted address, settings, delivery result
and pending recovery. The singular `/webhook` routes and the account's
`lastWebhookDelivery` still refer only to this compatibility slot. If it
is deleted, older clients see no saved destination. Saving through an
older client can recreate the slot. It never takes over another receiver.
The account's `failedWebhooks` counts destinations whose last post failed.

To roll back the schema, first remove additional destinations and clear
any event restrictions on the original one. The migration refuses a
downgrade that would drop recipients or silently widen their filters.
