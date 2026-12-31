using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Dogma;
using Eve.Ships;

namespace Eve.Services.Inventory;

/// <summary>
/// (<see cref="CharacterShips.MoveAsync"/>), so the rules, the notifications and the persistence are the same. A piece that cannot go is the reply.
/// In space, the active ship uses its own cargo and the pilot's available fitting depot.
/// </summary>
public sealed partial class InvBrokerService
{
    public Func<ClientSession, long, long, int?, CancellationToken, Task<ShipOutcome>>? MoveControlledFittingAsync { get; init; }
    public Func<ClientSession, long, long, CancellationToken, Task<ShipOutcome>>? DestroyControlledRigAsync { get; init; }

    private bool IsControlledFittingMove(ServiceCall call, Context context, long source, PyValue? requestedFlag)
    {
        var flag = requestedFlag is PyNone || requestedFlag is null && context.Kind == Kind.Structure
            ? 0 : IdOf(requestedFlag ?? None);
        return MoveControlledFittingAsync is not null
            && call.Session.GetInt("shipid") == context.ItemId
            && call.Session.GetInt("structureid") == context.ItemId
            && DockedLocationOf(call.Session) == context.ItemId
            && source == context.ItemId
            && context.Kind is (Kind.Structure or Kind.Hangar)
            && flag is >= 0 and <= int.MaxValue
            && (flag == 0 || flag == ItemFlags.Hangar || Slots.IsSlotFlag((int)flag.Value));
    }

    private async ValueTask<long?> DockedStructureFittingTargetAsync(ServiceCall call, Context context, long source, long itemId, PyValue? requestedFlag, int? flag)
    {
        if (MoveControlledFittingAsync is null || call.Session.GetInt("structureid") is not { } structureId
            || call.Session.GetInt("shipid") is not { } activeShip
            || DockedLocationOf(call.Session) != structureId || source != structureId)
            return null;
        var structureHangar = context.Kind == Kind.Hangar && context.ItemId == structureId;
        // ClientDogmaLocation.TryFit opens the active ship even when the selected slot belongs to the docked structure.
        if (!structureHangar && (activeShip == structureId || context.Kind != Kind.Ship || context.ItemId != activeShip))
            return null;
        if (flag is { } slot && Slots.FamilyOfFlag(slot) == SlotFamily.Service)
            return structureId;
        var rigSlot = flag is { } rigFlag && Slots.FamilyOfFlag(rigFlag) == SlotFamily.Rig;
        if (rigSlot && structureHangar)
            return structureId;
        var autoFit = requestedFlag is null or PyNone || IdOf(requestedFlag) == 0;
        var serviceUnfit = structureHangar && flag == ItemFlags.Hangar;
        if (!autoFit && !rigSlot && !serviceUnfit)
            return null;
        if (await items.GetAsync(itemId, call.Cancellation) is not { } item || item.LocationId != structureId)
            return null;
        if (serviceUnfit)
            return Slots.FamilyOfFlag(item.Flag) == SlotFamily.Service ? structureId : null;
        await statics.EnsureTypesAsync([item.TypeId], call.Cancellation);
        if (statics.Type(item.TypeId) is not { } type)
            return null;
        return Slots.FamilyOfType(type) switch
        {
            SlotFamily.Rig when type.CategoryId == statics.CategoryId("Structure Module") => structureId,
            SlotFamily.Service when autoFit && requestedFlag is not null => structureId,
            _ => null,
        };
    }

    private async Task<PyValue> MoveControlledFitItemAsync(ServiceCall call, long structureId, long character, long itemId, int? flag)
    {
        switch (await MoveControlledFittingAsync!(call.Session, structureId, itemId, flag, call.Cancellation))
        {
            case ShipChanged changed:
                await SendDockedMoveAsync(call.Session, character, changed, null);
                return InventoryWire.Id(changed.ItemId);
            case ShipRefused refused:
                throw ShipErrors.Of(refused, statics);
            default:
                return None;
        }
    }

    private const int MaxFittingPayloadItems = 500;
    private const long IceProductGroup = 423;
    private const int ImplantCategory = 20;     // SDE category "Implant"

