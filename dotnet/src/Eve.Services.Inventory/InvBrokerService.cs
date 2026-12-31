using System.Collections.Concurrent;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Universe;

namespace Eve.Services.Inventory;

public sealed record ControlledStructureInventory(Item Structure, IReadOnlyList<Item> Contents);

public sealed record DockableAssetLocation(long Id, long SolarSystemId, int TypeId);

[Service("invbroker")]
public sealed partial class InvBrokerService(
    PgItemStore items, ItemTypeCatalog types, StationCatalog stations, CharacterShips ships, DogmaStatic statics, Func<long> nowUnixMs, ISpaceContainers? space = null, ISpaceDroneBays? droneBays = null, CorporationHangarAccess? corporationHangarAccess = null, IReadOnlyList<Eve.Services.ICharacterEntryHook>? entryHooks = null,
    Func<ClientSession, long, CancellationToken, ValueTask<ControlledStructureInventory?>>? controlledStructureInventory = null,
            Func<IReadOnlyCollection<long>, CancellationToken, Task<IReadOnlyDictionary<long, double>>>? crystalDamage = null,
            Func<long, CancellationToken, ValueTask<DockableAssetLocation?>>? dockableAssetLocation = null,
    Func<long, long, int?, long, CancellationToken, Task<IReadOnlyList<ItemChanged>>>? stackAll = null,
    Func<long, long, CancellationToken, ValueTask<bool>>? hasCorporationOffice = null,
    Func<long, long, CancellationToken, ValueTask<bool>>? capsuleerDeliveriesAccess = null,
    CharacterSessions? characterSessions = null,
    Func<long, long, CancellationToken, ValueTask<NpcCorporationOffice?>>? readNpcCorporationOffice = null) : IBoundObjectReleaseHandler, IContractInventoryReader, IShipInventoryBinding
{
    public Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, long, long, long, int, CancellationToken, Task<bool>>? LockCorporationHangarTakeAsync { get; init; }
    public Func<ClientSession, long, int, IReadOnlyList<long>, long, long?, CancellationToken, Task<(bool Handled, bool Accepted, long ChargeItemId)>>?
        TopUpFittedChargeInSpaceAsync { get; set; }

    /// <summary>The container the client asks for to get the hangar of the station it is docked at.</summary>
    public const int ContainerHangar = 10004;
    public const int ContainerCorpMarket = 10012;
    public const int ContainerStructure = 10014;
    public const int ContainerCapsuleerDeliveries = 10015;

    private const int ShipCategory = 6;

    /// <summary>The category of characters: the one row the reference gives a custom info.</summary>
    private const int PlayerCategory = 1;

    private const int MaxGetItemsIds = 500;

    /// <summary>The volume that holds what a station keeps for one character, when the hangar is asked how much it holds of a flag the reference gives no ship to.</summary>
    private const double HangarCapacity = 1_000_000;

    private const double BareCargoCapacity = 5000;

    private enum Kind
    {
        /// <summary>The character's hangar in its station (also what the station's own inventory shows).</summary>
        Hangar,

        CorporationOffice,

        PlasticWrap,
        AssetSafetyWrap,

        CustomsOffice,
        OrbitalMaterialBay,

        /// <summary>The current corporation's one-way Capsuleer Deliveries inventory.</summary>
        CapsuleerDeliveries,

        /// <summary>A ship in the hangar, or the ship the character flies in space: its fitted modules and its cargo.</summary>
        Ship,

        SharedShip,

        /// <summary>The solar system the character flies in: what the client binds first to reach the inventory of its ship or of a can beside it. It holds nothing itself.</summary>
        Space,

        /// <summary>A can or a wreck in space beside the ship.</summary>
        Container,

        /// <summary>The current pilot's structure inventory; Quantum Core installation has its own access check.</summary>
        Structure,

        /// <summary>All personal assets for the bound character's global assets window.</summary>
        GlobalAssets,

        /// <summary>The selected character's learned skills, primed by godma as a location.</summary>
        Character,
    }

    /// <summary>What a bound inventory is: which kind, whose item it is, and the session that opened it.</summary>
    private sealed record Context(Kind Kind, long ItemId, long SessionId, long FlagId = 0)
    {
        public ConcurrentDictionary<int,byte> CorporationHangarFlags { get; } = new();
        public Item? SpaceContainerAtBind { get; init; }
        public NpcCorporationOffice? Office { get; init; }
    }

    private readonly ConcurrentDictionary<string, Context> _bound = new(StringComparer.Ordinal);

    private static PyValue None => PyNone.Instance;

    /// <summary>The station the session is docked at.</summary>
    private static long? StationOf(ClientSession session) => session.DockedLocationId;
    private static long? DockedLocationOf(ClientSession session) => StationOf(session) ?? session.GetInt("structureid");

    public void OnBoundObjectReleased(string oid, ClientSession? session) => _bound.TryRemove(oid, out _);

    public bool IsShipInventory(string oid, ClientSession session, long shipId) =>
        _bound.TryGetValue(oid, out var context) && context.Kind == Kind.Ship
        && context.SessionId == session.SessionId && context.ItemId == shipId;

    public bool IsSolarSystemInventory(string oid, ClientSession session, long solarSystemId) =>
        _bound.TryGetValue(oid, out var context) && context.Kind == Kind.Space
        && context.SessionId == session.SessionId && context.ItemId == solarSystemId;

    /// <summary>Tell online members who listed an authorized division that its rows changed.</summary>
    public async Task NotifyCorporationHangarObserversAsync(IReadOnlyList<ItemChanged> changes, ClientSession? actorSession)
    {
        if (characterSessions is null || !changes.Any(change =>
            ItemFlags.IsCorporationHangar(change.After.Flag) || ItemFlags.IsCorporationHangar(change.PreviousFlag))) return;
        foreach (var observer in characterSessions.All())
        {
            if (observer.CharacterId is not { } observerCharacter || ReferenceEquals(observer,actorSession)) continue;
            var stationId=StationOf(observer);
            var corporationId=observer.CorporationId;
            if (stationId is null || corporationId<=0) continue;
            var contexts = _bound.Values.Where(context => context.SessionId == observer.SessionId
                && context.CorporationHangarFlags.Count > 0
                && (context is { Kind: Kind.Hangar } && context.ItemId == stationId
                    || context.Office?.StationId == stationId)).ToArray();
            if (contexts.Length==0) continue;
            try
            {
                var office = await OfficeAtAsync(observer, CancellationToken.None);
                if (office is null && (hasCorporationOffice is null
                    || !await hasCorporationOffice(corporationId, stationId.Value, CancellationToken.None)))
                    contexts = contexts.Where(context => context.FlagId == ItemFlags.CorpDeliveries).ToArray();
                contexts = contexts.Where(context => context.Office is null || context.Office == office).ToArray();
                var seen=new HashSet<long>();
                foreach (var change in changes)
                {
                    if (!seen.Add(change.After.Id)) continue;
                    var previousOwner=change.PreviousOwnerId ?? change.After.OwnerId;
                    bool Observes(long locationId, int flag) => (locationId == stationId || office?.Matches(locationId) == true)
                        && contexts.Any(context => (context.Office is not null || locationId == stationId)
                            && context.CorporationHangarFlags.ContainsKey(flag));
                    var previousVisible = previousOwner == corporationId && ItemFlags.IsCorporationHangar(change.PreviousFlag)
                        && Observes(change.PreviousLocationId, change.PreviousFlag);
                    var currentVisible = change.After.OwnerId == corporationId && ItemFlags.IsCorporationHangar(change.After.Flag)
                        && Observes(change.After.LocationId, change.After.Flag);
                    if (!previousVisible && !currentVisible) continue;
                    var previousAllowed = previousVisible;
                    var currentAllowed = currentVisible;
                    if (previousAllowed)
                        previousAllowed=await CorporationAccessAsync(observerCharacter,corporationId,stationId.Value,
                            change.PreviousFlag,CorporationHangarOperation.Query,CancellationToken.None);
                    if (currentAllowed)
                        currentAllowed=await CorporationAccessAsync(observerCharacter,corporationId,stationId.Value,
                            change.After.Flag,CorporationHangarOperation.Query,CancellationToken.None);
                    if (!previousAllowed && !currentAllowed) continue;
                    ItemChanged projected;
                    if (previousAllowed && currentAllowed)
                        projected=change;
                    else if (previousAllowed)
                    {
                        var removed=change.After with
                        {
                            OwnerId=previousOwner,LocationId=CharacterShips.JunkLocation,
                            Flag=change.PreviousFlag,Quantity=change.PreviousQuantity,
                        };
                        projected=new(removed,change.PreviousLocationId,change.PreviousFlag,change.PreviousQuantity,previousOwner);
                    }
                    else
                        projected=new(change.After,0,change.After.Flag,0,change.After.OwnerId);
                    if (office is not null && contexts.Any(context => context.Office == office &&
                        (previousAllowed && context.CorporationHangarFlags.ContainsKey(change.PreviousFlag)
                            || currentAllowed && context.CorporationHangarFlags.ContainsKey(change.After.Flag))))
                        projected = ProjectOfficeChange(projected, office);
                    ShipNotifications.SendItemChange(observer, projected, DogmaRow);
                }
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"eve-host: corporation hangar inventory notification failed for {observerCharacter}: {error.Message}");
            }
        }
    }

    /// <summary>The planetary customs offices (set by the host when the planets are running).</summary>
    public ICustomsOffices? Customs { get; set; }

    private PyValue Bind(Context context, ClientSession session)
    {
        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        _bound[oid] = context with { SessionId = session.SessionId };
        session.Closed += () => _bound.TryRemove(oid, out _); // an inventory does not outlive the connection that opened it
        return new PySubStruct(new PySubStream(Py.Tuple(new PyStr(oid), new PyLong(Py.FileTimeFromUnixMs(nowUnixMs())))));
    }

    /// <summary>The bound inventory the call is addressed to, when this session opened it.</summary>
    private Context? ContextOf(ServiceCall call) =>
        call.BoundObjectId is { } oid && _bound.TryGetValue(oid, out var context) && context.SessionId == call.Session.SessionId ? context : null;

    private async ValueTask<ControlledStructureInventory?> ControlledStructureAsync(
        ClientSession session, long structureId, CancellationToken cancellationToken)
    {
        if (controlledStructureInventory is null || structureId <= 0 || session.CharacterId is null
            || session.GetInt("shipid") != structureId || session.GetInt("structureid") != structureId)
            return null;
        var view = await controlledStructureInventory(session, structureId, cancellationToken);
        if (view is null || view.Structure.Id != structureId || view.Structure.OwnerId <= 0
            || statics.CategoryId("Structure") is not { } category
            || statics.Type(view.Structure.TypeId)?.CategoryId != category
            || view.Contents.Any(item => item.LocationId != structureId))
            return null;
        return view;
    }

    private async ValueTask<DockableAssetLocation?> GlobalAssetStructureAsync(
        long locationId, CancellationToken cancellationToken)
    {
        if (dockableAssetLocation is null || locationId <= 0)
            return null;
        var location = await dockableAssetLocation(locationId, cancellationToken);
        if (location is null || location.Id != locationId || location.SolarSystemId <= 0 || location.TypeId <= 0 ||
            statics.CategoryId("Structure") is not { } category)
            return null;
        await statics.EnsureTypesAsync([location.TypeId], cancellationToken);
        return statics.Type(location.TypeId)?.CategoryId == category ? location : null;
    }

    private void RequireMutableInventory(ServiceCall call, bool allowStructure = false)
    {
        space?.RequirePublicMoveSettled(call.Session);
        if (ContextOf(call)?.Kind == Kind.Character)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("The character skill inventory is read-only.")));
        if (!allowStructure && ContextOf(call)?.Kind == Kind.Structure)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("The controlled structure inventory is read-only.")));
        if (ContextOf(call)?.Kind == Kind.AssetSafetyWrap)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        if (ContextOf(call)?.Kind == Kind.CapsuleerDeliveries)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Capsuleer Deliveries does not accept items.")));
    }

    private async Task<PyValue> StructureCapacityAsync(
        ControlledStructureInventory view, int? flag, CancellationToken cancellationToken)
    {
        await statics.EnsureTypesAsync([view.Structure.TypeId, .. view.Contents.Select(item => item.TypeId)], cancellationToken);

        var capacityAttribute = statics.AttributeId("capacity");
        var capacity = capacityAttribute is { } attribute && statics.Type(view.Structure.TypeId) is { } hull
            && hull.Attributes.TryGetValue(attribute, out var value) ? value : HangarCapacity;
        if (flag == ItemFlags.StructureFuel)
            capacity = HangarCapacity;
        else if (flag == CharacterShips.FighterBayFlag)
            capacity = CharacterShips.StructureFighterBayCapacity(statics, view.Structure.TypeId);
        else if (flag is { } slot && Eve.Fitting.Slots.IsSlotFlag(slot))
        {
            var module = view.Contents.FirstOrDefault(item => item.Flag == slot
                && statics.Type(item.TypeId)?.CategoryId != statics.CategoryId("Charge"));
            capacity = module is not null && capacityAttribute is { } moduleCapacity
                ? statics.Type(module.TypeId)?.Attributes.GetValueOrDefault(moduleCapacity) ?? 0 : 0;
        }
        var used = await ships.VolumeOfAsync(view.Contents.Where(item => flag is null || item.Flag == flag), cancellationToken);
        return KeyVal(capacity, used);
    }

    private async Task<IReadOnlyList<ItemRow>> RowsAsync(IEnumerable<Item> list, CancellationToken cancellationToken)
    {
        var all = list.ToList();
        var known = await types.GetAsync(all.Select(i => i.TypeId), cancellationToken);
        return [.. all.Where(i => known.ContainsKey(i.TypeId)).Select(i => Row(i, known[i.TypeId]))];
    }

    public Func<int, bool>? IsVoidSpaceKey { get; set; }

    // OfferActivateVoidSpaceKey checks the inventory row's group, even for expired event keys.
    private int InventoryGroup(int typeId, int groupId) =>
        groupId == 4776 && IsVoidSpaceKey?.Invoke(typeId) == true ? 4743 : groupId;

    private ItemRow Row(Item item, ItemType type) =>
        new(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.QuantityForClient(),
            InventoryGroup(item.TypeId, type.GroupId), type.CategoryId);

    private ValueTask<bool> CorporationAccessAsync(
        long characterId, long corporationId, long stationId, int flag,
        CorporationHangarOperation operation, CancellationToken cancellationToken) =>
        corporationHangarAccess is { } authorize
            ? authorize(characterId, corporationId, stationId, flag, operation, cancellationToken)
            : ValueTask.FromResult(false);

    private async Task SubscribeCorporationHangarFlagsAsync(Context context,ClientSession session,IEnumerable<int> flags,
        CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId) return;
        var corporationId=session.CorporationId;
        if (corporationId<=0 || corporationId==characterId) return;
        var deliveries = context.FlagId == ItemFlags.CorpDeliveries;
        if (!deliveries && (hasCorporationOffice is null ||
            !await hasCorporationOffice(corporationId,context.ItemId,cancellationToken))) return;
        foreach (var flag in flags.Distinct())
            if ((!deliveries || flag == ItemFlags.CorpDeliveries) && ItemFlags.IsCorporationHangar(flag) &&
                await CorporationAccessAsync(characterId,corporationId,context.ItemId,flag,
                    CorporationHangarOperation.Query,cancellationToken))
                context.CorporationHangarFlags.TryAdd(flag,0);
    }

    private ValueTask<bool> CapsuleerDeliveriesAccessAsync(
        long characterId, long corporationId, CancellationToken cancellationToken) =>
        capsuleerDeliveriesAccess is { } authorize
            ? authorize(characterId, corporationId, cancellationToken)
            : ValueTask.FromResult(false);

    private async Task<(long StationId, int DivisionFlag)?> CorporationDivisionOfItemAsync(
        ClientSession session, Item item, long corporationId, CancellationToken cancellationToken)
    {
        if (item.OwnerId != corporationId)
            return null;
        if (ItemFlags.IsCorporationHangar(item.Flag) &&
            (stations.Get(item.LocationId) is not null || session.GetInt("structureid") == item.LocationId))
            return (item.LocationId, item.Flag);

        var location = item.LocationId;
        var seen = new HashSet<long>();
        for (var depth = 0; depth < 32 && location > 0 && seen.Add(location); depth++)
        {
            if (await items.GetAsync(location, cancellationToken) is not { OwnerId: var owner, LocationId: var parentLocation, Flag: var flag } parent
                || owner != corporationId)
                return null;
            if (ItemFlags.IsCorporationHangar(flag) &&
                (stations.Get(parentLocation) is not null || session.GetInt("structureid") == parentLocation))
                return (parentLocation, flag);
            location = parentLocation;
        }
        return null;
    }

    private async ValueTask<bool> CanAccessCorporationItemAsync(
        ClientSession session, Item item, CorporationHangarOperation operation, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character)
            return false;
        var corporationId = session.CorporationId;
        if (corporationId <= 0 || corporationId != item.OwnerId)
            return false;
        if (item.Flag == ItemFlags.CapsuleerDeliveries)
        {
            return operation is CorporationHangarOperation.Query or CorporationHangarOperation.Take
                && DockedLocationOf(session) == item.LocationId
                && await CapsuleerDeliveriesAccessAsync(character, corporationId, cancellationToken);
        }
        var division = await CorporationDivisionOfItemAsync(session, item, corporationId, cancellationToken);
        return division is { } location
            && await CorporationAccessAsync(character, corporationId, location.StationId, location.DivisionFlag, operation, cancellationToken);
    }

    private async Task<IReadOnlyList<Item>> StationItemsAsync(
        ClientSession session, long characterId, long stationId, CancellationToken cancellationToken, bool includeDeliveries = false)
    {
        var visible = new List<Item>(await items.InLocationAsync(stationId, characterId, cancellationToken));
        var corporationId = session.CorporationId;
        if (corporationId <= 0 || corporationId == characterId || corporationHangarAccess is null)
            return visible;

        var divisions = (await items.InLocationAsync(stationId, corporationId, cancellationToken))
            .Where(item => ItemFlags.IsCorporationHangar(item.Flag) || includeDeliveries && item.Flag == ItemFlags.CorpDeliveries)
            .GroupBy(item => item.Flag);
        foreach (var division in divisions)
        {
            if (division.Key == ItemFlags.CorpDeliveries || await CorporationAccessAsync(characterId, corporationId, stationId, division.Key,
                    CorporationHangarOperation.Query, cancellationToken))
                visible.AddRange(division);
        }
        return visible;
    }

    private async Task<IReadOnlyList<ItemRow>> HangarAsync(ClientSession session, long locationId, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character
            || StationOf(session) != locationId && session.GetInt("structureid") != locationId)
            return [];
        var contents = stations.Get(locationId) is not null
            ? await StationItemsAsync(session, character, locationId, cancellationToken)
            : await items.InLocationAsync(locationId, character, cancellationToken);
        var corporation = session.CorporationId;
        if (AssetSafety is { } safety && corporation > 0 && corporation != character)
        {
            var delivered = (await items.InLocationAsync(locationId, corporation, cancellationToken))
                .Where(item => item.Flag == ItemFlags.AssetSafety).ToArray();
            if (delivered.Length > 0 && await safety.CanOpenAsync(session, delivered[0], cancellationToken))
                contents = [.. contents, .. delivered];
        }
        return await RowsAsync(contents, cancellationToken);
    }

    public Func<long, long, CancellationToken, Task<bool>>? CanDockForContractsAsync { get; set; }
    public Func<long, long, long, CancellationToken, ValueTask>? OpenContractPackageAsync { get; set; }

    public async ValueTask<bool> CanCreateRemoteContractAsync(long stationId, long characterId, long corporationId,
        int? takeDivision, CancellationToken cancellationToken) =>
        (stations.Get(stationId) is not null || CanDockForContractsAsync is { } canDock &&
            await canDock(characterId, stationId, cancellationToken)) && (takeDivision is not { } flag ||
            await CorporationAccessAsync(characterId, corporationId, stationId, flag, CorporationHangarOperation.Take, cancellationToken));

    private async ValueTask<bool> IsContractLocationAsync(ClientSession session, long stationId, long characterId, CancellationToken token) =>
        stationId > 0 && (StationOf(session) == stationId ||
            await CanCreateRemoteContractAsync(stationId, characterId, 0, null, token));

    public async ValueTask<IReadOnlyList<ItemRow>> GetContractDockableItemsAsync(
        ClientSession session, long stationId, bool forCorporation, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character || !await IsContractLocationAsync(session, stationId, character, cancellationToken))
            return [];
        var ownerId = forCorporation ? session.CorporationId : character;
        if (ownerId <= 0)
            return [];
        if (forCorporation && readNpcCorporationOffice is not null &&
            await readNpcCorporationOffice(ownerId, stationId, cancellationToken) is { } office)
        {
            var visible = new List<Item>();
            foreach (var division in (await OfficeItemsAsync(office, cancellationToken)).GroupBy(item => item.Flag))
                if (ItemFlags.IsCorporationHangar(division.Key) && await CorporationAccessAsync(character, ownerId,
                    stationId, division.Key, CorporationHangarOperation.Query, cancellationToken))
                    visible.AddRange(division);
            if (await CorporationAccessAsync(character, ownerId, stationId, ItemFlags.CorpDeliveries,
                CorporationHangarOperation.Query, cancellationToken))
                visible.AddRange((await items.InLocationAsync(stationId, ownerId, cancellationToken))
                    .Where(item => item.Flag == ItemFlags.CorpDeliveries));
            return await RowsAsync(visible.Where(item => !statics.IsAcademyType(item.TypeId)).OrderBy(item => item.Id), cancellationToken);
        }
        var canQueryDeliveries = forCorporation && await CorporationAccessAsync(character, ownerId, stationId,
            ItemFlags.CorpDeliveries, CorporationHangarOperation.Query, cancellationToken);
        var itemsAtStation = forCorporation
            ? await StationItemsAsync(session, character, stationId, cancellationToken, canQueryDeliveries)
            : await items.InLocationAsync(stationId, character, cancellationToken);
        return await RowsAsync(itemsAtStation
            .Where(item => !statics.IsAcademyType(item.TypeId) && item.OwnerId == ownerId && (forCorporation
                ? ItemFlags.IsCorporationHangar(item.Flag) || canQueryDeliveries && item.Flag == ItemFlags.CorpDeliveries
                : item.Flag == 4))
            .OrderBy(item => item.Id), cancellationToken);
    }

    public async ValueTask<IReadOnlyList<ItemRow>> GetContractContainerItemsAsync(
        ClientSession session, long stationId, long containerId, bool forCorporation, int flagId,
        CancellationToken cancellationToken)
    {
        if (containerId <= 0 || session.CharacterId is not { } character
            || !await IsContractLocationAsync(session, stationId, character, cancellationToken))
            return [];
        var ownerId = forCorporation ? session.CorporationId : character;
        if (ownerId <= 0 || await items.GetAsync(containerId, cancellationToken) is not { } container
            || container.OwnerId != ownerId)
            return [];
        if (container.LocationId != stationId && (!forCorporation || readNpcCorporationOffice is null ||
            await readNpcCorporationOffice(ownerId, stationId, cancellationToken) is not { } office || !office.Contains(container.LocationId)))
            return [];

        if (forCorporation)
        {
            var flagAllowed = ItemFlags.IsCorporationHangar(container.Flag) || container.Flag is ItemFlags.Hangar or ItemFlags.CorpDeliveries;
            var selectedFlagAllowed = flagId <= 0 || ItemFlags.IsCorporationHangar(flagId) || flagId is ItemFlags.Hangar or ItemFlags.CorpDeliveries;
            var sameDivision = flagId <= 0 || container.Flag == flagId
                || container.Flag == 4 && flagId == 115 || container.Flag == 115 && flagId == 4;
            if (!flagAllowed || !selectedFlagAllowed || !sameDivision
                || !(container.LocationId == stationId && container.Flag != ItemFlags.CorpDeliveries
                    ? await CanAccessCorporationItemAsync(session, container, CorporationHangarOperation.Query, cancellationToken)
                    : await CorporationAccessAsync(character, ownerId, stationId, container.Flag, CorporationHangarOperation.Query, cancellationToken)))
                return [];
        }
        else if (container.Flag != 4)
        {
            return [];
        }

        var contents = await items.InContainerAsync(containerId, cancellationToken);
        return await RowsAsync(contents.Where(item => item.OwnerId == ownerId).OrderBy(item => item.Id), cancellationToken);
    }

    /// <summary>Capsuleer Deliveries at the current docked location, after checking corporation role access.</summary>
    private async Task<IReadOnlyList<ItemRow>> CapsuleerDeliveriesContentsAsync(
        ClientSession session, long locationId, CancellationToken cancellationToken)
    {
        var corporationId = session.CorporationId;
        if (session.CharacterId is not { } characterId
            || corporationId <= 0
            || DockedLocationOf(session) != locationId
            || !await CapsuleerDeliveriesAccessAsync(characterId, corporationId, cancellationToken))
            return [];

        var delivered = await items.InLocationAsync(locationId, corporationId, cancellationToken);
        return await RowsAsync(delivered.Where(item => item.Flag == ItemFlags.CapsuleerDeliveries), cancellationToken);
    }

    private const int MobileDepotGroup = 1246;
    private const int MobileTractorUnitGroup = 1250;

    private async Task<IReadOnlyList<ItemRow>> HangarOrStructureContentsAsync(Context context, ClientSession session,
        ControlledStructureInventory? controlled, CancellationToken cancellationToken)
    {
        if (context is { Kind: Kind.Hangar, FlagId: ItemFlags.CorpDeliveries })
        {
            var corporation = session.CorporationId;
            if (session.CharacterId is not { } member || corporation <= 0
                || DockedLocationOf(session) != context.ItemId
                || !await CorporationAccessAsync(member, corporation, context.ItemId, ItemFlags.CorpDeliveries,
                    CorporationHangarOperation.Query, cancellationToken))
                return [];
            var deliveries = await items.InLocationAsync(context.ItemId, corporation, cancellationToken);
            return await RowsAsync(deliveries.Where(item => item.Flag == ItemFlags.CorpDeliveries), cancellationToken);
        }

        if (controlled is not null)
        {
            var visible = controlled.Contents.Where(item => item.OwnerId == controlled.Structure.OwnerId
                && item.Flag != ItemFlags.CapsuleerDeliveries);
            var rows = await RowsAsync(visible, cancellationToken);
            return context.Kind == Kind.Hangar && DockedLocationOf(session) == context.ItemId
                ? [.. rows, .. await CapsuleerDeliveriesContentsAsync(session, context.ItemId, cancellationToken)]
                : rows;
        }
        if (context.Kind == Kind.Structure)
            return [];

        var hangarRows = await HangarAsync(session, context.ItemId, cancellationToken);
        if (session.GetInt("structureid") != context.ItemId || DockedLocationOf(session) != context.ItemId)
            return hangarRows;
        return [
            .. hangarRows.Where(row => row.Flag != ItemFlags.CapsuleerDeliveries),
            .. await RowsAsync(await StructureBayContentsAsync(session, context.ItemId, cancellationToken), cancellationToken),
            .. await CapsuleerDeliveriesContentsAsync(session, context.ItemId, cancellationToken),
        ];
    }

    /// <summary>What is in the bound inventory: the hangar's ships, a ship's fitted modules and cargo, or what a can or a wreck holds.</summary>
    private async Task<IReadOnlyList<ItemRow>> ContentsAsync(Context context, ClientSession session,
        CancellationToken cancellationToken, IReadOnlyList<Item>? ownedAssets = null)
    {
        if (context.Kind == Kind.SharedShip)
            return space is not null && await space.OpenSharedShipBaysAsync(session, context.ItemId, cancellationToken) is { } bays
                ? await RowsAsync((await items.InContainerAsync(context.ItemId, cancellationToken))
                    .Where(item => item.Flag switch
                    {
                        CharacterShips.FleetHangarFlag => bays.FleetHangar,
                        CharacterShips.ShipMaintenanceBayFlag => bays.MaintenanceBay,
                        _ => false,
                    }), cancellationToken)
                : [];
        if (context.Kind == Kind.CorporationOffice)
            return await OfficeContentsAsync(context, session, cancellationToken);
        if (context.Kind is Kind.Structure or Kind.Hangar)
        {
            var controlled = context is { Kind: Kind.Hangar, FlagId: ItemFlags.CorpDeliveries }
                ? null : await ControlledStructureAsync(session, context.ItemId, cancellationToken);
            return await HangarOrStructureContentsAsync(context, session, controlled, cancellationToken);
        }
        if (context.Kind == Kind.CapsuleerDeliveries)
            return await CapsuleerDeliveriesContentsAsync(session, context.ItemId, cancellationToken);
        if (context.Kind == Kind.AssetSafetyWrap)
        {
            if (AssetSafety is not { } safety || await FindSafetyWrapAsync(context.ItemId, cancellationToken) is not { } wrap
                || DockedLocationOf(session) != wrap.LocationId || !await safety.CanOpenAsync(session, wrap, cancellationToken))
                return [];
            await RequireSecureVisibilityAsync(session, context.ItemId, cancellationToken);
            return await RowsAsync((await items.InContainerAsync(context.ItemId, cancellationToken))
                .Where(item => item.OwnerId == wrap.OwnerId), cancellationToken);
        }

        if (context.Kind == Kind.Space || session.CharacterId is not { } character)
            return [];
        if (context.Kind == Kind.GlobalAssets)
        {
            if (context.ItemId != character)
                return [];
            return await RowsAsync(ownedAssets ?? await VisibleOwnedItemsAsync(session, character, cancellationToken), cancellationToken);
        }
        if (context.Kind == Kind.Character)
        {
            if (context.ItemId != character ||
                await ships.ReadPilotInventoryAsync(character, includeSkills: true, cancellationToken) is not { } pilot)
                return [];
            return await RowsAsync(pilot.Skills.Select(skill => new Item(
                ShipSnapshot.SkillItemId(character, skill.TypeId), skill.TypeId, character, character,
                ShipSnapshot.SkillFlag, 1, true, null)), cancellationToken);
        }
        if (context.Kind == Kind.CustomsOffice)
            return space is not null && await space.OpenAsync(session, context.ItemId, cancellationToken) is not null
                ? await RowsAsync(await CustomsContentsAsync(context.ItemId, character, cancellationToken), cancellationToken)
                : [];
        if (context.Kind == Kind.OrbitalMaterialBay)
            return Customs is IOrbitalConstruction construction &&
                await construction.OpenMaterialBayAsync(session, context.ItemId, cancellationToken) is not null
                ? await RowsAsync((await items.InContainerAsync(context.ItemId, cancellationToken))
                    .Where(item => item.Flag == ItemFlags.SpecializedMaterialBay), cancellationToken)
                : [];
        if (context.Kind is not (Kind.Container or Kind.Ship))
            return [];

        if (await items.GetAsync(context.ItemId, cancellationToken) is not { } container)
            return [];
        if (container.CustomInfo?.StartsWith("analysis_beacon_loot:", StringComparison.Ordinal) == true
            && (space is null || await space.OpenAsync(session, container.Id, cancellationToken) is null))
            return [];
        await RequireSecureVisibilityAsync(session, context.ItemId, cancellationToken);
        var contents = await items.InContainerAsync(context.ItemId, cancellationToken);
        if (context.Kind == Kind.Ship && space?.IsInSpace(session) == true && droneBays is not null)
            contents = contents.Where(item => item.Flag != CharacterShips.DroneBayFlag || !droneBays.IsScoopPending(item.Id)).ToArray();
        if (container.CustomInfo == "analysis_beacon_wreck")
            return await RowsAsync(contents, cancellationToken);
        if (container.CustomInfo?.StartsWith("analysis_beacon_loot:", StringComparison.Ordinal) == true)
            return await RowsAsync(contents.Where(item => item.OwnerId == character), cancellationToken);
        if (context.Kind == Kind.Container && space is not null && space.IsInSpace(session))
        {
            if (!await space.MayViewFromAsync(session, container, cancellationToken))
                return [];
            if (statics.Type(container.TypeId) is { } type && CharacterShips.PosStorageFlag(type) is { } storageFlag)
            {
                var owner = storageFlag == ItemFlags.Hangar ? character : container.OwnerId;
                return await RowsAsync(contents.Where(item => item.OwnerId == owner && CharacterShips.IsPosStorageBay(type, item.Flag) &&
                    (storageFlag != ItemFlags.CorpSAG1 || space.MayViewCorporateHangarDivision(session, item.Flag))), cancellationToken);
            }
            // Existing mobile storage may still contain items with the old container flag.
            if (statics.Type(container.TypeId)?.GroupId is MobileDepotGroup or MobileTractorUnitGroup)
                return await RowsAsync(contents.Select(item => item.Flag == CharacterShips.ContainerFlag
                    ? item with { Flag = CharacterShips.CargoFlag } : item), cancellationToken);
            return await RowsAsync(contents, cancellationToken);
        }
        if (container.OwnerId == character)
            return await RowsAsync(contents.Where(item => item.OwnerId == character), cancellationToken);
        if (await CanAccessCorporationItemAsync(session, container, CorporationHangarOperation.Query, cancellationToken))
            return await RowsAsync(contents.Where(item => item.OwnerId == container.OwnerId || item.OwnerId == character), cancellationToken);
        return [];
    }

    /// <summary>The station as an item of its own: the "container" the hangar is in.</summary>
    private async Task<ItemRow?> StationRowAsync(ClientSession session, CancellationToken cancellationToken)
    {
        var locationId = StationOf(session) ?? session.GetInt("structureid");
        if (locationId is not { } id)
            return null;
        if (stations.Get(id) is { } station &&
            await types.GetAsync(station.TypeId, cancellationToken) is { } type)
            return new ItemRow(station.Id, station.TypeId, station.OwnerId, station.Id, 0, 1, type.GroupId, type.CategoryId);
        if (session.GetInt("structureid") != id)
            return null;
        var structure = StructureCores is null ? null : await StructureCores.HullAsync(session, id, cancellationToken);
        structure ??= await items.GetAsync(id, cancellationToken);
        if (structure is null) return null;
        return (await RowsAsync([structure], cancellationToken)).FirstOrDefault();
    }

    /// <summary>The item the bound inventory is of: the station, the ship, or the can or wreck.</summary>
    private async Task<ItemRow?> SelfAsync(Context context, ClientSession session, CancellationToken cancellationToken)
    {
        if (context.Kind == Kind.OrbitalMaterialBay)
            return Customs is IOrbitalConstruction construction &&
                await construction.OpenMaterialBayAsync(session, context.ItemId, cancellationToken) is { } gantry
                ? (await RowsAsync([gantry], cancellationToken)).Single() : null;
        if (context.Kind == Kind.SharedShip)
            return space is not null && await space.OpenSharedShipBaysAsync(session, context.ItemId, cancellationToken) is { } shared
                ? (await RowsAsync([shared.Ship], cancellationToken)).FirstOrDefault() : null;
        if (context.Kind == Kind.CorporationOffice)
            return await CurrentOfficeAsync(context, session, cancellationToken) is { } office
                && await items.GetAsync(office.ItemId, cancellationToken) is { } folder
                && await types.GetAsync(folder.TypeId, cancellationToken) is { } folderType
                ? Row(folder, folderType) with { ItemId = context.ItemId } : null;
        if (context.Kind is Kind.Structure or Kind.Hangar)
        {
            if (await ControlledStructureAsync(session, context.ItemId, cancellationToken) is { } controlled)
                return (await RowsAsync([controlled.Structure], cancellationToken)).FirstOrDefault();
            if (context.Kind == Kind.Structure)
                return null;
        }
        if (context.Kind == Kind.Hangar)
        {
            return DockedLocationOf(session) == context.ItemId ? await StationRowAsync(session, cancellationToken) : null;
        }
        if (context.Kind == Kind.Character)
        {
            if (session.CharacterId != context.ItemId ||
                await ships.ReadPilotInventoryAsync(context.ItemId, includeSkills: false, cancellationToken) is not { } pilot)
                return null;
            return (await RowsAsync([new Item(pilot.Character.Id, pilot.Character.TypeId, pilot.Character.Id,
                pilot.ShipId, ShipSnapshot.PilotFlag, 1, true, null)], cancellationToken)).FirstOrDefault();
        }
        if (context.Kind == Kind.Space)
        {
            return null;
        }
        if (context.Kind == Kind.AssetSafetyWrap && (AssetSafety is not { } safety
            || await FindSafetyWrapAsync(context.ItemId, cancellationToken) is not { } wrap
            || DockedLocationOf(session) != wrap.LocationId || !await safety.CanOpenAsync(session, wrap, cancellationToken)))
            return null;
        if (await items.GetAsync(context.ItemId, cancellationToken) is not { } item)
            return null;
        await RequireSecureVisibilityAsync(session, item.LocationId, cancellationToken);
        return (await RowsAsync([item], cancellationToken)).FirstOrDefault();
    }

    /// <summary>The descriptor the client reads item rows through.</summary>
    [Method("GetItemDescriptor")]
    public PyValue GetItemDescriptor(ServiceCall call) => InventoryWire.DescriptorHeader;

    /// <summary><c>GetInventory(containerID)</c>: the hangar of the station the character is docked at, asked for by its container id, the station's id or nothing.</summary>
    [Method("GetInventory")]
    public PyValue GetInventory(ServiceCall call)
    {
        var container = WireRead.Integer(call.Arg(0));
        if (container == ContainerStructure)
            return call.Session.GetInt("structureid") is { } structureId and > 0
                ? Bind(new Context(Kind.Hangar, structureId, 0), call.Session)
                : None;

        if (container == ContainerCapsuleerDeliveries)
        {
            var locationId = DockedLocationOf(call.Session);
            return locationId is > 0 && call.Session.CorporationId > 0
                ? Bind(new Context(Kind.CapsuleerDeliveries, locationId.Value, 0, ItemFlags.CapsuleerDeliveries), call.Session)
                : None;
        }

        if (container == ContainerCorpMarket)
        {
            var locationId = StationOf(call.Session) ?? call.Session.GetInt("structureid");
            return locationId is > 0 && call.Session.CorporationId > 0
                ? Bind(new Context(Kind.Hangar, locationId.Value, 0, ItemFlags.CorpDeliveries), call.Session)
                : None;
        }

        if (DockedLocationOf(call.Session) is not { } station)
            return None;
        return container is null || container == ContainerHangar || container == station
            ? Bind(new Context(Kind.Hangar, station, 0), call.Session)
            : None;
    }

    /// <summary>
    /// <c>GetInventoryFromId(itemID)</c>: the station's own inventory (what its hangar shows) or the inventory of a ship of the character in the hangar; in space the solar system
    /// (to bind first), the ship the character flies, or a can or wreck the pilot can open (<see cref="ISpaceContainers.OpenAsync"/>).
    /// </summary>
    private async ValueTask<PyValue> CompleteInventoryRpcAsync(ServiceCall call, PyValue response)
    {
        var context = ContextOf(call);
        var stationHangar = context is { Kind: Kind.Hangar };
        var activeSpaceShipInventoryList = call.Method == "List" &&
            context is { Kind: Kind.Ship } ship &&
            call.Session.DockedLocationId is null &&
            call.Session.GetInt("shipid") == ship.ItemId;
        if (entryHooks is not null)
            foreach (var hook in entryHooks)
                await hook.OnInventoryRpcAsync(
                    call.Session,
                    call.Method,
                    stationHangar,
                    activeSpaceShipInventoryList,
                    call.Cancellation);
        return response;
    }

    [Method("GetInventoryFromId")]
    public async ValueTask<PyValue> GetInventoryFromId(ServiceCall call)
    {
        PyValue result;
        if (WireRead.Integer(call.Arg(0)) is not { } id)
        {
            result = None;
        }
        else if (call.Session.CharacterId == id)
        {
            result = Bind(new Context(Kind.Character, id, 0), call.Session);
        }
        else if (call.Session.GetInt("structureid") == id && call.Session.GetInt("shipid") == id)
        {
            result = await ControlledStructureAsync(call.Session, id, call.Cancellation) is not null
                ? Bind(new Context(Kind.Structure, id, 0), call.Session)
                : None;
        }
        else if (Customs is not null && await Customs.IsOfficeAsync(id, call.Cancellation))
        {
            result = space is not null && await space.OpenAsync(call.Session, id, call.Cancellation) is not null
                ? Bind(new Context(Kind.CustomsOffice, id, 0, ItemFlags.Hangar), call.Session)
                : None;
        }
        else if (DockedLocationOf(call.Session) is not { } station)
        {
            result = await OpenInSpaceAsync(call, id);
        }
        else if (id == station)
        {
            result = Bind(new Context(Kind.Hangar, station, 0), call.Session);
        }
        else if (await OfficeAtAsync(call.Session, call.Cancellation) is { } office && office.Matches(id)
            && call.Session.CharacterId is { } member && await CorporationAccessAsync(member, office.CorporationId,
                office.StationId, ItemFlags.CorpSAG1, CorporationHangarOperation.Deposit, call.Cancellation))
        {
            result = Bind(new Context(Kind.CorporationOffice, id, 0) { Office = office }, call.Session);
        }
        else if (call.Session.CharacterId is not { } character
            || await items.GetAsync(id, call.Cancellation) is not { } item)
        {
            result = None;
        }
        else if (AssetSafety is { } safety && await FindSafetyWrapAsync(id, call.Cancellation) is { } wrap)
        {
            result = wrap.LocationId == station && await safety.CanOpenAsync(call.Session, wrap, call.Cancellation)
                ? Bind(new Context(Kind.AssetSafetyWrap, id, 0), call.Session)
                : None;
        }
        else if (item.LocationId == station
            && await types.GetAsync(item.TypeId, call.Cancellation) is { CategoryId: ShipCategory })
        {
            result = item.OwnerId == character
                || await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Query, call.Cancellation)
                ? Bind(new Context(Kind.Ship, item.Id, 0, CharacterShips.CargoFlag), call.Session)
                : None;
        }
        else if (item is { TypeId: 60, Singleton: true } && AssetSafetySelectionPriceAsync is { } safetyPrice
            && await safetyPrice(call, id, null) is not null)
        {
            result = Bind(new Context(Kind.AssetSafetyWrap, id, 0), call.Session);
        }
        else if (OpenContractPackageAsync is not null && item is
                 { TypeId: ItemVolumes.PlasticWrapTypeId, Singleton: true, Flag: ItemFlags.Hangar }
                 && item.OwnerId == character && item.LocationId == station)
        {
            result = Bind(new Context(Kind.PlasticWrap, id, 0), call.Session);
        }
        else if (item.OwnerId == character
            && await ships.IsOwnedDockedContainerAsync(id, character, station, call.Cancellation))
        {
            result = Bind(new Context(Kind.Container, id, 0, CharacterShips.ContainerFlag), call.Session);
        }
        else if (await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Query, call.Cancellation)
            && await ships.IsOwnedDockedContainerAsync(id, item.OwnerId, station, call.Cancellation))
        {
            result = Bind(new Context(Kind.Container, id, 0, CharacterShips.ContainerFlag), call.Session);
        }
        else
        {
            result = None;
        }
        if (result is PyNone)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        return await CompleteInventoryRpcAsync(call, result);
    }

    [Method("BreakPlasticWrap")]
    public async ValueTask<PyValue> BreakPlasticWrap(ServiceCall call)
    {
        if (ContextOf(call) is not { Kind: Kind.PlasticWrap } wrap || OpenContractPackageAsync is not { } open ||
            call.Session.CharacterId is not { } character || DockedLocationOf(call.Session) is not { } station)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        await open(wrap.ItemId, character, station, call.Cancellation);
        return PyNone.Instance;
    }

    /// <summary>
    /// <c>ImportExportWithPlanet(spaceportPinID, importData, exportData, taxRate)</c> on a bound customs office: the import of the pilot's
    /// stacks in the office, the export of the launchpad's contents to the office, charged and recorded in one transaction (planets).
    /// </summary>
    [Method("ImportExportWithPlanet")]
    public async ValueTask<PyValue> ImportExportWithPlanet(ServiceCall call)
    {
        if (ContextOf(call) is not { Kind: Kind.CustomsOffice } office || Customs is null)
            throw MachoErrors.ThrowUserError("CustomsOfficeAccessDenied");
        if (space is null || await space.OpenAsync(call.Session, office.ItemId, call.Cancellation) is null)
            throw MachoErrors.ThrowUserError("CustomsOfficeAccessDenied");
        if (call.Arg(1) is not PyDict importDict || call.Arg(2) is not PyDict exportDict)
            throw MachoErrors.ThrowUserError("INVENTORY_OPERATION_INVALID");
        var importEntries = importDict.Entries;
        var exportEntries = exportDict.Entries;
        var imports = new Dictionary<long, long>(importEntries.Count);
        foreach (var (key, quantity) in importEntries)
        {
            var itemId = WireRead.Integer(key);
            var amount = WireRead.Integer(quantity);
            if (itemId is null or <= 0 || amount is null or <= 0 || !imports.TryAdd(itemId.Value, amount.Value))
                throw MachoErrors.ThrowUserError("INVENTORY_OPERATION_INVALID");
        }
        var exports = new Dictionary<int, long>(exportEntries.Count);
        foreach (var (key, quantity) in exportEntries)
        {
            var typeId = WireRead.Integer(key);
            var amount = WireRead.Integer(quantity);
            if (typeId is null or <= 0 or > int.MaxValue || amount is null or <= 0
                || !exports.TryAdd((int)typeId.Value, amount.Value))
                throw MachoErrors.ThrowUserError("INVENTORY_OPERATION_INVALID");
        }
        var rate = call.Arg(3) switch { PyReal real => real.Value, PyInt number => number.Value, PyLong number => number.Value, _ => double.NaN };
        if (!double.IsFinite(rate) || rate < 0)
            throw MachoErrors.ThrowUserError("INVENTORY_OPERATION_INVALID");
        await Customs.ImportExportAsync(call.Session, office.ItemId, WireRead.Integer(call.Arg(0)) ?? 0, imports, exports, rate, call.Cancellation);
        return None;
    }

    /// <summary>The inventories of a pilot in space: the solar system it binds first, then its ship and the cans and wrecks beside it.</summary>
    private async Task<PyValue> OpenInSpaceAsync(ServiceCall call, long id)
    {
        if (space is null || !space.IsInSpace(call.Session) || space.SolarSystemOf(call.Session) is not { } system)
        {
            return None;
        }
        if (id == system)
        {
            return Bind(new Context(Kind.Space, system, 0), call.Session);
        }
        if (call.Session.GetInt("shipid") == id)
        {
            return Bind(new Context(Kind.Ship, id, 0, CharacterShips.CargoFlag), call.Session);
        }
        if (Customs is IOrbitalConstruction construction &&
            await construction.OpenMaterialBayAsync(call.Session, id, call.Cancellation) is not null)
            return Bind(new Context(Kind.OrbitalMaterialBay, id, 0, ItemFlags.SpecializedMaterialBay), call.Session);
        return await space.OpenAsync(call.Session, id, call.Cancellation) is { } container
            ? Bind(new Context(Kind.Container, container.Id, 0,
                CharacterShips.PosStorageFlag(statics.Type(container.TypeId)) ?? CharacterShips.ContainerFlag)
            {
                SpaceContainerAtBind = container,
            }, call.Session)
            : await space.OpenSharedShipBaysAsync(call.Session, id, call.Cancellation) is not null
                ? Bind(new Context(Kind.SharedShip, id, 0, CharacterShips.FleetHangarFlag), call.Session)
                : None;
    }

    private static int? FlagOf(ServiceCall call) => call.Kwarg("flag") is { } named ? Flag(named) : call.Args.Count > 0 ? Flag(call.Args[0]) : null;

    private static int? Flag(PyValue value) => WireRead.Integer(value) is { } flag && flag is >= int.MinValue and <= int.MaxValue and not 0
        ? (int)flag : null;

    /// <summary>
    /// <c>List(flag)</c>: everything in the inventory, or what is in one flag. A flag with nothing in it is answered with an empty
    /// Python <c>set</c>, as the reference does, and so is a ship in a hangar asked for everything (a set of rows that have no custom info; in space it is a list);
    /// everything else is a list of rows.
    /// </summary>
    [Method("List")]
    public ValueTask<PyValue> List(ServiceCall call) => ListAsync(call, FlagOf(call));

    [Method("ListFighterBay")]
    public ValueTask<PyValue> ListFighterBay(ServiceCall call) => ListAsync(call, CharacterShips.FighterBayFlag);

    private async ValueTask<PyValue> ListAsync(ServiceCall call, int? flag)
    {
        PyValue result;
        if (ContextOf(call) is not { } context)
        {
            result = None;
        }
        else
        {
            var controlled = context.Kind is Kind.Structure or Kind.Hangar
                ? await ControlledStructureAsync(call.Session, context.ItemId, call.Cancellation) : null;
            var ownedAssets = context.Kind == Kind.GlobalAssets && call.Session.CharacterId == context.ItemId
                ? await VisibleOwnedItemsAsync(call.Session, context.ItemId, call.Cancellation) : null;
            var contents = context.Kind switch
            {
                Kind.Hangar or Kind.Structure when controlled is not null && context.FlagId != ItemFlags.CorpDeliveries
                    && flag == ItemFlags.Hangar && DockedLocationOf(call.Session) == context.ItemId
                    && space?.IsInSpace(call.Session) != true
                    => await HangarAsync(call.Session, context.ItemId, call.Cancellation),
                Kind.Hangar or Kind.Structure
                    => await HangarOrStructureContentsAsync(context, call.Session, controlled, call.Cancellation),
                Kind.CorporationOffice => await OfficeContentsAsync(context, call.Session, call.Cancellation,
                    flag is { } division ? [division] : null, subscribe: true),
                _ => await ContentsAsync(context, call.Session, call.Cancellation, ownedAssets),
            };
            if (ownedAssets is not null)
            {
                var roots = await GlobalAssetRootsAsync(ownedAssets, call.Cancellation);
                contents = contents.Where(row => roots.LocationIds.Contains(row.LocationId)).ToArray();
            }
            if (flag is null && context.SpaceContainerAtBind is { } module &&
                statics.Type(module.TypeId)?.GroupId is 365 or CharacterShips.PosLaserBatteryGroup &&
                (call.Kwarg("flag") ?? call.Arg(0)) is { } requestedBay && WireRead.Integer(requestedBay) == CharacterShips.ContainerFlag)
                flag = CharacterShips.ContainerFlag;
            var chosen = flag is { } f ? contents.Where(r => r.Flag == f).ToList() : [.. contents];
            if (context.Kind == Kind.Hangar)
                await SubscribeCorporationHangarFlagsAsync(context,call.Session,
                    flag is { } requested ? [requested] : CorporationDivisionFlags(),call.Cancellation);
            result = context.Kind == Kind.Ship && flag is null && StationOf(call.Session) is not null
                ? InventoryWire.Set(chosen.Select(r => PackedInventoryRow(context, call.Session, r, r.CategoryId == PlayerCategory ? new PyStr("") : PyNone.Instance)))
                : chosen.Count == 0 && flag is not null
                    ? InventoryWire.EmptySet()
                    : new PyList([.. chosen.Select(row => PackedInventoryRow(context, call.Session, row, controlled is not null ? new PyStr("") : null))]);
        }
        return await CompleteInventoryRpcAsync(call, result);
    }

    private PyValue PackedInventoryRow(Context context, ClientSession session, ItemRow row, PyValue? customInfo = null) =>
        context.Kind == Kind.Ship && session.GetInt("shipid") == context.ItemId
        && row.LocationId == context.ItemId && Eve.Fitting.Slots.IsSlotFlag(row.Flag)
        && statics.CategoryId("Charge") is { } chargeCategory && row.CategoryId == chargeCategory
            ? InventoryWire.PackedChargeRow(row, customInfo)
            : InventoryWire.PackedRow(row, customInfo);

    /// <summary><c>ListByFlags(flags)</c>: the rows in any of the flags, as a Python set.</summary>
    [Method("ListByFlags")]
    public async ValueTask<PyValue> ListByFlags(ServiceCall call)
    {
        if (ContextOf(call) is not { } context)
        {
            return None;
        }
        var flags = call.Arg(0);
        if (flags is PyNone) flags = call.Kwarg("flags") ?? PyNone.Instance;
        var requestedFlags = flags switch { PyTuple t => t.Items, PyList l => l.Items, _ => [] };
        var wanted = requestedFlags.Select(WireRead.Integer).Where(v => v is not null).Select(v => (int)v!.Value).ToHashSet();
        var contents = context.Kind == Kind.CorporationOffice
            ? await OfficeContentsAsync(context, call.Session, call.Cancellation, wanted, subscribe: true)
            : await ContentsAsync(context, call.Session, call.Cancellation);
        if (context.Kind == Kind.Hangar)
            await SubscribeCorporationHangarFlagsAsync(context,call.Session,wanted,call.Cancellation);
        return InventoryWire.Set(contents.Where(r => wanted.Contains(r.Flag)).Select(r => PackedInventoryRow(context, call.Session, r)));
    }

    /// <summary><c>GetItems(itemIDs)</c>: the rows of these items where they are in the inventory (none, when no ids are given).</summary>
    [Method("GetItems")]
    public async ValueTask<PyValue> GetItems(ServiceCall call)
    {
        if (ContextOf(call) is not { } context)
        {
            return None;
        }
        var requested = call.Arg(0) switch { PyTuple t => t.Items, PyList l => l.Items, _ => [] };
        var wanted = requested.Select(WireRead.Integer).Where(v => v is not null).Select(v => v!.Value).ToHashSet();
        var contents = await ContentsAsync(context, call.Session, call.Cancellation);
        return new PyList([.. contents.Where(r => wanted.Contains(r.ItemId)).Select(r => InventoryWire.PackedRow(r))]);
    }

    /// <summary>The item the inventory is of (the station, or the ship) as a client row.</summary>
    [Method("GetItem")]
    public async ValueTask<PyValue> GetItem(ServiceCall call) =>
        ContextOf(call) is { } context && await SelfAsync(context, call.Session, call.Cancellation) is { } self ? InventoryWire.Row(self) : None;

    /// <summary>The same item as a packed row.</summary>
    [Method("GetSelfInvItem")]
    public async ValueTask<PyValue> GetSelfInvItem(ServiceCall call)
    {
        if (ContextOf(call) is not { } context)
            return await CompleteInventoryRpcAsync(call, None);
        var self = await SelfAsync(context, call.Session, call.Cancellation);
        // A cached inventory can ask for its own row while processing the move that emptied and removed it.
        if (self is null && context.SpaceContainerAtBind is { } container)
            self = (await RowsAsync([container], call.Cancellation)).FirstOrDefault();
        return await CompleteInventoryRpcAsync(call, self is null ? None : InventoryWire.PackedRow(self));
    }

    [Method("GetDamageForCrystals")]
    public async ValueTask<PyValue> GetDamageForCrystals(ServiceCall call)
    {
        var itemIds = new HashSet<long>();
        void CollectIds(PyValue value)
        {
            var children = value switch
            {
                PyTuple tuple => tuple.Items,
                PyList list => list.Items,
                PyObjectEx
                {
                    Kind: ObjectExKind.Ex1,
                    Header: PyTuple { Items: [PyToken { Value: "__builtin__.set" }, PyTuple { Items: [PyList values] }] },
                    List.Count: 0,
                    Dict.Count: 0,
                } => values.Items,
                _ => null,
            };
            if (children is not null)
            {
                foreach (var child in children) CollectIds(child);
            }
            else if (WireRead.Integer(value) is > 0 and var itemId)
            {
                itemIds.Add(itemId);
            }
        }

        CollectIds(call.Arg(0));
        if (itemIds.Count == 0 || call.Session.CharacterId is not { } characterId
            || statics.AttributeId("crystalsGetDamaged") is not { } damageAttributeId)
            return new PyDict([]);

        var ownedItems = (await VisibleOwnedItemsAsync(call.Session, characterId, call.Cancellation))
            .Where(item => itemIds.Contains(item.Id))
            .ToArray();
        await statics.EnsureTypesAsync(ownedItems.Select(item => item.TypeId), call.Cancellation);
        var damageableIds = ownedItems
            .Where(item => statics.Type(item.TypeId)?.Attributes.GetValueOrDefault(damageAttributeId) > 0)
            .Select(item => item.Id)
            .ToArray();
        if (damageableIds.Length == 0)
            return new PyDict([]);
        if (crystalDamage is null)
            throw new InvalidOperationException("Crystal damage state is not configured.");

        var damageByItem = await crystalDamage(damageableIds, call.Cancellation);
        return new PyDict(damageableIds.Select(itemId => new KeyValuePair<PyValue, PyValue>(
            new PyLong(itemId), new PyReal(Math.Clamp(damageByItem.GetValueOrDefault(itemId), 0d, 1d)))).ToArray());
    }

    [Method("ValidateItemCanBeOpened")]
    public async ValueTask<PyValue> ValidateItemCanBeOpened(ServiceCall call)
    {
        var itemId = InventoryItemId(call.Arg(0));
        return itemId is null or <= 0 || await CanOpenInventoryItemAsync(call, itemId.Value)
            ? PyBool.True
            : PyBool.False;
    }

    [Method("ValidateItemListCanBeOpened")]
    public async ValueTask<PyValue> ValidateItemListCanBeOpened(ServiceCall call)
    {
        var values = call.Arg(0) switch
        {
            PyTuple tuple => tuple.Items,
            PyList list => list.Items,
            _ => []
        };
        var invalid = new List<PyValue>();
        foreach (var value in values)
        {
            if (InventoryItemId(value) is { } itemId && itemId > 0
                && !await CanOpenInventoryItemAsync(call, itemId))
                invalid.Add(new PyLong(itemId));
        }
        return PyList.Of([.. invalid]);
    }

    private async Task<bool> CanOpenInventoryItemAsync(ServiceCall call, long itemId)
    {
        if (space?.IsInSpace(call.Session) == true)
            return await space.OpenAsync(call.Session, itemId, call.Cancellation) is not null
                || await space.OpenSharedShipBaysAsync(call.Session, itemId, call.Cancellation) is not null;
        if (call.Session.CharacterId is not { } characterId
            || await items.GetAsync(itemId, call.Cancellation) is not { } item)
            return false;

        if (DockedLocationOf(call.Session) is not { } stationId || item.LocationId != stationId)
            return false;
        if (item.Flag == ItemFlags.Hangar && item.OwnerId != characterId)
            return false;
        if (ItemFlags.IsCorporationHangar(item.Flag)
            && !await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Query, call.Cancellation))
            return false;
        return true;
    }

    private static long? InventoryItemId(PyValue value) => value switch
    {
        PyInt or PyLong => WireRead.Integer(value),
        PyPackedRow row => row.Fields()
            .Where(field => string.Equals(field.Key, "itemID", StringComparison.Ordinal))
            .Select(field => WireRead.Integer(field.Value))
            .FirstOrDefault(),
        PyDict dict => InventoryItemId(dict),
        _ => null
    };

    private static long? InventoryItemId(PyDict dict)
    {
        var direct = dict.Entries
            .Where(entry => entry.Key is PyStr { Value: "itemID" })
            .Select(entry => WireRead.Integer(entry.Value))
            .FirstOrDefault();
        if (direct is not null)
            return direct;

        var header = dict.Entries.Where(entry => entry.Key is PyStr { Value: "header" }).Select(entry => entry.Value).FirstOrDefault();
        var line = dict.Entries.Where(entry => entry.Key is PyStr { Value: "line" }).Select(entry => entry.Value).FirstOrDefault();
        var headers = header switch { PyList list => list.Items, PyTuple tuple => tuple.Items, _ => [] };
        var values = line switch { PyList list => list.Items, PyTuple tuple => tuple.Items, _ => [] };
        var itemIdIndex = headers.ToList().FindIndex(value => value is PyStr { Value: "itemID" });
        return itemIdIndex >= 0 && itemIdIndex < values.Count ? WireRead.Integer(values[itemIdIndex]) : null;
    }

    /// <summary>Everything in the requested container as a <c>Rowset</c>.</summary>
    [Method("GetContainerContents")]
    public async ValueTask<PyValue> GetContainerContents(ServiceCall call)
    {
        var context = ContextOf(call);
        if (context is null || (call.Args.Count > 0 && context.Kind is Kind.Hangar or Kind.Space))
        {
            if (WireRead.Integer(call.Arg(0)) is not { } itemId)
                return InventoryWire.Rowset([]);
            if (WireRead.Integer(call.Arg(1)) is { } requested && requested > 0 && requested != itemId
                && call.Session.CharacterId is { } owner
                && await items.GetAsync(itemId, call.Cancellation) is { OwnerId: var shipOwner, Singleton: true, Quantity: 1 } ship
                && shipOwner == owner
                && await types.GetAsync(ship.TypeId, call.Cancellation) is { CategoryId: ShipCategory }
                && await ships.IsOwnedDockedInventoryAsync(itemId, owner, requested, call.Cancellation))
                context = new Context(Kind.Ship, itemId, 0, CharacterShips.CargoFlag);
            else
            {
                if (context is not null && DockedLocationOf(call.Session) is { } docked
                    && WireRead.Integer(call.Arg(1)) is { } location && location != docked)
                    return InventoryWire.Rowset([]);
                context = await ContainerContentsContextAsync(call.Session, itemId, call.Cancellation);
            }
        }
        if (context is null)
            return InventoryWire.Rowset([]);
        return InventoryWire.Rowset(await ContentsAsync(context, call.Session, call.Cancellation));
    }

    private async ValueTask<Context?> ContainerContentsContextAsync(
        ClientSession session, long itemId, CancellationToken cancellationToken)
    {
        if (itemId <= 0 || session.CharacterId is not { } character)
            return null;
        if (session.GetInt("structureid") == itemId && session.GetInt("shipid") == itemId)
            return await ControlledStructureAsync(session, itemId, cancellationToken) is not null
                ? new Context(Kind.Structure, itemId, 0)
                : null;
        var dockedLocation = StationOf(session) ?? session.GetInt("structureid");
        if (dockedLocation is not { } station)
        {
            if (space is null || !space.IsInSpace(session) || space.SolarSystemOf(session) is not { } system)
                return null;
            if (itemId == system)
                return new Context(Kind.Space, system, 0);
            if (session.GetInt("shipid") == itemId)
                return new Context(Kind.Ship, itemId, 0, CharacterShips.CargoFlag);
            if (Customs is IOrbitalConstruction construction &&
                await construction.OpenMaterialBayAsync(session, itemId, cancellationToken) is not null)
                return new Context(Kind.OrbitalMaterialBay, itemId, 0, ItemFlags.SpecializedMaterialBay);
            if (await space.OpenAsync(session, itemId, cancellationToken) is not { } container)
                return null;
            return Customs is not null && await Customs.IsOfficeAsync(container.Id, cancellationToken)
                ? new Context(Kind.CustomsOffice, container.Id, 0, ItemFlags.Hangar)
                : new Context(Kind.Container, container.Id, 0, CharacterShips.ContainerFlag);
        }
        if (itemId == station)
            return new Context(Kind.Hangar, station, 0);
        if (await items.GetAsync(itemId, cancellationToken) is not { } item)
            return null;
        if (item.LocationId == station
            && await types.GetAsync(item.TypeId, cancellationToken) is { CategoryId: ShipCategory }
            && (item.OwnerId == character
                || await CanAccessCorporationItemAsync(session, item, CorporationHangarOperation.Query, cancellationToken)))
            return new Context(Kind.Ship, item.Id, 0, CharacterShips.CargoFlag);
        if ((item.OwnerId == character
                && await ships.IsOwnedDockedContainerAsync(itemId, character, station, cancellationToken))
            || (await CanAccessCorporationItemAsync(session, item, CorporationHangarOperation.Query, cancellationToken)
                && await ships.IsOwnedDockedContainerAsync(itemId, item.OwnerId, station, cancellationToken)))
            return new Context(Kind.Container, item.Id, 0, CharacterShips.ContainerFlag);
        return null;
    }

    /// <summary>How the client is told the room of a bay: <c>util.KeyVal(capacity, used)</c>.</summary>
    private static PyValue KeyVal(double capacity, double used) => new PyObject(
        new PyStr("util.KeyVal"), new PyDict([new(new PyStr("capacity"), Py.Number(capacity)), new(new PyStr("used"), Py.Number(used))]));

    /// <summary>The root locations and owned items that resolve to them in the global assets view.</summary>
        private sealed record GlobalAssetRoots(
        HashSet<long> LocationIds,
        HashSet<long> ItemIds,
        Dictionary<long, DockableAssetLocation> Structures);

    private async Task<GlobalAssetRoots> GlobalAssetRootsAsync(
        IReadOnlyList<Item> owned, CancellationToken cancellationToken)
    {
        var itemsById = owned.ToDictionary(item => item.Id);
        var locationIds = new HashSet<long>();
        var itemIds = new HashSet<long>();
        var structures = new Dictionary<long, DockableAssetLocation>();
        var checkedStructureIds = new HashSet<long>();

        async ValueTask<DockableAssetLocation?> StructureAtAsync(long locationId)
        {
            if (structures.TryGetValue(locationId, out var cached))
                return cached;
            if (!checkedStructureIds.Add(locationId))
                return null;
            var structure = await GlobalAssetStructureAsync(locationId, cancellationToken);
            if (structure is not null)
                structures.Add(locationId, structure);
            return structure;
        }

        foreach (var item in owned.Where(item => item.Quantity != 0))
        {
            var current = item;
            var visited = new HashSet<long>();
            while (current.LocationId > 0)
            {
                var locationId = current.LocationId;
                if (stations.Get(locationId) is not null)
                {
                    locationIds.Add(locationId);
                    itemIds.Add(item.Id);
                    break;
                }

                if (!visited.Add(locationId))
                    break;
                if (itemsById.TryGetValue(locationId, out var parent))
                {
                    current = parent;
                    continue;
                }
                if (await StructureAtAsync(locationId) is not null)
                {
                    locationIds.Add(locationId);
                    itemIds.Add(item.Id);
                }
                break;
            }
        }

        return new GlobalAssetRoots(locationIds, itemIds, structures);
    }

    [Method("ListStations")]
    public async ValueTask<PyValue> ListStations(ServiceCall call)
    {
        var context = ContextOf(call);
        var character = context is { Kind: Kind.GlobalAssets } ? context.ItemId : call.Session.CharacterId;
        if (character is not { } characterId)
            return Py.Rowset(
                ["stationID", "solarSystemID", "typeID", "itemCount", "upkeepState"],
                []);

        var owned = await VisibleOwnedItemsAsync(call.Session, characterId, call.Cancellation);
        var roots = await GlobalAssetRootsAsync(owned, call.Cancellation);
        var itemCounts = owned.Where(item => item.Quantity != 0)
            .GroupBy(item => item.LocationId)
            .ToDictionary(group => group.Key, group => group.Count());
        var rows = new List<(long SolarSystemId, long LocationId, PyValue Row)>();
        foreach (var locationId in roots.LocationIds)
        {
            var itemCount = itemCounts.GetValueOrDefault(locationId);
            if (stations.Get(locationId) is { } station)
            {
                rows.Add((station.SolarSystemId, station.Id, Py.Tuple([
                    InventoryWire.Id(station.Id),
                    InventoryWire.Id(station.SolarSystemId),
                    new PyInt(station.TypeId),
                    new PyInt(itemCount),
                    PyNone.Instance
                ])));
            }
            else if (roots.Structures.TryGetValue(locationId, out var structure))
            {
                rows.Add((structure.SolarSystemId, structure.Id, Py.Tuple([
                    InventoryWire.Id(structure.Id),
                    InventoryWire.Id(structure.SolarSystemId),
                    new PyInt(structure.TypeId),
                    new PyInt(itemCount),
                    PyNone.Instance
                ])));
            }
        }

        return Py.Rowset(
            ["stationID", "solarSystemID", "typeID", "itemCount", "upkeepState"],
            rows.OrderBy(row => row.SolarSystemId).ThenBy(row => row.LocationId).Select(row => row.Row));
    }

    [Method("ListStationItems")]
    public async ValueTask<PyValue> ListStationItems(ServiceCall call)
    {
        var context = ContextOf(call);
        var character = context is { Kind: Kind.GlobalAssets } ? context.ItemId : call.Session.CharacterId;
        if (character is not { } characterId || WireRead.Integer(call.Arg(0)) is not { } station)
            return new PyList([]);

        if (stations.Get(station) is null &&
            (context?.Kind == Kind.GlobalAssets
                ? await GlobalAssetStructureAsync(station, call.Cancellation) is null
                : StationOf(call.Session) != station))
            return new PyList([]);

        var stationItems = context is { Kind: Kind.GlobalAssets }
            ? await items.InLocationAsync(station, characterId, call.Cancellation)
            : await StationItemsAsync(call.Session, characterId, station, call.Cancellation);
        var rows = await RowsAsync(stationItems.Where(item => item.Quantity != 0), call.Cancellation);
        return new PyList([.. rows.Select(row => InventoryWire.PackedRow(row))]);
    }

    [Method("ListIncludingContainers")]
    public async ValueTask<PyValue> ListIncludingContainers(ServiceCall call)
    {
        if (ContextOf(call) is not { } context || call.Session.CharacterId is not { } character) return None;
        if (context.Kind == Kind.GlobalAssets)
        {
            if (context.ItemId != character) return new PyList([]);
            // OwnedByAsync includes nested items in ID order. Only IDs from that set can have a personal asset root.
            var owned = await VisibleOwnedItemsAsync(call.Session, character, call.Cancellation);
            var roots = await GlobalAssetRootsAsync(owned, call.Cancellation);
            var assets = await RowsAsync(owned.Where(item => roots.ItemIds.Contains(item.Id)), call.Cancellation);
            // Asset search resolves hangar items and one level of cargo containers. A ship's contents leave stationID unset.
            var searchableContainers = assets
                .Where(row => roots.LocationIds.Contains(row.LocationId) &&
                    row.Flag is ItemFlags.Hangar or ItemFlags.AssetSafety &&
                    (row.GroupId is 12 or 340 or 448 or 649 || row.TypeId == 60))
                .Select(row => row.ItemId).ToHashSet();
            return new PyList([.. assets.Where(row => searchableContainers.Contains(row.LocationId) ||
                    (roots.LocationIds.Contains(row.LocationId) && row.Flag is ItemFlags.Hangar or ItemFlags.AssetSafety))
                .Select(row => InventoryWire.PackedRow(row))]);
        }

        var pending = new Queue<ItemRow>(await ContentsAsync(context, call.Session, call.Cancellation));
        var seen = new HashSet<long>();
        var rows = new List<ItemRow>();
        while (pending.TryDequeue(out var row))
        {
            if (!seen.Add(row.ItemId)) continue;
            rows.Add(row);
            if (!await items.CanReadSecureContainerAsync(row.ItemId, call.Session.SecureContainerGrants(), call.Cancellation))
                continue;
            var contents = await items.InContainerAsync(row.ItemId, call.Cancellation);
            var visible = new List<Item>();
            foreach (var item in contents)
            {
                if (item.OwnerId == character
                    || await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Query, call.Cancellation))
                    visible.Add(item);
            }
            foreach (var child in await RowsAsync(visible, call.Cancellation))
                pending.Enqueue(child);
        }

        return new PyList([.. rows.Select(row => InventoryWire.PackedRow(row))]);
    }

    [Method("GetAssetWorth")]
    public async ValueTask<PyValue> GetAssetWorth(ServiceCall call)
    {
        const int PlexTypeId = 44992;
        const int BlueprintCategoryId = 9;
        var context = ContextOf(call);
        var character = context is { Kind: Kind.GlobalAssets } ? context.ItemId : call.Session.CharacterId;
        if (character is not { } characterId)
            return Py.Tuple([Py.Number(0d), Py.Number(0d)]);

        var owned = await VisibleOwnedItemsAsync(call.Session, characterId, call.Cancellation);
        var roots = await GlobalAssetRootsAsync(owned, call.Cancellation);
        var typesById = await types.GetAsync(owned.Select(item => item.TypeId).Append(PlexTypeId), call.Cancellation);
        decimal assetWorth = 0m;
        decimal plexWorth = 0m;
        var plexUnitPrice = typesById.GetValueOrDefault(PlexTypeId)?.BasePrice ?? 0m;

        foreach (var item in owned.Where(item => roots.ItemIds.Contains(item.Id)))
        {
            if (item.Quantity == 0 || !typesById.TryGetValue(item.TypeId, out var type))
                continue;

            var units = item.Singleton ? 1 : Math.Max(0, item.Quantity);
            if (units == 0)
                continue;

            if (item.TypeId == PlexTypeId)
            {
                plexWorth += plexUnitPrice * units;
                continue;
            }

            if (type.CategoryId != BlueprintCategoryId && type.BasePrice > 0)
                assetWorth += type.BasePrice * units;
        }

        return Py.Tuple([
            Py.Number((double)Math.Round(assetWorth, 2, MidpointRounding.AwayFromZero)),
            Py.Number((double)Math.Round(plexWorth, 2, MidpointRounding.AwayFromZero))
        ]);
    }

    [Method("IsMyItemAtDockableLocation")]
    public async ValueTask<PyValue> IsMyItemAtDockableLocation(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } character || WireRead.Integer(call.Arg(0)) is not { } dockable
            || (DockedLocationOf(call.Session) != dockable && stations.Get(dockable) is null)
            || InventoryItemId(call.Arg(1) is PyObject row ? row.Args : call.Arg(1)) is not { } itemId
            || await items.GetAsync(itemId, call.Cancellation) is not { } item || item.OwnerId != character)
            return PyBool.False;
        var seen = new HashSet<long> { itemId };
        while (item.LocationId != dockable)
        {
            if (!seen.Add(item.LocationId) || await items.GetAsync(item.LocationId, call.Cancellation) is not { } parent)
                return PyBool.False;
            item = parent;
        }
        return PyBool.True;
    }

    private async Task<Item[]> CustomsContentsAsync(long officeId, long character, CancellationToken cancellationToken) =>
        (await items.InLocationAsync(officeId, character, cancellationToken))
            .Where(item => item.Flag == ItemFlags.Hangar).ToArray();

    /// <summary>
    /// The pilot's stack from its ship's hold into a customs office in its system (importExportUI.MoveFromInventory). Only the ship's hold is a
    /// source here: a station hangar is refused (shortcut: a station's hangar into an office in the station's system, when a walk needs it).
    /// The office's room is checked as the client checks it (NotEnoughSpace with the volume and the room left).
    /// </summary>
    private async ValueTask<PyValue> AddToCustomsOfficeAsync(ServiceCall call, long character, long itemId, long source, long officeId, long? quantity)
    {
        if (call.Session.GetInt("shipid") is not { } shipId || source != shipId || space?.SolarSystemOf(call.Session) is not { } system
            || await space.OpenAsync(call.Session, officeId, call.Cancellation) is null
            || await items.GetAsync(itemId, call.Cancellation) is not { } stack || stack.OwnerId != character || stack.LocationId != shipId
            || !CharacterShips.IsShipHoldFlag(stack.Flag)
            || await items.GetAsync(officeId, call.Cancellation) is not { } office || office.LocationId != system)
            return None;
        var moving = stack.Singleton ? stack.Quantity : Math.Min(quantity ?? stack.Quantity, stack.Quantity);
        if (moving <= 0)
            return None;
        // the office is not a cargo container (no room of the container model): its room is its type's capacity less what is in it
        var used = await ships.VolumeOfAsync(await CustomsContentsAsync(officeId, character, call.Cancellation), call.Cancellation);
        var required = await ships.VolumeOfAsync([stack with { Quantity = moving }], call.Cancellation);
        var available = Customs!.OfficeCapacity - used;
        if (required - available > 1e-5)
            throw MachoErrors.ThrowUserError("NotEnoughSpace", ("volume", new PyReal(required)), ("available", new PyReal(available)));
        var landed = await Customs!.MoveToOfficeAsync(call.Session, officeId, itemId, moving, call.Cancellation);
        return landed == 0 ? None : InventoryWire.Id(landed);
    }

    /// <summary>
    /// <c>GetCapacity(flag)</c>: how big the inventory is and how much is in it. Station hangars report the client's effectively unlimited capacity and zero used;
    /// ship holds and structure inventories report their actual capacity and contents.
    /// </summary>
    [Method("GetCapacity")]
    public async ValueTask<PyValue> GetCapacity(ServiceCall call)
    {
        if (ContextOf(call) is not { } context || call.Session.CharacterId is not { } character)
            return None;
        var flag = FlagOf(call);
        if (context.Kind == Kind.SharedShip)
            return space is not null
                && await space.OpenSharedShipBaysAsync(call.Session, context.ItemId, call.Cancellation, flag) is { } shared
                && await ships.RoomAsync(shared.Ship.OwnerId, shared.Ship.Id,
                    flag ?? (shared.FleetHangar ? CharacterShips.FleetHangarFlag : CharacterShips.ShipMaintenanceBayFlag), call.Cancellation) is { } sharedRoom
                ? KeyVal(sharedRoom.Capacity, sharedRoom.Used) : None;
        if (context.Kind == Kind.CorporationOffice)
            return await CurrentOfficeAsync(context, call.Session, call.Cancellation) is not null
                ? KeyVal(9_000_000_000_000_000d, 0) : None;
        if (context.Kind == Kind.Hangar && stations.Get(context.ItemId) is not null)
            return new PyObject(new PyStr("util.KeyVal"), new PyDict([
                new(new PyStr("capacity"), new PyReal(9_000_000_000_000_000d)),
                new(new PyStr("used"), new PyReal(0)),
            ]));
        if (context.Kind is Kind.Structure or Kind.Hangar)
        {
            if (await ControlledStructureAsync(call.Session, context.ItemId, call.Cancellation) is { } controlled)
                return await StructureCapacityAsync(controlled, flag, call.Cancellation);
            if (context.Kind == Kind.Structure)
                return None;
            if (flag is { } bay && IsStructureBayFlag(bay)
                && call.Session.GetInt("structureid") == context.ItemId)
            {
                if (await OwnedStructureHullAsync(call.Session, context.ItemId, call.Cancellation) is not { } hull)
                    return KeyVal(0, 0);
                return KeyVal(await StructureBayCapacityAsync(hull, bay, call.Cancellation),
                    await ships.VolumeOfAsync(await StructureBayContentsAsync(hull, bay, call.Cancellation), call.Cancellation));
            }
        }
        if (context.Kind == Kind.Ship)
        {
            if (space is not null && space.IsInSpace(call.Session) && flag == CharacterShips.DroneBayFlag)
            {
                return droneBays is not null
                    && await droneBays.RoomAsync(call.Session, context.ItemId, flag.Value, call.Cancellation) is { } inSpaceRoom
                    ? KeyVal(inSpaceRoom.Capacity, inSpaceRoom.Used)
                    : None;
            }
            if (await items.GetAsync(context.ItemId, call.Cancellation) is not { } hull)
                return None;
            if (hull.OwnerId != character
                && !await CanAccessCorporationItemAsync(call.Session, hull, CorporationHangarOperation.Query, call.Cancellation))
                return None;
            if (flag == CharacterShips.DroneBayFlag && hull.OwnerId == character
                && !await IsDockedShipContextAsync(call.Session, character, context.ItemId, call.Cancellation))
                return None;
            return await ships.RoomAsync(hull.OwnerId, context.ItemId, flag ?? CharacterShips.CargoFlag, call.Cancellation) is { } room
                ? KeyVal(room.Capacity, room.Used)
                : None;
        }
        if (context.Kind == Kind.Space)
            return None;
        if (context.Kind == Kind.CustomsOffice)
        {
            if (Customs is null || space is null || await space.OpenAsync(call.Session, context.ItemId, call.Cancellation) is null)
                return None;
            return flag is null or ItemFlags.Hangar
                ? KeyVal(Customs.OfficeCapacity, await ships.VolumeOfAsync(
                    await CustomsContentsAsync(context.ItemId, character, call.Cancellation), call.Cancellation))
                : KeyVal(0, 0);
        }
        if (context.Kind == Kind.Container)
        {
            if (await items.GetAsync(context.ItemId, call.Cancellation) is not { } container)
                return None;
            await RequireSecureVisibilityAsync(call.Session, context.ItemId, call.Cancellation);
            if (space?.IsInSpace(call.Session) == true && statics.Type(container.TypeId) is { GroupId: 365 } tower)
            {
                if (!await space.MayViewFromAsync(call.Session, container, call.Cancellation)) return None;
                var bay = flag ?? CharacterShips.ContainerFlag;
                if (bay is not (CharacterShips.ContainerFlag or 122)) return KeyVal(0, 0);
                var contents = await items.InContainerAsync(container.Id, call.Cancellation);
                return KeyVal(tower.Attributes.GetValueOrDefault(bay == 122 ? 1233 : 38),
                    await ships.VolumeOfAsync(contents.Where(item => item.Flag == bay), call.Cancellation));
            }
            if (space is not null && space.IsInSpace(call.Session) && statics.Type(container.TypeId) is { CategoryId: 23 } type &&
                (type.GroupId == CharacterShips.PosShipMaintenanceArrayGroup || CharacterShips.PosStorageFlag(type) is not null))
            {
                if (!await space.MayViewFromAsync(call.Session, container, call.Cancellation))
                    return None;
                if (CharacterShips.PosStorageFlag(type) is ItemFlags.Hangar or ItemFlags.HiSlot0)
                {
                    var bay = WireRead.Integer(call.Kwarg("flag") ?? call.Arg(0) ?? None) == 0 ? CharacterShips.ContainerFlag : flag ?? (int)context.FlagId;
                    if (!CharacterShips.IsPosStorageBay(type, bay)) return KeyVal(0, 0);
                    var owner = bay == ItemFlags.Hangar ? character : container.OwnerId;
                    var contents = await items.InLocationAsync(container.Id, owner, call.Cancellation);
                    return KeyVal(type.Attributes.GetValueOrDefault(38),
                        await ships.VolumeOfAsync(contents.Where(item => item.Flag == bay), call.Cancellation));
                }
            }
            else if (container.OwnerId != character &&
                !await CanAccessCorporationItemAsync(call.Session, container, CorporationHangarOperation.Query, call.Cancellation))
                return None;
            return await ships.ContainerRoomAsync(context.ItemId, call.Cancellation) is { } inside
                ? KeyVal(inside.Capacity, inside.Used)
                : None;
        }
        var station = StationOf(call.Session);
        var inHangar = station is { } at ? await StationItemsAsync(call.Session, character, at, call.Cancellation) : [];
        var used = await ships.VolumeOfAsync(inHangar.Where(item => flag is null || item.Flag == flag), call.Cancellation);
        return KeyVal(flag == CharacterShips.CargoFlag ? BareCargoCapacity : HangarCapacity, used);
    }

    /// <summary>Remaining turret hardpoints, as queried from the inventory service by the fitting client.</summary>
    [Method("GetAvailableTurretSlots")]
    public async ValueTask<PyValue> GetAvailableTurretSlots(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } character
            || await ships.LoadAsync(character, call.Cancellation) is not { } snapshot)
        {
            return new PyInt(0);
        }

        if (call.Session.GetInt("structureid") is { } structureId && structureId > 0 && call.Session.GetInt("shipid") == structureId)
        {
            if (await ControlledStructureAsync(call.Session, structureId, call.Cancellation) is not { } controlled)
                return new PyInt(0);
            // shortcut: base HUD hardpoints only; fitted structure weapon accounting belongs to ST-8.
            var world = new DogmaWorld(statics, character, structureId, structureId);
            world.Add(ItemDogma.Of(controlled.Structure, character, controlled.Structure.LocationId, controlled.Structure.Flag));
            return new PyInt(Math.Max(0L, (long)world.Get(structureId, BuiltInEffects.TurretSlotsLeft)));
        }
        var remaining = snapshot.World.Get(snapshot.Ship.Id, BuiltInEffects.TurretSlotsLeft);
        return new PyInt(Math.Max(0L, (long)remaining));
    }

    /// <summary>
    /// <c>StackAll(flag)</c>: the stacks of one type in the inventory become one. Answers True when something was stacked and None when nothing was; the client
    /// is told each stack that grew and each that went.
    /// </summary>
