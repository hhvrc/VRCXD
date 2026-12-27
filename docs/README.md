# VRCXD documentation

Start with [local mode](local.md) for one PC or the [server guide](../server/README.md)
for an always-on installation. Both support [comparing and importing VRCX history](../server/LegacyImport/README.md).

## Use VRCXD

| I want to… | Read |
| --- | --- |
| Connect my gaming PC, start at login or troubleshoot desktop integration | [Desktop agent](../agent/README.md) |
| Configure shortcuts, microphone input or calibration | [Voice controls](voice.md) |
| Understand what leaves my PC, how to disconnect a service or how alerts work | [Assistant architecture](assistant-architecture.md) |
| Host transcription, contextual answers or optional [Hermes research](../voice/README.md#hermes-research) | [Speech worker and coordinator](../voice/README.md) |
| Send events to more than one destination | [Multiple webhooks](multiple-webhooks.md) |

## Troubleshooting

- **No voice response** · Check that voice is enabled, the tray microphone is unmuted and
  the worker accepts a [test from this PC](voice.md#configure-the-pc). For contextual
  answers, check [coordinator failures](../voice/README.md#when-something-fails).
- **Shortcuts missing on a new PC** · Reconnect the [account profile](voice.md#keep-shortcuts-with-your-account)
  before creating new aliases. A local SQLite installation also needs the original database.
- **Hermes is quiet** · The optional service returns a result on request. Say “Hermes status”
  after asking a question. Check the [research setup](../voice/README.md#hermes-research)
  if the service is unavailable.

## Develop and integrate

- [Server configuration and API](../server/README.md) · [Web client](../client/README.md) · [Test harness](../server/Testing/README.md)
- [Live topics](live-topics.md) · [Desktop named pipe](desktop-ipc.md) · [Database comparison map](db-compare-map.md)
- [Contributing](../.github/CONTRIBUTING.md) · [Upstream coverage](../upstream/README.md)

Dated audits and design proposals in this directory describe a point in time.
For current behavior, start with the guides above. When changing a feature, update
its guide and examples alongside the implementation.
