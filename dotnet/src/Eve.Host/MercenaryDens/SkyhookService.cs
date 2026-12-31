using System.Text.Json.Nodes;
using Eve.Corporations;
using Eve.Marshal;
using Eve.Planets;
using Eve.Services;
using Eve.Services.Planets;
using Eve.Services.Space;
using Eve.Space;
using Npgsql;

namespace Eve.Host.MercenaryDens;

/// <summary>What the skyhooks need to know of the rest of the host.</summary>
public sealed record SkyhookSources(
    Func<int, CancellationToken, Task<IReadOnlyList<PlanetBody>>> PlanetsOf,
    Func<long, CancellationToken, Task<bool>> IsPlanetTaken,
    Func<long, CancellationToken, Task<long?>> OfficeOwnerOf,
    Func<long, CancellationToken, Task<long>> WorkforceOf,
    Func<Skyhook, bool, CancellationToken, Task> SaveRecordAsync,
    Func<long, int, IEnumerable<long>, string, JsonObject, CancellationToken, Task> NotifyAsync)
{
    internal SemaphoreSlim DeploymentGate { get; init; } = new(1, 1);
    internal SemaphoreSlim? SovereigntyGate { get; init; }
    internal Func<NpgsqlConnection, NpgsqlTransaction, Skyhook, Skyhook, long, CancellationToken, Task<Action>>? StageProductionAsync { get; init; }
    internal Func<NpgsqlConnection, NpgsqlTransaction, Skyhook, long, CancellationToken, Task<Action?>>? StageStateAsync { get; init; }
    internal Func<NpgsqlConnection, NpgsqlTransaction, Skyhook, long, SimPlaceWreck, CancellationToken, Task<Action>>? StageDestructionAsync { get; init; }
    public long OnliningMs { get; init; } = 1_800_000;
    public int ExitHour { get; init; } = SkyhookRules.DefaultExitHour;
    public IReadOnlyDictionary<long, SkyhookReagentDefinition> Reagents { get; init; } = new Dictionary<long, SkyhookReagentDefinition>();
    public Action<Skyhook>? ReagentsChanged { get; init; }
    public Action<int>? SystemChanged { get; init; }
    public Func<long, long, CancellationToken, Task<bool>>? CanTakeFromGroup { get; init; }
    public Action<Skyhook, string>? WindowChanged { get; init; }
    public Func<int, int, long?, IEnumerable<long>>? NearbyCharacters { get; init; }
    public Func<long, CancellationToken, Task<int>>? ReinforceHour { get; init; }
    public Func<ClientSession, bool>? HasOmega { get; init; }
    public Func<int, CancellationToken, Task<bool>>? LinkableHull { get; init; }
    public Eve.Scheduler.LocalTimers? Timers { get; init; }
}

/// <summary>
/// The orbital skyhooks a corporation deploys from a ship's hold: placed at the nearest planet, online after half an hour, shot, reinforced once and destroyed. The rows the skyhook
/// windows read are the sovereignty table's (<see cref="SkyhookSources.SaveRecordAsync"/>); they begin when the skyhook is online.
/// </summary>
public sealed partial class SkyhookService
{
    private const int NoticeOnline = 281, NoticeLostShields = 282, NoticeUnderAttack = 283, NoticeDestroyed = 284, NoticeDeployed = 285;

    private readonly OrbitalStore<Skyhook> _store;
    private readonly OrbitalWorld _world;
    private readonly SkyhookSources _sources;
    private readonly OrbitalHits _hits;

    public SkyhookService(OrbitalStore<Skyhook> store, OrbitalWorld world, SkyhookSources sources)
    {
        (_store, _world, _sources) = (store, world, sources);
        _hits = new OrbitalHits(world.Sim, id => store.Get(id) is not null || _parents.ContainsKey(id), HitAsync, world.Log);
        world.OnSystemEntered(RestoreAsync);
        foreach (var hook in store.All)
            if (hook.Silo is { } silo)
                _parents[silo.ItemId] = hook.ItemId;
    }

