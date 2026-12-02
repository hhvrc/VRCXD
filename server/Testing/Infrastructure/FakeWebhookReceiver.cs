using System.Net;
using System.Text.Json;
using VRCX.Common.Features.Notifications.Webhooks;

namespace VRCX.Testing.Infrastructure;

/// <summary>One POST the server made to a webhook address.</summary>
public sealed record ReceivedWebhook(Uri Url, string Body, JsonElement Json, DateTimeOffset ReceivedAt)
{
    /// <summary>The plain format's event name; empty for another shape.</summary>
    public string Event => Json.ValueKind == JsonValueKind.Object && Json.TryGetProperty("event", out var e) ? e.GetString() ?? "" : "";
}

/// <summary>
/// Whatever the owner's webhooks point at: the handler behind the server's "webhooks" HTTP client
/// and its name resolver, so no webhook a test configures reaches the network or a name server.
/// It records every POST and answers 204 unless told otherwise. Every host name resolves to a
/// public documentation address unless <see cref="Resolve"/> says where it points.
/// </summary>
public sealed class FakeWebhookReceiver : HttpMessageHandler, IWebhookHostResolver
{
    private static readonly IPAddress[] Default = [IPAddress.Parse("203.0.113.10")];

    private readonly Lock _gate = new();
    private readonly List<ReceivedWebhook> _received = [];
    private readonly Queue<Func<ReceivedWebhook, HttpResponseMessage>> _answers = new();
    private readonly Dictionary<string, IPAddress[]> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _resolved = [];
    private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Every POST so far, oldest first.</summary>
    public IReadOnlyList<ReceivedWebhook> Received
    {
        get { lock (_gate) return _received.ToList(); }
    }

    /// <summary>The host names the server asked to resolve.</summary>
    public IReadOnlyList<string> Resolved
    {
        get { lock (_gate) return _resolved.ToList(); }
    }

    /// <summary>Forgets every POST and lookup recorded so far.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _received.Clear();
            _resolved.Clear();
        }
    }

    /// <summary>Answers the next POSTs with these, one each, before going back to 204.</summary>
    public void AnswerNext(params Func<ReceivedWebhook, HttpResponseMessage>[] answers)
    {
        lock (_gate)
            foreach (var answer in answers) _answers.Enqueue(answer);
    }

    /// <summary>Answers the next POSTs with these statuses, one each.</summary>
    public void AnswerNext(params HttpStatusCode[] statuses) =>
        AnswerNext([.. statuses.Select(status => (Func<ReceivedWebhook, HttpResponseMessage>)(_ => new HttpResponseMessage(status)))]);

    /// <summary>Where a host name points, as its name server would say.</summary>
    public void Resolve(string host, params string[] addresses)
    {
        lock (_gate) _hosts[host] = [.. addresses.Select(IPAddress.Parse)];
    }

    Task<IPAddress[]> IWebhookHostResolver.ResolveAsync(string host, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _resolved.Add(host);
            return Task.FromResult(_hosts.GetValueOrDefault(host, Default));
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        JsonElement json = default;
        try
        {
            json = JsonDocument.Parse(body).RootElement.Clone();
        }
        catch (JsonException)
        {
            // Kept as text only.
        }
        var received = new ReceivedWebhook(request.RequestUri!, body, json, DateTimeOffset.UtcNow);
        Func<ReceivedWebhook, HttpResponseMessage>? answer;
        TaskCompletionSource arrived;
        lock (_gate)
        {
            _received.Add(received);
            _answers.TryDequeue(out answer);
            arrived = _arrived;
            _arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        arrived.TrySetResult();
        return answer?.Invoke(received) ?? new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    /// <summary>The first POST that matches, waiting for it to arrive; fails with what did arrive when none does in time.</summary>
    public async Task<ReceivedWebhook> WaitForAsync(Func<ReceivedWebhook, bool> match, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (true)
        {
            Task arrived;
            lock (_gate)
            {
                if (_received.FirstOrDefault(match) is { } found) return found;
                arrived = _arrived.Task;
            }
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero || await Task.WhenAny(arrived, Task.Delay(left)) != arrived)
                throw new TimeoutException("No such webhook arrived. Received: " + string.Join(" | ", Received.Select(r => r.Body)));
        }
    }

    /// <summary>The first POST of the plain format's event.</summary>
    public Task<ReceivedWebhook> WaitForEventAsync(string @event, TimeSpan? timeout = null) => WaitForAsync(r => r.Event == @event, timeout);

    /// <summary>Waits <paramref name="quiet"/> and fails when a matching POST has arrived by then.</summary>
    public async Task AssertNoneAsync(Func<ReceivedWebhook, bool> match, TimeSpan? quiet = null)
    {
        await Task.Delay(quiet ?? TimeSpan.FromMilliseconds(500));
        if (Received.FirstOrDefault(match) is { } found) throw new InvalidOperationException("A webhook that should not have been sent arrived: " + found.Body);
    }
}
