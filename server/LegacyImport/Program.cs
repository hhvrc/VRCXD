using VRCX.Common.Features.LegacyImport;

// LegacyImport --sqlite <VRCX.sqlite3> [--dry-run] [--compare] [--replace-history] [--connection <npgsql>] [--game-log-account usr_...] [--match-window-seconds N]
// The connection string can also come from VRCX__DB__CONN, as for the server and dotnet ef.
string? sqlite = null, connection = Environment.GetEnvironmentVariable("VRCX__DB__CONN"), gameLogAccount = null;
var dryRun = false;
var replaceHistory = false;
var compare = false;
string? reportDir = null;
HashSet<string> skipTables = [];
Dictionary<string, OverwriteChoice> overwrite = [];
var window = TimeSpan.FromMinutes(2);
for (var i = 0; i < args.Length; i++)
{
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
    switch (args[i])
    {
        case "--sqlite": sqlite = Next(); break;
        case "--connection": connection = Next(); break;
        case "--dry-run": dryRun = true; break;
        case "--replace-history": replaceHistory = true; break;
        case "--compare": compare = true; break;
        case "--report-dir": reportDir = Next(); break;
        case "--skip-table": skipTables.Add(Next()); break;
        case "--overwrite-table":
        {
            // table:column,column. The table is named in full, so there is no bare switch to set by accident.
            var spec = Next();
            var parts = spec.Split(':', 2);
            overwrite[parts[0]] = new OverwriteChoice(parts.Length == 2 ? parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [], parts[0]);
            break;
        }
        case "--game-log-account": gameLogAccount = Next(); break;
        case "--match-window-seconds": window = TimeSpan.FromSeconds(int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture)); break;
        case "-h" or "--help":
            Console.WriteLine("""
                Imports an original VRCX database (VRCX.sqlite3, opened read-only) into this server's Postgres.

                  --sqlite PATH               the VRCX.sqlite3 file (default %APPDATA%\VRCX\VRCX.sqlite3)
                  --dry-run                   read the file only and report what would be imported; Postgres is not contacted
                  --compare                   compare the file's friend feeds with what this server holds, one row to one row, and report
                                              how many match, differ, or are only on one side; nothing is written
                  --report-dir DIR            with --compare, also write compare.json and compare.md there (they hold real names and ids: keep them out of the repository)
                  --skip-table NAME           leave this server table alone (a friend feed table: presence_events, user_status_changes, user_bio_changes, user_avatar_changes)
                  --overwrite-table NAME:COLS replace the server's value with the file's, in the named comma-separated columns, where both hold one and they differ
                                              (for example user_status_changes:status_description). Off unless given; the old values are printed. Back up first
                  --replace-history           first delete this server's feeds, name/trust changes, friend requests and game log
                                              up to the file's newest row of each, so the file's copy replaces them
                  --connection CONN           Npgsql connection string (or set VRCX__DB__CONN)
                  --game-log-account USR_ID   owner of game log stays the log cannot attribute (default: the account with most stays)
                  --match-window-seconds N    how close a feed row and one this server recorded must be to be the same event (default 120)

                Safe to run again: rows already there are not added twice.
                """);
            return 0;
        default:
            Console.Error.WriteLine($"Unknown argument {args[i]} (see --help)");
            return 2;
    }
}
sqlite ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VRCX", "VRCX.sqlite3");

using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};

try
{
    var report = await LegacyImporter.RunAsync(new LegacyImportOptions
    {
        SqlitePath = sqlite,
        ConnectionString = connection,
        DryRun = dryRun,
        Compare = compare,
        SkipTables = skipTables,
        Overwrite = overwrite,
        ReplaceHistory = replaceHistory,
        GameLogAccountId = gameLogAccount,
        MatchWindow = window,
    }, cancel.Token);
    Console.Write(report.ToText());
    foreach (var o in report.Overwritten) Console.WriteLine($"overwrote {o.Table} {o.RowId} {o.Column}: was \"{o.Old}\", now \"{o.New}\"");
    if (compare && reportDir is not null)
    {
        Directory.CreateDirectory(reportDir);
        await File.WriteAllTextAsync(Path.Combine(reportDir, "compare.json"), ComparisonReport.ToJson(report), cancel.Token);
        await File.WriteAllTextAsync(Path.Combine(reportDir, "compare.md"), ComparisonReport.ToMarkdown(report), cancel.Token);
        Console.WriteLine($"wrote compare.json and compare.md to {reportDir}");
    }
    return 0;
}
catch (Exception e) when (e is InvalidOperationException or FileNotFoundException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}