    [Method("DestroyFitting")]
    public async ValueTask<PyValue> DestroyFitting(ServiceCall call)
    {
        RequireMutableInventory(call, allowStructure: DestroyControlledRigAsync is not null);
        if (ContextOf(call) is not { } context || call.Session.CharacterId is not { } character
            || IdOf(call.Arg(0)) is not { } itemId || itemId <= 0)
            return None;

        var inSpace = context.Kind == Kind.Ship && call.Session.GetInt("shipid") == context.ItemId
            && space?.IsInSpace(call.Session) == true;
        var outcome = context.Kind switch
        {
            Kind.Structure when DestroyControlledRigAsync is { } destroy =>
                await destroy(call.Session, context.ItemId, itemId, call.Cancellation),
            Kind.Ship when StationOf(call.Session) is { } station =>
                await ships.DestroyRigAsync(character, context.ItemId, itemId, station, call.Cancellation),
            Kind.Ship when inSpace => await ships.DestroyRigAsync(character, context.ItemId, itemId, null, call.Cancellation),
            _ => new NothingHappened(),
        };
        switch (outcome)
        {
            case ShipChanged changed:
                await SendDockedMoveAsync(call.Session, character, changed, null);
                if (inSpace)
                    await space!.RefreshShipNameAsync(call.Session, context.ItemId, CancellationToken.None);
                break;
            case ShipRefused refused:
                throw ShipErrors.Of(refused, statics);
        }
        return None;
    }

