using System.Text.Json.Nodes;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;
using Npgsql;

namespace Eve.Host.MercenaryDens;

/// <summary>What the dens need to know of the rest of the host.</summary>
public sealed record MercenaryDenSources(
    IReadOnlyList<DenOperation> Operations,
    Func<long, int, CancellationToken, Task<int>> SkillLevelOf,
    Func<int, CancellationToken, Task<IReadOnlyList<double[]>>> ControlTowersOf,
    Func<long, int, IEnumerable<long>, string, JsonObject, CancellationToken, Task> NotifyAsync,
    Func<long, ClientSession?> SessionOf)
{
    public long ActivationMs { get; init; } = MercenaryDenRules.ActivationMs;
}

public enum DenActivityChange
{
    Added,
    ExpiryChanged,
    Started,
    Completed,
    Removed,
}

public enum DenAnswer
{
    Done,
    NotFound,
    AlreadyStarted,
}

/// <summary>
/// The mercenary dens the characters deploy at the skyhooks of temperate planets: deploying, activation, the growth of their two levels, the infomorphs they make and give out, their
/// operations, and their end.
/// </summary>
public sealed class MercenaryDenService
{
    private const int NoticeReinforced = 286, NoticeAttacked = 287;
    private const long NoticeSender = 1_000_438;
    private const int UnknownAggressor = 3006;
    private const int WormholeSystemMin = 31_000_000;

    private readonly OrbitalStore<MercenaryDen> _store;
    private readonly OrbitalWorld _world;
    private readonly SkyhookService _skyhooks;
    private readonly MercenaryDenSources _sources;
    private readonly OrbitalHits _hits;
    private readonly SemaphoreSlim _deploying = new(1, 1);

    public MercenaryDenService(OrbitalStore<MercenaryDen> store, OrbitalWorld world, SkyhookService skyhooks, MercenaryDenSources sources)
    {
        (_store, _world, _skyhooks, _sources) = (store, world, skyhooks, sources);
        _hits = new OrbitalHits(world.Sim, id => store.Get(id) is not null, HitAsync, world.Log);
        world.OnSystemEntered(RestoreAsync);
        skyhooks.Destroyed = async (hook, aggressor) =>
        {
            foreach (var den in _store.All.Where(den => den.SkyhookId == hook.ItemId))
                await DestroyAsync(den.ItemId, aggressor);
        };
    }

    /// <summary>An operation of a den changed: the den it is of, what happened, the operation, the time it ended before (of a start) and what clearing it did.</summary>
    public Action<MercenaryDen, DenActivityChange, DenActivity, long, DenOperation?>? ActivityChanged { get; set; }

    /// <summary>The growth of a den was paused, went on or was changed by an operation.</summary>
    public Action<MercenaryDen>? EvolutionChanged { get; set; }

    internal SemaphoreSlim? SovereigntyGate { get; init; }
    internal Func<NpgsqlConnection, NpgsqlTransaction, int, IReadOnlyCollection<MercenaryDen>,
        IReadOnlyCollection<MercenaryDen>, long, CancellationToken, Task<Action>>? StageWorkforceAsync { get; init; }
    internal IReadOnlyCollection<MercenaryDen> WorkforceDens => _store.All;

    internal IReadOnlyDictionary<long, long> WorkforceBySkyhook(long systemId) =>
        MercenaryDenRules.WorkforceBySkyhook(_store.All, systemId, _world.Now);

    public IReadOnlyList<DenOperation> Operations => _sources.Operations;

    /// <summary>The den as it is now, for its owner only.</summary>
    public MercenaryDen? Of(long characterId, long denId) =>
        _store.Get(denId) is { } den && den.CharacterId == characterId ? MercenaryDenRules.Advance(den, _world.Now, _sources.Operations) : null;

    public IReadOnlyList<MercenaryDen> OwnedBy(long characterId) =>
        [.. _store.All.Where(den => den.CharacterId == characterId).OrderBy(den => den.ItemId).Select(den => MercenaryDenRules.Advance(den, _world.Now, _sources.Operations))];

    /// <summary>The den an operation is of, with the operation; whoever asks.</summary>
    public (MercenaryDen Den, DenActivity Activity)? ActivityOf(Guid activityId) =>
        _store.All.SelectMany(den => den.Activities.Select(activity => ((MercenaryDen, DenActivity)?)(den, activity))).FirstOrDefault(found => found!.Value.Item2.Id == activityId);

