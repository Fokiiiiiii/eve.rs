using Eve.Inventory;
using Eve.Npc;
using Eve.Ships;

namespace Eve.Services.Space;

/// <summary>
/// The wreck an NPC leaves: an item in space that holds what the NPC's loot table gave this time (the reference rolls the table when the NPC dies, <c>destroyNativeNpcEntityWithWreck</c>).
/// The simulation tells the host that the ship is gone and what kind of wreck it leaves; the host makes the item, with its contents, and puts it in space like a player's.
/// </summary>
public sealed class NpcWrecks
{
    private readonly Func<string, LootTable?> _tableOf;
    private readonly Func<Task<NpcLoot>> _load;
    private readonly object _gate = new();
    private Task<NpcLoot>? _loading;
    private readonly CharacterShips _ships;

    public Func<long, int, decimal>? LootMultiplier { get; set; }

    internal static IEnumerable<WreckContent> ScaleLoot(IEnumerable<WreckContent> drops, decimal factor)
    {
        foreach (var drop in drops)
        {
            var units = (long)decimal.Floor((drop.Singleton ? 1 : drop.Quantity) * factor);
            if (drop.Singleton)
            {
                for (long copy = 0; copy < units; copy++)
                    yield return drop;
            }
            else if (units > 0)
                yield return drop with { Quantity = units };
        }
    }
    private readonly Func<double> _random;

    /// <param name="tableOf">The loot table of a profile's loot table id.</param>
    /// <param name="loot">What a table is rolled against (the types of the static data); read when the first NPC dies.</param>
    public NpcWrecks(Func<string, LootTable?> tableOf, Func<Task<NpcLoot>> loot, CharacterShips ships, Func<double>? random = null)
    {
        (_tableOf, _ships) = (tableOf, ships);
        _load = loot;
        _random = random ?? Random.Shared.NextDouble;
    }

    public NpcWrecks(NpcAuthority authority, Func<Task<NpcLoot>> loot, CharacterShips ships, Func<double>? random = null)
        : this(authority.LootTable, loot, ships, random)
    {
    }

    /// <summary>Where the NPC of a ship died, by its system: with it an NPC also leaves blueprint copies.</summary>
    public Func<int, long, CancellationToken, Task<NpcDeathPlace>>? PlaceOf { get; set; }

    /// <summary>What the ship carried besides its loot, by its system (the freight of a Homefront raid's hauler).</summary>
    public Func<int, long, CancellationToken, Task<IReadOnlyList<WreckContent>>>? CargoOf { get; set; }

    /// <summary>Starts reading the types the loot is drawn from, so the first kill does not wait for it.</summary>
    public void Warm() => _ = LootAsync();

    /// <summary>The types are read once; a read that failed (the database was away) is made again by the next kill, not remembered.</summary>
    private Task<NpcLoot> LootAsync()
    {
        lock (_gate)
        {
            if (_loading is null || _loading.IsFaulted || _loading.IsCanceled)
            {
                _loading = _load();
            }
            return _loading;
        }
    }

    /// <param name="profile">The NPC that died and <paramref name="hull"/> what it flew: its loot is of its rank, its pirates, its size and its weapons. Without them the table is rolled as it is written.</param>
    public async Task<MadeWreck> LeaveAsync(
        int wreckTypeId, string lootTableId, long ownerId, int solarSystemId,
        CancellationToken cancellationToken = default, int warFactionId = 0, Eve.Events.EventContext? context = null, SpaceItem? pose = null,
        NpcProfile? profile = null, Eve.Dogma.TypeDef? hull = null, long shipId = 0)
    {
        var loot = await LootAsync();
        var place = profile is null || PlaceOf is not { } placeOf ? null : await placeOf(solarSystemId, shipId, cancellationToken);
        var drops = loot.Roll(_tableOf(lootTableId), profile is null ? null : loot.DropperOf(profile, hull), _random, _tableOf, place);
        var contents = drops.Select(d => new WreckContent(d.TypeId, d.Quantity, d.Singleton) { BlueprintRuns = d.BlueprintRuns }).ToArray();
        if (LootMultiplier?.Invoke(pose?.CharacterId ?? ownerId, solarSystemId) is { } factor && factor != 1m)
            contents = ScaleLoot(contents, factor).ToArray();
        if (shipId != 0 && CargoOf is { } cargoOf)
            contents = [.. contents, .. await cargoOf(solarSystemId, shipId, cancellationToken)];
        return context is null
            ? await _ships.LeaveWreckAsync(wreckTypeId, ownerId, solarSystemId, contents, cancellationToken, warFactionId, pose, profile?.ShipTypeId ?? 0)
            : await _ships.LeaveWreckInTransactionAsync(context.Connection, context.Transaction, wreckTypeId, ownerId, solarSystemId,
                contents, cancellationToken, warFactionId, pose, profile?.ShipTypeId ?? 0);
    }
}