    /// <summary>
    /// The ship service's multi-fit operation (<c>fittingSvc.py:510</c>): assemble one packaged hull at a time, apply the same fit operation used by
    /// <c>FitFitting</c>, and stop at the first hull that cannot be completed. A packaged stack is split one hull at a time by CharacterShips.
    /// </summary>
    public async ValueTask<PyValue> FitShipsAsync(
        ServiceCall call,
        Func<ClientSession, long, CancellationToken, ValueTask<bool>> canUseFittingService)
    {
        var character = call.Session.CharacterId;
        var shipTypeId = IdOf(call.Kwarg("shipTypeID") ?? call.Arg(0));
        var fitInfo = call.Kwarg("fitInfo") ?? call.Arg(1);
        var locationId = IdOf(call.Kwarg("itemLocationID") ?? call.Arg(2));
        var cargoItemsByType = call.Kwarg("cargoItemsByType") ?? call.Arg(3);
        var fitRigs = (call.Kwarg("fitRigs") ?? call.Arg(4)) is not PyBool { Value: false };
        var fittingName = JsSemantics.StringValue(call.Kwarg("name") ?? call.Arg(5)) ?? "";
        var numToFit = IdOf(call.Kwarg("numToFit") ?? call.Arg(6)) ?? 0;
        var itemContainerId = IdOf(call.Kwarg("itemContainerID") ?? call.Arg(7)) ?? 0;
        if (character is not > 0 || shipTypeId is not > 0 || locationId is not > 0 || numToFit <= 0)
            return PyNone.Instance;
        if (call.Session.DockedLocationId != locationId || call.Session.GetInt("stationid") is null && call.Session.GetInt("structureid") is null)
            throw MachoErrors.ThrowUserError("CannotLoadFittingInSpace");
        if (!await canUseFittingService(call.Session, locationId.Value, call.Cancellation))
            throw MachoErrors.ThrowUserError("CannotLoadFittingInSpace");
        if (!IsMap(fitInfo) || !IsMap(cargoItemsByType))
            throw MachoErrors.ThrowUserError("INVENTORY_OPERATION_INVALID");
        if (await types.GetAsync((int)shipTypeId.Value, call.Cancellation) is not { CategoryId: ShipCategory })
            return PyNone.Instance;

        var packaged = (await items.InLocationAsync(locationId.Value, character.Value, call.Cancellation))
            .Where(item => item.Flag == ItemFlags.Hangar && item.TypeId == shipTypeId.Value && !item.Singleton && item.Quantity > 0)
            .OrderBy(item => item.Id)
            .ToArray();
        var available = packaged.Sum(item => item.Quantity);
        if (available < numToFit)
            return FitShipsFailure([(shipTypeId.Value, numToFit - available)], null);

        var sourceLocationId = itemContainerId > 0 ? itemContainerId : locationId.Value;
        var fitEntries = Entries(fitInfo);
        var required = new SortedDictionary<long, long>();
        void AddRequired(long typeId, long quantity)
        {
            if (typeId > 0 && quantity > 0)
                required[typeId] = required.GetValueOrDefault(typeId) + quantity;
        }
        var modulesByFlag = Pairs(Named(fitEntries, "modulesByFlag"));
        foreach (var (flag, typeId) in modulesByFlag)
        {
            if (fitRigs || Slots.FamilyOfFlag((int)flag) != SlotFamily.Rig)
                AddRequired(typeId, 1);
        }
        foreach (var (typeId, quantity) in Pairs(cargoItemsByType))
            AddRequired(typeId, quantity);
        foreach (var name in new[] { "dronesByType", "chargesByType", "fightersByTypeID", "iceByType", "implantsByTypeID" })
        foreach (var (typeId, quantity) in Pairs(Named(fitEntries, name)))
            AddRequired(typeId, quantity);

        if (itemContainerId > 0)
        {
            var sourceContainer = await items.GetAsync(itemContainerId, call.Cancellation);
            if (sourceContainer is null || sourceContainer.OwnerId != character || sourceContainer.LocationId != locationId
                || sourceContainer.Flag != ItemFlags.Hangar)
                return PyNone.Instance;
        }
        async Task<(PyDict Items, IReadOnlyList<long> Subsystems)> CandidatesAsync()
        {
            var sourceItems = itemContainerId > 0
                ? await items.InContainerAsync(itemContainerId, call.Cancellation)
                : await items.InLocationAsync(sourceLocationId, character.Value, call.Cancellation);
            var candidateMap = new PyDict(required.Keys.Select(typeId =>
            {
                var matching = sourceItems.Where(item => item.OwnerId == character && item.TypeId == typeId
                        && (itemContainerId > 0 || item.Flag == ItemFlags.Hangar))
                    .OrderBy(item => item.Id)
                    .ToArray();
                var remaining = required[typeId];
                var ids = new List<PyValue>();
                foreach (var item in matching)
                {
                    if (remaining <= 0) break;
                    ids.Add(new PyLong(item.Id));
                    remaining -= item.Singleton ? 1 : item.Quantity;
                }
                return new KeyValuePair<PyValue, PyValue>(new PyLong(typeId), new PyList(ids));
            }).ToArray());
            var subsystemIds = modulesByFlag
                .Where(module => Slots.FamilyOfFlag((int)module.Key) == SlotFamily.Subsystem)
                .SelectMany(module => candidateMap.Entries
                    .Where(entry => IdOf(entry.Key) == module.Value)
                    .SelectMany(entry => SequenceItems(entry.Value).Select(IdOf).OfType<long>()))
                .Distinct()
                .ToArray();
            return (candidateMap, subsystemIds);
        }
        var packagedIndex = 0;
        for (long round = 0; round < numToFit; round++)
        {
            var (candidates, subsystemIds) = await CandidatesAsync();
            while (packagedIndex < packaged.Length && packaged[packagedIndex].Quantity <= 0)
                packagedIndex++;
            if (packagedIndex >= packaged.Length)
                return FitShipsFailure([(shipTypeId.Value, numToFit - round)], null);
            var stack = packaged[packagedIndex];
            var assembled = await ships.AssembleAsync(character.Value, locationId.Value, [stack.Id], subsystemIds, null, call.Cancellation,
                subsystemContainerId: itemContainerId > 0 ? itemContainerId : null);
            if (assembled.Count != 1)
                return FitShipsFailure([], stack.Id);
            var assembly = assembled[0];
            packaged[packagedIndex] = stack with { Quantity = stack.Quantity - 1 };
            ShipNotifications.Send(call.Session, character.Value, assembly, DogmaRow, Py.FileTimeFromUnixMs(nowUnixMs()));

            var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
            _bound[oid] = new Context(Kind.Ship, assembly.ItemId, call.Session.SessionId, CharacterShips.CargoFlag);
            PyValue missing;
            try
            {
                missing = await FitFitting(new ServiceCall
                {
                    Method = "FitFitting",
                    Args = [InventoryWire.Id(assembly.ItemId), InventoryWire.Id(shipTypeId.Value), candidates,
                        InventoryWire.Id(sourceLocationId), fitInfo, cargoItemsByType, fitRigs ? PyBool.True : PyBool.False],
                    Session = call.Session,
                    BoundObjectId = oid,
                    Cancellation = call.Cancellation,
                });
            }
            finally
            {
                _bound.TryRemove(oid, out _);
            }
            if (missing is PyList { Items.Count: > 0 } missingRows)
            {
                var failures = missingRows.Items.Select(row => row switch
                {
                    PyTuple { Items: [var type, var quantity] } => (IdOf(type) ?? 0, IdOf(quantity) ?? 0),
                    PyList { Items: [var type, var quantity] } => (IdOf(type) ?? 0, IdOf(quantity) ?? 0),
                    _ => (0L, 0L),
                }).Where(pair => pair.Item1 > 0 && pair.Item2 > 0).ToArray();
                return FitShipsFailure(failures, assembly.ItemId);
            }
            var normalizedName = CharacterShips.NormalizeName(fittingName);
            if (normalizedName is not null && await items.GetAsync(assembly.ItemId, call.Cancellation) is { } before
                && await items.SetCustomNameAsync(before, normalizedName, call.Cancellation) is { } renamed)
            {
                ShipNotifications.SendItemChange(call.Session,
                    new ItemChanged(renamed, before.LocationId, before.Flag, before.Quantity), DogmaRow);
            }
        }
        return PyNone.Instance;
    }

