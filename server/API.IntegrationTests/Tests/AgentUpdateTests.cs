using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.AgentUpdate;
using VRCX.Common.Options;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The agent builds the server hands out for the agent's self-update: the manifest, the download,
// and nothing at all when the server carries no builds (a development server).
public sealed class AgentUpdateTests
{
    private static Task<VrcxScenario> StartAsync(string dir) => VrcxScenario.StartAsync(new()
    {
        ConfigureServices = s => s.AddSingleton(new AgentUpdateOptions { Dir = dir }),
    });

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vrcxd-agent-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Test]
    public async Task A_server_without_builds_offers_its_version_and_no_platforms()
    {
        await using var app = await StartAsync(Path.Combine(Path.GetTempPath(), "vrcxd-no-such-dir-" + Guid.NewGuid().ToString("N")));

        var manifest = await app.GetJsonAsync("/1/agent/update");

        await Assert.That(manifest.GetProperty("version").GetString()).IsEqualTo(AgentUpdates.ServerVersion);
        await Assert.That(manifest.GetProperty("platforms").EnumerateObject().Count()).IsEqualTo(0);
        var (status, type) = await VrcxScenario.ProblemAsync(app.Api.GetAsync("/1/agent/update/windows-x64"));
        await Assert.That(status).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(type).IsEqualTo("Agent.NoUpdate");
    }

    [Test]
    public async Task The_manifest_lists_each_signed_build_with_its_hash_and_the_download_sends_it()
    {
        var dir = NewDir();
        try
        {
            byte[] windows = [0x4d, 0x5a, 1, 2, 3];
            await File.WriteAllBytesAsync(Path.Combine(dir, "vrcxd-agent-windows-x64.exe"), windows);
            await File.WriteAllTextAsync(Path.Combine(dir, "vrcxd-agent-windows-x64.exe.sig"), "c2lnbmF0dXJl\n");
            // A build without its signature is not offered: the agent would refuse it anyway.
            await File.WriteAllBytesAsync(Path.Combine(dir, "vrcxd-agent-linux-x64"), [0x7f, 0x45]);
            await using var app = await StartAsync(dir);

            var manifest = await app.GetJsonAsync("/1/agent/update");

            var platforms = manifest.GetProperty("platforms");
            await Assert.That(platforms.EnumerateObject().Select(p => p.Name).ToList()).IsEquivalentTo(["windows-x64"]);
            var build = platforms.GetProperty("windows-x64");
            await Assert.That(build.GetProperty("file").GetString()).IsEqualTo("vrcxd-agent-windows-x64.exe");
            await Assert.That(build.GetProperty("sha256").GetString()).IsEqualTo(Convert.ToHexStringLower(SHA256.HashData(windows)));
            await Assert.That(build.GetProperty("signature").GetString()).IsEqualTo("c2lnbmF0dXJl");

            var download = await app.Api.GetAsync("/1/agent/update/windows-x64");
            await Assert.That(download.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(await download.Content.ReadAsByteArrayAsync()).IsEquivalentTo(windows);
            await Assert.That(download.Content.Headers.ContentLength).IsEqualTo(windows.Length);

            var (status, type) = await VrcxScenario.ProblemAsync(app.Api.GetAsync("/1/agent/update/linux-x64"));
            await Assert.That(status).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(type).IsEqualTo("Agent.NoUpdate");
            // Only the platforms the agent is built for: no way to name another file in the folder.
            (status, _) = await VrcxScenario.ProblemAsync(app.Api.GetAsync("/1/agent/update/..%2F..%2Fappsettings.json"));
            await Assert.That(status).IsEqualTo(HttpStatusCode.NotFound);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task A_new_build_in_the_folder_gets_its_own_hash()
    {
        var dir = NewDir();
        try
        {
            var path = Path.Combine(dir, "vrcxd-agent-linux-x64");
            await File.WriteAllBytesAsync(path, [1]);
            await File.WriteAllTextAsync(path + ".sig", "sig");
            await using var app = await StartAsync(dir);
            await app.GetJsonAsync("/1/agent/update");

            await File.WriteAllBytesAsync(path, [1, 2]);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            var manifest = await app.GetJsonAsync("/1/agent/update");

            await Assert.That(manifest.GetProperty("platforms").GetProperty("linux-x64").GetProperty("sha256").GetString())
                .IsEqualTo(Convert.ToHexStringLower(SHA256.HashData([1, 2])));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Without_the_api_token_neither_the_manifest_nor_a_build_is_given()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = app.CreateClient(authenticated: false);

        await Assert.That((await client.GetAsync("/1/agent/update")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await client.GetAsync("/1/agent/update/windows-x64")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task The_version_is_the_servers_without_build_metadata()
    {
        await Assert.That(AgentUpdates.Normalize("2.1.0+0123abcd")).IsEqualTo("2.1.0");
        await Assert.That(AgentUpdates.Normalize(" 2.1.0 ")).IsEqualTo("2.1.0");
        await Assert.That(AgentUpdates.ServerVersion).DoesNotContain("+");
        await Assert.That(AgentUpdates.ServerVersion).IsNotEmpty();
        // What CI signs and the agent checks, byte for byte (agent/src/update.rs, statement).
        await Assert.That(AgentUpdates.Statement("2.1.0", "linux-x64", "ab"))
            .IsEqualTo("vrcxd-agent-update\n2.1.0\nlinux-x64\nab\n");
    }
}
