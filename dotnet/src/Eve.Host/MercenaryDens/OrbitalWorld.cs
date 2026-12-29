using Eve.Characters;
using Eve.Corporations;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Host.MercenaryDens;

/// <summary>Who shot an orbital, as its notices name them.</summary>
public sealed record OrbitalAggressor(long CharacterId, long CorporationId, string CorporationName, long? AllianceId, string? AllianceName);

/// <summary>What the skyhooks and the mercenary dens have in common: taking the item out of the hold, putting the body in space, and the wreck it leaves.</summary>
public sealed class OrbitalWorld(
    ISimulation sim, SpaceSessions space, DogmaStatic statics, CharacterShips ships, PgCharacterStore characters, CorporationStore corporations, Func<long> now, Action<string> log)
{
    private const int ShieldCapacity = 263, ArmorHitPoints = 265, HullPoints = 9, RadiusAttribute = 162, ShieldRechargeRate = 479, WreckGroup = 186;
    private const int ShieldDamageLimit = 2034, ArmorDamageLimit = 2035, HullDamageLimit = 2036;
    private static readonly int[] Resonances = [271, 274, 273, 272, 267, 270, 269, 268, 113, 110, 109, 111];
    private static readonly long FileTimeEpoch = DateTime.UnixEpoch.ToFileTimeUtc();

    public ISimulation Sim => sim;
    public SpaceSessions Space => space;
    public PgCharacterStore Characters => characters;
    public CorporationStore Corporations => corporations;
    public CharacterShips Ships => ships;
    public long Now => now();

    public void Log(string text) => log(text);

    /// <summary>Brings what a service has in a system back into space when a pilot comes there.</summary>
    public void OnSystemEntered(Func<int, CancellationToken, Task> restore)
    {
        var retry = new SystemRestoreRetry(space.HasPilotsIn, restore,
            (system, error) => log($"the orbitals of system {system} were not put in space: {error.Message}"),
            space.RestorationStopping);
        space.SystemEntered += retry.Request;
    }

    public static long FileTime(long unixMs) => unixMs * 10_000 + FileTimeEpoch;

    public static MachoWrappedException Refuse(string text) => MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(text)));

    public async Task<TypeDef> TypeAsync(int typeId, CancellationToken cancellationToken = default)
    {
        await statics.EnsureTypesAsync([typeId], cancellationToken);
        return statics.Type(typeId) ?? throw new InvalidOperationException($"type {typeId} is not in the static data");
    }

    public async Task<double> AttributeAsync(int typeId, int attributeId) => (await TypeAsync(typeId)).Attributes.GetValueOrDefault(attributeId);

    public Task<double> ShieldRechargeMsAsync(int typeId) => AttributeAsync(typeId, ShieldRechargeRate);

    /// <summary>The pilot, the ship and the system of a session that may put something out of its hold; otherwise the client is told why not.</summary>
    public (long CharacterId, long ShipId, int SolarSystemId) Pilot(ClientSession session)
    {
        var system = (int)(session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0);
        if (session.CharacterId is not { } character || session.GetInt("shipid") is not { } ship || ship <= 0 || system <= 0 || !space.IsInSpace(session) || space.IsInAbyssalRun(session))
            throw Refuse("It can only be deployed from a ship in space.");
        if (space.IsWarping(session))
            throw Refuse("It cannot be deployed while the ship is warping.");
        return (character, ship, system);
    }

    /// <summary>Takes one of the item out of the ship's hold and into the system, for its owner. Answers the id of what is in space.</summary>
    public async Task<long> DropAsync(ClientSession session, long itemId, long ownerId, CancellationToken cancellationToken,
        Func<NpgsqlConnection, NpgsqlTransaction, Item, Task>? persist = null, Action? committed = null)
    {
        var (character, ship, system) = Pilot(session);
        if (await ships.DropDisruptorAsync(character, ship, itemId, system, cancellationToken, ownerId, persist: persist) is not { } dropped)
            throw Refuse("That item is not in your ship's cargo hold.");
        committed?.Invoke();
        foreach (var change in dropped.Changes)
            ShipNotifications.SendItemChange(session, change, RowOf);
        return dropped.Disruptor.Id;
    }

    public ItemRow RowOf(Item item)
    {
        var type = statics.Type(item.TypeId);
        return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.Singleton ? -1 : item.Quantity, type?.GroupId ?? 0, type?.CategoryId ?? 0);
    }

    public static SimStructureStatus Status(int state, long timerStartMs, long timerEndMs) => new(
        state, UpkeepState.FullPower, timerEndMs > 0 ? (FileTime(timerStartMs), FileTime(timerEndMs), null) : null, null, null);

    /// <summary>Puts a body in space when a pilot is there to see it; whoever comes later brings it with the system.</summary>
    public async Task PlaceAsync(
        long itemId, int solarSystemId, int typeId, double[] position, long ownerId, long corporationId, long allianceId, long planetId, SimStructureStatus status,
        CancellationToken cancellationToken = default, bool requirePlacement = false, SimStructureCheckpoint? checkpoint = null)
    {
        if (!space.HasPilotsIn(solarSystemId))
            return;
        var type = await TypeAsync(typeId, cancellationToken);
        double Attribute(int id, double otherwise = 0) => type.Attributes.GetValueOrDefault(id, otherwise);
        var silo = typeId == SkyhookSilo.TypeId;
        var placed = await sim.PlaceStructureAsync(new SimPlaceStructure(
            itemId, solarSystemId, type.Name, typeId, type.GroupId, position, Attribute(RadiusAttribute), ownerId, (int)corporationId, (int)allianceId,
            new SimStructureHealth(Attribute(ShieldCapacity), Attribute(ArmorHitPoints, silo ? 1 : 0), Attribute(HullPoints, silo ? 1 : 0), [.. Resonances.Select(id => Math.Max(0, Attribute(id, 1)))],
                silo ? 0 : Attribute(ShieldRechargeRate), [Attribute(ShieldDamageLimit), Attribute(ArmorDamageLimit), Attribute(HullDamageLimit)], [0, 0, 0]),
            status, planetId, Checkpoint: checkpoint), cancellationToken);
        if (requirePlacement && !placed)
            throw new InvalidOperationException($"orbital {itemId} placement failed");
    }

    /// <summary>Takes a destroyed orbital out of space with its item, and leaves its wreck.</summary>
    public async Task LeaveWreckAsync(
        long itemId, int solarSystemId, int wreckTypeId, long ownerId, double[] position, long aggressorId, IReadOnlyList<WreckContent> contents, CancellationToken cancellationToken = default)
    {
        sim.RemoveStructure(itemId);
        var type = await TypeAsync(wreckTypeId, cancellationToken);
        var radius = type.Attributes.GetValueOrDefault(RadiusAttribute) is > 0 and var known ? known : 1_000;
        var wreck = await ships.LeaveWreckAsync(wreckTypeId, ownerId, solarSystemId, contents, cancellationToken,
            pose: new SpaceItem(0, solarSystemId, position, [0, 0, 0], radius, WreckGroup, 0, 0, 0, 0, 0, Now + (long)SpaceContainers.CanLifetime.TotalMilliseconds));
        await ships.DeleteDisruptorAsync(itemId, cancellationToken);
        var by = aggressorId > 0 ? await characters.GetAsync(aggressorId, cancellationToken) : null;
        sim.PlaceWreck(new SimPlaceWreck(SimSceneKey.SolarSystem(solarSystemId), wreck.Wreck.Id, WreckGroup, new SimWreckKind(wreckTypeId, type.Name, type.GraphicId), position, [1, 0, 0],
            radius, 0, by is null ? SimCredit.Nobody : new SimCredit(by.Id, by.CorporationId, by.AllianceId ?? 0, 0), contents.Count == 0));
    }

    /// <summary>Stores the skyhook wreck and removes the inventory item in the orbital's deletion transaction.</summary>
    internal async Task<SimPlaceWreck> StoreSkyhookWreckAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Skyhook hook, long aggressorId, PgSpaceItemStore? legacyPlacements = null)
    {
        var type = await TypeAsync(SkyhookRules.WreckTypeId);
        var radius = type.Attributes.GetValueOrDefault(RadiusAttribute) is > 0 and var known ? known : 1_000;
        var by = aggressorId > 0 ? await characters.GetAsync(aggressorId) : null;
        var position = hook.Position;
        double[] direction = [1, 0, 0];
        var pose = new SpaceItem(0, hook.SolarSystemId, position, direction, radius, WreckGroup, 0, 0, 0, 0, 0,
            Now + (long)SpaceContainers.CanLifetime.TotalMilliseconds);
        await ships.RemoveContainerAsync(connection, transaction, hook.ItemId, withContents: true);
        if (hook.Silo is { } silo)
            await ships.RemoveContainerAsync(connection, transaction, silo.ItemId, withContents: true);
        if (legacyPlacements is not null)
        {
            await legacyPlacements.RemoveAsync(connection, transaction, hook.ItemId);
            if (hook.Silo is { } oldSilo)
                await legacyPlacements.RemoveAsync(connection, transaction, oldSilo.ItemId);
        }
        var made = await ships.LeaveWreckInTransactionAsync(connection, transaction, type.TypeId, hook.CorporationId,
            hook.SolarSystemId, [], CancellationToken.None, warFactionId: 0, pose: pose, destroyedTypeId: 0);
        return new SimPlaceWreck(SimSceneKey.SolarSystem(hook.SolarSystemId), made.Wreck.Id, WreckGroup,
            new SimWreckKind(type.TypeId, type.Name, type.GraphicId), position, direction, radius, 0,
            by is null ? SimCredit.Nobody : new SimCredit(by.Id, by.CorporationId, by.AllianceId ?? 0, 0), true);
    }

    /// <summary>Who a hit came from, when that is a character.</summary>
    public async Task<OrbitalAggressor?> AggressorAsync(long characterId, CancellationToken cancellationToken = default)
    {
        if (characterId <= 0 || await characters.GetAsync(characterId, cancellationToken) is not { } character
            || await corporations.GetAsync(character.CorporationId, cancellationToken) is not { } corporation)
            return null;
        var alliance = character.AllianceId is > 0 and var id ? await corporations.AllianceAsync(id, cancellationToken) : null;
        return new OrbitalAggressor(characterId, corporation.Id, corporation.Name, alliance?.Id, alliance?.Name);
    }

    public static double Distance(IReadOnlyList<double> a, IReadOnlyList<double> b) => Math.Sqrt(Math.Pow(a[0] - b[0], 2) + Math.Pow(a[1] - b[1], 2) + Math.Pow(a[2] - b[2], 2));

    public static System.Text.Json.Nodes.JsonArray ShowInfo(int typeId, long itemId) => ["showinfo", typeId, itemId];
}

/// <summary>Hands hits to each structure in the order the simulation reported them.</summary>
public sealed class OrbitalHits
{
    private readonly StructureDamagePersistence _writes = new();

    public Task DrainAsync(long itemId) => _writes.DrainAsync(itemId);

    public OrbitalHits(ISimulation sim, Func<long, bool> mine, Func<SimStructureDamaged, Task> apply, Action<string> log) => sim.Received += message =>
    {
        if (message is not SimStructureDamaged hit || !mine(hit.StructureId))
            return;
        _ = _writes.Enqueue(hit.StructureId, async () =>
        {
            try
            {
                await apply(hit);
            }
            catch (Exception error)
            {
                log($"the hit on {hit.StructureId} was not applied: {error.Message}");
            }
        });
    };
}
