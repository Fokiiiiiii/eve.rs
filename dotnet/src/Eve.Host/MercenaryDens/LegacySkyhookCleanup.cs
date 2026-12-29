using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Planets;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Host.MercenaryDens;

/// <summary>Destroys a Skyhook that predates the deployed orbital store through the same durable destruction path.</summary>
internal sealed class LegacySkyhookCleanup(NpgsqlDataSource source, PgItemStore items, StructureStore structures,
    PgSpaceItemStore spaceItems, OrbitalWorld world, Func<int, CancellationToken, Task<IReadOnlyList<PlanetBody>>> planetsOf,
    Func<NpgsqlConnection, NpgsqlTransaction, Skyhook, long, SimPlaceWreck?, CancellationToken, Task<Action>> stage)
{
    internal async Task<bool> DestroyAsync(long itemId, JsonObject legacy, long aggressor, CancellationToken token)
    {
        if (Id(legacy["typeID"]) != SkyhookRules.TypeId || Id(legacy["solarSystemID"]) is not (> 0 and <= int.MaxValue and var systemId))
            return false;
        var system = (int)systemId;
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var item = await items.LockAndGetAsync(connection, transaction, itemId, token);
        var structure = await structures.GetAsync(connection, transaction, itemId, true, token);
        var placement = await spaceItems.GetAsync(connection, transaction, itemId, token);
        if (placement is not null && (placement.SolarSystemId != system || placement.GroupId != SkyhookRules.GroupId))
            return false;
        var physical = item is not null || structure is { Snapshot.DestroyedMs: 0 };
        var owner = Id(legacy["corporationID"] ?? legacy["ownerCorpID"]);
        if (owner <= 0)
            owner = item?.OwnerId ?? structure?.OwnerCorporationId ?? 0;
        if (owner <= 0 || item is not null && (item.TypeId != SkyhookRules.TypeId ||
            item.LocationId != system || item.OwnerId != owner || item.Flag != ItemFlags.InSpace) ||
            structure is not null && (structure.TypeId != SkyhookRules.TypeId ||
                structure.SolarSystemId != system || structure.OwnerCorporationId != owner))
            return false;

        var planetId = Id(legacy["planetID"] ?? structure?.Doc["planetID"]);
        var planet = (await planetsOf(system, token)).FirstOrDefault(body => body.PlanetId == planetId);
        if (physical && structure is null && placement is null && planet is null)
            return false;
        var position = structure is { } persisted ? new[] { persisted.X, persisted.Y, persisted.Z }
            : placement?.Position.ToArray() ?? (planet is null ? [0, 0, 0] : [planet.X, planet.Y, planet.Z - 2 * planet.Radius]);

        var raid = legacy["raid"] as JsonObject;
        SkyhookSilo? silo = null;
        if (raid?["closed"]?.ToString() is not ("true" or "True" or "1") && Id(raid?["siloID"]) is > 0 and var siloId)
        {
            var siloItem = await items.LockAndGetAsync(connection, transaction, siloId, token);
            if (siloItem is not null && (siloItem.TypeId != SkyhookSilo.TypeId ||
                siloItem.LocationId != system || siloItem.OwnerId != owner))
                return false;
            silo = new SkyhookSilo(siloId, 0);
        }
        var hook = new Skyhook(itemId, system, planetId, planet?.TypeId ?? 0, owner,
            structure?.AllianceId ?? Id(legacy["allianceID"]), position, 0, 0, Id(legacy["workforce"]))
        {
            State = checked((int)Id(legacy["state"])),
            Silo = silo,
        };
        SimPlaceWreck? wreck = null;
        if (physical)
            wreck = await world.StoreSkyhookWreckAsync(connection, transaction, hook, aggressor, spaceItems);
        else
        {
            if (placement is null && silo is null && legacy["destroyed"]?.ToString() is ("true" or "True" or "1"))
                return true;
            if (silo is not null)
                await world.Ships.RemoveContainerAsync(connection, transaction, silo.ItemId, withContents: true, token);
            await spaceItems.RemoveAsync(connection, transaction, itemId, token);
            if (silo is not null)
                await spaceItems.RemoveAsync(connection, transaction, silo.ItemId, token);
        }
        var committed = await stage(connection, transaction, hook, aggressor, wreck, token);
        await transaction.CommitAsync(CancellationToken.None);
        committed();
        return true;
    }

    private static long Id(JsonNode? value) =>
        long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0;
}