[Method("SetLabel")]
    public ValueTask<PyValue> SetLabel(ServiceCall call) => WithSecureMoveAsync(call, SetLabelCoreAsync);

    private async ValueTask<PyValue> SetLabelCoreAsync(ServiceCall call)
    {
        space?.RequirePublicMoveSettled(call.Session);
        if (call.Session.CharacterId is not { } character || WireRead.Integer(call.Arg(0)) is not { } itemId)
            return None;
        if (await items.GetAsync(itemId, call.Cancellation) is not { } item)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");

        var owner = item.OwnerId;
        var type = await types.GetAsync(item.TypeId, call.Cancellation);
        var isShip = type is { CategoryId: ShipCategory };
        if (type is { CategoryId: 23 } && item.Flag == ItemFlags.InSpace && space is not null)
        {
            if (!CanManageSecureContainer(call.Session, item))
                return None;
            var name = CharacterShips.NormalizeName(JsSemantics.StringValue(call.Arg(1)));
            if (name is not null && await space.RenameStarbaseAsync(call.Session, item, name, call.Cancellation) is { } starbase)
                PublishItemLabel(call.Session, starbase);
            return None;
        }
        var station = StationOf(call.Session);
        var isDockedContainer = station is { } at
            && await ships.IsOwnedDockedContainerAsync(itemId, owner, at, call.Cancellation);
        if (owner != character)
        {
            if (owner != call.Session.CorporationId)
                throw MachoErrors.ThrowUserError("SetNameNotYourStuff");
            if (await CorporationDivisionOfItemAsync(call.Session, item, owner, call.Cancellation) is not { } division
                || division.StationId != station)
                return None;
            if (!await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Take, call.Cancellation))
                throw MachoErrors.CorporationAccessDenied();
        }
        var isSpaceContainer = owner == character
            && item is { Flag: ItemFlags.InSpace, Singleton: true }
            && type is { GroupId: 12 or 340 or 448 or 649 }
            && space?.SolarSystemOf(call.Session) is { } system && item.LocationId == system;
        if (!isShip && !isDockedContainer && !isSpaceContainer)
            return None;

        var rawLabel = call.Arg(1) is PyNone ? null : JsSemantics.StringValue(call.Arg(1));
        var label = isShip
            ? CharacterShips.NormalizeName(rawLabel)
            : System.Text.RegularExpressions.Regex.Replace(rawLabel ?? "", "[\\r\\n]+", " ").Trim();
        if (!isShip && label is { Length: > 100 }) label = label[..100];
        if (string.IsNullOrEmpty(label))
            return None;

        // Refuse a stale authorization snapshot, and publish only the item returned after commit.
        if (await items.SetCustomNameAsync(item, label, call.Cancellation) is not { } updated)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        if (call.Session.GetInt("shipid") == itemId)
            call.Session.Set("shipName", new PyStr(updated.CustomName!));
        if (isDockedContainer && type is not null)
            ShipNotifications.SendItemChange(call.Session,
                new ItemChanged(updated, item.LocationId, item.Flag, item.Quantity), value => Row(value, type));
        PublishItemLabel(call.Session, updated);
        if (space is not null)
        {
            if (isShip && space.IsInSpace(call.Session))
                await space.RefreshShipNameAsync(call.Session, updated.Id, call.Cancellation);
            else if (isSpaceContainer)
                await space.RefreshContainerNameAsync(updated.Id, updated.CustomName!);
        }
        return None;
    }

    private static void PublishItemLabel(ClientSession session, Item item) =>
        session.SendNotification("OnCfgDataChanged", "charid", new PyStr("evelocations"),
            new PyList([InventoryWire.Id(item.Id), new PyWString(item.CustomName!), PyNone.Instance,
                new PyReal(0), new PyReal(0), new PyReal(0), PyNone.Instance]));

    private static List<(long SourceId, long DestinationId, long Quantity)> MergeOperations(ServiceCall call)
    {
        var operations = call.Arg(0) switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => [],
        };

        var parsedOperations = new List<(long SourceId, long DestinationId, long Quantity)>(operations.Count);
        foreach (var operation in operations)
        {
            if (operation is not PyTuple { Items.Count: >= 3 } triple
                || WireRead.Integer(triple.Items[0]) is not { } sourceId || sourceId <= 0
                || WireRead.Integer(triple.Items[1]) is not { } destinationId || destinationId <= 0
                || WireRead.Integer(triple.Items[2]) is not { } quantity || quantity < 0)
                throw MachoErrors.ThrowUserError("INVENTORY_OPERATION_INVALID");
            parsedOperations.Add((sourceId, destinationId, quantity));
        }
        return parsedOperations;
    }

    /// <summary>Drops stacks from another hold in reach onto stacks of this one: each is moved under the rules of <c>Add</c>, then joined.</summary>
    private async ValueTask<PyValue> MergeAcrossSpaceAsync(ServiceCall call, Context context, long character, long sourceContainer)
    {
        var moved = false;
        foreach (var (sourceId, destinationId, quantity) in MergeOperations(call))
        {
            if (await items.GetAsync(sourceId, call.Cancellation) is not { Singleton: false } from || from.LocationId != sourceContainer ||
                await items.GetAsync(destinationId, call.Cancellation) is not { Singleton: false } to || to.LocationId != context.ItemId ||
                from.TypeId != to.TypeId || to.OwnerId != character || Eve.Fitting.Slots.IsSlotFlag(from.Flag) ||
                context.Kind == Kind.Ship && !CharacterShips.IsShipHoldFlag(to.Flag) || quantity > from.Quantity)
                continue;

            var count = quantity == 0 ? from.Quantity : quantity;
            if (await space!.MoveAsync(call.Session, sourceId, sourceContainer, context.ItemId, count,
                    context.Kind == Kind.Ship ? to.Flag : null, call.Cancellation) is not { } arrived)
                continue;
            moved = true;
            if (arrived == destinationId)
                continue;

            var (changes, _) = await ships.MergeInventoryStacksAsync(character, null, null, [(arrived, destinationId, count)],
                (stack, target, _, _, _) => Task.FromResult(stack.OwnerId == character && stack.LocationId == context.ItemId &&
                    target.LocationId == context.ItemId && stack.Flag == target.Flag), call.Cancellation);
            await SendStackChangesAsync(call.Session, changes, null);
        }
        return moved ? PyBool.True : None;
    }

    [Method("MultiMerge")]
    public ValueTask<PyValue> MultiMerge(ServiceCall call) => WithSecureMoveAsync(call, MultiMergeCoreAsync);

    private async ValueTask<PyValue> MultiMergeCoreAsync(ServiceCall call)
    {
        RequireMutableInventory(call);
        if (ContextOf(call) is not { Kind: Kind.Hangar or Kind.Ship or Kind.Container or Kind.CorporationOffice } context ||
            call.Session.CharacterId is not { } character || WireRead.Integer(call.Arg(1)) is not { } sourceContainer)
            return None;

        if (space?.IsInSpace(call.Session) == true && sourceContainer != context.ItemId &&
            (context.Kind == Kind.Container || context.Kind == Kind.Ship && call.Session.GetInt("shipid") == context.ItemId))
            return await MergeAcrossSpaceAsync(call, context, character, sourceContainer);

        var station = DockedLocationOf(call.Session);
        int? activeSystem = null;
        if (space?.IsInSpace(call.Session) == true)
        {
            if (context.Kind != Kind.Ship || call.Session.GetInt("shipid") != context.ItemId ||
                sourceContainer != context.ItemId || space.SolarSystemOf(call.Session) is not { } system)
                return None;
            activeSystem = system;
        }
        else if (station is null)
            return None;

        var office = context.Kind == Kind.CorporationOffice
            ? await CurrentOfficeAsync(context, call.Session, call.Cancellation) : null;
        if (context.Kind == Kind.CorporationOffice && (office is null || !office.Matches(sourceContainer)))
            return None;
        Item? storage = null;
        if (context.Kind is Kind.Ship or Kind.Container)
        {
            storage = await items.GetAsync(context.ItemId, call.Cancellation);
            if (storage is null || context.Kind == Kind.Ship && station is not null && storage.LocationId != station)
                return None;
            if (context.Kind == Kind.Container)
                await RequireSecureVisibilityAsync(call.Session, context.ItemId, call.Cancellation);
        }
        var destination = context.Kind == Kind.Hangar ? station!.Value : context.ItemId;
        var corporationId = call.Session.CorporationId;
        var parsedOperations = MergeOperations(call);
        var (changes, refusal) = await ships.MergeInventoryStacksAsync(character, storage, activeSystem, parsedOperations,
            async (from, to, connection, transaction, token) =>
            {
                if (office is not null)
                {
                    return MatchesOfficeSource(from, office) && MatchesOfficeSource(to, office) && from.Flag == to.Flag &&
                        await AuthorizeOfficeStackAsync(character, office, from.Flag, connection, transaction, token);
                }
                if (from.LocationId != sourceContainer || to.LocationId != destination)
                    return false;
                if (activeSystem is not null && (!CharacterShips.IsShipHoldFlag(from.Flag) || !CharacterShips.IsShipHoldFlag(to.Flag)))
                    return false;
                if (from.OwnerId == character)
                    return true;
                return activeSystem is null && station is { } at && corporationId > 0 && from.OwnerId == corporationId &&
                    await AuthorizeCorporateSourceAsync(connection, transaction, character, corporationId, at, from.Id, null, token) &&
                    await AuthorizeCorporateSourceAsync(connection, transaction, character, corporationId, at, to.Id, null, token);
            }, call.Cancellation);
        if (refusal is not null)
            throw ShipErrors.Of(refusal, statics);
        await SendStackChangesAsync(call.Session, changes, office);
        return changes.Count > 0 ? PyBool.True : None;
    }

    [Method("QALockItem")]
    public ValueTask<PyValue> QALockItem(ServiceCall call) => SetQaItemLockAsync(call, locked: true);

    [Method("QAUnlockItem")]
    public ValueTask<PyValue> QAUnlockItem(ServiceCall call) => SetQaItemLockAsync(call, locked: false);

    private async ValueTask<PyValue> SetQaItemLockAsync(ServiceCall call, bool locked)
    {
        GameMasterRoles.Require(call.Session, GameMasterRoles.Gml | GameMasterRoles.WorldMod);
        if (ContextOf(call) is not { Kind: Kind.Hangar or Kind.CorporationOffice or Kind.Container or Kind.Ship or Kind.Structure } context
            || WireRead.Integer(call.Arg(0)) is not { } itemId || itemId <= 0)
            return None;
        var office = context.Kind == Kind.CorporationOffice ? await CurrentOfficeAsync(context, call.Session, call.Cancellation) : null;
        if (context.Kind == Kind.CorporationOffice && office is null)
            return None;
        await items.SetQaLockAsync(itemId,
            item => office is null ? item.LocationId == context.ItemId : MatchesOfficeSource(item, office),
            locked, call.Cancellation);
        return None;
    }

    [Method("StackAll")]
    public ValueTask<PyValue> StackAll(ServiceCall call) => WithSecureMoveAsync(call, StackAllCoreAsync);

    private async ValueTask<PyValue> StackAllCoreAsync(ServiceCall call)
    {
        RequireMutableInventory(call);
        if (ContextOf(call) is not { } context || context.Kind is Kind.Structure or Kind.SharedShip or Kind.OrbitalMaterialBay
            || call.Session.CharacterId is not { } character)
        {
            return None;
        }
        if (context.Kind == Kind.CorporationOffice)
        {
            if (await CurrentOfficeAsync(context, call.Session, call.Cancellation) is not { } office)
                return None;
            if (FlagOf(call) is not { } division || !ItemFlags.IsCorporationHangar(division))
                return None;
            if (!await CanTakeOfficeDivisionAsync(character, office, division, call.Cancellation))
                throw OfficeAccessDenied();

            var officeChanges = await ships.StackAllAsync(character, office.OfficeId, division, call.Cancellation, office.CorporationId,
                [office.StationId, office.ItemId, office.OfficeId],
                (connection, transaction, token) => AuthorizeOfficeStackAsync(character, office, division, connection, transaction, token));
            await SendStackChangesAsync(call.Session, officeChanges, office);
            return officeChanges.Count > 0 ? PyBool.True : None;
        }
        if (context.Kind == Kind.CustomsOffice
            && (space is null || await space.OpenAsync(call.Session, context.ItemId, call.Cancellation) is null))
            return None;
        var container = context.Kind switch
        {
            Kind.Hangar => StationOf(call.Session),
            Kind.Space => null,
            _ => context.ItemId,
        };
        if (container is not { } place)
        {
            return None;
        }
        if (context.Kind == Kind.Container)
            await RequireSecureVisibilityAsync(call.Session, place, call.Cancellation);
        var containerHangar = context is { Kind: Kind.Container, FlagId: CharacterShips.ContainerFlag };
        var flag = FlagOf(call) ?? context.Kind switch
        {
            Kind.Hangar or Kind.CustomsOffice => ItemFlags.Hangar,
            Kind.Container when containerHangar => (int?)null,
            Kind.Container => await items.GetAsync(place, call.Cancellation) is { } stackContainer
                && await types.GetAsync(stackContainer.TypeId, call.Cancellation) is { GroupId: AuditContainerGroup }
                ? (int?)null : CharacterShips.ContainerFlag,
            _ => CharacterShips.CargoFlag,
        };
        var ownerId = character;
        if (context.Kind == Kind.Hangar && flag is { } divisionFlag && ItemFlags.IsCorporationHangar(divisionFlag))
        {
            var corporationId = call.Session.CorporationId;
            if (corporationId <= 0
                || !await CorporationAccessAsync(character, corporationId, place, divisionFlag,
                    CorporationHangarOperation.Take, call.Cancellation))
                throw MachoErrors.CorporationAccessDenied();
            ownerId = corporationId;
        }
        var changes = stackAll is null
            ? await ships.StackAllAsync(character, place, flag, call.Cancellation, ownerId, containerHangar: containerHangar)
            : await stackAll(character, place, flag, ownerId, call.Cancellation);
        foreach (var change in changes)
        {
            ShipNotifications.SendItemChange(call.Session, change, item => DogmaRow(item));
        }
        return changes.Count > 0 ? PyBool.True : None;
    }

    /// <summary>
    /// <c>Add(itemID, sourceLocationID, qty=None, flag=None)</c>: moves an item into this inventory: a module into a slot of the ship (or the first
    /// free one), a module out of its slot into the hangar, goods into the cargo hold. Answers the id of the item that moved, and the client is
    /// told what changed. What cannot be done is answered with a message or, for an item that is not there, with None.
    /// </summary>