    private static PyValue FitShipsFailure(IEnumerable<(long TypeId, long Quantity)> failedToLoad, long? failedShipId) =>
        new PyList([
            new PyList([.. failedToLoad.Select(row => (PyValue)Py.Tuple(InventoryWire.Id(row.TypeId), InventoryWire.Id(row.Quantity)))]),
            failedShipId is { } shipId ? InventoryWire.Id(shipId) : PyNone.Instance,
        ]);

    private static int FitRank(long flag) => Slots.FamilyOfFlag((int)flag) switch
    {
        SlotFamily.Subsystem => 0,
        SlotFamily.Rig => 1,
        _ => 2,
    };

    [Method("StripFitting")]
    public async ValueTask<PyValue> StripFitting(ServiceCall call)
    {
        RequireMutableInventory(call);
        if (ContextOf(call) is not { Kind: Kind.Ship } context || call.Session.CharacterId is not { } character
            || StationOf(call.Session) is not { } station)
            return None;

        switch (await ships.StripFittingAsync(character, context.ItemId, station, call.Cancellation))
        {
            case ShipChanged changed:
                ShipNotifications.SendBatch(call.Session, character, [changed], DogmaRow, Py.FileTimeFromUnixMs(nowUnixMs()));
                break;
            case ShipRefused refused:
                throw ShipErrors.Of(refused, statics);
        }
        return None;
    }

