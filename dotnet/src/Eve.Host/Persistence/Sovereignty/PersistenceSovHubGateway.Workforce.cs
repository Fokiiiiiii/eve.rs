using Eve.Data;
using System.Globalization;
using System.Text.Json.Nodes;
using Eve.GameStore;
using Eve.Host.PublicGateway;
using Npgsql;

namespace Eve.Host;

internal sealed partial class PersistenceSovHubGateway
{
    private const string WorkforceConfiguration = "workforceConfiguration";

    private IReadOnlyList<SovNetworkableHub> NetworkableHubs(long systemId, long alliance)
    {
        if (alliance <= 0 || systemId is <= 0 or > int.MaxValue || cache.Read(Table, "/systems").Data is not JsonObject systems)
            return [];
        var pending = new Queue<int>([(int)systemId]);
        var visited = new HashSet<int> { (int)systemId };
        var found = new List<SovNetworkableHub>();
        while (pending.TryDequeue(out var system))
        {
            foreach (var next in gates.Neighbors(system))
            {
                if (!visited.Add(next) || systems[Key(next)] is not JsonObject row ||
                    StoredJson.Integer(row["allianceID"]) != alliance || StoredJson.Integer(row["infrastructureHubID"]) is not (> 0 and var hub))
                    continue;
                var workforce = ReadWorkforce((next, row), systems: systems);
                found.Add(new(hub, next, workforce));
                if (workforce.Mode == "transit")
                    pending.Enqueue(next);
            }
        }
        return [.. found.OrderBy(hub => hub.SystemId)];
    }

    private async Task<SovHubResult> ConfigureWorkforceAsync(
        SovHubCommand request, long systemId, long corporation, long alliance, CancellationToken token)
    {
        if (request.Workforce is not { } configuration || alliance <= 0 ||
            cache.Read(Table, "/systems").Data is not JsonObject systems || systems[Key(systemId)] is not JsonObject root ||
            StoredJson.Integer(root["infrastructureHubID"]) != request.HubId)
            return new(400, "invalid sovereignty hub request");

        var targets = configuration.Destination is { } destination ? configuration.Sources.Append(destination) : configuration.Sources;
        if (targets.Any(id => id == systemId || systems[Key(id)] is not JsonObject peer ||
            StoredJson.Integer(peer["allianceID"]) != alliance || StoredJson.Integer(peer["infrastructureHubID"]) <= 0))
            return new(400, "invalid sovereignty hub request");

        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (MayManageAsync is not { } mayManage || !await mayManage(connection, transaction, request.CharacterId, corporation, token))
            return new(403, "sovereignty hub access denied");

        var data = new JsonObject { ["mode"] = configuration.Mode };
        if (configuration.Mode == "export")
        {
            data["amount"] = configuration.Amount;
            data["destinationSystemID"] = configuration.Destination;
        }
        else if (configuration.Mode == "import")
            data["sourceSystemIDs"] = new JsonArray(configuration.Sources.Order().Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        if (JsonNode.DeepEquals(root[WorkforceConfiguration], data))
            return new(200);

        var changedSystems = (JsonObject)systems.DeepClone();
        changedSystems[Key(systemId)]![WorkforceConfiguration] = data;
        var at = now();
        var updates = new List<(string Group, string Key, JsonObject? Row)>();
        var notices = new List<(SovHubView View, SovWorkforce Before, SovWorkforce After, bool Configured, bool StateChanged)>();
        var jammerChanges = new List<CynoSuppressionChanged>();
        foreach (var (key, node) in systems.OrderBy(row => row.Key, StringComparer.Ordinal))
        {
            if (node is not JsonObject previous || StoredJson.Integer(previous["allianceID"]) != alliance ||
                StoredJson.Integer(previous["infrastructureHubID"]) is not (> 0 and var hub) ||
                !long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                continue;
            var afterRow = (JsonObject)changedSystems[key]!;
            var before = ReadWorkforce((id, previous), systems: systems);
            var after = ReadWorkforce((id, afterRow), systems: changedSystems);
            var stateChanged = before.Mode != after.Mode || before.Destination != after.Destination ||
                before.Connected != after.Connected || before.Reserved != after.Reserved ||
                !before.Sources.OrderBy(row => row.Key).SequenceEqual(after.Sources.OrderBy(row => row.Key));
            if (id != systemId && !stateChanged)
                continue;
            if (definitions.Count == 0 && previous[Configuration] is JsonArray { Count: > 0 })
                return new(503, "sovereignty upgrade definitions are not loaded");

            var json = await store.ReadRowAsync(connection, transaction, Table,
                $"{Systems}{GameStoreTables.RowKeySeparator}{key}", token, forUpdate: true);
            if (json is null || !JsonNode.DeepEquals(JsonNode.Parse(json), previous))
                throw new InvalidOperationException("Sovereignty data changed during workforce configuration.");

            var settled = (JsonObject)previous.DeepClone();
            var oldView = ReadView(hub, id, settled, at, systems: systems);
            if (id == systemId)
                settled[WorkforceConfiguration] = data.DeepClone();
            var newView = ReadView(hub, id, settled, at, systems: changedSystems);
            updates.Add((Systems, key, settled));
            notices.Add((newView, before, after, id == systemId, stateChanged));
            if (SuppressionOnline(oldView) != SuppressionOnline(newView))
                jammerChanges.Add(new(id, SuppressionOnline(newView)));
        }
        owner.AssertHealthy();
        await store.ApplyChangesAsync(connection, transaction, Table, updates.Select(row =>
            new RowUpsert($"{row.Group}{GameStoreTables.RowKeySeparator}{row.Key}", row.Row!.ToJsonString())).ToArray(),
            null, owner.Fence, token);
        if (events is not null)
            foreach (var change in jammerChanges)
                await events.PublishInTransactionAsync(connection, transaction, CynoSuppressionChangedTopic, change, Key(change.SolarSystemId), token);
        await transaction.CommitAsync(CancellationToken.None);
        cache.RememberCommittedGroupRows(Table, updates);
        if (jammerChanges.Count != 0)
            events?.Wake();
        foreach (var notice in notices)
        {
            announceHub?.Invoke(request.CharacterId, SovHubAction.ConfigureWorkforce, notice.View);
            AnnounceWorkforce?.Invoke(request.CharacterId, notice.View, notice.Before, notice.After, notice.Configured, notice.StateChanged);
        }
        return new(200);
    }
}
