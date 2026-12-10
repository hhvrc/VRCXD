---
kind: added
---
Report where each API request's time went and list slow requests under Settings > Advanced > Diagnostics

## Release Note
Show where a slow request spent its time
Every API response now carries a Server-Timing header that splits its time into waiting on VRChat's pace, waiting on a sync already running, VRChat itself, the database and Redis. The web client lists the requests that took longer than a second under Settings > Advanced > Diagnostics, and the server logs a warning with the same breakdown for them.
- `VRCX:Profiling:ServerTiming` (default true) turns the header off; `VRCX:Profiling:SlowRequestMs` (default 1000, 0 for off) sets the log threshold.
- `/metrics` gains `vrcx_request_phase_duration_seconds` per phase and route, and `vrcx_request_vrchat_calls`.
