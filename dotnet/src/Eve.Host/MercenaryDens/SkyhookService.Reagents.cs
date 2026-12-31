using System.Text.Json;
using Eve.Inventory;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Host.MercenaryDens;

public sealed record SkyhookReagentDefinition(int TypeId, long CycleSeconds, long PerCycle, long SecuredCapacity, long UnsecuredCapacity)
{
    public long SecuredPercentage => (long)((Int128)100 * SecuredCapacity / ((Int128)SecuredCapacity + UnsecuredCapacity));

    internal static SkyhookReagentDefinition? FromPlanet(JsonElement planet)
    {
        if (!planet.TryGetProperty("reagent", out var reagent) || reagent.ValueKind != JsonValueKind.Object)
            return null;
        var definition = new SkyhookReagentDefinition((int)Number("type_id"), Number("cycle_period"), Number("amount_per_cycle"),
            Number("secured_capacity"), Number("unsecured_capacity"));
        return definition is { TypeId: > 0, CycleSeconds: > 0, PerCycle: > 0, SecuredCapacity: >= 0, UnsecuredCapacity: >= 0 }
            && (definition.SecuredCapacity > 0 || definition.UnsecuredCapacity > 0) ? definition : null;

        long Number(string name) => reagent.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : 0;
    }
}

public sealed record SkyhookReagentStock(long Secured, long Unsecured, long CycleAtMs, long SecuredRemainder = 0)
{
    public SkyhookReagentStock Advance(SkyhookReagentDefinition definition, long now)
    {
        var period = definition.CycleSeconds * 1000;
        var cycles = (now - CycleAtMs) / period;
        if (cycles <= 0)
            return this;

        var harvested = (Int128)cycles * definition.PerCycle;
        var split = harvested * definition.SecuredPercentage + SecuredRemainder;
        var secured = (Int128)Secured + split / 100;
        var unsecured = (Int128)Unsecured + harvested - split / 100;
        var both = Int128.Min(secured + unsecured, (Int128)definition.SecuredCapacity + definition.UnsecuredCapacity);
        // If one bay is full, what still fits is routed to the other bay.
        secured = Int128.Clamp(secured, Int128.Max(0, both - definition.UnsecuredCapacity), definition.SecuredCapacity);
        return new SkyhookReagentStock((long)secured, (long)(both - secured), CycleAtMs + cycles * period, (long)(split % 100));
    }
}

public sealed partial class SkyhookService
{
    private const int ColonyResourcesHold = 185;
    private const double ExtractionRange = 2_500;
    private readonly object _reagentNotices = new();

    internal async Task LoadLegacyReagentsAsync(IEnumerable<Eve.Services.Core.SkyhookResourceSnapshot> rows, CancellationToken token)
    {
        foreach (var row in rows)
        {
            if (Get(row.SkyhookId) is not { ReagentStock: null, ProductionPaused: null } hook || ReagentOf(hook) is not { } definition)
                continue;
            var legacy = row.Reagents.FirstOrDefault(reagent => reagent.TypeId == definition.TypeId);
            if (row.ProductionActive && (legacy is null || legacy.SecureStock == 0 && legacy.InsecureStock == 0))
                continue;
            await _store.ChangeAsync(row.SkyhookId, current => current with
            {
                ProductionPaused = !row.ProductionActive,
                ReagentStock = new SkyhookReagentStock(legacy?.SecureStock ?? 0, legacy?.InsecureStock ?? 0, _world.Now),
            }, cancellationToken: token);
        }
    }

    private void TellReagents(Skyhook committed)
    {
        lock (_reagentNotices)
        {
            if (Get(committed.ItemId) is { } current && current.ReagentStock == committed.ReagentStock && current.Producing == committed.Producing)
                _sources.ReagentsChanged?.Invoke(committed);
        }
    }

    internal SkyhookReagentDefinition? ReagentOf(Skyhook hook) => _sources.Reagents.GetValueOrDefault(hook.PlanetId);

    internal Skyhook ReagentSnapshot(Skyhook hook, long now)
    {
        if (!hook.Online || ReagentOf(hook) is not { } definition)
            return hook;
        var stock = hook.ReagentStock ?? new SkyhookReagentStock(0, 0, hook.OnlineAtMs);
        if (hook.Producing)
            stock = stock.Advance(definition, now);
        return stock == hook.ReagentStock ? hook : hook with { ReagentStock = stock };
    }

    private Skyhook Advance(Skyhook hook, long now) => ReagentSnapshot(SkyhookRules.Advance(hook, now), now);

    internal IReadOnlyCollection<Skyhook> All => _store.All;

    internal async Task<bool> MayExtractAsync(long character, Skyhook hook, CancellationToken cancellationToken)
    {
        if (await _world.Corporations.MemberAsync(character, cancellationToken) is { } member && member.CorporationId == hook.CorporationId)
            return true;

        return hook.Settings?.AccessGroupId is { } group && _sources.CanTakeFromGroup is { } canTake &&
            await canTake(character, group, cancellationToken);
    }

    internal async Task<long?> CorporationOfAsync(long character, CancellationToken cancellationToken) =>
        (await _world.Corporations.MemberAsync(character, cancellationToken))?.CorporationId;

