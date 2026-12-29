using System.Text.Json;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Planets;
using Eve.Scheduler;
using Eve.Services;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Services.Planets;

public sealed partial class PlanetMgrService
{
    private const int CustomsShieldReinforced = 12;
    private const int CustomsVulnerable = 11;
    private const string CustomsReinforcementJob = "planet.customs.reinforcement";
    private const string CustomsRemovalJob = "planet.customs.remove";
    private const long CustomsRepairDelayMs = 15 * 60 * 1000;
    private static readonly int[] OrbitalResonances = [271, 274, 273, 272, 267, 270, 269, 268, 113, 110, 109, 111];

    private sealed record OrbitalSite(long PlanetId, long ItemId, double[]? Position, bool Destroyed, SimCondition? Condition);
    private sealed record ReinforcementDue(long ItemId, int State, long EndsAtMs);
    private sealed record CustomsRemoval(long ItemId, int SystemId);
    private sealed class GantryPlacementRejected : Exception;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _customsBalls = new();

    public bool IsCustomsOrbitalInSpace(long itemId) => _customsBalls.ContainsKey(itemId);

    public Func<Item, PlanetBody, SimStructureAttack, long?, Task>? NotifyCustomsAttackAsync { get; set; }
    public Func<long, bool>? HasPendingCustomsDamage { get; set; }

