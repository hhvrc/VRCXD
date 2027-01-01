namespace VRCX.Common.Features.Activity;

/// <summary>
/// Groups the nodes of a friendship graph into circles by label propagation: every node starts in
/// a circle of its own and, in turn, moves to the circle most of its neighbours are in, until
/// nobody moves. A neighbour counts once, and once more for every friend the two have in common,
/// so a single acquaintance between two groups does not pull one into the other. Nodes are
/// visited in id order and ties go to the circle a node is already in, then to the lowest id, so
/// the same links always give the same circles. A graph is not a table, so this is the one
/// aggregate that is worked out in memory, over the links alone.
/// </summary>
public static class FriendCircles
{
    public sealed record Member(string UserId, int LinksInside);

    public sealed record Circle(IReadOnlyList<Member> Members, double Density);

    private const int MaxRounds = 30;

    /// <summary>The circles of two or more, largest first; inside each, the best connected member first.</summary>
    public static IReadOnlyList<Circle> Group(IEnumerable<string> nodes, IEnumerable<(string A, string B)> edges)
    {
        var neighbours = nodes.Distinct().ToDictionary(n => n, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var (a, b) in edges)
        {
            if (a == b || !neighbours.TryGetValue(a, out var ofA) || !neighbours.TryGetValue(b, out var ofB)) continue;
            ofA.Add(b);
            ofB.Add(a);
        }

        var order = neighbours.Keys.Order(StringComparer.Ordinal).ToList();
        var label = order.ToDictionary(n => n, n => n, StringComparer.Ordinal);
        for (var round = 0; round < MaxRounds; round++)
        {
            var moved = false;
            foreach (var node in order)
            {
                if (neighbours[node].Count == 0) continue;
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var other in neighbours[node])
                    counts[label[other]] = counts.GetValueOrDefault(label[other]) + 1 + neighbours[other].Count(neighbours[node].Contains);
                var most = counts.Values.Max();
                var current = label[node];
                if (counts.GetValueOrDefault(current) == most) continue;
                label[node] = counts.Where(c => c.Value == most).Select(c => c.Key).Order(StringComparer.Ordinal).First();
                moved = true;
            }
            if (!moved) break;
        }

        return order.GroupBy(n => label[n], StringComparer.Ordinal)
            .Where(g => g.Count() >= 2)
            .Select(g =>
            {
                var inside = g.ToHashSet(StringComparer.Ordinal);
                var members = g.Select(n => new Member(n, neighbours[n].Count(inside.Contains)))
                    .OrderByDescending(m => m.LinksInside).ThenBy(m => m.UserId, StringComparer.Ordinal).ToList();
                var pairs = members.Count * (members.Count - 1) / 2.0;
                return new Circle(members, Math.Round(members.Sum(m => m.LinksInside) / 2.0 / pairs, 3));
            })
            .OrderByDescending(c => c.Members.Count).ThenBy(c => c.Members[0].UserId, StringComparer.Ordinal)
            .ToList();
    }
}
