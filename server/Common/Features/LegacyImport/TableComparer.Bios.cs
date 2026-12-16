namespace VRCX.Common.Features.LegacyImport;

public static partial class TableComparer
{
    // The original's applyUserProfileUpdate timestamps observation. The two apps can notice the
    // same change days apart. After ordinary time pairing, compare the transition for this user
    // without treating that delay as clock skew or using it to select an overwrite target.
    private sealed class DelayedBios
    {
        private readonly record struct Transition(string? Bio, string? Links, string? PreviousBio, string? PreviousLinks);

        private readonly Dictionary<Transition, Queue<Row>> _server = [];
        private readonly List<Row> _file = [];

        // The last column is the display name at observation time, not part of the bio change.
        private static Transition Content(Row row) => new(row.Values[0], row.Values[1], row.Values[2], row.Values[3]);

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
                if (_server.TryGetValue(Content(row), out var queue) && queue.TryDequeue(out _))
                {
                    result.Matched++;
                    result.MatchedByContent++;
                }
                else alone(row, false);
            }
            foreach (var queue in _server.Values)
                foreach (var row in queue)
                    alone(row, true);
        }
    }
}
