using System.Text.Json;
using VRCX.Common.Features.Notifications;
using VRCX.Common.Services;

namespace VRCX.Common.Features.LegacyImport;

public static partial class TableComparer
{
    private static void CompareNotifications(TableComparison result, List<Row> file, List<Row> server, TimeSpan window,
        Sampling sampling, Action<DifferingPair>? onDiffering, ServerUptime uptime, CompareSpec spec, List<int> offsets)
    {
        void Unpaired(Row row, bool onServer) => Alone(spec, result, row, onServer, sampling, uptime);

        if (file.Count == 0 || server.Count == 0)
        {
            foreach (var row in file) Unpaired(row, false);
            foreach (var row in server) Unpaired(row, true);
            return;
        }

        if (file[0].Values[0] != "groupChange")
        {
            // A VRChat id is unique within the account and pairs regardless of delivery time.
            // Only suppress presentation differences. A real overwrite must keep the original
            // stored values for both its update and its audit record.
            var f = file[0];
            var s = server[0];
            if (NotificationText(f) == NotificationText(s)) s.Values[2] = f.Values[2];
            Pair(spec, result, f, s, offsets, sampling, onDiffering);
            return;
        }

        // A sync can discover several role changes for one group at the same time, in any
        // order. Pair each message once and leave repeated notices visible as extras.
        var queues = server.GroupBy(NotificationText).ToDictionary(g => g.Key, g => new Queue<Row>(g));
        foreach (var row in file)
        {
            if (queues.TryGetValue(NotificationText(row), out var candidates))
            {
                while (candidates.TryPeek(out var early) && row.At - early.At > window)
                    Unpaired(candidates.Dequeue(), true);
                if (candidates.TryPeek(out var next) && next.At - row.At <= window)
                {
                    // Local IDs are unrelated. An inferred pair can never authorize an overwrite.
                    var partner = candidates.Dequeue();
                    partner.Values[2] = row.Values[2];
                    Pair(spec, result, row, partner, offsets, sampling, null);
                    continue;
                }
            }
            Unpaired(row, false);
        }
        foreach (var queue in queues.Values)
            foreach (var row in queue) Unpaired(row, true);
    }

    private static string NotificationText(Row row)
    {
        var message = row.Values[2];
        if (row.Note is not null)
        {
            using var parts = JsonDocument.Parse(row.Note);
            message = NotificationPayload.BoopMessage(parts.RootElement[0].GetString(), message, parts.RootElement[1].GetString());
        }
        return VrchatText.ReplaceBioSymbols(message);
    }
}