    public Skyhook? SkyhookOf(MercenaryDen den) => _skyhooks.Get(den.SkyhookId);

    public async Task<int> MaximumOfAsync(long characterId, CancellationToken cancellationToken = default) =>
        Math.Min(MercenaryDenRules.MaximumDens, await _sources.SkillLevelOf(characterId, MercenaryDenRules.SkillTypeId, cancellationToken));

    public async Task<bool> CanExtractAsync(MercenaryDen den) =>
        den.Active && den.State != OrbitalState.ArmorReinforce && await ShieldAsync(den) >= MercenaryDenRules.ExtractionShield;

    private async Task<double> ShieldAsync(MercenaryDen den) => MercenaryDenRules.ShieldAt(den, await _world.ShieldRechargeMsAsync(den.TypeId), _world.Now);

    // ── deploying ──────────────────────────────────────────────────────────

    /// <summary>Takes a den out of the pilot's hold and puts it near the skyhook the ship is at. A refusal is the client's own dialog (<c>OnMercenaryDenRegistrationInvalid</c>) or its notice.</summary>
    public async Task<long?> DeployAsync(ClientSession session, long itemId, int typeId, CancellationToken cancellationToken)
    {
        var (character, ship, system) = _world.Pilot(session);
        if (system >= WormholeSystemMin)
            throw MachoErrors.ThrowUserError("NotAllowedToDeployInWormholeSpace", ("deployTypeID", new PyInt(typeId)));
        if (_world.Space.SecurityOfSystem(system) is not <= 0)
            throw MachoErrors.ThrowUserError("CantDeploySecurityLevelRestrictionTooHigh", ("typeID", new PyInt(typeId)), ("maxSecurityLevel", new PyReal(0)));
        if (await _world.Characters.GetAsync(character, cancellationToken) is not { } pilot || await _world.Space.PositionOfAsync(session, ship, cancellationToken) is not { } at)
            throw OrbitalWorld.Refuse("Space is not available right now. Try again in a moment.");
        var here = new[] { at.X, at.Y, at.Z };

        await _deploying.WaitAsync(cancellationToken);
        try
        {
            if (_skyhooks.In(system).MinBy(hook => OrbitalWorld.Distance(here, hook.Position)) is not { } skyhook
                || OrbitalWorld.Distance(here, skyhook.Position) - skyhook.Radius - (at.Radius ?? 0) > MercenaryDenRules.SkyhookRangeMeters)
                return Invalid("_RequiresNearbySkyhook", ("typeID", new PyInt(SkyhookRules.TypeId)), ("minDistance", new PyInt((long)MercenaryDenRules.SkyhookRangeMeters)));
            if (skyhook.PlanetTypeId != MercenaryDenRules.TemperatePlanetTypeId)
                return Invalid("_MustBeTemperatePlanet");
            if (!skyhook.Online)
                return Invalid("_RequiresOnlineSkyhook");
            if (_store.All.Any(den => den.SkyhookId == skyhook.ItemId))
                return Invalid("_SkyhookAlreadyOccupied");
            var level = await _sources.SkillLevelOf(character, MercenaryDenRules.SkillTypeId, cancellationToken);
            var owned = _store.All.Count(den => den.CharacterId == character);
            if (owned >= MercenaryDenRules.MaximumDens)
                return Invalid("_MaximumDensReached");
            if (owned >= level)
            {
                return Invalid("_SkillLimits", ("typeID", new PyInt(typeId)), ("skillTypeID", new PyInt(MercenaryDenRules.SkillTypeId)), ("level", new PyInt(owned + 1)));
            }

            // on the far side of the ship from the skyhook, clear of both
            var away = OrbitalWorld.Distance(here, skyhook.Position);
            var type = await _world.TypeAsync(typeId, cancellationToken);
            var reach = MercenaryDenRules.DropDistanceMeters + (at.Radius ?? 0) + type.Attributes.GetValueOrDefault(162);
            double[] position = [.. here.Zip(skyhook.Position, (own, hook) => own + (away > 0 ? (own - hook) / away : 0) * reach)];
            if (_store.All.Any(den => den.SolarSystemId == system && OrbitalWorld.Distance(den.Position, position) < MercenaryDenRules.DenSpacingMeters))
                throw TooNear(MercenaryDenRules.DenSpacingMeters, MercenaryDenRules.GroupId);
            if ((await _sources.ControlTowersOf(system, cancellationToken)).Any(tower => OrbitalWorld.Distance(tower, position) < MercenaryDenRules.TowerSpacingMeters))
                throw TooNear(MercenaryDenRules.TowerSpacingMeters, 365);

            var id = await _world.DropAsync(session, itemId, character, cancellationToken);
            var now = _world.Now;
            var made = new MercenaryDen(id, typeId, system, skyhook.PlanetId, skyhook.PlanetTypeId, skyhook.ItemId, character, pilot.CorporationId, pilot.AllianceId ?? 0, position,
                now + _sources.ActivationMs, skyhook.Workforce, now + MercenaryDenRules.ActivitiesEveryMs) { ShieldAtMs = now };
            await _store.AddAsync(made, cancellationToken);
            await PlaceAsync(made, cancellationToken);
            session.SendNotification("OnMercenaryDenRegistrationSuccess", "charid", new PyStr("MercenaryDen_DeploymentSuccessful"),
                Py.Dict(("itemID", new PyLong(id)), ("typeID", new PyInt(typeId))));
            return id;
        }
        finally
        {
            _deploying.Release();
        }

        long? Invalid(string reason, params (string Name, PyValue Value)[] arguments)
        {
            session.SendNotification("OnMercenaryDenRegistrationInvalid", "charid", new PyStr("MercenaryDen_DeploymentFailed" + reason), Py.Dict(arguments));
            return null;
        }

        MachoWrappedException TooNear(double meters, int groupId) => MachoErrors.ThrowUserError(
            "CantDeployNearGroup", ("typeID", new PyInt(typeId)), ("groupName", Py.Tuple(new PyInt(7), new PyInt(groupId))), ("distance", new PyReal(meters)));
    }

