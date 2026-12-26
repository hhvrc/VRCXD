using System.Text.Json.Nodes;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// Upstream issue 1420: the original's instance queue (instance-queue-joined, -position, -left),
// which the port parsed and dropped.
public sealed class InstanceQueueTests
{
    private const string Queued = "wrld_queue:1~group(grp_q)~groupAccessType(public)~region(eu)";
    private const string Other = "wrld_queue:2~region(eu)";

    private static JsonObject Content(string location, int? position = null, int? size = null)
    {
        var content = new JsonObject { ["instanceLocation"] = location };
        if (position is not null) content["position"] = position;
        if (size is not null) content["queueSize"] = size;
        return content;
    }

    // Another program on the PC asked for the place in the queue without the VRChat login.
    [Test, Regressions.Pr(1994)]
    public async Task Pr_1994_queue_ipc_follows_the_signed_in_pc_and_preserves_the_last_position()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-queue");
        await Assert.That((await pc.NextIpcAsync()).Type).IsEqualTo("VRCXLaunch");
        await pc.SendLogAsync(GameLog.UserAuthenticated("usr_other", "Other"));
        await app.Pipeline.SendAsync("instance-queue-joined", Content(Other, 8, 9));
        await app.Pipeline.SendAsync("instance-queue-left", Content(Other));
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        async Task Check(string state, int position, int size = 10)
        {
            var packet = await pc.NextIpcAsync();
            await Assert.That(packet.Type).IsEqualTo("VrcxMessage");
            await Assert.That(packet.MsgType).IsEqualTo("InstanceQueue");
            var data = JsonNode.Parse(packet.Data)!;
            await Assert.That(data["state"]!.GetValue<string>()).IsEqualTo(state);
            await Assert.That(data["location"]!.GetValue<string>()).IsEqualTo(Queued);
            await Assert.That(data["position"]!.GetValue<int>()).IsEqualTo(position);
            await Assert.That(data["queueSize"]!.GetValue<int>()).IsEqualTo(size);
            await Assert.That(data["worldName"]).IsNotNull();
            await Assert.That(data["groupName"]).IsNotNull();
        }

        await app.Pipeline.SendAsync("instance-queue-joined", Content(Queued, 5, 10));
        await Check("queued", 5);
        await app.Pipeline.SendAsync("instance-queue-position", Content(Queued, 2, 10));
        await Check("queued", 2);
        await app.Pipeline.SendAsync("instance-queue-ready", Content(Queued));
        await Check("ready", 2);
        await app.Pipeline.SendAsync("instance-queue-joined", Content(Queued, 3, 10));
        await Check("queued", 3);
        await app.Pipeline.UserLocationAsync(Other);
        await Check("left", 3);
        await app.Pipeline.SendAsync("instance-queue-left", Content(Queued));
        await Check("left", 0, 0);
        await app.Pipeline.SendAsync("instance-queue-ready", Content(Queued));
        await Check("ready", 0, 0);
    }

    [Test, Regressions.Issue(1420)]
    public async Task Issue_1420_joining_then_moving_up_reports_the_place_and_leaving_clears_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        await app.Pipeline.SendAsync("instance-queue-joined", Content(Queued, 5, 10));
        await app.Pipeline.SendAsync("instance-queue-position", Content(Queued, 3, 10));
        var queues = await app.GetJsonAsync(app.AccountPath("instance-queue"));
        await Assert.That(queues.GetArrayLength()).IsEqualTo(1);
        await Assert.That(queues[0].GetProperty("location").GetString()).IsEqualTo(Queued);
        await Assert.That(queues[0].GetProperty("position").GetInt32()).IsEqualTo(3);
        await Assert.That(queues[0].GetProperty("queueSize").GetInt32()).IsEqualTo(10);

        await app.Pipeline.SendAsync("instance-queue-left", Content(Queued));
        queues = await app.GetJsonAsync(app.AccountPath("instance-queue"));
        await Assert.That(queues.GetArrayLength()).IsEqualTo(0);
    }

    [Test, Regressions.Issue(1420)]
    public async Task Issue_1420_ready_or_moving_elsewhere_clears_the_queue()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        await app.Pipeline.SendAsync("instance-queue-joined", Content(Queued, 2, 4));
        await app.Pipeline.SendAsync("instance-queue-ready", Content(Queued));
        await Assert.That((await app.GetJsonAsync(app.AccountPath("instance-queue"))).GetArrayLength()).IsEqualTo(0);

        await app.Pipeline.SendAsync("instance-queue-joined", Content(Queued, 2, 4));
        await app.Pipeline.UserLocationAsync(Other);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("instance-queue"))).GetArrayLength()).IsEqualTo(0);
    }
}
