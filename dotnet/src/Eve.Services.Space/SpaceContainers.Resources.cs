using Eve.Inventory;
using Eve.Services.Space.Homefront;
using Eve.Services.Space.Sites;
using Eve.Ships;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space;

public sealed partial class SpaceContainers
{
    /// <summary>Persist the entire field with its content instance so a partial placement cannot strand its depletion objective.</summary>
    public async Task StoreIceFieldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int system, long site,
        SiteTemplate template, double[] origin)
    {
        var rocks = template.Rocks ?? throw new InvalidDataException($"Ice field {site} has no deposits.");
        await _statics.EnsureTypesAsync(rocks.Select(rock => rock.TypeId).Distinct().ToArray());
        foreach (var rock in rocks)
        {
            if (_statics.Type(rock.TypeId) is not { } type || !MiningTargets.IsIce(_statics, type))
                throw new InvalidDataException($"Invalid ice type {rock.TypeId} in field {site}.");
            double[] position = [origin[0] + rock.Offset[0], origin[1] + rock.Offset[1], origin[2] + rock.Offset[2]];
            await _ships.CreateAsteroidAsync(connection, transaction, rock.TypeId, system, site, rock.Quantity,
                position, [1d, 0d, 0d], ResourceRadius(type), _spaceItems);
        }
    }

    /// <summary>
    /// The resources of a gas or ore site, made when the site starts: the cloud of a reservoir (one of the candidates of its template, picked by the
    /// site's id), and the rocks of a deposit at their offsets from the site's origin. Each is an item launched by the site, in the scene of its system,
    /// as a belt's rock is. shortcut: the resources are not removed when the site ends (a belt keeps its rocks the same way until they are mined).
    /// </summary>
    public async Task PlaceSiteResourcesAsync(int solarSystemId, long siteId, SiteTemplate template, double[] origin)
    {
        try
        {
            if (template.Clouds is { Count: > 0 } clouds)
            {
                var cloud = clouds[(int)(Math.Abs(siteId) % clouds.Count)];
                await PlaceSiteResourceAsync(solarSystemId, siteId, cloud, 1_000, origin);
            }
            foreach (var rock in template.Rocks ?? [])
            {
                var position = new[] { origin[0] + rock.Offset[0], origin[1] + rock.Offset[1], origin[2] + rock.Offset[2] };
                await PlaceSiteResourceAsync(solarSystemId, siteId, rock.TypeId, rock.Quantity, position);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the resources of site {siteId} could not be placed: {error.Message}");
        }
    }

    /// <summary>
    /// The resources of the live sites of a system are put back in its scene when a pilot comes to it (the scene is made for the pilot, and the
    /// simulation drops it when nobody is left in it). A placement that is already in the scene is replaced, as the simulation does.
    /// </summary>
    public async Task RestoreSiteResourcesAsync(int solarSystemId, IReadOnlyCollection<long> siteIds)
    {
        if (siteIds.Count == 0)
        {
            return;
        }
        try
        {
            foreach (var spaceItem in await _spaceItems.InSystemAsync(solarSystemId))
            {
                if (!siteIds.Contains(spaceItem.LauncherId) || await _items.GetAsync(spaceItem.ItemId) is not { } stored || stored.Quantity <= 0)
                {
                    continue;
                }
                await _statics.EnsureTypesAsync([stored.TypeId]);
                if (_statics.Type(stored.TypeId) is not { } type)
                {
                    continue;
                }
                if (type.GroupId == MissionContainerGroup)
                {
                    if (!await _sim.QueueOneWayAsync(MissionContainerBody(spaceItem, type)))
                        return;
                    continue;
                }
                // RestoreAsync owns wrecks, including their contents and loot rights.
                if (type.GroupId == WreckGroup)
                    continue;
                var marked = _placed.TryAdd(stored.Id, 0);
                if (!await _sim.QueueOneWayAsync(new SimPlaceAsteroid(
                    solarSystemId, stored.Id, stored.TypeId, type.GroupId, type.CategoryId, stored.CustomName ?? type.Name ?? "Asteroid", type.GraphicId,
                    spaceItem.Position, spaceItem.Direction, spaceItem.Radius, stored.Quantity)))
                {
                    if (marked)
                        _placed.TryRemove(stored.Id, out _);
                    return;
                }
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the resources of system {solarSystemId} were not put back: {error.Message}");
        }
    }

    /// <summary>
    /// The resources of a site that ends leave the world: each leaves the scene (as a depleted rock does) and the store (its item and its place), in the
    /// transaction of the end. A site's resources that the store does not have (none was placed) are no change.
    /// </summary>
    public async Task RemoveSiteResourcesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int solarSystemId, long siteId)
    {
        foreach (var spaceItem in await _spaceItems.InSystemAsync(solarSystemId))
        {
            if (spaceItem.LauncherId != siteId)
            {
                continue;
            }
            _placed.TryRemove(spaceItem.ItemId, out _);
            try
            {
                if (spaceItem.GroupId == MissionContainerGroup)
                    _sim.RemoveDeployed(spaceItem.ItemId);
                else
                    _sim.RemoveWreck(spaceItem.ItemId, 2);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log?.Invoke($"resource {spaceItem.ItemId} of site {siteId} could not be taken out of the scene: {error.Message}");
            }
            await _ships.RemoveContainerAsync(connection, transaction, spaceItem.ItemId, withContents: true);
            await _spaceItems.RemoveAsync(connection, transaction, spaceItem.ItemId);
        }
    }

    internal async Task<List<long>> CreateOperationResourcesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, HomefrontState state,
        long instanceId, double[] center, IReadOnlyList<HomefrontObject> objects, CancellationToken token)
    {
        await _statics.EnsureTypesAsync([.. objects.Select(item => item.TypeId).Distinct()], token);
        var ids = new List<long>(objects.Count);
        foreach (var item in objects)
        {
            var type = _statics.Type(item.TypeId) ?? throw new InvalidOperationException($"Missing operation type {item.TypeId}.");
            var wreck = type.GroupId == WreckGroup;
            if (!wreck && (item.Quantity <= 0 || !MiningTargets.IsMineable(_statics, type)))
                throw new InvalidOperationException($"Invalid operation resource {item.TypeId}.");
            double[] position = [center[0] + item.Offset[0], center[1] + item.Offset[1], center[2] + item.Offset[2]];
            var radius = type.Attributes.GetValueOrDefault(SimShips.Radius);
            var pose = new SpaceItem(0, state.SolarSystemId, position, [1d, 0d, 0d], double.IsFinite(radius) && radius > 0 ? radius : 25, type.GroupId,
                instanceId, 0, 0, 0, 0, long.MaxValue);
            if (item.Loot is { } loot)
            {
                var made = await _ships.LeaveWreckInTransactionAsync(connection, transaction, type.TypeId, 0, state.SolarSystemId, loot, token, 0, pose);
                ids.Add(made.Wreck.Id);
                continue;
            }
            var id = await _items.CreateAsync(connection, transaction,
                new NewItem(type.TypeId, 0, state.SolarSystemId, CharacterShips.InSpaceFlag, wreck ? 1 : item.Quantity, true), token);
            await _spaceItems.SaveAsync(connection, transaction, pose with { ItemId = id }, token);
            if (wreck)
                await _ships.SaveResearchProductAsync(connection, transaction, id, token);
            ids.Add(id);
        }
        return ids;
    }

    /// <summary>The one rock of a site: the one it has already, or a new one. 0 when its type has no static data.</summary>
    public async Task<long> EnsureSiteRockAsync(int solarSystemId, long siteId, int typeId, long quantity, double[] position) =>
        (await _spaceItems.InSystemAsync(solarSystemId)).FirstOrDefault(item => item.LauncherId == siteId) is { } placed
            ? placed.ItemId
            : await PlaceSiteResourceAsync(solarSystemId, siteId, typeId, quantity, position);

    private double ResourceRadius(Eve.Dogma.TypeDef type)
    {
        var radius = _statics.AttributeId("radius") is { } id ? type.Attributes.GetValueOrDefault(id) : 0;
        return double.IsFinite(radius) && radius > 0 ? radius : 25d;
    }

    private async Task<long> PlaceSiteResourceAsync(int solarSystemId, long siteId, int typeId, long quantity, double[] position)
    {
        await _statics.EnsureTypesAsync([typeId]);
        if (_statics.Type(typeId) is not { } type)
        {
            _log?.Invoke($"site {siteId}: the resource type {typeId} has no static data and is not placed");
            return 0;
        }
        var radius = ResourceRadius(type);
        var created = await _ships.CreateAsteroidAsync(type.TypeId, solarSystemId, siteId, quantity, position, [1d, 0d, 0d], radius, _spaceItems);
        if (_placed.TryAdd(created.Item.Id, 0))
        {
            _sim.PlaceAsteroid(new SimPlaceAsteroid(
                solarSystemId, created.Item.Id, type.TypeId, type.GroupId, type.CategoryId, type.Name ?? "Asteroid", type.GraphicId,
                created.SpaceItem.Position, created.SpaceItem.Direction, created.SpaceItem.Radius, created.Item.Quantity));
        }
        return created.Item.Id;
    }
}