    // ── time ───────────────────────────────────────────────────────────────

    public async Task RestoreAsync(int solarSystemId, CancellationToken cancellationToken = default)
    {
        Exception? failure = null;
        foreach (var den in _store.All.Where(den => den.SolarSystemId == solarSystemId))
        {
            try { await PlaceAsync(den, cancellationToken, requirePlacement: true); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error) { failure ??= error; }
        }
        if (failure is not null) throw failure;
    }

    /// <summary>Brings every den to the present and tells its owner what changed.</summary>
    public async Task SettleAsync(CancellationToken cancellationToken = default)
    {
        foreach (var known in _store.All)
        {
            var recharge = await _world.ShieldRechargeMsAsync(known.TypeId);
            if (ReferenceEquals(Settled(known), known) || await ChangeWorkforceAsync(known.ItemId, Settled, cancellationToken: cancellationToken) is not { } changed)
                continue;
            Tell(changed.Before, changed.After);

            MercenaryDen Settled(MercenaryDen den) => MercenaryDenRules.Recover(MercenaryDenRules.Advance(den, _world.Now, _sources.Operations), recharge, _world.Now);
        }
    }

    private async Task<(MercenaryDen Before, MercenaryDen After)?> ChangeWorkforceAsync(
        long id, Func<MercenaryDen, MercenaryDen> change,
        Func<NpgsqlConnection, NpgsqlTransaction, MercenaryDen, Task<bool>>? with = null,
        CancellationToken cancellationToken = default)
    {
        if (StageWorkforceAsync is not { } stage || SovereigntyGate is not { } gate)
            return await _store.ChangeAsync(id, change, with, cancellationToken);

        await gate.WaitAsync(cancellationToken);
        try
        {
            MercenaryDen? before = null;
            Action? committed = null;
            var changed = await _store.ChangeAsync(id, current =>
            {
                before = current;
                return change(current);
            }, async (connection, transaction, after) =>
            {
                if (before is null || ReferenceEquals(before, after) ||
                    with is not null && !await with(connection, transaction, after))
                    return false;

                var at = _world.Now;
                var projected = MercenaryDenRules.WorkforceAt(before, at);
                if (projected != MercenaryDenRules.WorkforceTaken(before) || projected != MercenaryDenRules.WorkforceAt(after, at))
                {
                    var previous = _store.All;
                    var updated = previous.Select(den => den.ItemId == id ? after : den).ToArray();
                    committed = await stage(connection, transaction, after.SolarSystemId, previous, updated, at, cancellationToken);
                }
                return true;
            }, cancellationToken);
            if (changed is not null)
                committed?.Invoke();
            return changed;
        }
        finally
        {
            gate.Release();
        }
    }

