# VRCXD on one PC

Local mode starts the API and the web client on the same PC, using a separate SQLite
database. It needs neither Docker nor a running PostgreSQL or Redis service. The usual
server configuration is still the default.

## Using the Windows build

1. Releases do not carry a local build yet, so [build one from source](#building-from-source)
   first. Run `Start-Local.cmd` in the output folder (`build/local`).
2. Open [VRCXD](http://127.0.0.1:5280/) and paste the contents of the `api-token`
   file the console names into the token prompt. Keep this file private.
3. Sign in to VRChat in the web client. Leave the console running while you want
   tracking. Press Ctrl+C there for an orderly shutdown.

The local server tracks accounts only while it is running. The PC agent is optional
for account sync. Game logs, safe-avatar changes on join and PC controls require the
[agent](https://github.com/hhvrc/VRCXD/blob/develop/agent/README.md). Voice has its [own settings](https://github.com/hhvrc/VRCXD/blob/develop/docs/voice.md) and stays off by default.
Avoid signing the same account into two VRCXD servers at once. Each server opens its own
pipeline and performs its own sync.

### Connecting an existing agent

Quit the existing agent before running another copy. To keep an existing remote
configuration, point the local agent at a separate file. In PowerShell from the agent
directory with the local server running on the default port, run the following commands.

```powershell
$profileDir = Join-Path $env:LOCALAPPDATA 'VRCXD/local'
$env:VRCX_CLIENT_CONFIG = Join-Path $profileDir 'client-service.json'
if (!(Test-Path -LiteralPath $env:VRCX_CLIENT_CONFIG)) {
    $settings = @{
        serverAddress = 'http://127.0.0.1:5280'
        bearerToken = (Get-Content -LiteralPath (Join-Path $profileDir 'api-token') -Raw).Trim()
    }
    [IO.File]::WriteAllText($env:VRCX_CLIENT_CONFIG, ($settings | ConvertTo-Json))
}
.\vrcxd-agent.exe run
```

This sets the override in the current shell only. Launch the agent with the same
override each time. The existing agent's service or startup entry keeps its own settings.

## Importing from VRCX

You can bring the history of the original VRCX into the local profile, or only compare the two.
Both happen in the web client and send nothing to VRChat.

1. Close VRCX, so its latest changes are in `VRCX.sqlite3` and not in the `-wal` file beside it.
2. In VRCXD open **Settings → Advanced → Import from VRCX**. Pick
   `%APPDATA%\VRCX\VRCX.sqlite3` and select **Upload**. This makes a temporary copy in the
   profile's `imports` folder, so the drive needs free space for the whole file.
3. Select **Check** for a count of what the file holds, or **Compare with this server** to see
   which rows match, differ or are only on one side. Neither changes your history.
4. Review the result, then select **Import**. By default it adds what is missing. Importing the
   same file again does not add rows twice.

Back up the profile first (see below) if you turn on **Replace this server's history** or choose
to overwrite fields. Replacing deletes rows VRCXD recorded, and only a backup brings them back.

VRCXD reads the uploaded copy and never changes your VRCX file. The copy is deleted after a
successful import or when you select **Discard**. Saved VRChat logins are not imported, so sign in
to each imported account that VRCXD does not already track. The
[import reference](https://github.com/hhvrc/VRCXD/blob/develop/server/LegacyImport/README.md) lists what is matched, replaced and left out.
Its command line tool works only with a PostgreSQL server.

## Local data

The default profile is `%LOCALAPPDATA%\VRCXD\local` on Windows and
`$XDG_DATA_HOME/VRCXD/local` (usually `~/.local/share/VRCXD/local`) on Linux.
Use a private directory on a local drive. Only one server can hold a profile open.

- `vrcxd.sqlite3` stores history, accounts, settings and pending offline changes.
  SQLite uses WAL. Stop the server and copy the **entire profile** for a backup,
  including any WAL files, `keys`, and the token. Protect that backup like a password.
- `keys` protects saved account sessions. Losing it can require signing in again.
- The server rebuilds presence from history and registers scheduled jobs when it starts.
  In-memory job progress and live PC heartbeats do not survive shutdown.
- `images` holds downloaded pictures, which are fetched again if deleted. `imports` holds
  a VRCX database waiting to be imported.
- This mode starts with a fresh database. Never put an original `VRCX.sqlite3` in place of
  `vrcxd.sqlite3`: the server refuses to start with it. Use the import above.
- There is no transfer between a PostgreSQL server, such as one on a NAS, and a local profile.
- SQLite's default case-insensitive LIKE search covers ASCII. Non-ASCII case matching
  can differ from PostgreSQL.

## Building from source

Install the .NET SDK `server/global.json` names (11), Node and the pnpm version in
`client/package.json`. Start in the repository root.

```sh
cd client
pnpm install --frozen-lockfile
pnpm run build
cd ../server
dotnet publish API -c Release -r win-x64 --self-contained true -p:PublishProfile=Local -o ../build/local
```

Pass `-p:LocalAgent=<absolute path to the matching agent binary>` to include it under
`agent/`. The API does not start the agent automatically.

For Linux x64 use `-r linux-x64` and run `./VRCX.API --local` from the output
directory. For development use `dotnet run --project API --no-launch-profile -- --local --VRCX:Local:Client=../../client/build`
from `server/`. Without a client build, the API is still available.

Set `VRCX__Local__Port` to change the port and `VRCX__Local__Directory` to
choose a different profile. `VRCX__Local__Client` points to a static client build
containing `200.html`. Keep it outside the data directory. Local mode binds only
to IPv4 loopback. Enabling `VRCX__Local__Enabled=true` is equivalent to `--local`.