    private async Task<PyValue?> TryDepotMoveAsync(ServiceCall call, Context context, long source, IReadOnlyList<long> ids,
        int? flag, long? quantity, bool bulk)
    {
        if (ships?.LockFittingDepotAsync is null || space is null || !space.IsInSpace(call.Session) ||
            call.Session.CharacterId is not { } pilot || call.Session.GetInt("shipid") is not { } ship ||
            context.Kind is not (Kind.Ship or Kind.Container) ||
            (context.ItemId != ship && source != ship) || source == space.SolarSystemOf(call.Session))
            return null;

        var ct = call.Cancellation;
        var fromShip = source == ship;
        var toShip = context.ItemId == ship;
        var autoFit = toShip && flag is null or 0 && (fromShip || call.Kwarg("flag") is not null);
        var refit = toShip && (flag == CharacterShips.DroneBayFlag || flag is { } slot && Slots.IsSlotFlag(slot));
        if (!fromShip)
        {
            // Ordinary loot goes through the space container provider.
            if ((!refit && !autoFit) || await items.GetAsync(source, ct) is not { } container)
                return null;
            await statics.EnsureTypesAsync([container.TypeId], ct);
            if (statics.Type(container.TypeId)?.GroupId != 1246) // SDE group: Mobile Depot
                return null;
        }
        if (!refit)
        {
            foreach (var item in await items.GetManyAsync(ids, ct))
            {
                if (item.LocationId != source || item.OwnerId != pilot) continue;
                if (fromShip && (Slots.IsSlotFlag(item.Flag) || item.Flag == CharacterShips.DroneBayFlag))
                    refit = true;
                if (autoFit)
                {
                    await statics.EnsureTypesAsync([item.TypeId], ct);
                    if (statics.Type(item.TypeId) is { } type && Slots.FamilyOfType(type) is not null)
                        refit = true;
                }
            }
        }
        if (!refit) return null;
        if (context.Kind == Kind.Ship && !toShip)
            throw MachoErrors.ThrowUserError("CannotLoadFittingInSpace");

        var outcomes = new List<ShipChanged>();
        try
        {
            foreach (var id in ids)
            {
                var outcome = await ships.MoveAsync(pilot, id, source, context.ItemId, flag, quantity, ct, depotRefit: true);
                if (outcome is ShipRefused refused) throw ShipErrors.Of(refused, statics);
                if (outcome is not ShipChanged changed) throw MachoErrors.ThrowUserError("CannotLoadFittingInSpace");
                outcomes.Add(changed);
            }
        }
        finally
        {
            if (outcomes.Count > 0)
            {
                ShipNotifications.SendBatch(call.Session, pilot, outcomes, DogmaRow, Py.FileTimeFromUnixMs(nowUnixMs()));
                await space.RefreshShipNameAsync(call.Session, ship, CancellationToken.None);
            }
        }
        return bulk ? PyBool.True : InventoryWire.Id(outcomes[0].ItemId);
    }

