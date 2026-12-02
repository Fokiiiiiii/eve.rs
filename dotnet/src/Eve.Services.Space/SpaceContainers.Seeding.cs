using System.Collections.Concurrent;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceContainers
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _naturalBeltGates = new();

    // A public scene can be evicted without disconnecting the Host. Replay durable rocks before Bind/SetState;
    // the scene accepts each item ID once, even if another pilot already bound here.
    private Task PrepareNaturalBeltsAsync(int system, CancellationToken cancellationToken) =>
        PrepareNaturalBeltsAsync(system, null, cancellationToken);

    private async Task PrepareNaturalBeltsAsync(int system, long? beltId, CancellationToken cancellationToken)
    {
        var belts = beltId is { } target
            ? _space.BeltsOfSystem(system).Where(belt => belt.Id == target).ToArray()
            : _space.BeltsOfSystem(system);
        if (belts.Count == 0 || _space.SecurityOfSystem(system) is not { } security)
            return;

        var gate = _naturalBeltGates.GetOrAdd(system, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var beltIds = belts.Select(belt => belt.Id).ToHashSet();
            var records = beltId is { } id
                ? await _spaceItems.InBeltAsync(system, id, cancellationToken)
                : await _spaceItems.InSystemAsync(system, cancellationToken);
            var rows = records
                .Where(row => row.MoonExtractionId == 0 && beltIds.Contains(row.LauncherId)).ToArray();
            var byBelt = rows.ToLookup(row => row.LauncherId);
            var items = (await _items.GetManyAsync(rows.Select(row => row.ItemId), cancellationToken))
                .Where(item => item.RunSpaceProvenance is null).ToDictionary(item => item.Id);
            await _statics.EnsureTypesAsync(items.Values.Select(item => item.TypeId), cancellationToken);
            var ores = BeltOres.For(security);
            IReadOnlyDictionary<string, TypeDef>? oreTypes = null;
            var radiusId = _statics.AttributeId("radius");
            var volumeId = _statics.AttributeId("volume");
            var now = _nowUnixMs();

            async Task PlaceAsync(SpaceItem row, Item item, TypeDef type)
            {
                if (!await _sim.QueueOneWayAsync(new SimPlaceAsteroid(
                    system, item.Id, item.TypeId, type.GroupId, type.CategoryId, item.CustomName ?? type.Name, type.GraphicId,
                    row.Position, row.Direction, row.Radius, item.Quantity), cancellationToken))
                    throw new SimUnavailableException("The natural belt could not be sent to the simulation.");
            }

            foreach (var belt in belts)
            {
                var generated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in byBelt[belt.Id])
                {
                    if (!items.TryGetValue(row.ItemId, out var item) || _statics.Type(item.TypeId) is not { } type ||
                        _statics.CategoryName(type.CategoryId) != "Asteroid")
                        continue;
                    generated.Add(type.Name);
                    if (item.Quantity > 0)
                        await PlaceAsync(row, item, type);
                    else if (row.ReplenishAtMs <= now && volumeId is { } volumeAttribute &&
                        type.Attributes.TryGetValue(volumeAttribute, out var unitVolume) && double.IsFinite(unitVolume) && unitVolume > 0 &&
                        await _ships.ReplenishNaturalRockAsync(row, BeltOres.UnitsFor(unitVolume), now, _spaceItems, cancellationToken) is { } replenished)
                        await PlaceAsync(replenished.SpaceItem, replenished.Item, type);
                }

                for (var index = 0; index < ores.Count; index++)
                {
                    var ore = ores[index];
                    if (generated.Contains(ore))
                        continue;
                    oreTypes ??= (await _statics.TypesInCategoryAsync("Asteroid", cancellationToken))
                        .Where(type => ores.Contains(type.Name, StringComparer.OrdinalIgnoreCase))
                        .GroupBy(type => type.Name, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
                    if (!oreTypes.TryGetValue(ore, out var type) || volumeId is not { } volumeAttribute ||
                        !type.Attributes.TryGetValue(volumeAttribute, out var volume) || !double.IsFinite(volume) || volume <= 0)
                    {
                        _log?.Invoke($"ore {ore} for belt {belt.Id} has no published asteroid type with a volume");
                        continue;
                    }

                    var radius = radiusId is { } attribute ? type.Attributes.GetValueOrDefault(attribute, 25d) : 25d;
                    if (!double.IsFinite(radius) || radius <= 0)
                        radius = 25d;
                    var angle = 2d * Math.PI * index / ores.Count;
                    var distance = Math.Max(1_000d, radius * 2d);
                    double[] position = [belt.X + Math.Cos(angle) * distance, belt.Y, belt.Z + Math.Sin(angle) * distance];
                    var created = await _ships.CreateAsteroidAsync(type.TypeId, system, belt.Id, BeltOres.UnitsFor(volume),
                        position, [1d, 0d, 0d], radius, _spaceItems, cancellationToken);
                    await PlaceAsync(created.SpaceItem, created.Item, type);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// A belt holds a harvestable gas cloud beside its rock: the arrival that seeds the rock seeds the cloud too (the belt generation, reused). When no live cloud
    /// is left in the belt, a pilot's arrival makes one, of the published cloud type the belt's id picks (a belt keeps its kind). shortcut: CCP keeps gas clouds in
    /// </summary>
    private async Task SeedGasCloudAsync(SimArrived arrived)
    {
        try
        {
            await SeedGasCloudCoreAsync(arrived);
        }
        catch (Exception error)
        {
            _log?.Invoke($"gas cloud for belt {arrived.BeltId} could not be seeded: {error.Message}");
        }
    }

    private async Task SeedGasCloudCoreAsync(SimArrived arrived)
    {
        if (arrived.BeltId <= 0 || arrived.Position.Count != 3 || arrived.Position.Any(position => !double.IsFinite(position)))
        {
            return;
        }
        var session = _space.ClientSessionOf(arrived.SessionId);
        if (session is null || !_space.IsInSpace(session) || _space.SolarSystemOf(session) is not { } system || system <= 0)
        {
            return;
        }
        var belt = (system, arrived.BeltId);
        if (!_seedingClouds.TryAdd(belt, 0))
        {
            return;
        }
        try
        {
            foreach (var spaceItem in await _spaceItems.InSystemAsync(system))
            {
                if (spaceItem.LauncherId != arrived.BeltId || await _items.GetAsync(spaceItem.ItemId) is not { } stored)
                {
                    continue;
                }
                await _statics.EnsureTypesAsync([stored.TypeId]);
                if (_statics.Type(stored.TypeId) is { } storedType && MiningTargets.IsGasCloud(_statics, storedType) && stored.Quantity > 0)
                {
                    return;
                }
            }

            // the clouds that have a gas to yield (MiningTargets); the belt's id picks one of them
            var clouds = new List<TypeDef>();
            foreach (var cloud in await _statics.TypesInGroupsAsync([MiningTargets.GasCloudGroup]))
            {
                if (await _statics.GasYieldTypeAsync(cloud.TypeId) is not null)
                {
                    clouds.Add(cloud);
                }
            }
            if (clouds.Count == 0)
            {
                _log?.Invoke($"no published gas cloud type with a gas to yield is available for belt {arrived.BeltId}");
                return;
            }
            var type = clouds[(int)(arrived.BeltId % clouds.Count)];
            var radiusId = _statics.AttributeId("radius");
            var radius = radiusId is { } id ? type.Attributes.GetValueOrDefault(id, 25d) : 25d;
            if (!double.IsFinite(radius) || radius <= 0)
            {
                radius = 25d;
            }
            var position = arrived.Position.ToArray();
            position[2] += Math.Max(1_000d, radius * 2d);

            // shortcut: a cloud holds 1,000 units, as a belt rock does; the stock of a cloud is not in the SDE (docs/reference/compat/DEVIATIONS.md)
            const long initialUnits = 1_000;
            var created = await _ships.CreateAsteroidAsync(
                type.TypeId, system, arrived.BeltId, initialUnits, position, [0d, 0d, 1d], radius, _spaceItems);
            if (_placed.TryAdd(created.Item.Id, 0))
            {
                try
                {
                    _sim.PlaceAsteroid(new SimPlaceAsteroid(
                        system, created.Item.Id, type.TypeId, type.GroupId, type.CategoryId, type.Name ?? MiningTargets.GasCloudGroup, type.GraphicId,
                        created.SpaceItem.Position, created.SpaceItem.Direction, created.SpaceItem.Radius, created.Item.Quantity));
                }
                catch (Exception error)
                {
                    _placed.TryRemove(created.Item.Id, out _);
                    _log?.Invoke($"gas cloud {created.Item.Id} in belt {arrived.BeltId} could not be placed: {error.Message}");
                }
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"gas cloud for belt {arrived.BeltId} could not be seeded: {error.Message}");
        }
        finally
        {
            _seedingClouds.TryRemove(belt, out _);
        }
    }

    private async Task SeedAsteroidBeltAsync(SimArrived arrived)
    {
        if (arrived.BeltId <= 0 || arrived.Position.Count != 3 || arrived.Position.Any(position => !double.IsFinite(position)))
        {
            return;
        }
        var session = _space.ClientSessionOf(arrived.SessionId);
        if (session is null || !_space.IsInSpace(session))
        {
            return;
        }
        if (_space.SolarSystemOf(session) is not { } system || system <= 0)
        {
            return;
        }
        if (_space.BeltsOfSystem(system).Any(belt => belt.Id == arrived.BeltId))
        {
            try
            {
                await PrepareNaturalBeltsAsync(system, arrived.BeltId, CancellationToken.None);
            }
            catch (Exception error)
            {
                _log?.Invoke($"natural belt {arrived.BeltId} could not be restored: {error.Message}");
            }
            return;
        }

        var belt = (system, arrived.BeltId);
        // one arrival seeds a belt at a time; a second that comes meanwhile finds the rocks the first one made
        if (!_seedingBelts.TryAdd(belt, 0))
        {
            return;
        }
        try
        {
            var live = 0;
            foreach (var spaceItem in await _spaceItems.InSystemAsync(system))
            {
                if (spaceItem.LauncherId != arrived.BeltId
                    || await _items.GetAsync(spaceItem.ItemId) is not { } stored)
                {
                    continue;
                }
                await _statics.EnsureTypesAsync([stored.TypeId]);
                var storedType = _statics.Type(stored.TypeId);
                if (storedType is null || _statics.CategoryName(storedType.CategoryId) != "Asteroid")
                {
                    continue;
                }

                if (stored.Quantity <= 0)
                {
                    // a depleted rock is not the belt's any more: it does not stop the belt being seeded again
                    _placed.TryAdd(stored.Id, 0);
                    continue;
                }
                live++;
                if (_placed.TryAdd(stored.Id, 0))
                {
                    try
                    {
                        _sim.PlaceAsteroid(new SimPlaceAsteroid(
                            system, stored.Id, stored.TypeId, storedType.GroupId, storedType.CategoryId,
                            stored.CustomName ?? storedType.Name ?? "Asteroid", storedType.GraphicId,
                            spaceItem.Position, spaceItem.Direction, spaceItem.Radius, stored.Quantity));
                    }
                    catch (Exception error)
                    {
                        _placed.TryRemove(stored.Id, out _);
                        _log?.Invoke($"asteroid {stored.Id} in belt {arrived.BeltId} could not be placed: {error.Message}");
                    }
                }
            }
            if (live > 0)
            {
                return;
            }

            // shortcut: a store error part-way through leaves the belt short of ores until the rocks it has deplete and it is seeded again
            var types = await _statics.TypesInCategoryAsync("Asteroid");
            var radiusId = _statics.AttributeId("radius");
            var volumeId = _statics.AttributeId("volume");
            var index = 0;
            foreach (var name in BeltOres.For(_space.SecurityOfSystem(system) ?? 0d))
            {
                var type = types.FirstOrDefault(candidate => candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                var unitVolume = type is not null && volumeId is { } volumeAttribute ? type.Attributes.GetValueOrDefault(volumeAttribute) : 0d;
                if (type is null || !(unitVolume > 0))
                {
                    _log?.Invoke($"ore {name} for belt {arrived.BeltId} has no published asteroid type with a volume");
                    continue;
                }

                var radius = radiusId is { } id ? type.Attributes.GetValueOrDefault(id, 25d) : 25d;
                if (!double.IsFinite(radius) || radius <= 0)
                {
                    radius = 25d;
                }
                var position = arrived.Position.ToArray();
                position[0] += (++index) * Math.Max(1_000d, radius * 2d);
                var created = await _ships.CreateAsteroidAsync(
                    type.TypeId, system, arrived.BeltId, BeltOres.UnitsFor(unitVolume), position, [1d, 0d, 0d], radius, _spaceItems);
                if (_placed.TryAdd(created.Item.Id, 0))
                {
                    try
                    {
                        _sim.PlaceAsteroid(new SimPlaceAsteroid(
                            system, created.Item.Id, type.TypeId, type.GroupId, type.CategoryId, type.Name, type.GraphicId,
                            created.SpaceItem.Position, created.SpaceItem.Direction, created.SpaceItem.Radius, created.Item.Quantity));
                    }
                    catch (Exception error)
                    {
                        _placed.TryRemove(created.Item.Id, out _);
                        _log?.Invoke($"seed asteroid {created.Item.Id} was saved but could not be placed: {error.Message}");
                    }
                }
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"asteroids for belt {arrived.BeltId} could not be seeded: {error.Message}");
        }
        finally
        {
            _seedingBelts.TryRemove(belt, out _);
        }
    }

    internal async Task RestoreMoonFieldAsync(int system, long extractionId, CancellationToken cancellationToken = default)
    {
        foreach (var item in await _spaceItems.MoonFieldAsync(extractionId, cancellationToken))
        {
            if (item.SolarSystemId != system)
            {
                throw new InvalidDataException($"moon field {extractionId} contains a rock from another system");
            }
            if (!_placed.TryAdd(item.ItemId, 0))
            {
                continue;
            }
            try
            {
                if (item.ExpiresAtMs <= _nowUnixMs()
                    || await _items.GetAsync(item.ItemId, cancellationToken) is not { Quantity: > 0 } stored)
                {
                    continue;
                }
                await _statics.EnsureTypesAsync([stored.TypeId], cancellationToken);
                var type = _statics.Type(stored.TypeId);
                if (type is null || !MiningTargets.IsMineable(_statics, type))
                {
                    throw new InvalidDataException($"moon field asteroid {item.ItemId} has no mineable SDE type");
                }
                _sim.PlaceAsteroid(new SimPlaceAsteroid(
                    system, item.ItemId, stored.TypeId, type.GroupId, type.CategoryId, stored.CustomName ?? type.Name ?? "",
                    item.MoonGraphicId > 0 ? item.MoonGraphicId : type.GraphicId,
                    item.Position, item.Direction, item.Radius, stored.Quantity));
            }
            catch
            {
                _placed.TryRemove(item.ItemId, out _);
                throw;
            }
        }
    }
}