    private void Tell(MercenaryDen before, MercenaryDen after)
    {
        if (before.State != after.State)
            _world.Sim.SetStructureState(new SimSetStructureState(after.SolarSystemId, after.ItemId, StatusOf(after)));
        if (before.State != after.State || before.Active != after.Active)
            TellComponents(after);
        if (before.Paused != after.Paused || before.Active != after.Active)
            EvolutionChanged?.Invoke(after);
        foreach (var gone in before.Activities.Where(activity => after.Activities.All(kept => kept.Id != activity.Id)))
            ActivityChanged?.Invoke(after, DenActivityChange.Removed, gone, 0, null);
        foreach (var made in after.Activities.Where(activity => before.Activities.All(known => known.Id != activity.Id)))
            ActivityChanged?.Invoke(after, DenActivityChange.Added, made, 0, null);
    }

    // ── operations ─────────────────────────────────────────────────────────

    /// <summary>The owner starts an operation of a den: its site can be warped to for at least the next two hours.</summary>
    public async Task<(DenAnswer Answer, MercenaryDen? Den, DenActivity? Activity)> StartActivityAsync(long characterId, Guid activityId, CancellationToken cancellationToken = default)
    {
        var now = _world.Now;
        if (ActivityOf(activityId) is not { } found || found.Den.CharacterId != characterId || found.Activity.ExpiresMs <= now)
            return (DenAnswer.NotFound, null, null);
        if (await _store.ChangeAsync(found.Den.ItemId, den => den.Activities.Any(activity => activity.Id == activityId && !activity.Started)
                ? den with
                {
                    Activities = [.. den.Activities.Select(activity => activity.Id != activityId ? activity
                        : activity with { Started = true, ExpiresMs = Math.Max(activity.ExpiresMs, now + MercenaryDenRules.ActivityMs) })],
                }
                : den, cancellationToken: cancellationToken) is not { } changed)
            return (DenAnswer.AlreadyStarted, null, null);
        var started = changed.After.Activities.Single(activity => activity.Id == activityId);
        var expired = changed.Before.Activities.Single(activity => activity.Id == activityId).ExpiresMs;
        if (expired != started.ExpiresMs)
            ActivityChanged?.Invoke(changed.After, DenActivityChange.ExpiryChanged, started, expired, null);
        ActivityChanged?.Invoke(changed.After, DenActivityChange.Started, started, 0, null);
        return (DenAnswer.Done, changed.After, started);
    }

    /// <summary>The site of an operation was cleared.</summary>
    public async Task CompleteActivityAsync(Guid activityId, CancellationToken cancellationToken = default)
    {
        if (ActivityOf(activityId) is not { } found)
            return;
        DenOperation? applied = null;
        if (await ChangeWorkforceAsync(found.Den.ItemId, den =>
            {
                var done = MercenaryDenRules.Complete(den, activityId, _world.Now, _sources.Operations);
                applied = done?.Applied;
                return done?.Den ?? den;
            }, cancellationToken: cancellationToken) is not { } changed || applied is null)
            return;
        ActivityChanged?.Invoke(changed.After, DenActivityChange.Completed, found.Activity, 0, applied);
        EvolutionChanged?.Invoke(changed.After);
    }

    // ── infomorphs ─────────────────────────────────────────────────────────