private async ValueTask<bool> IsDockedShipContextAsync(ClientSession session, long characterId, long shipId, CancellationToken cancellationToken)
    {
        if (StationOf(session) is not { } station || await items.GetAsync(shipId, cancellationToken) is not { } ship)
        {
            return false;
        }
        return ship.OwnerId == characterId
            && ship.LocationId == station
            && await types.GetAsync(ship.TypeId, cancellationToken) is { CategoryId: ShipCategory };
    }

    [Method("Add")]
    public ValueTask<PyValue> Add(ServiceCall call) => WithSecureMoveAsync(call, AddCoreAsync);

    private async ValueTask<PyValue> AddCoreAsync(ServiceCall call)
    {
        var flagValue = call.Kwarg("flag");
        var flag = flagValue is not null ? Flag(flagValue) : null;
        var bayFlag = flag is { } requested && CharacterShips.IsDockedStructureStorageFlag(requested);
        var context = ContextOf(call);
        var withdrawFromStructure = context?.Kind == Kind.Structure && flag == ItemFlags.Hangar;
        var source = WireRead.Integer(call.Arg(1)) ?? 0;
        var fitting = context is not null && IsControlledFittingMove(call, context, source, flagValue);
        RequireMutableInventory(call, allowStructure: flag == ItemFlags.StructureDeed || bayFlag || fitting || withdrawFromStructure);
        if (context is null
            || call.Session.CharacterId is not { } character
            || WireRead.Integer(call.Arg(0)) is not { } itemId
            || context.Kind == Kind.Space)
            return None;
        if (!fitting && await DockedStructureFittingTargetAsync(call, context, source, itemId, flagValue, flag) is { } structureId)
            return await MoveControlledFitItemAsync(call, structureId, character, itemId, flag);
        if (context.Kind == Kind.Structure && (bayFlag || withdrawFromStructure)
            && await ControlledStructureAsync(call.Session, context.ItemId, call.Cancellation) is null)
            throw StructureBayAccessDenied();
        if (fitting)
        {
            var fitted = await MoveControlledFitItemAsync(call, context.ItemId, character, itemId, flag);
            if (flag != ItemFlags.Hangar || fitted is not PyNone)
                return fitted;
        }
        var office = context.Kind == Kind.CorporationOffice
            ? await RequireOfficeDestinationAsync(context, call, flag) : null;
        await RejectDeedRemovalAsync(call, source, [itemId]);
        if (flag == ItemFlags.StructureDeed)
            return await InstallCoreAsync(call, context, source, [itemId]) is { } core ? InventoryWire.Id(core) : None;
        long? quantity = (call.Kwarg("qty") ?? call.Kwarg("quantity")) is { } asked ? WireRead.Integer(asked) : null;
        if (await RecoverAssetSafetyAsync(call, context, source, [itemId], quantity, flag, bulk: false) is { } recovered)
            return recovered;
        if (context.Kind == Kind.OrbitalMaterialBay)
        {
            if (Customs is not IOrbitalConstruction construction || flag is not (null or ItemFlags.SpecializedMaterialBay))
                return None;
            var moved = await construction.LoadMaterialsAsync(call.Session, context.ItemId, source, [itemId], quantity, call.Cancellation);
            return moved.Count == 1 ? InventoryWire.Id(moved[0]) : None;
        }
        if (context.Kind == Kind.CustomsOffice)
            return Customs is not null && flag is null or ItemFlags.Hangar
                ? await AddToCustomsOfficeAsync(call, character, itemId, source, context.ItemId, quantity)
                : None;
        if (space is not null && space.IsInSpace(call.Session))
        {
            if (context.Kind == Kind.SharedShip)
            {
                if (source != call.Session.GetInt("shipid") || flag is not (null or CharacterShips.FleetHangarFlag))
                    return None;
                return await space.MoveAsync(call.Session, itemId, source, context.ItemId, quantity,
                    CharacterShips.FleetHangarFlag, call.Cancellation) is { } deposited ? InventoryWire.Id(deposited) : None;
            }
            if (context.SpaceContainerAtBind is { } module && CharacterShips.PosStorageFlag(statics.Type(module.TypeId)) is not null)
            {
                var bay = flagValue is not null && WireRead.Integer(flagValue) == 0 ? CharacterShips.ContainerFlag : flag;
                return await space.MoveAsync(call.Session, itemId, source, context.ItemId, quantity, bay, call.Cancellation) is { } stored
                    ? InventoryWire.Id(stored) : None;
            }
            if (context.Kind == Kind.Ship && context.ItemId == call.Session.GetInt("shipid") &&
                flag is { } chargeSlot && Eve.Fitting.Slots.IsSlotFlag(chargeSlot) && TopUpFittedChargeInSpaceAsync is { } topUp)
            {
                var result = await topUp(call.Session, context.ItemId, chargeSlot, [itemId], source, quantity, call.Cancellation);
                if (result.Handled)
                    return result.ChargeItemId > 0 ? InventoryWire.Id(result.ChargeItemId) : None;
            }
            if (await TryDepotMoveAsync(call, context, source, [itemId], flag, quantity, bulk: false) is { } refitted)
                return refitted;
            if (context.Kind == Kind.Ship && flag == CharacterShips.DroneBayFlag)
            {
                return droneBays is not null
                    && await droneBays.AddAsync(call.Session, itemId, source, context.ItemId, flag.Value, quantity, call.Cancellation) is { } drone
                    ? InventoryWire.Id(drone)
                    : None;
            }
            if (context.Kind == Kind.Ship && source == context.ItemId && flag is { } hold && CharacterShips.IsShipHoldFlag(hold))
            {
                switch (await ships.MoveAsync(character, itemId, source, context.ItemId, hold, quantity, call.Cancellation))
                {
                    case ShipChanged changed:
                        ShipNotifications.Send(call.Session, character, changed, DogmaRow, Py.FileTimeFromUnixMs(nowUnixMs()));
                        return InventoryWire.Id(changed.ItemId);
                    case ShipRefused refused:
                        throw ShipErrors.Of(refused, statics);
                    default:
                        return None;
                }
            }
            return await space.MoveAsync(call.Session, itemId, source, context.ItemId, quantity, flag, call.Cancellation) is { } moved
                ? InventoryWire.Id(moved)
                : None;
        }

        if (context.Kind == Kind.SharedShip || DockedLocationOf(call.Session) is not { } dockedLocation
            || (context.Kind is Kind.Hangar or Kind.Structure && context.ItemId != dockedLocation)
            || await items.GetAsync(itemId, call.Cancellation) is not { } item)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        if (item.Flag == ItemFlags.AssetSafety)
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        var fromOffice = false;
        if (item.LocationId != source || item.OwnerId != character && source != dockedLocation
            && ItemFlags.IsCorporationHangar(item.Flag))
        {
            office ??= await NpcOfficeAtAsync(call.Session, call.Cancellation);
            if (office is not null && office.Matches(source))
            {
                if (!MatchesOfficeSource(item, office))
                    throw MachoErrors.ThrowUserError("FakeItemNotFound");
                source = item.LocationId;
                fromOffice = true;
            }
            else if (item.LocationId != source)
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
        }
        var corporationId = call.Session.CorporationId;
        var bayDestination = bayFlag && context.Kind is (Kind.Hangar or Kind.Structure)
            && call.Session.GetInt("structureid") == context.ItemId;
        var bayHull = await StructureMoveHullAsync(call, item, bayDestination ? context.ItemId : null);
        if (bayDestination && bayHull is null)
            throw StructureBayAccessDenied();
        var baySourceFlag = IsStructureBaySource(item, bayHull) ? item.Flag : (int?)null;
        if (withdrawFromStructure && baySourceFlag is null)
            throw StructureBayAccessDenied();
        long? sourceOwnerId = null;
        if (item.OwnerId != character)
        {
            if (corporationId <= 0 || item.OwnerId != corporationId
                || !(fromOffice
                    ? await CanTakeFromOfficeAsync(character, item, office!, call.Cancellation)
                    : baySourceFlag is not null || await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Take, call.Cancellation)))
            {
                if (fromOffice || corporationId > 0 && item.OwnerId == corporationId)
                    throw OfficeAccessDenied();
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
            }
            sourceOwnerId = corporationId;
        }
        long? destinationOwnerId = null;
        if (bayDestination)
            destinationOwnerId = bayHull!.OwnerId;
        else if (context.Kind == Kind.CorporationOffice)
            destinationOwnerId = office!.CorporationId;
        else if (context.Kind == Kind.Hangar && flag is { } corpDivision && ItemFlags.IsCorporationHangar(corpDivision))
        {
            if (corporationId <= 0
                || !await CorporationAccessAsync(character, corporationId, dockedLocation, corpDivision, CorporationHangarOperation.Deposit, call.Cancellation))
                throw OfficeAccessDenied();
            destinationOwnerId = corporationId;
        }
        else if (context.Kind is Kind.Container or Kind.Ship
            && await items.GetAsync(context.ItemId, call.Cancellation) is { OwnerId: var targetOwner }
            && targetOwner != character)
        {
            if (corporationId <= 0 || targetOwner != corporationId
                || await items.GetAsync(context.ItemId, call.Cancellation) is not { } targetContainer
                || !await CanAccessCorporationItemAsync(call.Session, targetContainer, CorporationHangarOperation.Deposit, call.Cancellation))
                throw OfficeAccessDenied();
            destinationOwnerId = corporationId;
        }
        if (context.Kind == Kind.Ship && flag == CharacterShips.DroneBayFlag
            && !await IsDockedShipContextAsync(call.Session, character, context.ItemId, call.Cancellation))
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        (long StationId, int Flag)? officeSource = fromOffice ? (office!.StationId, item.Flag) : null;
        Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, CancellationToken, Task<bool>>? authorizeOfficeTake =
            sourceOwnerId is { } owner && baySourceFlag is null
                ? (connection, transaction, token) => AuthorizeCorporateSourceAsync(connection, transaction, character, owner,
                    dockedLocation, itemId, fromOffice ? office : null, token,
                    capsuleerDelivery: item.Flag == ItemFlags.CapsuleerDeliveries)
                : null;
        ShipOutcome outcome;
        if (context.Kind == Kind.Container)
        {
            outcome = await ships.MoveContainerAsync(character, itemId, source, context.ItemId, quantity, flag,
                call.Cancellation, sourceOwnerId, destinationOwnerId, structureSourceFlag: baySourceFlag, officeSource: officeSource,
                authorizeOfficeTake: authorizeOfficeTake);
        }
        else
        {
            var destination = context.Kind == Kind.CorporationOffice ? office!.StationId : context.ItemId;
            outcome = await ships.MoveAsync(character, itemId, source, destination, flag, quantity,
                call.Cancellation, sourceOwnerId, destinationOwnerId,
                structureHull: bayHull, structureSourceFlag: baySourceFlag, officeSource: officeSource,
                authorizeOfficeTake: authorizeOfficeTake, loadFittedCharge: context.Kind == Kind.Ship);
        }
        switch (outcome)
        {
            case Reloaded loaded:
                ShipNotifications.SendAmmo(call.Session, character, loaded, DogmaRow, Py.FileTimeFromUnixMs(nowUnixMs()));
                return loaded.ChargeItemId > 0 ? InventoryWire.Id(loaded.ChargeItemId) : None;
            case ShipChanged changed:
                await SendDockedMoveAsync(call.Session, character, changed, office);
                NotifyStructureBayMove(call.Session, bayHull, changed);
                return InventoryWire.Id(changed.ItemId);
            case ShipRefused refused:
                throw ShipErrors.Of(refused, statics);
            default:
                throw MachoErrors.ThrowUserError("FakeItemNotFound");
        }
    }

    private async Task<bool> AuthorizeCorporateSourceAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        long character, long corporation, long location, long itemId, NpcCorporationOffice? office, CancellationToken token,
        bool capsuleerDelivery = false)
    {
        if (LockCorporationHangarTakeAsync is not { } check) return false;
        var current = await items.LockAndGetAsync(connection, transaction, itemId, token);
        if (capsuleerDelivery)
            return office is null && current is { Flag: ItemFlags.CapsuleerDeliveries } &&
                current.OwnerId == corporation && current.LocationId == location &&
                await check(connection, transaction, character, corporation, location, current.Flag, token);
        var visited = new HashSet<long>();
        while (current is not null && current.OwnerId == corporation && visited.Add(current.Id))
        {
            if (office is not null ? office.Contains(current.LocationId) : current.LocationId == location)
                return ItemFlags.IsCorporationHangar(current.Flag) &&
                    await check(connection, transaction, character, corporation, location, current.Flag, token);
            current = await items.LockAndGetAsync(connection, transaction, current.LocationId, token);
        }
        return false;
    }

    /// <summary>
    /// <c>MultiAdd(itemIDs, sourceLocationID, flag=None)</c>: the loot window's "Loot All": what is in a can or a wreck beside the ship goes into its hold at once (room for all of it, or nothing moves).
    /// Answers True when something moved; a batch of which nothing could be moved is the message the client shows. Only the hold in space is served: elsewhere the answer is None.
    /// </summary>
    /// <summary>Splits part of a docked stack in place, preserving its owner, location and flag.</summary>
    [Method("SplitStack")]
    public async ValueTask<PyValue> SplitStack(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } character
            || WireRead.Integer(call.Arg(0)) is not { } station || DockedLocationOf(call.Session) != station)
            throw MachoErrors.ThrowUserError("CanOnlyDoInStations");
        if (WireRead.Integer(call.Arg(1)) is not { } itemId || WireRead.Integer(call.Arg(2)) is not { } quantity
            || WireRead.Integer(call.Arg(3)) is not { } ownerId || quantity <= 0)
            return None;
        if (await items.GetAsync(itemId, call.Cancellation) is not { } item
            || item.OwnerId != ownerId || item.Singleton || quantity >= item.Quantity
            || (ownerId != character && ownerId != call.Session.CorporationId))
            return None;

        var office = ownerId == character ? null : await OfficeAtAsync(call.Session, call.Cancellation);
        var inOffice = office is not null && office.StationId == station && MatchesOfficeSource(item, office);
        if (ownerId != character)
        {
            var canSplit = inOffice
                ? await CorporationAccessAsync(character, ownerId, station, item.Flag, CorporationHangarOperation.Take, call.Cancellation)
                : await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Take, call.Cancellation)
                    && await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Deposit, call.Cancellation);
            if (!canSplit)
            {
                if (inOffice)
                    throw OfficeAccessDenied();
                return None;
            }
        }

        var outcome = await ships.SplitStackAsync(character, itemId, station, ownerId, quantity, call.Cancellation,
            authorizedOfficeStack: inOffice ? (item.LocationId, item.Flag) : null);
        switch (outcome)
        {
            case ShipChanged changed:
                await SendDockedMoveAsync(call.Session, character, changed, office);
                return None;
            case ShipRefused refused:
                throw ShipErrors.Of(refused, statics);
            default:
                return None;
        }
    }

    [Method("MultiAdd")]
    public ValueTask<PyValue> MultiAdd(ServiceCall call) => WithSecureMoveAsync(call, MultiAddCoreAsync);

    private async ValueTask<PyValue> MultiAddCoreAsync(ServiceCall call)
    {
        var flagValue = call.Kwarg("flag");
        var explicitFlag = flagValue is not null ? Flag(flagValue) : null;
        var context = ContextOf(call);
        var withdrawFromStructure = context?.Kind == Kind.Structure && explicitFlag == ItemFlags.Hangar;
        var sourceId = WireRead.Integer(call.Arg(1));
        var fitting = context is not null && sourceId is { } at && IsControlledFittingMove(call, context, at, flagValue);
        var storageMove = explicitFlag is { } storage && CharacterShips.IsDockedStructureStorageFlag(storage);
        RequireMutableInventory(call, allowStructure: explicitFlag == ItemFlags.StructureDeed || storageMove || fitting || withdrawFromStructure);
        if (context is null
            || context.Kind is not (Kind.Ship or Kind.Container or Kind.Hangar or Kind.Structure or Kind.CorporationOffice or Kind.SharedShip or Kind.OrbitalMaterialBay)
            || sourceId is not { } source)
            return None;
        var requestedIds = call.Arg(0) switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => [],
        };
        IReadOnlyList<long> ids = [.. requestedIds.Select(WireRead.Integer).OfType<long>().Distinct()];
        if (ids.Count == 0) return None;
        var safetyQuantity = WireRead.Integer(call.Kwarg("qty") ?? call.Kwarg("quantity") ?? None);
        if (await RecoverAssetSafetyAsync(call, context, source, ids, safetyQuantity, explicitFlag, bulk: true) is { } recovered)
            return recovered;
        if (fitting && explicitFlag != ItemFlags.Hangar && call.Session.CharacterId is { } fitter)
        {
            var fitted = false;
            foreach (var itemId in ids)
                if (await MoveControlledFitItemAsync(call, context.ItemId, fitter, itemId, explicitFlag) is not PyNone)
                    fitted = true;
            return fitted ? PyBool.True : None;
        }
        if (context.Kind == Kind.Structure && (storageMove || withdrawFromStructure)
            && await ControlledStructureAsync(call.Session, context.ItemId, call.Cancellation) is null)
            throw StructureBayAccessDenied();
        var quantityValue = call.Kwarg("qty");
        if (quantityValue is null or PyNone) quantityValue = call.Kwarg("quantity");
        long? quantity = quantityValue is not null && WireRead.Integer(quantityValue) is { } amount && amount > 0 ? amount : null;
        var requestedFlag = flagValue is null ? context.FlagId : flagValue is PyNone ? 0L : WireRead.Integer(flagValue);
        if (requestedFlag is not { } flag || flag is < int.MinValue or > int.MaxValue)
            return None;
        if (context.Kind == Kind.OrbitalMaterialBay)
            return flag == ItemFlags.SpecializedMaterialBay && Customs is IOrbitalConstruction construction &&
                (await construction.LoadMaterialsAsync(call.Session, context.ItemId, source, ids, quantity, call.Cancellation)).Count > 0
                ? PyBool.True : None;
        var office = context.Kind == Kind.CorporationOffice
            ? await RequireOfficeDestinationAsync(context, call, (int)flag) : null;
        await RejectDeedRemovalAsync(call, source, ids);
        if (flag == ItemFlags.StructureDeed)
            return await InstallCoreAsync(call, context, source, ids) is not null ? PyBool.True : None;
        var corporationId = call.Session.CorporationId;
        var bayDestination = context.Kind is Kind.Hangar or Kind.Structure
            && call.Session.GetInt("structureid") == context.ItemId
            && CharacterShips.IsDockedStructureStorageFlag((int)flag);
        var corporationDestination = context.Kind is Kind.Hangar or Kind.CorporationOffice
            && ItemFlags.IsCorporationHangar((int)flag);
        var personalHangarDestination = context.Kind is (Kind.Hangar or Kind.Structure) && flag == ItemFlags.Hangar;
        if (context.Kind == Kind.Container && flag is CharacterShips.ContainerFlag or 122 && space?.IsInSpace(call.Session) == true &&
            context.SpaceContainerAtBind is { } tower && statics.Type(tower.TypeId)?.GroupId == 365)
        {
            return await space.MoveAllAsync(call.Session, ids, source, context.ItemId, (int)flag, quantity, call.Cancellation) == true
                ? PyBool.True : None;
        }
        if (context.Kind == Kind.Container && space?.IsInSpace(call.Session) == true &&
            context.SpaceContainerAtBind is { } array && CharacterShips.PosStorageFlag(statics.Type(array.TypeId)) is not null)
        {
            return await space.MoveAllAsync(call.Session, ids, source, context.ItemId, (int)flag, quantity, call.Cancellation) == true
                ? PyBool.True : None;
        }
        if (context.SpaceContainerAtBind?.CustomInfo == ISpaceContainers.EpicDeliveryMarker && space?.IsInSpace(call.Session) == true)
        {
            if (quantityValue is not (null or PyNone) && quantity is null) return None;
            return await space.MoveAllAsync(call.Session, ids, source, context.ItemId,
                flag == 0 ? CharacterShips.ContainerFlag : (int)flag, quantity, call.Cancellation) == true ? PyBool.True : None;
        }
        var fittedChargeSlot = context.Kind == Kind.Ship && Eve.Fitting.Slots.IsSlotFlag((int)flag);
        if (fittedChargeSlot && context.ItemId == call.Session.GetInt("shipid") &&
            space?.IsInSpace(call.Session) == true && TopUpFittedChargeInSpaceAsync is { } topUp)
        {
            var result = await topUp(call.Session, context.ItemId, (int)flag, ids, source, quantity, call.Cancellation);
            if (result.Handled)
                return result.Accepted ? PyBool.True : None;
        }
        if (await TryDepotMoveAsync(call, context, source, ids, (int)flag, quantity, bulk: true) is { } refitted)
            return refitted;
        if (context.Kind == Kind.Container && flag is CharacterShips.CargoFlag or CharacterShips.ContainerFlag &&
            space?.IsInSpace(call.Session) == true &&
            context.SpaceContainerAtBind is { } depot && statics.Type(depot.TypeId)?.GroupId == MobileDepotGroup)
        {
            return await space.MoveAllAsync(call.Session, ids, source, context.ItemId, (int)flag, quantity, call.Cancellation) == true
                ? PyBool.True : None;
        }
        if (context.Kind == Kind.Container && flag is 0 or CharacterShips.ContainerFlag or CharacterShips.CargoFlag &&
            space?.IsInSpace(call.Session) == true)
        {
            return await space.MoveAllAsync(call.Session, ids, source, context.ItemId, (int)flag, quantity, call.Cancellation) == true
                ? PyBool.True : None;
        }
        if (flag != 0 && !fittedChargeSlot && !CharacterShips.IsShipHoldFlag((int)flag) && !corporationDestination && !personalHangarDestination && !bayDestination)
            return None;

        if (space is not null && space.IsInSpace(call.Session))
        {
            if (context.Kind == Kind.Ship && flag == CharacterShips.ShipMaintenanceBayFlag && source == context.ItemId
                && call.Session.GetInt("shipid") == context.ItemId && call.Session.CharacterId is { } pilot)
            {
                switch (await ships.MoveAllInSpaceAsync(pilot, ids, source, (int)flag, call.Cancellation, quantity, betweenHolds: true))
                {
                    case ShipChanged changed:
                        ShipNotifications.Send(call.Session, pilot, changed, DogmaRow, Py.FileTimeFromUnixMs(nowUnixMs()));
                        return PyBool.True;
                    case ShipRefused refused:
                        throw ShipErrors.Of(refused, statics);
                    default:
                        throw MachoErrors.ThrowUserError("FakeItemNotFound");
                }
            }
            if (context.Kind == Kind.SharedShip)
            {
                if (source != call.Session.GetInt("shipid") || flag != CharacterShips.FleetHangarFlag) return None;
            }
            else if (context.Kind != Kind.Ship || (source == context.ItemId
                ? !CharacterShips.IsShipHoldFlag((int)flag)
                : flag != CharacterShips.CargoFlag)) return None;
            return await space.MoveAllAsync(call.Session, ids, source, context.ItemId, (int)flag, quantity, call.Cancellation) switch
            {
                true => PyBool.True,
                false => PyBool.False,
                null => None,
            };
        }
        if (context.Kind == Kind.SharedShip || DockedLocationOf(call.Session) is not { } dockedLocation || call.Session.CharacterId is not { } character
            || (context.Kind is Kind.Hangar or Kind.Structure && context.ItemId != dockedLocation)) return None;

        var fromOffice = false;
        if (source != dockedLocation && (office ?? await NpcOfficeAtAsync(call.Session, call.Cancellation)) is { } sourceOffice
            && sourceOffice.Matches(source))
        {
            // Check the batch before changing any stacks; the station also holds personal items.
            foreach (var itemId in ids)
            {
                if (await items.GetAsync(itemId, call.Cancellation) is not { } item || !MatchesOfficeSource(item, sourceOffice))
                    throw MachoErrors.ThrowUserError("FakeItemNotFound");
                if (!await CanTakeFromOfficeAsync(character, item, sourceOffice, call.Cancellation))
                    throw OfficeAccessDenied();
            }
            office = sourceOffice;
            fromOffice = true;
        }

        long? destinationOwnerId = null;
        var destinationHull = bayDestination
            ? await OwnedStructureHullAsync(call.Session, context.ItemId, call.Cancellation) ?? throw StructureBayAccessDenied()
            : null;
        if (destinationHull is not null)
            destinationOwnerId = destinationHull.OwnerId;
        else if (context.Kind == Kind.CorporationOffice)
            destinationOwnerId = office!.CorporationId;
        else if (corporationDestination)
        {
            if (corporationId <= 0
                || !await CorporationAccessAsync(character, corporationId, dockedLocation, (int)flag,
                    CorporationHangarOperation.Deposit, call.Cancellation))
                throw OfficeAccessDenied();
            destinationOwnerId = corporationId;
        }
        else if (context.Kind is Kind.Ship or Kind.Container
            && await items.GetAsync(context.ItemId, call.Cancellation) is { } destination
            && destination.OwnerId != character)
        {
            if (!await CanAccessCorporationItemAsync(call.Session, destination, CorporationHangarOperation.Deposit, call.Cancellation))
                throw OfficeAccessDenied();
            destinationOwnerId = destination.OwnerId;
        }

        var destinationId = context.Kind == Kind.CorporationOffice ? office!.StationId : context.ItemId;
        if (context.Kind == Kind.Container
            && await items.GetAsync(destinationId, call.Cancellation) is { } container)
        {
            var sourceTypeIds = new List<int>();
            foreach (var itemId in ids)
            {
                if (await items.GetAsync(itemId, call.Cancellation) is not { } item
                    || (fromOffice ? !MatchesOfficeSource(item, office!) : item.LocationId != source))
                    continue;
                if (item.OwnerId != character
                    && (corporationId <= 0 || item.OwnerId != corporationId
                        || !(fromOffice
                            ? await CanTakeFromOfficeAsync(character, item, office!, call.Cancellation)
                            : IsStructureBaySource(item, await StructureMoveHullAsync(call, item, null))
                                || await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Take, call.Cancellation))))
                    continue;
                sourceTypeIds.Add(item.TypeId);
            }
            if (await ships.ContainerNestingRefusalAsync(sourceTypeIds, container.TypeId, call.Cancellation) is { } nesting)
                throw ShipErrors.Of(nesting, statics);
        }
        if (call.Session.GetInt("shipid") == source
            && (context.Kind is Kind.Hangar or Kind.Ship or Kind.CorporationOffice || bayDestination)
            && await ships.CheckBatchUnfitCargoCapacityAsync(
                character,
                source,
                ids,
                toCargo: context.Kind == Kind.Ship && context.ItemId == source && flag == CharacterShips.CargoFlag,
                call.Cancellation) is { } cargoRefusal)
        {
            throw ShipErrors.Of(cargoRefusal, statics);
        }
        var moved = false;
        foreach (var itemId in ids)
        {
            if (await items.GetAsync(itemId, call.Cancellation) is not { } item || item.Flag == ItemFlags.AssetSafety
                || (fromOffice ? !MatchesOfficeSource(item, office!) : item.LocationId != source))
                continue;
            if (fittedChargeSlot)
            {
                await statics.EnsureTypesAsync([item.TypeId], call.Cancellation);
                if (statics.Type(item.TypeId)?.CategoryId != 8 || Eve.Fitting.Slots.IsSlotFlag(item.Flag))
                    continue;
            }
            if (fitting && flag == ItemFlags.Hangar && Eve.Fitting.Slots.IsSlotFlag(item.Flag))
            {
                moved |= await MoveControlledFitItemAsync(call, context.ItemId, character, itemId, explicitFlag) is not PyNone;
                continue;
            }
            var bayHull = destinationHull ?? await StructureMoveHullAsync(call, item, null);
            var baySourceFlag = IsStructureBaySource(item, bayHull) ? item.Flag : (int?)null;
            if (withdrawFromStructure && baySourceFlag is null)
                continue;
            long? sourceOwnerId = null;
            if (item.OwnerId != character)
            {
                if (corporationId <= 0 || item.OwnerId != corporationId)
                    return None;
                if (!(fromOffice
                    ? await CanTakeFromOfficeAsync(character, item, office!, call.Cancellation)
                    : baySourceFlag is not null || await CanAccessCorporationItemAsync(call.Session, item, CorporationHangarOperation.Take, call.Cancellation)))
                {
                    if (fromOffice) throw OfficeAccessDenied();
                    continue;
                }
                sourceOwnerId = corporationId;
            }
            var itemSource = fromOffice ? item.LocationId : source;
            (long StationId, int Flag)? officeSource = fromOffice ? (office!.StationId, item.Flag) : null;
            Func<Npgsql.NpgsqlConnection, Npgsql.NpgsqlTransaction, CancellationToken, Task<bool>>? authorizeOfficeTake =
                sourceOwnerId is { } owner && baySourceFlag is null
                    ? (connection, transaction, token) => AuthorizeCorporateSourceAsync(connection, transaction, character, owner,
                        dockedLocation, itemId, fromOffice ? office : null, token,
                        capsuleerDelivery: item.Flag == ItemFlags.CapsuleerDeliveries)
                    : null;
            var outcome = context.Kind == Kind.Container
                ? await ships.MoveContainerAsync(character, itemId, itemSource, destinationId, quantity, (int)flag,
                    call.Cancellation, sourceOwnerId, destinationOwnerId, structureSourceFlag: baySourceFlag, officeSource: officeSource,
                    authorizeOfficeTake: authorizeOfficeTake)
                : await ships.MoveAsync(character, itemId, itemSource, destinationId, (int)flag, quantity,
                    call.Cancellation, sourceOwnerId, destinationOwnerId,
                    structureHull: bayHull, structureSourceFlag: baySourceFlag, officeSource: officeSource,
                    authorizeOfficeTake: authorizeOfficeTake, loadFittedCharge: fittedChargeSlot);
            switch (outcome)
            {
                case Reloaded loaded:
                    ShipNotifications.SendAmmo(call.Session, character, loaded, DogmaRow, Py.FileTimeFromUnixMs(nowUnixMs()));
                    moved = true;
                    break;
                case ShipChanged changed:
                    await SendDockedMoveAsync(call.Session, character, changed, office);
                    NotifyStructureBayMove(call.Session, bayHull, changed);
                    moved = true;
                    break;
                case ShipRefused refused:
                    throw ShipErrors.Of(refused, statics);
            }
        }
        return moved ? PyBool.True : PyBool.False;
    }

    [Method("AssembleCargoContainer")]
    public ValueTask<PyValue> AssembleCargoContainer(ServiceCall call) => WithSecureMoveAsync(call, AssembleCargoContainerCoreAsync);

    private async ValueTask<PyValue> AssembleCargoContainerCoreAsync(ServiceCall call)
    {
        var session = call.Session;
        if (session.CharacterId is not { } character || DockedLocationOf(session) is not { } docked || docked <= 0
            || WireRead.Integer(call.Arg(0)) is not { } itemId || itemId <= 0)
            return None;

        space?.RequirePublicMoveSettled(session);
        var corporation = session.CorporationId;
        NpcCorporationOffice? office = null;
        async ValueTask<bool> CanTakeCorporationItem(Item item, CancellationToken token)
        {
            if (item.OwnerId != corporation) return false;
            office = await OfficeAtAsync(session, token);
            if (office is null || !MatchesOfficeSource(item, office)) return false;
            if (!await CanTakeFromOfficeAsync(character, item, office, token))
                throw OfficeAccessDenied();
            return true;
        }

        switch (await ships.AssembleCargoContainerAsync(character, docked, itemId, CanTakeCorporationItem, call.Cancellation, nowUnixMs()))
        {
            case ShipChanged changed:
                await SendDockedMoveAsync(session, character, changed, office);
                break;
            case ShipRefused refused:
                throw ShipErrors.Of(refused, statics);
        }
        return None;
    }

    private ItemRow DogmaRow(Item item) =>
        new(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.QuantityForClient(),
            InventoryGroup(item.TypeId, statics.Type(item.TypeId)?.GroupId ?? 0), statics.Type(item.TypeId)?.CategoryId ?? 0);

    // ── binding by the inventory's own name ──────────────────────────────────

    /// <summary>Processes station-hangar repackaging requests.</summary>
    internal ValueTask<PyValue> RepackageItems(ServiceCall call) => WithSecureMoveAsync(call, RepackageItemsCoreAsync);

    private async ValueTask<PyValue> RepackageItemsCoreAsync(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } characterId
            || StationOf(call.Session) is not { } dockedStation
            || call.Arg(0) is not PyDict byStation)
            return None;

        var requests = new List<RepackageItemRequest>();
        var corporationId = call.Session.CorporationId;
        NpcCorporationOffice? office = null;
        var checkedOffice = false;
        foreach (var (stationKey, rawItems) in byStation.Entries)
        {
            if (WireRead.Integer(stationKey) != dockedStation)
                continue;
            var requestedStation = dockedStation;
            var values = rawItems switch
            {
                PyList list => list.Items,
                PyTuple tuple => tuple.Items,
                _ => [],
            };
            foreach (var raw in values)
            {
                var parts = raw switch
                {
                    PyTuple tuple => tuple.Items,
                    PyList list => list.Items,
                    _ => [],
                };
                if (parts.Count == 0 || WireRead.Integer(parts[0]) is not { } itemId || itemId <= 0)
                    continue;
                var itemLocationId = parts.Count > 1
                    ? WireRead.Integer(parts[1]) ?? requestedStation
                    : requestedStation;
                if (await items.GetAsync(itemId, call.Cancellation) is not { } item)
                    continue;

                var personalHangar = item.OwnerId == characterId
                    && item.LocationId == dockedStation
                    && item.LocationId == itemLocationId
                    && item.Flag == ItemFlags.Hangar;
                var corporationHangar = false;
                if (!personalHangar && corporationId > 0 && item.OwnerId == corporationId
                    && ItemFlags.IsCorporationHangar(item.Flag))
                {
                    if (!checkedOffice)
                    {
                        office = await NpcOfficeAtAsync(call.Session, call.Cancellation);
                        checkedOffice = true;
                    }
                    var matchesOffice = office is not null && MatchesOfficeSource(item, office)
                        && (office.Matches(itemLocationId) || item.LocationId == itemLocationId);
                    if (matchesOffice || (item.LocationId == itemLocationId
                        && await CorporationDivisionOfItemAsync(call.Session, item, corporationId, call.Cancellation)
                            == (dockedStation, item.Flag)))
                    {
                        corporationHangar = await CorporationAccessAsync(
                            characterId, corporationId, dockedStation, item.Flag,
                            CorporationHangarOperation.Take, call.Cancellation);
                    }
                }
                if (!personalHangar && !corporationHangar)
                    continue;
                if (corporationHangar)
                {
                    await statics.EnsureTypesAsync([item.TypeId], call.Cancellation);
                    if (statics.Type(item.TypeId) is { GroupId: 12 or SecureCargoGroup or AuditContainerGroup or 649 } containerType &&
                        (!await CorporationAccessAsync(characterId, corporationId, dockedStation, item.Flag,
                            CorporationHangarOperation.TakeContainer, call.Cancellation) ||
                         (containerType.GroupId is SecureCargoGroup or AuditContainerGroup && !CanManageSecureContainer(call.Session, item))))
                        continue;
                }

                requests.Add(new RepackageItemRequest(
                    itemId, requestedStation, item.OwnerId, item.LocationId, item.Flag));
            }
        }

        if (requests.Count == 0)
            return None;
        var destroyable = call.Kwarg("destroyable") switch
        {
            PyBool value => value.Value,
            PyInt value => value.Value == 1,
            PyLong value => value.Value == 1,
            _ => false,
        };
        var (changes, confirmationItemIds, hasDamagedItem) = await ships.RepackageItemsAsync(
            characterId, requests, destroyable, nowUnixMs(), call.Cancellation);
        foreach (var changed in changes)
            await SendDockedMoveAsync(call.Session, characterId, changed, office);

        if (confirmationItemIds.Count > 0)
        {
            // The client retries the whole batch for this confirmation. A preflight leaves every item untouched.
            if (confirmationItemIds.Count == 1 || changes.Count == 0)
                throw MachoErrors.ThrowUserError("ConfirmRepackageSomethingWithUpgrades");

            throw MachoErrors.ThrowUserError(
                "ConfirmRepackageMultipleItemsWithUpgrades",
                ("itemIDs", new PyList([.. confirmationItemIds.Select(InventoryWire.Id)])));
        }
        if (hasDamagedItem)
            throw MachoErrors.ThrowUserError("CantRepackageDamagedItem");
        return None;
    }

    /// <summary>The proxy node serves every inventory.</summary>
    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    /// <summary>
    /// <c>MachoBindObject((inventoryID[, flag]), (method, args, kwargs))</c>: opens the inventory named in the bind parameters, then
    /// makes the nested call to the service, whose answer goes back with the bound object.
    /// </summary>
    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var bindArguments = call.Arg(0) switch
        {
            PyTuple tuple => tuple.Items,
            PyList list => list.Items,
            _ => []
        };
        var parameters = bindArguments.Count > 0 ? bindArguments[0] : call.Arg(0);
        var sessionCharacterId = call.Session.CharacterId;
        var globalAssets = sessionCharacterId is { } boundCharacterId
            && bindArguments.Count > 1
            && WireRead.Integer(bindArguments[0]) == boundCharacterId
            && WireRead.Integer(bindArguments[1]) == 10002;
        var dockedSystem = call.Session.GetInt("structureid") is > 0
            && bindArguments.Count > 1 && WireRead.Integer(bindArguments[1]) == 5
            && WireRead.Integer(parameters) is { } systemId and > 0 && call.Session.GetInt("solarsystemid") == systemId;
        var opened = globalAssets
            ? Bind(new Context(Kind.GlobalAssets, call.Session.CharacterId!.Value, 0), call.Session)
            : dockedSystem ? Bind(new Context(Kind.Space, WireRead.Integer(parameters)!.Value, 0), call.Session)
            : await ((IService)this).CallAsync(new ServiceCall
            {
                Method = WireRead.Integer(parameters) == ContainerHangar ? "GetInventory" : "GetInventoryFromId",
                Args = [parameters],
                Session = call.Session,
                CallId = call.CallId,
                Cancellation = call.Cancellation,
            });
        if (opened is not PySubStruct)
            return None;

        PyValue result = None;
        if (call.Arg(1) is PyTuple { Items.Count: > 0 } nested && JsSemantics.StringValue(nested.Items[0]) is { } method)
        {
            var oid = JsSemantics.StringValue(((PyTuple)((PySubStream)((PySubStruct)opened).Value).Decoded!).Items[0]);
            result = await ((IService)this).CallAsync(new ServiceCall
            {
                Method = method,
                Args = nested.Items.Count > 1 && nested.Items[1] is PyTuple or PyList
                    ? nested.Items[1] is PyTuple argsTuple ? argsTuple.Items : ((PyList)nested.Items[1]).Items
                    : [],
                Kwargs = nested.Items.Count > 2 ? nested.Items[2] : None,
                Session = call.Session,
                CallId = call.CallId,
                BoundObjectId = oid,
                Cancellation = call.Cancellation,
            });
        }
        return Py.Tuple(opened, result);
    }
}