    /// <summary>The skyhook is gone: what stood at it goes too.</summary>
    public Func<Skyhook, long, Task>? Destroyed { get; set; }

    public Skyhook? Get(long skyhookId) => _store.Get(skyhookId);

    internal OrbitalSettings? GetOrbitalSettings(long skyhookId) =>
        Get(skyhookId) is { } hook ? OrbitalSettingsOf(hook) : null;

    internal async Task<SkyhookCustomsSite?> ReadActiveCustomsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, long id, CancellationToken token) =>
        await _store.ReadAsync(connection, transaction, id, token) is { Online: true } hook
            ? new SkyhookCustomsSite(hook.PlanetId, hook.SolarSystemId, hook.CorporationId, OrbitalSettingsOf(hook))
            : null;

    private OrbitalSettings OrbitalSettingsOf(Skyhook hook) =>
        hook.Settings ?? new OrbitalSettings(_sources.ExitHour, Customs.OwnerTaxRates.Default, 0, false, false, null);

    internal async Task UpdateOrbitalSettingsAsync(ServiceCall call, long skyhookId, OrbitalSettings settings, CancellationToken token)
    {
        if (Get(skyhookId) is not { } hook)
            throw MachoErrors.ThrowUserError("CustomsOfficeNotFound");

        var rates = settings.TaxRates;
        if (new[] { rates.Corporation, rates.Alliance, rates.Excellent, rates.Good, rates.Neutral, rates.Bad, rates.Terrible }
            .Any(rate => !double.IsFinite(rate) || rate is < 0 or > 1))
            throw MachoErrors.ThrowUserError("CustomsOfficeNotFound");

        if (call.Session.CharacterId is not { } actor ||
            await _world.Corporations.MemberAsync(actor, token) is not { } member || member.CorporationId != hook.CorporationId ||
            await _world.Corporations.GetAsync(hook.CorporationId, token) is not { IsNpc: false, Deleted: false } corporation ||
            !(corporation.CeoId == actor && !corporation.CeoRolesSuspended ||
              await _world.Corporations.HasRoleAsync(actor, corporation.Id, CorporationRoles.StationManager, token)))
            throw MachoErrors.ThrowUserError("CustomsOfficeAccessDenied");

        if (await _store.ChangeLockedAsync(skyhookId, async (connection, transaction, current) =>
            {
                if (current.CorporationId != corporation.Id
                    || await _world.Corporations.GetForUpdateAsync(connection, transaction, current.CorporationId, token)
                        is not { IsNpc: false, Deleted: false } owner
                    || !await _world.Corporations.HasLockedRoleAsync(connection, transaction, owner, actor, CorporationRoles.StationManager, token))
                    throw MachoErrors.ThrowUserError("CustomsOfficeAccessDenied");
                return current with { Settings = settings };
            }, token) is null)
            throw MachoErrors.ThrowUserError("CustomsOfficeNotFound");
    }

    public IReadOnlyList<Skyhook> In(int solarSystemId) => [.. _store.All.Where(hook => hook.SolarSystemId == solarSystemId)];

    /// <summary>Takes a skyhook out of the pilot's hold and puts it at the nearest planet, for the pilot's corporation. A refusal is the client's notice.</summary>
    public async Task<long?> DeployAsync(ClientSession session, long itemId, CancellationToken cancellationToken)
    {
        var (character, ship, system) = _world.Pilot(session);
        if (await _world.Characters.GetAsync(character, cancellationToken) is not { } pilot || await _world.Corporations.GetAsync(pilot.CorporationId, cancellationToken) is not { IsNpc: false } corporation
            || (corporation.CeoId != character && !await _world.Corporations.HasRoleAsync(character, corporation.Id, CorporationRoles.StationManager, cancellationToken)))
            throw OrbitalWorld.Refuse("Only the CEO or a Station Manager of a player corporation can deploy an Orbital Skyhook.");
        if (await _world.Space.PositionOfAsync(session, ship, cancellationToken) is not { } at)
            throw OrbitalWorld.Refuse("Space is not available right now. Try again in a moment.");
        var here = new[] { at.X, at.Y, at.Z };
        if ((await _sources.PlanetsOf(system, cancellationToken)).MinBy(body => OrbitalWorld.Distance(here, [body.X, body.Y, body.Z]) - body.Radius) is not { } planet)
            throw OrbitalWorld.Refuse("There is no planet here to deploy an Orbital Skyhook at.");

        await _sources.DeploymentGate.WaitAsync(cancellationToken);
        try
        {
            if (_store.All.Any(hook => hook.PlanetId == planet.PlanetId) || await _sources.IsPlanetTaken(planet.PlanetId, cancellationToken))
                throw OrbitalWorld.Refuse("This planet already has an Orbital Skyhook.");
            if (await _sources.OfficeOwnerOf(planet.PlanetId, cancellationToken) is { } owner && owner != corporation.Id
                && await _world.Corporations.GetAsync(owner, cancellationToken) is { IsNpc: false })
                throw OrbitalWorld.Refuse("Another corporation has a customs office at this planet.");
            var now = _world.Now;
            var type = await _world.TypeAsync(SkyhookRules.TypeId, cancellationToken);
            var workforce = await _sources.WorkforceOf(planet.PlanetId, cancellationToken);
            Skyhook? hook = null;
            var id = await _world.DropAsync(session, itemId, corporation.Id, cancellationToken, async (connection, transaction, item) =>
            {
                hook = new Skyhook(item.Id, system, planet.PlanetId, planet.TypeId, corporation.Id, corporation.AllianceId ?? 0,
                    [planet.X, planet.Y, planet.Z - 2 * planet.Radius], type.Attributes.GetValueOrDefault(162), now + _sources.OnliningMs, workforce);
                await _store.InsertAsync(connection, transaction, hook, cancellationToken);
            }, () => _store.RememberCommitted(hook ?? throw new InvalidOperationException("The deployed Skyhook was not saved.")));
            if (hook is null)
                throw new InvalidOperationException("The deployed Skyhook was not saved.");
            await PlaceAsync(hook, cancellationToken);
            _sources.SystemChanged?.Invoke(system);
            await NotifyAsync(hook, NoticeDeployed, $"deployed:{id}", new JsonObject
            {
                ["ownerCorpName"] = corporation.Name, ["ownerCorpLinkData"] = OrbitalWorld.ShowInfo(2, corporation.Id), ["timeLeft"] = _sources.OnliningMs * 10_000,
            });
            return id;
        }
        finally
        {
            _sources.DeploymentGate.Release();
        }
    }

    /// <summary>Writes the rows of the skyhooks that are online, in case the last write before a stop did not get through.</summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        foreach (var hook in _store.All)
        {
            await _sources.SaveRecordAsync(hook, false, cancellationToken);
            if (hook.Online)
                await UpdateWindowAsync(hook, cancellationToken);
        }
    }

    public async Task RestoreAsync(int solarSystemId, CancellationToken cancellationToken = default)
    {
        Exception? failure = null;
        foreach (var hook in In(solarSystemId))
        {
            try
            {
                await _hits.DrainAsync(hook.ItemId);
                if (_store.Get(hook.ItemId) is { } current && current.SolarSystemId == solarSystemId)
                    await PlaceAsync(current, cancellationToken, requirePlacement: true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) { failure ??= error; }
        }
        if (failure is not null) throw failure;
    }

    /// <summary>Puts online, takes out of the reinforcement and repairs what is due.</summary>
    public async Task SettleAsync(CancellationToken cancellationToken = default)
    {
        foreach (var id in _store.All.Where(hook => !ReferenceEquals(Advance(hook, _world.Now), hook)).Select(hook => hook.ItemId))
        {
            var at = _world.Now;
            if (await ChangeStateAsync(id, hook => Advance(hook, at), true, cancellationToken) is not { } changed)
                continue;
            if (changed.Before.State != changed.After.State)
                await TellStateAsync(changed.Before, changed.After, cancellationToken);
            if (changed.After.ReagentStock != changed.Before.ReagentStock)
                TellReagents(changed.After);
        }
        foreach (var hook in _store.All.Where(hook => hook.Online && ReagentOf(hook) is not null))
        {
            await UpdateWindowAsync(hook, cancellationToken);
            if (_links.TryGetValue(hook.ItemId, out var link))
                await CheckLinkAsync(hook.ItemId, link, cancellationToken);
        }
    }

    /// <summary>A game master's <c>/skyhook state</c>: null when no such skyhook was deployed, else whether its state changed.</summary>
    public async Task<bool?> SetStateAsync(long skyhookId, int state, CancellationToken cancellationToken = default)
    {
        var now = _world.Now;
        var roll = Random.Shared.NextDouble();
        if (Get(skyhookId) is not { } known)
            return null;
        if (known.State == state)
            return false;
        if (await ChangeStateAsync(skyhookId, hook => hook with
            {
                State = state, QuietSinceMs = now, AttackToldState = 0, DamageCheckpoint = null,
                OnlineAtMs = state == OrbitalState.Offline ? now + _sources.OnliningMs : Math.Min(hook.OnlineAtMs, now),
                TimerStartMs = state == OrbitalState.ArmorReinforce ? now : 0,
                TimerEndMs = state == OrbitalState.ArmorReinforce ? SkyhookRules.ExitAt(now, hook.Settings?.ReinforceHour ?? _sources.ExitHour, roll) : 0,
            }, false, cancellationToken) is not { } changed)
            return null;
        await TellStateAsync(changed.Before, changed.After, cancellationToken);
        return true;
    }

    private async Task<(Skyhook Before, Skyhook After)?> ChangeStateAsync(long id, Func<Skyhook, Skyhook> change,
        bool naturalTransition, CancellationToken token)
    {
        if (_sources.StageStateAsync is not { } stage || _sources.SovereigntyGate is not { } gate)
            return await _store.ChangeAsync(id, change, cancellationToken: token);

        await gate.WaitAsync(token);
        try
        {
            Skyhook? before = null;
            Action? committed = null;
            var changed = await _store.ChangeAsync(id, hook =>
            {
                before = hook;
                return change(hook);
            }, async (connection, transaction, after) =>
            {
                if (before is null || ReferenceEquals(before, after))
                    return false;
                if (before.Producing != after.Producing)
                {
                    var at = naturalTransition && !before.Online ? before.OnlineAtMs : _world.Now;
                    committed = await stage(connection, transaction, after, at, token);
                }
                return true;
            }, token);
            if (changed is not null)
                committed?.Invoke();
            return changed;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task HitAsync(SimStructureDamaged hit)
    {
        if (_parents.TryGetValue(hit.StructureId, out var parent))
        {
            await SiloHitAsync(parent, hit);
            return;
        }
        var now = _world.Now;
        var roll = Random.Shared.NextDouble();
        var layers = hit.Attack is { } seen ? new OrbitalLayers(seen.Shield, seen.Armor, seen.Hull) : new OrbitalLayers(1, 1, 1);
        var aggressor = hit.Attack?.AggressorId ?? 0;
        if (hit.Depleted == 3)
        {
            await DestroyAsync(hit.StructureId, aggressor);
            return;
        }
        (Skyhook Before, Skyhook After)? changed = null;
        await StructureDamagePersistence.RetryBoundaryAsync(hit.StructureId, async () =>
        {
            changed = await _store.ChangeAsync(hit.StructureId, hook =>
            {
                if (hit.Checkpoint is { } saved && (saved.State != hook.State ||
                    hook.DamageCheckpoint is { } previous && saved.At < previous.At))
                    return hook;
                var after = SkyhookRules.Hit(SkyhookRules.Advance(hook, now), hit.Depleted, now, hook.Settings?.ReinforceHour ?? _sources.ExitHour, roll);
                if (hit.Checkpoint is { } checkpoint && hit.Depleted == 0 && after.State == hook.State)
                    after = after with { DamageCheckpoint = checkpoint };
                return hit.Attack is not null && after.State == hook.State && after.AttackToldState != after.State
                    ? after with { AttackToldState = after.State } : after;
            });
        }, _world.Log);
        if (changed is not { } rows)
            return;
        var (before, after) = rows;
        if (before.State != after.State)
            await TellStateAsync(before, after);
        if (after.State == OrbitalState.ArmorReinforce && before.State != after.State)
        {
            await NotifyAsync(after, NoticeLostShields, $"shields:{after.ItemId}:{after.TimerStartMs}", new JsonObject
            {
                ["timeLeft"] = (after.TimerEndMs - now) * 10_000, ["timestamp"] = OrbitalWorld.FileTime(after.TimerEndMs), ["vulnerableTime"] = SkyhookRules.RepairMs * 10_000,
            });
        }
        else if (after.AttackToldState != before.AttackToldState && await _world.AggressorAsync(aggressor) is { } by)
        {
            await NotifyAsync(after, NoticeUnderAttack, $"attack:{after.ItemId}:{after.State}:{now}", new JsonObject
            {
                ["shieldPercentage"] = layers.Shield * 100, ["armorPercentage"] = layers.Armor * 100, ["hullPercentage"] = layers.Hull * 100, ["isActive"] = after.Online,
                ["charID"] = by.CharacterId, ["corpName"] = by.CorporationName, ["corpLinkData"] = OrbitalWorld.ShowInfo(2, by.CorporationId),
                ["allianceID"] = by.AllianceId, ["allianceName"] = by.AllianceName ?? "",
                ["allianceLinkData"] = by.AllianceId is { } alliance ? OrbitalWorld.ShowInfo(16_159, alliance) : null,
            });
        }
    }

    internal async Task<bool> DestroyAsync(long skyhookId, long aggressorId, bool sovereigntyLocked = false,
        CancellationToken cancellationToken = default)
    {
        var stage = _sources.StageDestructionAsync;
        var gate = stage is not null && !sovereigntyLocked ? _sources.SovereigntyGate : null;
        if (gate is not null)
            await gate.WaitAsync(cancellationToken);

        Skyhook hook;
        SimPlaceWreck? wreck = null;
        var removed = false;
        try
        {
            if (_store.Get(skyhookId) is not { } current)
                return false;
            hook = current;
            Action? committed = null;
            await StructureDamagePersistence.RetryBoundaryAsync(skyhookId, async () =>
            {
                removed = await _store.RemoveAsync(skyhookId, beforeCommit: async (connection, transaction) =>
                {
                    wreck = await _world.StoreSkyhookWreckAsync(connection, transaction, current, aggressorId);
                    if (stage is not null)
                        committed = await stage(connection, transaction, current, aggressorId, wreck, cancellationToken);
                });
            }, _world.Log);
            if (removed)
                committed?.Invoke();
        }
        finally
        {
            gate?.Release();
        }
        if (!removed)
            return false;

        if (stage is null && wreck is not null)
        {
            await StructureDamagePersistence.RetryBoundaryAsync(skyhookId,
                () => _sources.SaveRecordAsync(hook, true, CancellationToken.None), _world.Log);
            await FinishDestructionAsync(hook, aggressorId, wreck);
        }
        return true;
    }

    internal async Task FinishDestructionAsync(Skyhook hook, long aggressorId, SimPlaceWreck? wreck)
    {
        if (hook.Silo is { } silo)
        {
            _parents.TryRemove(silo.ItemId, out _);
            _links.TryRemove(hook.ItemId, out _);
            _world.Sim.RemoveStructure(silo.ItemId);
            _sources.WindowChanged?.Invoke(hook, "Ended");
        }
        _world.Sim.RemoveStructure(hook.ItemId);
        if (wreck is not null)
            _world.Sim.PlaceWreck(wreck);
        _sources.SystemChanged?.Invoke(hook.SolarSystemId);
        if (hook.PlanetId > 0 && hook.PlanetTypeId > 0)
            await NotifyAsync(hook, NoticeDestroyed, $"destroyed:{hook.ItemId}", []);
        if (Destroyed is { } destroyed)
            await destroyed(hook, aggressorId);
    }

    private async Task PlaceAsync(Skyhook hook, CancellationToken cancellationToken = default, bool requirePlacement = false)
    {
        await _world.PlaceAsync(hook.ItemId, hook.SolarSystemId, SkyhookRules.TypeId, hook.Position, hook.CorporationId, hook.CorporationId, hook.AllianceId, hook.PlanetId, StatusOf(hook),
            cancellationToken, requirePlacement, hook.DamageCheckpoint);
        _world.Sim.SetSlimField(hook.ItemId, "component_activate", Activation(hook));
        if (hook.Silo is not null)
            await PlaceSiloAsync(hook, cancellationToken, requirePlacement);
    }

    private async Task TellStateAsync(Skyhook before, Skyhook hook, CancellationToken cancellationToken = default)
    {
        _world.Sim.SetStructureState(new SimSetStructureState(hook.SolarSystemId, hook.ItemId, StatusOf(hook)));
        await _sources.SaveRecordAsync(hook, false, cancellationToken);
        if (!before.Online && hook.Online)
        {
            _world.Sim.SetSlimField(hook.ItemId, "component_activate", Activation(hook));
            foreach (var session in _world.Space.SessionsInSystem(hook.SolarSystemId))
                session.SendNotification("OnSkyhookFirstActivation", "clientID", new PyLong(hook.ItemId), new PyLong(hook.PlanetId));
            _sources.SystemChanged?.Invoke(hook.SolarSystemId);
            await NotifyAsync(hook, NoticeOnline, $"online:{hook.ItemId}", []);
        }
    }

    private static SimStructureStatus StatusOf(Skyhook hook) => OrbitalWorld.Status(hook.State, hook.TimerStartMs, hook.TimerEndMs);

    private static SimSlimValue Activation(Skyhook hook) =>
        new SimSlimTuple([new SimSlimBool(hook.Online), hook.Online ? new SimSlimNone() : new SimSlimInt(OrbitalWorld.FileTime(hook.OnlineAtMs))]);

    private async Task NotifyAsync(Skyhook hook, int typeId, string key, JsonObject data)
    {
        data["itemID"] = hook.ItemId;
        data["typeID"] = SkyhookRules.TypeId;
        data["solarsystemID"] = hook.SolarSystemId;
        data["planetID"] = hook.PlanetId;
        data["skyhookShowInfoData"] = OrbitalWorld.ShowInfo(SkyhookRules.TypeId, hook.ItemId);
        data["planetShowInfoData"] = OrbitalWorld.ShowInfo(hook.PlanetTypeId, hook.PlanetId);
        var members = typeId == 6031 && _sources.NearbyCharacters is { } nearby
            ? nearby(hook.SolarSystemId, 2, hook.CorporationId)
            : (await _world.Characters.ForCorporationAsync(hook.CorporationId)).Select(member => member.Id);
        await _sources.NotifyAsync(hook.CorporationId, typeId, members, $"skyhook-{key}", data, CancellationToken.None);
    }
}