    /// <summary>
    /// <c>ExtractInfomorphsToShip(flagID, quantity)</c>: the owner takes infomorphs out of the den into the ship, as many as fit in its hold. Answers how many were taken.
    /// </summary>
    public async Task<long> ExtractAsync(ClientSession session, long denId, int flag, long quantity, CancellationToken cancellationToken = default)
    {
        var (character, ship, system) = _world.Pilot(session);
        if (Of(character, denId) is not { } known || known.SolarSystemId != system)
            throw MachoErrors.ThrowUserError("MercenaryDenUnknown");
        if (flag != CharacterShips.CargoFlag || quantity <= 0 || !known.Active)
            throw MachoErrors.ThrowUserError("MercenaryDenExtractionInvalid");
        if (await _world.Space.SurfaceDistanceToItemAsync(session, denId, cancellationToken) is not <= MercenaryDenRules.ExtractionRangeMeters)
            throw MachoErrors.ThrowUserError("ConfigureMercenaryDenTooFar");
        if (known.State == OrbitalState.ArmorReinforce)
            throw MachoErrors.ThrowUserError("MercenaryDenExtractionDenied_Reinforced");
        if (await ShieldAsync(known) is var shield && shield < MercenaryDenRules.ExtractionShield)
        {
            throw MachoErrors.ThrowUserError("MercenaryDenExtractionWithoutShieldHp",
                ("minShieldHpPercent", new PyInt((long)(MercenaryDenRules.ExtractionShield * 100))), ("currentShieldHpPercent", new PyInt((long)(shield * 100))));
        }
        if (known.Infomorphs < quantity)
            throw MachoErrors.ThrowUserError("MercenaryDenNotEnoughUnits");
        var volume = await _world.Ships.VolumeOfAsync([new Eve.Inventory.Item(0, MercenaryDenRules.InfomorphTypeId, character, ship, flag, 1, false, null)], cancellationToken);
        var room = await _world.Ships.RoomAsync(character, ship, flag, cancellationToken);
        var taken = room is not { } hold || volume <= 0 ? 0 : Math.Min(quantity, (long)Math.Floor((hold.Capacity - hold.Used + 1e-6) / volume));
        if (taken <= 0)
            throw MachoErrors.ThrowUserError("MercenaryDenNoUnitsFitInShipCargo");

        IReadOnlyList<ItemChanged>? changes = null;
        if (await ChangeWorkforceAsync(denId,
                den => MercenaryDenRules.Advance(den, _world.Now, _sources.Operations) is var current && current.Infomorphs >= taken ? current with { Infomorphs = current.Infomorphs - taken } : den,
                async (connection, transaction, after) =>
                {
                    // a den that had fewer by now was left as it is
                    if (ReferenceEquals(after, _store.Get(denId)))
                        return false;
                    changes = await _world.Ships.GrantToShipCargoAsync(connection, transaction, character, ship, MercenaryDenRules.InfomorphTypeId, taken, cancellationToken);
                    return changes is not null;
                }, cancellationToken) is not { } changed || changes is null)
            throw MachoErrors.ThrowUserError("MercenaryDenExtractionFailed");
        foreach (var change in changes)
            ShipNotifications.SendItemChange(session, change, _world.RowOf);
        Tell(changed.Before, changed.After);
        return taken;
    }

    // ── hits ───────────────────────────────────────────────────────────────

    private async Task HitAsync(SimStructureDamaged hit)
    {
        if (_store.Get(hit.StructureId) is not { } known)
            return;
        var aggressor = hit.Attack?.AggressorId ?? 0;
        if (hit.Depleted == 3 && known.State != OrbitalState.ArmorReinforce)
        {
            await DestroyAsync(hit.StructureId, aggressor);
            return;
        }
        var now = _world.Now;
        var recharge = await _world.ShieldRechargeMsAsync(known.TypeId);
        var roll = Random.Shared.NextDouble();
        var left = hit.Attack is { } seen ? new OrbitalLayers(seen.Shield, seen.Armor, seen.Hull) : new OrbitalLayers(hit.Depleted > 0 ? 0 : 1, 1, 1);
        if (await ChangeWorkforceAsync(hit.StructureId, den =>
            {
                var after = MercenaryDenRules.Hit(MercenaryDenRules.Advance(den, now, _sources.Operations), hit.Depleted > 0, left.Shield, recharge, now, roll);
                return after.State != OrbitalState.ArmorReinforce && left.Shield < MercenaryDenRules.AttackNoticeShield && after.AttackToldMs + MercenaryDenRules.AttackNoticeMs <= now
                    ? after with { AttackToldMs = now }
                    : after;
            }) is not { } changed)
            return;
        var (before, after) = changed;
        Tell(before, after);
        if (before.State != after.State && after.State == OrbitalState.ArmorReinforce)
        {
            var data = await AttackDataAsync(aggressor);
            data["timestampEntered"] = OrbitalWorld.FileTime(after.TimerStartMs);
            data["timestampExited"] = OrbitalWorld.FileTime(after.TimerEndMs);
            await NotifyAsync(after, NoticeReinforced, $"reinforced:{after.ItemId}:{after.TimerStartMs}", data);
        }
        else if (after.AttackToldMs != before.AttackToldMs)
        {
            var data = await AttackDataAsync(aggressor);
            data["shieldPercentage"] = left.Shield * 100;
            data["armorPercentage"] = left.Armor * 100;
            data["hullPercentage"] = left.Hull * 100;
            await NotifyAsync(after, NoticeAttacked, $"attacked:{after.ItemId}:{after.AttackToldMs}", data);
        }
    }

