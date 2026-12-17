using VRCX.Common.Features.Notifications.Webhooks;

namespace VRCX.Common.Features.Notifications.Routing;

/// <summary>One notification waiting for an account's webhook.</summary>
public sealed record QueuedWebhookNotification(string Kind, string Title, string Body, string Text, DateTimeOffset At);

/// <summary>
/// The notifications on their way to each account's webhook, so a busy instance cannot flood the
/// receiver. Each account has its own queue and at most one post under way. Posts of one account
/// start at least <see cref="Spacing"/> apart (3 seconds, so 20 a minute at the very most, under
/// the roughly 30 a minute a Discord webhook takes); everything that arrived in the meantime goes
/// into the next post as one message of up to <see cref="MaxLines"/> lines, and what is over that
/// is counted in it and dropped. A queue never holds more than <see cref="MaxLines"/> entries plus
/// that count, whatever arrives.
/// </summary>
public sealed class NotificationWebhookQueue(AccountWebhooks webhooks, TimeProvider time, ILogger<NotificationWebhookQueue> logger)
{
    public const string SingleEvent = "notification";
    public const string CoalescedEvent = "notifications";

    /// <summary>The most notifications one post lists.</summary>
    public const int MaxLines = 20;

    /// <summary>The least time between the starts of two posts of one account.</summary>
    /// <remarks>Settable, on the one server, so a test need not wait.</remarks>
    public TimeSpan Spacing { get; set; } = TimeSpan.FromSeconds(3);

    private sealed class Queue
    {
        public readonly List<QueuedWebhookNotification> Waiting = [];
        public FeedDestination? Destination;
        public int Dropped;
        public bool Sending;
        public DateTimeOffset LastPostAt = DateTimeOffset.MinValue;
    }

    private readonly Dictionary<string, Queue> _queues = new(StringComparer.Ordinal);

    /// <summary>Adds the account's notifications of one batch and starts its sender unless one is at work. Never waits for a post.</summary>
    public void Enqueue(FeedDestination destination, string accountName, IReadOnlyCollection<QueuedWebhookNotification> notifications)
    {
        var accountId = destination.AccountId;
        if (notifications.Count == 0) return;
        lock (_queues)
        {
            if (!_queues.TryGetValue(accountId, out var queue)) _queues[accountId] = queue = new Queue();
            // Never combine a previous recipient's lines or overflow count with a new batch.
            if (queue.Destination != destination)
            {
                queue.Destination = destination;
                queue.Waiting.Clear();
                queue.Dropped = 0;
            }
            foreach (var notification in notifications)
            {
                if (queue.Waiting.Count < MaxLines) queue.Waiting.Add(notification);
                else queue.Dropped++;
            }
            if (queue.Sending) return;
            queue.Sending = true;
            _ = Task.Run(() => SendAsync(accountId, accountName, queue));
        }
    }

    private async Task SendAsync(string accountId, string accountName, Queue queue)
    {
        try
        {
            while (true)
            {
                TimeSpan wait;
                lock (_queues) wait = queue.LastPostAt + Spacing - time.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait);

                List<QueuedWebhookNotification> lines;
                FeedDestination destination;
                int dropped;
                lock (_queues)
                {
                    if (queue.Waiting.Count == 0)
                    {
                        queue.Sending = false;
                        return;
                    }
                    destination = queue.Destination!;
                    lines = [.. queue.Waiting];
                    dropped = queue.Dropped;
                    queue.Waiting.Clear();
                    queue.Dropped = 0;
                    queue.LastPostAt = time.GetUtcNow();
                }
                await webhooks.DeliverFeedAsync(destination, Message(accountName, lines, dropped), CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Posting the notifications of {AccountId} to its webhook failed", accountId);
            lock (_queues) queue.Sending = false;
        }
    }

    /// <summary>One notification as itself; several as one message with a line each.</summary>
    public static WebhookMessage Message(string accountName, IReadOnlyList<QueuedWebhookNotification> lines, int dropped)
    {
        var account = new WebhookField("Account", accountName);
        if (lines.Count == 1 && dropped == 0)
        {
            var one = lines[0];
            return new WebhookMessage(SingleEvent, one.Title.Length > 0 ? one.Title : "VRCXD", one.Body, WebhookSeverity.Info, one.At)
            {
                Fields = [new WebhookField("Kind", one.Kind), account],
            };
        }
        var text = string.Join('\n', lines.Select(l => l.Text));
        if (dropped > 0) text += $"\nand {dropped} more";
        return new WebhookMessage(CoalescedEvent, $"{lines.Count + dropped} notifications", text, WebhookSeverity.Info, lines[^1].At)
        {
            Fields = [account],
        };
    }
}
