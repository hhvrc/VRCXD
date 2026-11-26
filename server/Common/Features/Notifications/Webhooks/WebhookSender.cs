using System.Net;
using System.Net.Sockets;
using System.Text;
using VRCX.Common.Options;

namespace VRCX.Common.Features.Notifications.Webhooks;

/// <summary>What came of sending one message: whether it arrived, and in words why not. Never holds the address.</summary>
public sealed record WebhookDelivery(bool Delivered, int? Status, string Result, int Attempts);

/// <summary>
/// Posts a <see cref="WebhookMessage"/> to an address its owner typed in. Everything that makes
/// that safe is here: the address rules (<see cref="WebhookAddressPolicy"/>), no redirects, a
/// short timeout, a few tries, and no exception ever reaching the caller.
/// </summary>
/// <remarks>
/// This is not a VRChat request. The rule that VRChat is only ever called through
/// <c>VrchatApiClient</c> and its one pace stays as it is; webhooks go to the owner's own receiver
/// through a named client of their own, which carries no VRChat cookie and no VRChat pace.
/// </remarks>
public sealed class WebhookSender(IHttpClientFactory clients, IWebhookHostResolver resolver, WebhookOptions options, ILogger<WebhookSender> logger)
{
    public const string ClientName = "webhooks";

    /// <summary>How long one try may take, from connecting to the answer's headers.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>The longest a receiver's Retry-After is waited for; one asking for more is not tried again.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The waits between tries after a 5xx, a 429 or no answer; one more try than waits. A receiver's
    /// Retry-After replaces the wait when it is longer.
    /// </summary>
    /// <remarks>Settable, on the one server, so a test need not wait.</remarks>
    public IReadOnlyList<TimeSpan> RetryDelays { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)];

    /// <summary>Sends the message. Never throws: a failure is the result.</summary>
    public async Task<WebhookDelivery> SendAsync(Uri url, string format, WebhookMessage message, CancellationToken cancellationToken)
    {
        // Only ever the masked address in the log: the address itself lets anyone post to the receiver.
        var masked = WebhookAddressPolicy.Mask(url);
        try
        {
            if (await RefusalAsync(url, cancellationToken) is { } refusal)
            {
                logger.LogWarning("Not sending the {Event} webhook to {Webhook}: {Refusal}", message.Event, masked, refusal);
                return new WebhookDelivery(false, null, refusal, 0);
            }

            var body = WebhookFormats.Render(format, message);
            var client = clients.CreateClient(ClientName);
            var delays = RetryDelays;
            for (var attempt = 1; ; attempt++)
            {
                var (status, failure, retryAfter) = await PostOnceAsync(client, url, body, cancellationToken);
                if (status is >= 200 and < 300)
                {
                    logger.LogInformation("Sent the {Event} webhook to {Webhook} (HTTP {Status}, try {Attempt})", message.Event, masked, status, attempt);
                    return new WebhookDelivery(true, status, $"Delivered (HTTP {status})", attempt);
                }

                var result = status is { } answered ? $"The receiver answered HTTP {answered}" : failure!;
                // A 4xx other than 429 says the message or the address is wrong, and a 3xx is a
                // redirect, which is never followed: asking again cannot change either.
                var retryable = status is null or 429 or >= 500;
                if (!retryable || attempt > delays.Count || retryAfter > MaxRetryAfter)
                {
                    logger.LogWarning("The {Event} webhook to {Webhook} was not delivered after {Attempt} tries: {Result}", message.Event, masked, attempt, result);
                    return new WebhookDelivery(false, status, result, attempt);
                }
                var wait = delays[attempt - 1];
                if (retryAfter > wait) wait = retryAfter.Value;
                await Task.Delay(wait, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new WebhookDelivery(false, null, "Cancelled", 0);
        }
        catch (Exception ex)
        {
            // The exception's own text is not logged: one from the HTTP stack may quote the address.
            logger.LogError("Sending the {Event} webhook to {Webhook} failed unexpectedly ({Error})", message.Event, masked, ex.GetType().Name);
            return new WebhookDelivery(false, null, "Sending failed unexpectedly", 0);
        }
    }

    /// <summary>Why the address may not be posted to, or null. Resolves a host name through <see cref="IWebhookHostResolver"/>.</summary>
    private async Task<string?> RefusalAsync(Uri url, CancellationToken cancellationToken)
    {
        if (WebhookAddressPolicy.Parse(url.OriginalString, options.AllowPrivateAddresses) is Problems.VrcxProblem problem) return problem.Detail;
        var (addresses, failure) = await ResolveAsync(resolver, url, cancellationToken);
        return failure ?? WebhookAddressPolicy.Check(url, addresses, options.AllowPrivateAddresses);
    }

    private static async Task<(IPAddress[] Addresses, string? Failure)> ResolveAsync(IWebhookHostResolver resolver, Uri url, CancellationToken cancellationToken)
    {
        var host = url.IdnHost.Trim('[', ']');
        if (IPAddress.TryParse(host, out var literal)) return ([literal], null);
        try
        {
            return (await resolver.ResolveAsync(host, cancellationToken), null);
        }
        catch (SocketException)
        {
            return ([], "The host name could not be resolved");
        }
    }

    private static async Task<(int? Status, string? Failure, TimeSpan? RetryAfter)> PostOnceAsync(HttpClient client, Uri url, string body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        try
        {
            // Headers only: the answer's body is of no use, so none of it is read and a receiver
            // cannot make the server hold megabytes. Disposing the response drops the connection's rest.
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            TimeSpan? retryAfter = response.Headers.RetryAfter switch
            {
                { Delta: { } delta } => delta,
                { Date: { } date } => date - DateTimeOffset.UtcNow,
                _ => null,
            };
            return ((int)response.StatusCode, null, retryAfter);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "The receiver did not answer in time", null);
        }
        catch (HttpRequestException ex)
        {
            return (null, ex.InnerException is WebhookRefusedException refused ? refused.Message : "The receiver could not be reached", null);
        }
    }

    private sealed class WebhookRefusedException(string message) : Exception(message);

    /// <summary>
    /// The handler behind the named client. It connects only to an address that passed
    /// <see cref="WebhookAddressPolicy.Check"/> at that moment, so a name that resolved to a public
    /// address when it was checked and to an internal one a moment later (DNS rebinding) gets
    /// nowhere. It follows no redirect (one could lead inside), uses no proxy from the environment
    /// (the proxy would do the connecting, past the check), and keeps no cookies.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(IServiceProvider services)
    {
        var resolver = services.GetRequiredService<IWebhookHostResolver>();
        var options = services.GetRequiredService<WebhookOptions>();
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            MaxResponseHeadersLength = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectCallback = async (context, cancellationToken) =>
            {
                var url = context.InitialRequestMessage.RequestUri!;
                var (addresses, failure) = await ResolveAsync(resolver, url, cancellationToken);
                if ((failure ?? WebhookAddressPolicy.Check(url, addresses, options.AllowPrivateAddresses)) is { } refusal)
                    throw new WebhookRefusedException(refusal);
                Exception? last = null;
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                    {
                        socket.Dispose();
                        if (cancellationToken.IsCancellationRequested) throw;
                        last = ex;
                    }
                }
                throw last!;
            },
        };
    }
}