    [Method("FitFitting")]
    public async ValueTask<PyValue> FitFitting(ServiceCall call)
    {
        RequireMutableInventory(call);
        var itemEntries = call.Arg(2) switch
        {
            PyObjectEx
            {
                Kind: ObjectExKind.Ex1,
                Header: PyTuple
                {
                    Items: [PyToken { Value: "collections.defaultdict" },
                        PyTuple { Items: [PyToken { Value: "__builtin__.set" }] }]
                },
                List.Count: 0,
            } candidatesByType => candidatesByType.Dict,
            var value when IsMap(value) => Entries(value),
            _ => null,
        };
        if (itemEntries is null || !IsMap(call.Arg(4)) || !IsMap(call.Arg(5)))
            throw MachoErrors.ThrowUserError("INVENTORY_OPERATION_INVALID");
        var keyVal = Entries(call.Arg(4));
        var rawItems = 0;
        void AddRawItems(int count)
        {
            if (count > MaxFittingPayloadItems || rawItems > MaxFittingPayloadItems - count)
                throw MachoErrors.ThrowUserError("INVENTORY_BULK_LIMIT_EXCEEDED");
            rawItems += count;
        }

        AddRawItems(itemEntries.Count);
        foreach (var entry in itemEntries)
            AddRawItems(SequenceItems(entry.Value).Count);
        AddRawItems(keyVal.Count);
        foreach (var key in new[] { "modulesByFlag", "chargesByType", "dronesByType", "fightersByTypeID", "iceByType", "implantsByTypeID" })
            AddRawItems(Entries(Named(keyVal, key)).Count);
        AddRawItems(Entries(call.Arg(5)).Count);

        if (ContextOf(call) is not { Kind: Kind.Ship } context || call.Session.CharacterId is not { } character)
        {
            return new PyList([]);
        }
        var docked = StationOf(call.Session);
        var station = docked ?? context.ItemId;
        if (docked is null && (space is null || call.Session.GetInt("shipid") != context.ItemId ||
            !await space.HasDepotFittingAsync(call.Session, call.Cancellation)))
            throw MachoErrors.ThrowUserError("CannotLoadFittingInSpace");
        if (docked is not null && !await IsDockedShipContextAsync(call.Session, character, context.ItemId, call.Cancellation))
        {
            return new PyList([]);
        }
        var ship = await items.GetAsync(context.ItemId, call.Cancellation);
        if (ship is null || IdOf(call.Arg(1)) is not { } shipType || shipType != ship.TypeId)
        {
            throw MachoErrors.ThrowUserError("ShipTypeInFittingNotSameAsShip");
        }
        var source = docked is null ? ship.Id : IdOf(call.Arg(3)) ?? station;
        var fitRigs = call.Arg(6) is not PyBool { Value: false };
        var ct = call.Cancellation;
        var outcomes = new List<ShipChanged>();
        var placedModules = new List<(long ItemId, long Flag, long TypeId)>();

        // the hangar items of each type the fitting needs, in the order the client gave them
        var candidates = new Dictionary<long, List<long>>();
        foreach (var (key, value) in itemEntries)
        {
            if (IdOf(key) is not { } typeId || typeId <= 0)
            {
                continue;
            }
            var list = candidates.TryGetValue(typeId, out var existing) ? existing : candidates[typeId] = [];
            foreach (var itemId in SequenceItems(value))
            {
                if (IdOf(itemId) is { } id && id > 0 && !list.Contains(id))
                {
                    list.Add(id);
                }
            }
        }

        var modules = Pairs(Named(keyVal, "modulesByFlag"));
        modules = [.. modules.OrderBy(m => FitRank(m.Key)).ThenBy(m => m.Key)];
        var modularHull = (await types.GetAsync(ship.TypeId, ct))?.GroupId == StrategicCruisers.GroupId;
        var charges = Pairs(Named(keyVal, "chargesByType"));
        var drones = Pairs(Named(keyVal, "dronesByType"));
        var fighters = Pairs(Named(keyVal, "fightersByTypeID"));
        var ice = Pairs(Named(keyVal, "iceByType"));
        var implants = Pairs(Named(keyVal, "implantsByTypeID"));
        var cargo = Pairs(call.Arg(5));

        var missing = new SortedDictionary<long, long>();
        void Missing(long typeId, long quantity)
        {
            if (quantity > 0)
            {
                missing[typeId] = missing.GetValueOrDefault(typeId) + quantity;
            }
        }
        Dictionary<(long Flag, long TypeId), long>? holdCounts = null;
        async Task<(long Quantity, long ItemId)> PlaceAsync(long itemId, long typeId, long flag, long want,
            Func<ItemType, bool>? allowed, bool replaceOccupiedSlot = false)
        {
            if (await items.GetAsync(itemId, ct) is not { } item || item.TypeId != typeId || (docked is not null && item.LocationId != source) || item.OwnerId != character)
            {
                return (0, 0);
            }
            if (item.LocationId == ship.Id && item.Flag == flag && CharacterShips.IsShipHoldFlag(item.Flag))
                return (0, 0);
            if (allowed is not null && (await types.GetAsync((int)typeId, ct) is not { } itemType || !allowed(itemType)))
            {
                return (0, 0);
            }
            var quantity = item.Singleton ? 1 : Math.Min(want, item.Quantity);
            var outcome = await ships.MoveAsync(character, itemId, docked is null ? item.LocationId : source, context.ItemId,
                (int)flag, item.Singleton ? null : quantity, ct, replacementTypeId: replaceOccupiedSlot ? item.TypeId : null,
                depotRefit: docked is null);
            if (outcome is not ShipChanged changed)
            {
                return (0, 0);
            }
            outcomes.Add(changed);
            if (holdCounts is not null)
            {
                if (item.LocationId == ship.Id && CharacterShips.IsShipHoldFlag(item.Flag))
                    holdCounts[(item.Flag, typeId)] = holdCounts.GetValueOrDefault((item.Flag, typeId)) - quantity;
                if (CharacterShips.IsShipHoldFlag((int)flag))
                    holdCounts[(flag, typeId)] = holdCounts.GetValueOrDefault((flag, typeId)) + quantity;
            }
            return (quantity, changed.ItemId);
        }

        async Task ApplyModulesAsync(CharacterShips.DockedFitting? fitting, List<ShipChanged> changes)
        {
            var fitted = (fitting?.SlottedItems ?? await items.InLocationAsync(ship.Id, character, ct))
                .Select(i => ((long)i.Flag, (long)i.TypeId)).ToHashSet();
            var pending = modules;
            while (pending.Count > 0)
            {
                var deferred = new List<(long Key, long Value)>();
                foreach (var (flag, typeId) in pending)
                {
                    if (!fitRigs && Slots.FamilyOfFlag((int)flag) == SlotFamily.Rig)
                    {
                        continue;
                    }
                    if (fitted.Contains((flag, typeId)) ||
                        (Slots.FamilyOfFlag((int)flag) == SlotFamily.Rig && fitted.Any(item => item.Item1 == flag)))
                    {
                        continue;
                    }

                    var replaceOccupiedSlot = Slots.FamilyOfFlag((int)flag) switch
                    {
                        SlotFamily.High or SlotFamily.Medium or SlotFamily.Low => true,
                        SlotFamily.Subsystem => modularHull,
                        _ => false,
                    };
                    var placed = false;
                    if (candidates.TryGetValue(typeId, out var list))
                    {
                        foreach (var itemId in list.ToList())
                        {
                            long placedItemId;
                            if (fitting is null)
                            {
                                var placement = await PlaceAsync(itemId, typeId, flag, 1, null, replaceOccupiedSlot);
                                if (placement.Quantity != 1)
                                    continue;
                                placedItemId = placement.ItemId;
                                var remainder = await items.GetAsync(itemId, ct);
                                if (remainder is null || remainder.TypeId != typeId || remainder.OwnerId != character
                                    || (docked is not null && remainder.LocationId != source) || remainder.Singleton || remainder.Quantity <= 0)
                                    list.Remove(itemId);
                            }
                            else
                            {
                                if (await fitting.MoveAsync(itemId, source, ship.Id, (int)flag, 1, typeId, replaceOccupiedSlot) is not ShipChanged changed)
                                    continue;
                                changes.Add(changed);
                                placedItemId = changed.ItemId;
                                if (placedItemId == itemId)
                                    list.Remove(itemId);
                            }
                            if (replaceOccupiedSlot)
                                fitted.RemoveWhere(entry => entry.Item1 == flag);
                            fitted.Add((flag, typeId));
                            placedModules.Add((placedItemId, flag, typeId));
                            placed = true;
                            break;
                        }
                    }
                    if (!placed)
                    {
                        deferred.Add((flag, typeId));
                    }
                }

                if (deferred.Count == pending.Count)
                {
                    foreach (var (_, typeId) in deferred)
                        Missing(typeId, 1);
                    break;
                }

                pending = deferred;
            }

            foreach (var (itemId, flag, typeId) in placedModules.OrderBy(m => m.Flag))
            {
                if (Slots.FamilyOfFlag((int)flag) is SlotFamily.Rig or SlotFamily.Subsystem)
                {
                    continue;
                }
                await statics.EnsureTypesAsync([(int)typeId], ct);
                if (statics.Type((int)typeId)?.EffectIds.Contains(BuiltInEffects.Online) != true)
                {
                    continue;
                }
                var online = fitting is null
                    ? await ships.SetOnlineAsync(character, context.ItemId, itemId, true, ct)
                    : await fitting.OnlineAsync(itemId);
                if (online is ShipChanged switched)
                {
                    changes.Add(switched);
                }
            }
        }

        // the bay legs, in the reference's order: cargo (rigs that were not fitted), drones, ice, implants, fighters, charges
        async Task LegAsync(IEnumerable<(long TypeId, long Quantity)> wanted, long flag, Func<ItemType, bool>? allowed)
        {
            foreach (var (typeId, quantity) in wanted)
            {
                if (holdCounts is null)
                {
                    holdCounts = new();
                    foreach (var aboard in await items.InLocationAsync(ship.Id, character, ct))
                    {
                        if (!CharacterShips.IsShipHoldFlag(aboard.Flag))
                            continue;
                        var key = ((long)aboard.Flag, (long)aboard.TypeId);
                        holdCounts[key] = holdCounts.GetValueOrDefault(key) + aboard.Quantity;
                    }
                }
                var existing = holdCounts.GetValueOrDefault((flag, typeId));
                var remaining = Math.Max(0, quantity - existing);
                if (candidates.TryGetValue(typeId, out var list))
                {
                    foreach (var itemId in list.ToList())
                    {
                        if (remaining <= 0)
                        {
                            break;
                        }
                        remaining -= (await PlaceAsync(itemId, typeId, flag, remaining, allowed)).Quantity;
                    }
                }
                Missing(typeId, remaining);
            }
        }

        try
        {
            if (modules.Count > 0)
            {
                var dockedChanges = new List<ShipChanged>();
                if (docked is not null && modules.All(slot => Slots.IsSlotFlag((int)slot.Key))
                    && await ships.WithDockedFittingAsync(character, ship.Id, station,
                        fitting => ApplyModulesAsync(fitting, dockedChanges), ct))
                    outcomes.AddRange(dockedChanges);
                else
                    await ApplyModulesAsync(null, outcomes);
            }

            await LegAsync(cargo, CharacterShips.CargoFlag, null);
            await LegAsync(drones, CharacterShips.DroneBayFlag, null);
            await LegAsync(ice, CharacterShips.CargoFlag, t => t.GroupId == IceProductGroup);
            await LegAsync(implants, CharacterShips.CargoFlag, t => t.CategoryId == ImplantCategory);
            await LegAsync(fighters, CharacterShips.FighterBayFlag, null);
            await LegAsync(charges, CharacterShips.CargoFlag, null);
        }
        finally
        {
            ShipNotifications.SendBatch(call.Session, character, outcomes, DogmaRow, Py.FileTimeFromUnixMs(nowUnixMs()));
        }
        if (docked is null && outcomes.Count > 0)
            await space!.RefreshShipNameAsync(call.Session, ship.Id, ct);
        return new PyList([.. missing.Select(pair => (PyValue)Py.Tuple(new PyInt(pair.Key), new PyInt(pair.Value)))]);
    }

