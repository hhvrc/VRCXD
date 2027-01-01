using System.Net;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;

namespace VRCX.API.Services;

internal sealed class LocalProfile : IDisposable
{
    private readonly FileStream _lock;
    public string DirectoryPath { get; }

    public LocalProfile(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        DirectoryPath = Path.GetFullPath(config["VRCX:Local:Directory"] ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRCXD", "local"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(DirectoryPath);
        else Directory.CreateDirectory(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _lock = new FileStream(Path.Combine(DirectoryPath, "server.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var token = Path.Combine(DirectoryPath, "api-token");
            if (!File.Exists(token))
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var temporary = Path.Combine(DirectoryPath, Path.GetRandomFileName());
                using (var writer = new StreamWriter(temporary, options))
                    writer.Write(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
                File.Move(temporary, token);
            }
            config["VRCX:Auth:Token"] = File.ReadAllText(token).Trim();
            config["VRCX:Keys:Dir"] = Path.Combine(DirectoryPath, "keys");
            config["VRCX:Images:Dir"] = Path.Combine(DirectoryPath, "images");
            config["VRCX:LegacyImport:Dir"] = Path.Combine(DirectoryPath, "imports");
            config["AllowedHosts"] = "127.0.0.1;localhost";
            config["VRCX:Api:PathBase"] = "";
            var port = config.GetValue("VRCX:Local:Port", 5280);
            // Replace the server's wildcard endpoint, including any custom Kestrel endpoints.
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Configure(new ConfigurationBuilder().Build());
                k.Listen(IPAddress.Loopback, port);
            });
            Console.WriteLine($"Local VRCXD at http://127.0.0.1:{port}/. API token file: {token}");
        }
        catch
        {
            _lock.Dispose();
            throw;
        }
    }

    private static async Task EnsureSchemaAsync(VrcxContext db)
    {
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "PRAGMA user_version";
        var version = Convert.ToInt32(await command.ExecuteScalarAsync());
        command.CommandText = "PRAGMA application_id";
        var application = Convert.ToInt32(await command.ExecuteScalarAsync());
        // An unrelated SQLite file can also have a low user_version. Never upgrade it.
        if ((version != 0 || application != 0) && application != 0x56525844)
            throw new InvalidOperationException("This database does not belong to VRCXD local mode.");
        if (version == 0)
        {
            command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
            if (Convert.ToInt64(await command.ExecuteScalarAsync()) != 0)
                throw new InvalidOperationException("Local mode requires its own empty database. Keep the original VRCX file separate.");
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL");
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
            await db.Database.ExecuteSqlRawAsync("PRAGMA application_id=0x56525844");
            await db.Database.ExecuteSqlRawAsync("PRAGMA user_version=1");
            await transaction.CommitAsync();
        }
        else if (version > 3) throw new InvalidOperationException($"Unsupported local database version {version}.");

        if (version < 2)
        {
            // As in the server's LegacyImport migration, pipeline visits start on an instance
            // change and end on the next change, including leaving for a private location.
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE VIEW instance_visits AS
                SELECT id, user_id, instance_location, joined_at, left_at, source, display_name, world_name, group_name
                FROM stored_instance_visits
                UNION ALL
                SELECT -c.id, c.user_id, c.instance_location, c.at, c.left_at, 0, c.display_name, c.world_name, c.group_name
                FROM (
                    SELECT e.*, lead(e.at) OVER (PARTITION BY e.user_id ORDER BY e.at, e.id) AS left_at
                    FROM (
                        SELECT id, user_id, at, instance_location, display_name, world_name, group_name,
                               lag(instance_location) OVER (PARTITION BY user_id ORDER BY at, id) AS previous
                        FROM presence_events
                    ) e WHERE e.instance_location IS NOT e.previous
                ) c WHERE c.instance_location IS NOT NULL;
                PRAGMA user_version=2;
                """);
            await transaction.CommitAsync();
        }

        if (version < 3)
        {
            // A new profile already has the table from the model; this is the same one, word for word.
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE IF NOT EXISTS "mcp_tokens" (
                    "id" TEXT NOT NULL CONSTRAINT "mcp_tokens_pkey" PRIMARY KEY,
                    "account_id" TEXT NOT NULL,
                    "name" TEXT NOT NULL,
                    "secret_digest" BLOB NOT NULL,
                    "created_at" INTEGER NOT NULL,
                    "expires_at" INTEGER NOT NULL,
                    CONSTRAINT "fk_mcp_tokens_account_id" FOREIGN KEY ("account_id") REFERENCES "accounts" ("user_id") ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS "ix_mcp_tokens_account" ON "mcp_tokens" ("account_id");
                CREATE UNIQUE INDEX IF NOT EXISTS "ux_mcp_tokens_secret_digest" ON "mcp_tokens" ("secret_digest");
                PRAGMA user_version=3;
                """);
            await transaction.CommitAsync();
        }
    }

    public async Task StartAsync(WebApplication app)
    {
        var factory = app.Services.GetRequiredService<IDbContextFactory<VrcxContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await EnsureSchemaAsync(db);

        var restored = await app.Services.GetRequiredService<PresenceEventReader>().ReadAsync(null, default);
        await app.Services.GetRequiredService<IPresenceCache>().SetManyAsync(
            restored.Select(p => new PresenceWrite(p.Key, p.Value, null)).ToArray(), default);

        var client = Path.GetFullPath(app.Configuration["VRCX:Local:Client"] ?? Path.Combine(AppContext.BaseDirectory, "web"));
        if (!File.Exists(Path.Combine(client, "200.html"))) return;
        static bool ContainsDirectory(string parent, string child)
        {
            var relative = Path.GetRelativePath(parent, child);
            return !Path.IsPathRooted(relative) && relative.Split(Path.DirectorySeparatorChar)[0] != "..";
        }
        if (ContainsDirectory(client, DirectoryPath) || ContainsDirectory(DirectoryPath, client))
            throw new InvalidOperationException("The web client must be separate from the local data directory.");
        var files = new PhysicalFileProvider(client);
        app.Lifetime.ApplicationStopped.Register(files.Dispose);
        var options = new StaticFileOptions { FileProvider = files };
        app.UseStaticFiles(options);
        app.MapFallbackToFile("200.html", options);
        app.MapFallback("/1/{**path}", () => Results.NotFound());
    }

    public void Dispose() => _lock.Dispose();
}
