namespace VRCX.Common.Features.LegacyImport;

public static partial class TableComparer
{
    // Several switches can fit in a single match window. Reserve the same before-and-after
    // images first, so a missing switch cannot take the partner of the next one. Both the
    // report and the overwrite use these pairs and still compare names, owners and thumbnails.
    private static void PairAvatarTransitions(List<Row> file, List<Row> server, TimeSpan window, Action<Row, Row> pair)
    {
        // The avatar spec projects current and previous images at positions zero and two.
        static (string? Previous, string? Current) Transition(Row row) => (row.Values[2], row.Values[0]);

        var candidates = new Dictionary<(string?, string?), Queue<int>>();
        for (var i = 0; i < server.Count; i++)
        {
            var key = Transition(server[i]);
            if (string.IsNullOrEmpty(key.Current)) continue;
            if (!candidates.TryGetValue(key, out var queue)) candidates[key] = queue = new Queue<int>();
            queue.Enqueue(i);
        }

        // Each queue is chronological. A candidate too early for this file row is too
        // early for every later one, but remains eligible for the ordinary time pairing.
        var used = new bool[server.Count];
        file.RemoveAll(row =>
        {
            if (!candidates.TryGetValue(Transition(row), out var queue)) return false;
            while (queue.TryPeek(out var early) && row.At - server[early].At > window) queue.Dequeue();
            if (!queue.TryPeek(out var next) || server[next].At - row.At > window) return false;
            used[queue.Dequeue()] = true;
            pair(row, server[next]);
            return true;
        });
        var index = 0;
        server.RemoveAll(_ => used[index++]);
    }
}