    /// <summary>The entries of a dict, or of a KeyVal whose state is one (the client's <c>KeyVal</c> arguments).</summary>
    private static IReadOnlyList<KeyValuePair<PyValue, PyValue>> Entries(PyValue value) => value switch
    {
        PyObject { Args: PyDict dict } => dict.Entries,
        PyDict dict => dict.Entries,
        _ => [],
    };

    private static bool IsMap(PyValue value) => value is PyDict or PyObject { Args: PyDict };

    private static IReadOnlyList<PyValue> SequenceItems(PyValue value) => value switch
    {
        PyList list => list.Items,
        PyTuple tuple => tuple.Items,
        PyObjectEx
        {
            Kind: ObjectExKind.Ex1,
            Header: PyTuple { Items: [PyToken { Value: "__builtin__.set" }, PyTuple { Items: [PyList setItems] }] },
            List.Count: 0,
            Dict.Count: 0,
        } => setItems.Items,
        _ => [value],
    };

    /// <summary>The value of a named entry of a KeyVal, or an empty dict when there is none.</summary>
    private static PyValue Named(IReadOnlyList<KeyValuePair<PyValue, PyValue>> keyVal, string name) =>
        keyVal.FirstOrDefault(e => JsSemantics.StringValue(e.Key) == name).Value ?? PyNone.Instance;

    /// <summary>The integer pairs of a dict (typeID or flag to a number), in the order given.</summary>
    private static List<(long Key, long Value)> Pairs(PyValue value) =>
        [.. Entries(value).Select(e => (IdOf(e.Key), IdOf(e.Value))).Where(p => p.Item1 is > 0 && p.Item2 is > 0).Select(p => (p.Item1!.Value, p.Item2!.Value))];
}
