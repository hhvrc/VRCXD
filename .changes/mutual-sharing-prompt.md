---
kind: changed
---
Offer to turn mutual friends sharing on from the mutual friends graph

## Release Note
Turn on mutual friends sharing from the graph
With mutual friends sharing off, the Mutual Friends graph no longer only says so: opening it with nothing fetched, or pressing Start Fetch, asks to turn sharing on, and then fetches.
- Upstream 8bccac4e.
- Turning a profile option on or off now updates the stored account at once, so the graph sees the change without waiting for the next friend sync.