    private async Task<OrbitalSite?> ReadOrbitalSiteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long id, bool byPlanet, CancellationToken token)
    {
        var key = byPlanet ? "planet_id" : "item_id";
        await using var command = new NpgsqlCommand($"""
            SELECT planet_id, item_id, position, destroyed, condition::text
            FROM {store.Schema}.customs_orbitals WHERE {key} = $1
            """, connection, transaction);
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return new OrbitalSite(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetFieldValue<double[]>(2),
            reader.GetBoolean(3), reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<SimCondition>(reader.GetString(4)));
    }

    private async Task SaveOrbitalSiteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OrbitalSite site, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {store.Schema}.customs_orbitals (planet_id, item_id, position, destroyed, condition)
            VALUES ($1, $2, $3, $4, $5::jsonb)
            ON CONFLICT (planet_id) DO UPDATE SET item_id = EXCLUDED.item_id, position = EXCLUDED.position,
                destroyed = EXCLUDED.destroyed, condition = EXCLUDED.condition
            """, connection, transaction);
        command.Parameters.AddWithValue(site.PlanetId);
        command.Parameters.AddWithValue(site.ItemId);
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)site.Position ?? DBNull.Value,
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Double });
        command.Parameters.AddWithValue(site.Destroyed);
        command.Parameters.Add(new NpgsqlParameter { Value = site.Condition is null ? DBNull.Value : JsonSerializer.Serialize(site.Condition),
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task<long?> OfficePlanetAsync(long itemId, CancellationToken token)
    {
        if (Customs.PlanetOf(itemId) is { } legacyPlanet) return legacyPlanet;
        await using var connection = await source.OpenConnectionAsync(token);
        var site = await ReadOrbitalSiteAsync(connection, null, itemId, byPlanet: false, token);
        return site is { Destroyed: false } ? site.PlanetId : null;
    }

    public async Task<Item?> OrbitalAtPlanetAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long planetId,
        CancellationToken token)
    {
        var site = await ReadOrbitalSiteAsync(connection, transaction, planetId, byPlanet: true, token);
        if (site is { Destroyed: true }) return null;
        var id = site?.ItemId ?? Customs.OfficeId(planetId);
        var item = transaction is null
            ? await items.GetAsync(id, token)
            : await items.LockAndGetAsync(connection, transaction, id, token);
        return item is { TypeId: Customs.OfficeTypeId or CustomsOfficeGantryTypeId, Flag: ItemFlags.InSpace } ? item : null;
    }

    public async Task<Item?> OrbitalAtPlanetAsync(long planetId, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        return await OrbitalAtPlanetAsync(connection, null, planetId, token);
    }

    public async Task<long?> DeployGantryAsync(ClientSession session, CharacterShips ships, long itemId, long corporation,
        PlanetBody planet, double[] position, CancellationToken token)
    {
        if (dogma is null || session.CharacterId is not { } character || session.GetInt("shipid") is not { } ship ||
            canManageCustomsOffice is null || !await canManageCustomsOffice(character, corporation, token))
            return null;
        await dogma.EnsureTypesAsync([CustomsOfficeGantryTypeId], token);
        if (dogma.Type(CustomsOfficeGantryTypeId) is not { } type ||
            await ships.MissingSkillAsync(character, type.Attributes, token) is not null)
            return null;

        var system = checked((int)planet.SolarSystemId);
        (Item Disruptor, IReadOnlyList<ItemChanged> Changes)? launched;
        try
        {
            launched = await ships.DropDisruptorAsync(character, ship, itemId, system, token, corporation,
                persist: async (connection, transaction, item) =>
                {
                    if (item.TypeId != CustomsOfficeGantryTypeId)
                        throw new GantryPlacementRejected();
                    await LockOrbitalAssignmentAsync(connection, transaction, planet.PlanetId, token);
                    if (await OrbitalAtPlanetAsync(connection, transaction, planet.PlanetId, token) is not null)
                        throw new GantryPlacementRejected();
                    await SaveOrbitalSiteAsync(connection, transaction, new OrbitalSite(planet.PlanetId, item.Id, position, false, null), token);
                    await store.SaveOrbitalStateAsync(connection, transaction, new OrbitalStateRecord(item.Id, system, OrbitalUnanchored, null, null), token);
                });
        }
        catch (GantryPlacementRejected)
        {
            return null;
        }
        if (launched is not { } dropped) return null;

        await NotifyCustomsItemsAsync(session, dropped.Changes, planetaryTransfer: false);
        try { await RestoreCustomsOrbitalAsync(dropped.Disruptor.Id, CancellationToken.None); }
        catch (SimUnavailableException error)
        {
            Console.Error.WriteLine($"eve-host: customs gantry {dropped.Disruptor.Id} placement will be restored: {error.Message}");
        }
        return dropped.Disruptor.Id;
    }

    private async Task RestoreCustomsOrbitalAsync(long itemId, CancellationToken token, bool replaceBall = false)
    {
        if (simulation is null || dogma is null) return;
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await items.LockAndGetAsync(connection, transaction, itemId, token) is not
            { TypeId: CustomsOfficeGantryTypeId or Customs.OfficeTypeId, Flag: ItemFlags.InSpace } item)
            return;
        var site = await ReadOrbitalSiteAsync(connection, transaction, itemId, byPlanet: false, token);
        if (site is { Destroyed: true } || (site?.PlanetId ?? Customs.PlanetOf(itemId)) is not { } planetId)
            return;
        var body = await BodyAsync(planetId, token);
        if (body.SolarSystemId != item.LocationId)
            return;
        var state = await store.LockOrbitalStateAsync(connection, transaction, itemId, token)
            ?? new OrbitalStateRecord(itemId, checked((int)item.LocationId), OrbitalIdle, null, null);
        await dogma.EnsureTypesAsync([item.TypeId], token);
        if (dogma.Type(item.TypeId) is not { } type)
            throw new InvalidOperationException($"Missing orbital type {item.TypeId} in the pinned SDE.");

        double Attribute(int id, double otherwise = 0) => type.Attributes.GetValueOrDefault(id, otherwise);
        if (replaceBall)
            simulation.RemoveStructure(itemId);
        _customsBalls.TryAdd(itemId, 0);
        var placed = await simulation.PlaceStructureAsync(new SimPlaceStructure(itemId, state.SolarSystemId, type.Name, type.TypeId, type.GroupId,
            site?.Position ?? Customs.OfficePosition(body), Attribute(162), item.OwnerId, checked((int)item.OwnerId), 0,
            new SimStructureHealth(Attribute(263), Attribute(265), Attribute(9),
                [.. OrbitalResonances.Select(id => Attribute(id, 1))], Attribute(479), [0, 0, 0], [0, 0, 0]),
            CustomsCombatStatus(state, item.TypeId), planetId, Condition: site?.Condition), token);
        if (placed)
            PresentOrbitalState(state);
        await transaction.CommitAsync(token);
    }

    private static SimStructureStatus CustomsCombatStatus(OrbitalStateRecord state, int typeId = Customs.OfficeTypeId) => new(
        typeId == CustomsOfficeGantryTypeId ? OrbitalUnanchored :
        state.State is CustomsShieldReinforced or CustomsVulnerable ? state.State : StructureState.ShieldVulnerable,
        UpkeepState.FullPower, null, null, null);

    public async Task ApplyCustomsDamageAsync(SimStructureDamaged hit)
    {
        var token = CancellationToken.None;
        await using var connection = await source.OpenConnectionAsync(token);
        var initialSite = await ReadOrbitalSiteAsync(connection, null, hit.StructureId, byPlanet: false, token);
        if ((initialSite?.PlanetId ?? Customs.PlanetOf(hit.StructureId)) is not { } planet)
            return;
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockOrbitalAssignmentAsync(connection, transaction, planet, token);
        if (await items.LockAndGetAsync(connection, transaction, hit.StructureId, token) is not
            { TypeId: Customs.OfficeTypeId or CustomsOfficeGantryTypeId, Flag: ItemFlags.InSpace } item)
            return;
        var site = await ReadOrbitalSiteAsync(connection, transaction, item.Id, byPlanet: false, token)
            ?? new OrbitalSite(planet, item.Id, null, false, null);
        if (site.Destroyed) return;
        var state = await store.LockOrbitalStateAsync(connection, transaction, item.Id, token)
            ?? new OrbitalStateRecord(item.Id, checked((int)item.LocationId), OrbitalIdle, null, null);
        if (state.State == CustomsShieldReinforced || hit.Attack is not { } seen ||
            seen.State != CustomsCombatStatus(state, item.TypeId).State)
            return;

        if (hit.Depleted == 3)
        {
            var inventory = orbitalShips ?? throw new InvalidOperationException("Customs destruction requires the inventory backend.");
            await inventory.RemoveContainerAsync(connection, transaction, item.Id, withContents: true, token);
            if (spaceItems is not null)
                await spaceItems.RemoveAsync(connection, transaction, item.Id, token);
            await SaveOrbitalSiteAsync(connection, transaction, site with { Destroyed = true, Condition = null }, token);
            await using var cleanup = new NpgsqlCommand($"""
                WITH office AS (DELETE FROM {store.Schema}.customs_offices WHERE office_id = $1)
                DELETE FROM {store.Schema}.orbital_states WHERE item_id = $1
                """, connection, transaction);
            cleanup.Parameters.AddWithValue(item.Id);
            await cleanup.ExecuteNonQueryAsync(token);
            var scheduler = _scheduler ?? throw new InvalidOperationException("Customs destruction requires the durable scheduler.");
            var key = item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await scheduler.CancelAsync(connection, transaction, CustomsReinforcementJob, key, token);
            await scheduler.ScheduleAsync(connection, transaction, new JobSpec(CustomsRemovalJob, nowMs())
            {
                Key = key,
                Payload = new CustomsRemoval(item.Id, checked((int)item.LocationId)),
            }, token);
            await transaction.CommitAsync(token);
            _customsBalls.TryRemove(item.Id, out _);
            scheduler.Wake();
            return;
        }

        var reinforce = item.TypeId == Customs.OfficeTypeId && item.OwnerId != CustomsOfficeOwner &&
            seen.State == StructureState.ShieldVulnerable && hit.Depleted == 1;
        if (reinforce)
        {
            var policy = await CustomsPolicyAsync(connection, transaction, item.Id, item.OwnerId, token);
            var start = nowMs();
            var end = await CustomsReinforcementEndAsync(start, policy.ReinforceHour, token);
            state = state with { State = CustomsShieldReinforced, StartedAtMs = start, EndsAtMs = end };
        }
        else if (state.State == CustomsVulnerable)
            state = state with { EndsAtMs = nowMs() + CustomsRepairDelayMs };
        if (state.EndsAtMs is { } dueAt && state.State is CustomsShieldReinforced or CustomsVulnerable)
        {
            await store.SaveOrbitalStateAsync(connection, transaction, state, token);
            await (_scheduler ?? throw new InvalidOperationException("Customs reinforcement requires the durable scheduler."))
                .ScheduleAsync(connection, transaction, CustomsJob(state, dueAt), token);
        }
        await SaveOrbitalSiteAsync(connection, transaction, site with { Condition = new SimCondition(1 - seen.Hull, 1 - seen.Armor, seen.Shield, 0) }, token);
        await transaction.CommitAsync(token);
        if (state.State is CustomsShieldReinforced or CustomsVulnerable)
            _scheduler!.Wake();
        if (reinforce)
            PresentCustomsCombatState(state);
        if (item.TypeId == Customs.OfficeTypeId && item.OwnerId != CustomsOfficeOwner &&
            (reinforce || site.Condition is null || site.Condition == SimCondition.Full) && NotifyCustomsAttackAsync is { } notifyAttack)
        {
            try { await notifyAttack(item, await BodyAsync(planet, token), seen, reinforce ? state.EndsAtMs : null); }
            catch (Exception error)
            {
                Console.Error.WriteLine($"eve-host: customs orbital {item.Id} notification failed: {error.Message}");
            }
        }
    }

    private async Task<long> CustomsReinforcementEndAsync(long start, int reinforceHour, CancellationToken token)
    {
        await dogma!.EnsureTypesAsync([Customs.OfficeTypeId], token);
        var type = dogma.Type(Customs.OfficeTypeId) ?? throw new InvalidOperationException("Missing customs office dogma.");
        var earliest = DateTimeOffset.FromUnixTimeMilliseconds(start)
            .AddSeconds(type.Attributes[1612]);
        var variance = type.Attributes[1613];
        var end = new DateTimeOffset(earliest.UtcDateTime.Date.AddHours(reinforceHour), TimeSpan.Zero)
            .AddSeconds(Random.Shared.NextDouble() * (2 * variance) - variance);
        return (end < earliest ? end.AddDays(1) : end).ToUnixTimeMilliseconds();
    }

    private static JobSpec CustomsJob(OrbitalStateRecord state, long due) => new(CustomsReinforcementJob, due)
    {
        Key = state.ItemId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Payload = new ReinforcementDue(state.ItemId, state.State, due),
    };

    private async Task CompleteCustomsReinforcementAsync(JobContext context, CancellationToken token)
    {
        if (context.Payload<ReinforcementDue>() is not { } due) return;
        if (HasPendingCustomsDamage?.Invoke(due.ItemId) == true)
        {
            context.RunAgainAt(context.NowMs + 100, due);
            return;
        }
        if (await items.LockAndGetAsync(context.Connection, context.Transaction, due.ItemId, token) is not { TypeId: Customs.OfficeTypeId } ||
            await store.LockOrbitalStateAsync(context.Connection, context.Transaction, due.ItemId, token) is not
                { EndsAtMs: { } end } state || state.State != due.State || end != due.EndsAtMs || context.NowMs < end)
            return;
        if (state.State == CustomsShieldReinforced)
        {
            var repairAt = end + CustomsRepairDelayMs;
            state = state with { State = CustomsVulnerable, StartedAtMs = null, EndsAtMs = repairAt };
            await store.SaveOrbitalStateAsync(context.Connection, context.Transaction, state, token);
            await context.ScheduleAsync(CustomsJob(state, repairAt), token);
            context.AfterCommit(_ =>
            {
                PresentCustomsCombatState(state);
                return Task.CompletedTask;
            });
        }
        else if (state.State == CustomsVulnerable && await ReadOrbitalSiteAsync(context.Connection, context.Transaction,
            state.ItemId, byPlanet: false, token) is { Destroyed: false } site)
        {
            await SaveOrbitalSiteAsync(context.Connection, context.Transaction, site with { Condition = null }, token);
            await store.SaveOrbitalStateAsync(context.Connection, context.Transaction,
                state with { State = OrbitalIdle, StartedAtMs = null, EndsAtMs = null }, token);
            context.AfterCommit(_ => RestoreCustomsOrbitalAsync(state.ItemId, CancellationToken.None, replaceBall: true));
        }
    }

    private async Task RemoveCustomsBallAsync(JobContext context, CancellationToken token)
    {
        if (context.Payload<CustomsRemoval>() is not { } removal || simulation is null) return;
        if (!simulation.IsConnected)
        {
            context.RunAgainAt(context.NowMs + 5_000, removal);
            return;
        }
        simulation.RemoveStructure(removal.ItemId);
        var body = await simulation.GetSceneBodyAsync(new SimGetSceneBody(SimClient.NextRequestId(),
            SimSceneKey.SolarSystem(removal.SystemId), removal.ItemId), token);
        if (body.Error is not ("SCENE_BODY_NOT_FOUND" or "SCENE_NOT_LOADED"))
            context.RunAgainAt(context.NowMs + 1_000, removal);
    }

    private void PresentCustomsCombatState(OrbitalStateRecord state)
    {
        simulation?.SetStructureState(new SimSetStructureState(state.SolarSystemId, state.ItemId, CustomsCombatStatus(state)));
        PresentOrbitalState(state);
    }
}
