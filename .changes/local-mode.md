---
kind: added
---
Run VRCXD on one PC with SQLite and no external database services

## Release Note
Local mode
Start the API with `--local` to use a separate local profile, a loopback-only web server and in-process background jobs. Tracking stops when the process exits. The Settings page can compare and import an original VRCX database, as on the PostgreSQL server. The command line import tool still requires PostgreSQL.
