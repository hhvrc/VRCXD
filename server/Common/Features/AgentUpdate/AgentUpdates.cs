using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using VRCX.Common.Errors;
using VRCX.Common.Options;

namespace VRCX.Common.Features.AgentUpdate;

/// <summary>One platform's agent build: the file to download, its SHA-256 (hex) and its ed25519 signature (base64).</summary>
public sealed record AgentUpdateFile(string File, string Sha256, string Signature);

/// <summary>
/// The agent build this server hands out. <c>Version</c> is always the server's own: the image
/// carries the agents built from the same tag, so an agent follows its server up and down. No
/// platforms means no agents are on this server (a development build).
/// </summary>
public sealed record AgentUpdateManifest(string Version, IReadOnlyDictionary<string, AgentUpdateFile> Platforms);

/// <summary>A build to send: where it is on disk and its file name.</summary>
public sealed record AgentUpdateDownload(string Path, string FileName);

/// <summary>
/// The agent builds kept in <see cref="AgentUpdateOptions.Dir"/>, which publish.yml bakes into the
/// API image: each platform's binary with its signature beside it as <c>&lt;file&gt;.sig</c>. The
/// signature is made in CI over <see cref="Statement"/>, and the agent checks it with the public key
/// it was built with; the server only passes it on, so it holds no key and cannot make one.
/// </summary>
public sealed class AgentUpdates(AgentUpdateOptions options, ILogger<AgentUpdates> logger)
{
    /// <summary>The platforms the agent is built for, and the file each build is kept as.</summary>
    public static readonly IReadOnlyDictionary<string, string> Files = new Dictionary<string, string>
    {
        ["windows-x64"] = "vrcxd-agent-windows-x64.exe",
        ["linux-x64"] = "vrcxd-agent-linux-x64",
    };

    /// <summary>The server's version without the build metadata the SDK appends (<c>2.1.0+abc123</c>), as the agent's own reads.</summary>
    public static readonly string ServerVersion = Normalize(
        typeof(AgentUpdates).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "");

    public static string Normalize(string version) => version.Split('+', 2)[0].Trim();

    /// <summary>What CI signs for one build, so a signature holds only for that version, platform and file.</summary>
    public static string Statement(string version, string platform, string sha256) =>
        $"vrcxd-agent-update\n{version}\n{platform}\n{sha256}\n";

    // Hashing a build reads the whole file; the files only change when the image does.
    private readonly ConcurrentDictionary<string, (long Length, DateTime Modified, string Sha256)> _hashes = new();

    public async Task<AgentUpdateManifest> ManifestAsync(CancellationToken cancellationToken)
    {
        var platforms = new Dictionary<string, AgentUpdateFile>();
        foreach (var (platform, name) in Files)
        {
            var path = System.IO.Path.Combine(Dir, name);
            var file = new FileInfo(path);
            if (!file.Exists) continue;
            var signaturePath = path + ".sig";
            if (!File.Exists(signaturePath))
            {
                logger.LogWarning("Agent build {File} has no signature beside it, so it is not offered", path);
                continue;
            }
            var signature = (await File.ReadAllTextAsync(signaturePath, cancellationToken)).Trim();
            platforms[platform] = new AgentUpdateFile(name, await Sha256Async(file, cancellationToken), signature);
        }
        return new AgentUpdateManifest(ServerVersion, platforms);
    }

    /// <summary>The build for a platform, or 404 when there is none.</summary>
    public Result<AgentUpdateDownload> Download(string platform)
    {
        if (!Files.TryGetValue(platform, out var name)) return AgentError.NoUpdate(platform);
        var path = System.IO.Path.Combine(Dir, name);
        if (!File.Exists(path) || !File.Exists(path + ".sig")) return AgentError.NoUpdate(platform);
        return new AgentUpdateDownload(path, name);
    }

    private string Dir => System.IO.Path.GetFullPath(options.Dir);

    private async Task<string> Sha256Async(FileInfo file, CancellationToken cancellationToken)
    {
        if (_hashes.TryGetValue(file.FullName, out var known) && known.Length == file.Length && known.Modified == file.LastWriteTimeUtc)
            return known.Sha256;
        await using var stream = file.OpenRead();
        var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        _hashes[file.FullName] = (file.Length, file.LastWriteTimeUtc, sha256);
        return sha256;
    }
}
