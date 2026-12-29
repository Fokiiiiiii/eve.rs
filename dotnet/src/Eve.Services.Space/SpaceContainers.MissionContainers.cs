using Eve.Dogma;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services.Space.Homefront;
using Eve.Ships;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space;

/// <summary>The container a site's pilots bring something to (the ship that takes the freight of a Homefront raid): what is put into it is gone, and counts for the site.</summary>
public sealed partial class SpaceContainers
{
    private const int MissionContainerGroup = 952;

    public Func<ClientSession, Item, long, IReadOnlyList<long>, long?, CancellationToken, Task<long?>>? DeliverEpicCargoAsync { get; set; }

    public void RemoveEpicDeliveryContainer(long containerId)
    {
        _placed.TryRemove(containerId, out _);
        _sim.RemoveDeployed(containerId);
    }

    /// <summary>The one container of a site: the one it has already, or a new one. 0 when its type has no static data.</summary>
    public async Task<long> EnsureMissionContainerAsync(int solarSystemId, long siteId, int typeId, double[] position)
    {
        await _statics.EnsureTypesAsync([typeId]);
        if (_statics.Type(typeId) is not { } type)
        {
            _log?.Invoke($"site {siteId}: the container type {typeId} has no static data and is not placed");
            return 0;
        }
        var placed = (await _spaceItems.InSystemAsync(solarSystemId)).FirstOrDefault(item => item.LauncherId == siteId);
        if (placed is null)
        {
            var radius = _statics.AttributeId("radius") is { } id && type.Attributes.GetValueOrDefault(id) is > 0 and var published ? published : 550d;
            placed = (await _ships.CreateSiteContainerAsync(typeId, solarSystemId, siteId, position, radius, _spaceItems)).SpaceItem;
        }
        // one that is in the scene is left as it is
        await _sim.QueueOneWayAsync(MissionContainerBody(placed, type));
        return placed.ItemId;
    }

    private static SimDeployed MissionContainerBody(SpaceItem place, TypeDef type) =>
        new(place.SolarSystemId, place.ItemId, type.Name ?? "Container", type.TypeId, type.GroupId, place.Position, place.Radius, 0, 0, 0, 0, AgentInSpaceLifetimeMs);

    /// <summary>A mission container takes only the freight of a raid.</summary>
    private bool RequireDelivery(Item container, Item item)
    {
        if (_statics.Type(container.TypeId)?.GroupId == MissionContainerGroup && item.TypeId != HomefrontRules.FreightTypeId)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Only Contraband Freight can be delivered here.")));
        return true;
    }

    /// <summary>Takes the delivered items of a type out of the world. The answer is how much of it each owner brought.</summary>
    public async Task<IReadOnlyList<(long CharacterId, long Quantity)>> TakeDeliveredAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long containerId, int typeId, CancellationToken cancellationToken)
    {
        // a pilot's move into or out of the container locks it first, too
        if (await _items.LockAndGetAsync(connection, transaction, containerId, cancellationToken) is null)
            return [];
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        var taken = new List<(long CharacterId, long Quantity)>();
        foreach (var item in await _items.InContainerAsync(connection, transaction, containerId, cancellationToken))
        {
            if (item.TypeId != typeId)
                continue;
            await _items.DeleteAsync(connection, transaction, item.Id, cancellationToken);
            taken.Add((item.OwnerId, item.Quantity));
        }
        return taken;
    }
}
