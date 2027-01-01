namespace VRCX.Common.Features.LegacyImport;

public static partial class TableComparer
{
    // The original's applyUserProfileUpdate timestamps observation. The two apps can notice the
    // same change days apart. After ordinary time pairing, compare the transition for this user
    // without treating that delay as clock skew or using it to select an overwrite target.
    private sealed class DelayedTransitions(TimeSpan limit)
    {
        private readonly record struct Transition(string? Current, string? Detail, string? Previous, string? PreviousDetail, string? Name, string? Owner);

        private readonly Dictionary<Transition, Queue<Row>> _server = [];
        private readonly List<Row> _file = [];

        // Each feed projects the before and after values, then the display name at observation.
        private static Transition Content(Row row) => row.Values switch
        {
            [var current, var detail, var previous, var oldDetail, _] => new(current, detail, previous, oldDetail, null, null),
            [var image, var thumb, var previous, var oldThumb, var name, var owner, _] => new(image, thumb, previous, oldThumb, name, owner),
            _ => throw new InvalidOperationException("Content pairing requires the complete feed projection."),
        };

        public void Add(Row row, bool onServer)
        {
            if (!onServer)
            {
                _file.Add(row);
                return;
            }
            var key = Content(row);
            if (!_server.TryGetValue(key, out var queue)) _server[key] = queue = new Queue<Row>();
            queue.Enqueue(row);
        }

        public void Finish(TableComparison result, Action<Row, bool> alone)
        {
            foreach (var row in _file)
            {
                if (!_server.TryGetValue(Content(row), out var queue))
                {
                    alone(row, false);
                    continue;
                }

                // Status and avatar switches recur. Only bridge a single hourly refresh and
                // never infer a switch from a missing current status or image.
                while (queue.TryPeek(out var early) && row.At - early.At > limit)
                    alone(queue.Dequeue(), true);
                if ((limit != TimeSpan.MaxValue && string.IsNullOrEmpty(row.Values[0]))
                    || !queue.TryPeek(out var next) || next.At - row.At > limit)
                {
                    alone(row, false);
                    continue;
                }
                queue.Dequeue();
                result.Matched++;
                result.MatchedByContent++;
            }
            foreach (var queue in _server.Values)
                foreach (var row in queue)
                    alone(row, true);
        }
    }
}
