using System.Globalization;
using System.Text.Json.Nodes;
using static Eve.Host.MapTelemetryState;

namespace Eve.Host;

internal readonly record struct MapKill(long SystemId, long ShipTypeId, long CharacterId, long FactionId, long Time)
{
    internal static MapKill From(JsonObject row) => new(
        PositiveLong(row["solarSystemID"]), PositiveLong(row["victimShipTypeID"]),
        PositiveLong(row["victimCharacterID"]), PositiveLong(row["victimFactionID"]),
        UnixMs(row["killTime"] ?? row["killmailTime"]));
}

// Rebuilt from the durable store on startup; live additions become visible only after commit.
internal sealed class MapKillHistory
{
    private readonly object _gate = new();
    private readonly Dictionary<long, MapKill> _byId = [];
    private readonly SortedSet<(long Time, long Id)> _byTime = [];

    internal void Load(JsonObject store, long now)
    {
        long anonymousId = 0;
        foreach (var group in new[] { "pending", "records" })
        {
            if (store[group] is JsonObject rows)
                foreach (var (key, value) in rows)
                    Add(key, value);
            else if (store[group] is JsonArray array)
                for (var i = 0; i < array.Count; i++)
                    Add(i.ToString(CultureInfo.InvariantCulture), array[i]);
        }

        void Add(string key, JsonNode? value)
        {
            if (value is not JsonObject row)
                return;
            var id = PositiveLong(row["killID"] ?? row["killmailID"]);
            if (id == 0 && (!long.TryParse(key, out id) || id <= 0))
                id = --anonymousId;
            Record(id, MapKill.From(row), now);
        }
    }

    internal void Record(long id, MapKill kill, long now)
    {
        lock (_gate)
        {
            var cutoff = HistoryCutoff(24, now);
            Prune(cutoff);
            if (_byId.Remove(id, out var previous))
                _byTime.Remove((previous.Time, id));
            if (kill.Time <= 0 || kill.Time < cutoff)
                return;
            _byId.Add(id, kill);
            _byTime.Add((kill.Time, id));
        }
    }

    internal MapKill[] During(long hours, long now)
    {
        lock (_gate)
        {
            Prune(HistoryCutoff(24, now));
            return _byTime.GetViewBetween((HistoryCutoff(hours, now), long.MinValue), (now + 60_000, long.MaxValue))
                .Select(key => _byId[key.Id]).ToArray();
        }
    }

    private void Prune(long cutoff)
    {
        while (_byTime.Count > 0 && _byTime.Min.Time < cutoff)
        {
            var first = _byTime.Min;
            _byTime.Remove(first);
            _byId.Remove(first.Id);
        }
    }
}