    private async Task DestroyAsync(long denId, long aggressorId)
    {
        var gate = SovereigntyGate;
        if (gate is not null)
            await gate.WaitAsync();
        MercenaryDen known;
        try
        {
            if (_store.Get(denId) is not { } current)
                return;
            known = current;
            Action? committed = null;
            var at = _world.Now;
            if (!await _store.RemoveAsync(denId, beforeCommit: async (connection, transaction) =>
                {
                    if (StageWorkforceAsync is not { } stage || MercenaryDenRules.WorkforceAt(current, at) == 0)
                        return;
                    var previous = _store.All;
                    var updated = previous.Where(den => den.ItemId != denId).ToArray();
                    committed = await stage(connection, transaction, current.SolarSystemId, previous, updated, at, CancellationToken.None);
                }))
                return;
            committed?.Invoke();
        }
        finally
        {
            gate?.Release();
        }
        var den = MercenaryDenRules.Advance(known, _world.Now, _sources.Operations);
        IReadOnlyList<WreckContent> contents = den.Infomorphs > 0 && Random.Shared.Next(2) == 0 ? [new WreckContent(MercenaryDenRules.InfomorphTypeId, den.Infomorphs, false)] : [];
        await _world.LeaveWreckAsync(denId, den.SolarSystemId, MercenaryDenRules.WreckTypeId, den.CharacterId, den.Position, aggressorId, contents);
        foreach (var activity in known.Activities)
            ActivityChanged?.Invoke(known, DenActivityChange.Removed, activity, 0, null);
        _sources.SessionOf(den.CharacterId)?.SendNotification("OnMyMercenaryDenRemoved", "charid", PyNone.Instance, Py.Dict(("itemID", new PyLong(denId))));
    }

    private async Task<JsonObject> AttackDataAsync(long aggressorId)
    {
        var by = await _world.AggressorAsync(aggressorId);
        return new JsonObject
        {
            ["aggressorCharacterID"] = by?.CharacterId ?? UnknownAggressor,
            ["aggressorCorporationName"] = by is null ? "Unknown" : Link(2, by.CorporationId, by.CorporationName),
            ["aggressorAllianceName"] = by?.AllianceId is { } alliance ? Link(16_159, alliance, by.AllianceName ?? "") : "Unknown",
        };
        static string Link(int typeId, long id, string name) => $"<a href=\"showinfo:{typeId}//{id}\">{System.Net.WebUtility.HtmlEncode(name)}</a>";
    }

    // ── the body in space ──────────────────────────────────────────────────

    private async Task PlaceAsync(MercenaryDen den, CancellationToken cancellationToken = default, bool requirePlacement = false)
    {
        await _world.PlaceAsync(den.ItemId, den.SolarSystemId, den.TypeId, den.Position, den.CharacterId, den.CorporationId, den.AllianceId, den.PlanetId, StatusOf(den), cancellationToken, requirePlacement);
        TellComponents(den);
    }

    private void TellComponents(MercenaryDen den)
    {
        var reinforced = den.State == OrbitalState.ArmorReinforce;
        _world.Sim.SetSlimField(den.ItemId, "component_activate", new SimSlimTuple(
            [new SimSlimBool(den.Active), den.Active ? new SimSlimNone() : new SimSlimInt(OrbitalWorld.FileTime(den.ActivateAtMs))]));
        _world.Sim.SetSlimField(den.ItemId, "component_reinforce", new SimSlimTuple(
            [new SimSlimBool(reinforced), reinforced ? new SimSlimInt(OrbitalWorld.FileTime(den.TimerEndMs)) : new SimSlimNone()]));
    }

    private static SimStructureStatus StatusOf(MercenaryDen den) => OrbitalWorld.Status(den.State, den.TimerStartMs, den.TimerEndMs);

    private Task NotifyAsync(MercenaryDen den, int typeId, string key, JsonObject data)
    {
        data["itemID"] = den.ItemId;
        data["typeID"] = den.TypeId;
        data["solarsystemID"] = den.SolarSystemId;
        data["planetID"] = den.PlanetId;
        data["mercenaryDenShowInfoData"] = OrbitalWorld.ShowInfo(den.TypeId, den.ItemId);
        data["planetShowInfoData"] = OrbitalWorld.ShowInfo(den.PlanetTypeId, den.PlanetId);
        return _sources.NotifyAsync(NoticeSender, typeId, [den.CharacterId], $"mercenary-den-{key}", data, CancellationToken.None);
    }
}