    internal async Task<bool> MaySetProductionAsync(long character, Skyhook hook, CancellationToken cancellationToken) =>
        await _world.Corporations.MemberAsync(character, cancellationToken) is { } member
        && member.CorporationId == hook.CorporationId
        && await _world.Corporations.GetAsync(hook.CorporationId, cancellationToken) is { Deleted: false } corporation
        && (corporation.CeoId == character && !corporation.CeoRolesSuspended || (member.Masks.Roles & Eve.Corporations.CorporationRoles.Director) != 0);

    // sovModernState.js:1174-1189,2185-2238. The orbital row is also the extraction and raid authority.
    internal async Task<uint> SetReagentStockAsync(Skyhook hook, long character, SkyhookReagentStock stock, CancellationToken token)
    {
        uint status = 404;
        var committed = await _store.ChangeLockedAsync(hook.ItemId, async (connection, transaction, current) =>
        {
            var pilot = (await _world.Characters.GetLiveManyAsync(connection, transaction, [character], token)).SingleOrDefault();
            if (pilot is null || (pilot.CorporationId != current.CorporationId &&
                !(current.AllianceId > 0 && pilot.AllianceId == current.AllianceId)))
            {
                status = 403;
                return null;
            }
            if (current.PlanetId != hook.PlanetId)
                return null;
            status = 200;
            return current.ReagentStock == stock ? null : current with { ReagentStock = stock };
        }, token);
        if (committed is not null)
        {
            TellReagents(committed);
            _sources.SystemChanged?.Invoke(committed.SolarSystemId);
        }
        return status;
    }

    internal async Task<bool> SetProductionAsync(long itemId, bool active, CancellationToken cancellationToken)
    {
        var gate = _sources.SovereigntyGate;
        var stage = _sources.StageProductionAsync;
        if (stage is not null && gate is null)
            throw new InvalidOperationException("Skyhook production requires the sovereignty write gate.");
        if (gate is not null)
            await gate.WaitAsync(cancellationToken);
        (Skyhook Before, Skyhook After)? changed;
        try
        {
            Skyhook? before = null;
            Action? committed = null;
            long at = 0;
            changed = await _store.ChangeAsync(itemId, hook =>
            {
                before = hook;
                if (!hook.Online || hook.Producing == active)
                    return hook;
                at = _world.Now;
                var settled = ReagentSnapshot(hook, at);
                return settled with
                {
                    ProductionPaused = !active,
                    ReagentStock = settled.ReagentStock is { } stock && active ? stock with { CycleAtMs = at } : settled.ReagentStock,
                };
            }, stage is null ? null : async (connection, transaction, after) =>
            {
                if (before is null || ReferenceEquals(before, after))
                    return false;
                committed = await stage(connection, transaction, before, after, at, cancellationToken);
                return true;
            }, cancellationToken);
            if (changed is not null)
                committed?.Invoke();
        }
        finally
        {
            gate?.Release();
        }
        if (changed is not { } rows)
            return false;

        TellReagents(rows.After);
        _sources.SystemChanged?.Invoke(rows.After.SolarSystemId);
        await UpdateWindowAsync(rows.After, cancellationToken);
        return true;
    }

    public async Task<long> ExtractReagentsAsync(ClientSession session, long itemId, int flag, long quantity, CancellationToken cancellationToken)
    {
        var (character, ship, system) = _world.Pilot(session);
        if (quantity <= 0 || flag is not (CharacterShips.CargoFlag or ColonyResourcesHold)
            || Get(itemId) is not { } known || known.SolarSystemId != system || ReagentOf(known) is not { } definition)
            throw MachoErrors.ThrowUserError("SkyhookExtractionFailed");
        if (await _world.Space.SurfaceDistanceToItemAsync(session, itemId, cancellationToken) is not <= ExtractionRange)
            throw MachoErrors.ThrowUserError("GenericTooFarAway");

        var volume = await _world.Ships.VolumeOfAsync([new Item(0, definition.TypeId, character, ship, flag, quantity, false, null)], cancellationToken);
        IReadOnlyList<ItemChanged>? changes = null;
        var mutation = await _store.ChangeAsync(itemId, hook =>
        {
            var current = ReagentSnapshot(hook, _world.Now);
            if (!current.Producing || current.ReagentStock is not { } stock || stock.Secured < quantity)
                return hook;
            return current with { ReagentStock = stock with { Secured = stock.Secured - quantity } };
        }, async (connection, transaction, after) =>
        {
            if (ReferenceEquals(after, Get(itemId)) || !await MayExtractAsync(character, after, cancellationToken))
                return false;
            await CharacterShips.LockAsync(connection, transaction, character, cancellationToken);
            if (volume <= 0 || await _world.Ships.RoomAsync(character, ship, flag, cancellationToken, settleTraining: false) is not { } room
                || room.Used + volume > room.Capacity + 1e-6)
                return false;
            changes = await _world.Ships.GrantToShipCargoAsync(connection, transaction, character, ship, definition.TypeId, quantity, cancellationToken, flag: flag);
            return changes is not null;
        }, cancellationToken);

        if (mutation is not { } committed || changes is null)
            throw MachoErrors.ThrowUserError("SkyhookExtractionFailed");
        foreach (var change in changes)
            ShipNotifications.SendItemChange(session, change, _world.RowOf);
        TellReagents(committed.After);
        return quantity;
    }
}
