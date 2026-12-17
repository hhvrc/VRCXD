using System.Net;

namespace VRCX.Testing.FakeVrchat;

// The browser requests the public status on startup. Real incidents would put an unexpected
// popover over unrelated controls, so only tests that ask for an outage should see one.
public sealed class FakeVrchatStatus(string description = "All Systems Operational", string indicator = "none") : HttpMessageHandler
{
    public int Calls;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        var url = request.RequestUri!.ToString();
        var body = url.EndsWith("summary.json", StringComparison.Ordinal)
            ? """{"components":[{"name":"API","status":"major_outage"},{"name":"Website","status":"operational"},{"name":"Realtime","status":"degraded_performance"}]}"""
            : $$$"""{"page":{"updated_at":"2026-11-08T12:00:00.000Z"},"status":{"indicator":"{{{indicator}}}","description":"{{{description}}}"}}""";
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }
}
