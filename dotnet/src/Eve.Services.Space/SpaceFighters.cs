using System.Collections.Concurrent;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space.Effects;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Space;
using Eve.Universe;

namespace Eve.Services.Space;

/// <summary>
/// The player fighters of the pilots, as the host serves <c>fighterMgr</c> (EVE.js <c>fighterMgrService</c>). The fighter bay and the launch tubes are items of
/// the ship in the database: a squadron goes into a tube, out of a tube into space, and back into a tube here. A squadron out in space is the simulation's
/// (<see cref="ISimulation.LaunchFighterAsync"/>, <see cref="ISimulation.FighterOrderAsync"/>): it flies, and it lands or is let go as the simulation says
/// (<c>SimFighterLanded</c>, <c>SimFighterReleased</c>). Without a simulation no squadron goes out, and each such call is refused with its reason.
/// The abilities of a squadron run in the simulation as effects built from its type (<see cref="FighterAbilityEffects"/>). Their charges and cooldowns are
/// kept on the squadron's item, so they survive a restart; a squadron that is out in space when its pilot enters space again is taken up again
/// (<see cref="RebuildAsync"/>). A squadron lost (destroyed) is removed from the database and its pilot is told. The scoop of an abandoned squadron takes
/// it back into a supported hold or tube (ADR 0015). Launch bomb is refused with its blocker.
/// </summary>
public sealed class SpaceFighters : ISpaceFighters, IDisposable
{
    /// <summary>The location of an item that is gone (the junkyard, as the drones' items are sent there).</summary>
    private const long Junkyard = 6;
    private const string NoShipText = "Your ship could not be found.";
    private const string NotInSpaceText = "That fighter is not in space.";
    private const string EmptyTubeText = "That launch tube is empty.";
    private const string NoSimulationText = "The space simulation is not running, so fighter squadrons cannot go out.";
    private const string NoSolarSystemText = "Your ship is not in space.";

    /// <summary>The orbit an order gives when it names no distance, metres (the reference's default).</summary>
    private const double DefaultOrbitMeters = 1_500;

    /// <summary>A squadron that is out in space: the item it is, the character and ship that launched it, the tube it came from and the pilot to tell.</summary>
    private sealed record Launched(
        long FighterId, int TypeId, long CharacterId, long OwnerId, long CorporationId, long AllianceId, long WarFactionId,
        long ShipId, int SolarSystemId, int TubeFlag, ClientSession Pilot, ulong? SquadronSession = null)
    {
        public bool IsStructure => OwnerId != CharacterId;
    }

    /// <summary>The members of each squadron out in space now (what its abilities land per member), and the state of its ability slots.</summary>
    private readonly ConcurrentDictionary<long, int> _sizes = new();
    private readonly object _fighterSizesLock = new();
    private readonly Dictionary<long, List<ScoopSize>> _scoopSizes = new();
    private sealed class ScoopSize(int size) { public int Value = size; }
    private readonly ConcurrentDictionary<(long Fighter, int Slot), AbilitySlot> _slots = new();
    private readonly object _fighterGatesLock = new();
    private readonly Dictionary<long, FighterGate> _fighterGates = new();

    private sealed class FighterGate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    private async Task<T> WithFighterGateAsync<T>(long fighterId, Func<Task<T>> work, CancellationToken token)
    {
        FighterGate gate;
        lock (_fighterGatesLock)
        {
            if (!_fighterGates.TryGetValue(fighterId, out gate!))
                _fighterGates.Add(fighterId, gate = new FighterGate());
            gate.Users++;
        }
        var entered = false;
        try
        {
            await gate.Semaphore.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            return await work().ConfigureAwait(false);
        }
        finally
        {
            if (entered) gate.Semaphore.Release();
            lock (_fighterGatesLock)
                if (--gate.Users == 0) _fighterGates.Remove(fighterId);
        }
    }

    private readonly ISimulation? _sim;
    private readonly CharacterShips _ships;
    private readonly DogmaStatic _statics;
    private readonly Func<ClientSession, int?> _solarSystemOf;
    private readonly Func<int, double?>? _securityOf;
    private readonly Func<long, ClientSession?>? _sessionOfCharacter;
    private readonly Action<ClientSession>? _requireMoveSettled;
    private readonly Action<string>? _log;
    private readonly Func<ClientSession, FighterHostResolver?>? _structureHostOf;
    private readonly Func<long, long, int, FighterHostResolver>? _structureRecoveryOf;
    private readonly Func<long, ClientSession?>? _sessionOfStructure;
    private readonly TimeProvider _timeProvider;
    private readonly Func<ClientSession, ShipSnapshot, CancellationToken, Task>? _prepareFlightDogma;
    private readonly ConcurrentDictionary<long, Launched> _launched = new();
    private readonly ConcurrentDictionary<long, Launched> _recalling = new();
    private readonly SemaphoreSlim _structureRebuildGate = new(1);
    private readonly ConcurrentDictionary<long, (long HostId, Task Completion)> _structureLandings = new();
    /// <summary>The squadrons let go in space: their items stay there until they are scooped back or destroyed (the simulation keeps them).</summary>
    private readonly ConcurrentDictionary<long, Launched> _abandoned = new();
    private sealed class Refuel(long shipId, int tubeFlag)
    {
        public long ShipId { get; set; } = shipId;
        public int? TubeFlag { get; set; } = tubeFlag;
        public long Start { get; set; }
        public long End { get; set; }
        public long Timestamp { get; set; }
        public TimeSpan Duration { get; set; }

        public TimeSpan Remaining(TimeProvider time) => Duration - time.GetElapsedTime(Timestamp);
    }

    private readonly object _refuelGate = new();
    private readonly Dictionary<long, Refuel> _refuels = new();
    private readonly CancellationTokenSource _timers = new();
    private readonly CancellationToken _timerToken;

    public SpaceFighters(ISimulation? sim, CharacterShips ships, DogmaStatic statics, Func<ClientSession, int?> solarSystemOf, Action<string>? log = null,
        Func<int, double?>? securityOf = null, Action<ClientSession>? requireMoveSettled = null,
        Func<long, ClientSession?>? sessionOfCharacter = null, TimeProvider? timeProvider = null,
        Func<ClientSession, FighterHostResolver?>? structureHostOf = null,
        Func<long, long, int, FighterHostResolver>? structureRecoveryOf = null, Func<long, ClientSession?>? sessionOfStructure = null,
        Func<ClientSession, ShipSnapshot, CancellationToken, Task>? prepareFlightDogma = null)
    {
        _sim = sim;
        _timerToken = _timers.Token;
        _ships = ships;
        _statics = statics;
        _solarSystemOf = solarSystemOf;
        _log = log;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _securityOf = securityOf;
        _sessionOfCharacter = sessionOfCharacter;
        _requireMoveSettled = requireMoveSettled;
        _structureHostOf = structureHostOf;
        _structureRecoveryOf = structureRecoveryOf;
        _sessionOfStructure = sessionOfStructure;
        _prepareFlightDogma = prepareFlightDogma;
        if (_sim is not null)
        {
            _sim.Received += OnReceived;
            _sim.Lost += OnLost;
        }
    }

    /// <summary>Stable identities and tube ownership of squadrons controlled by a ship.</summary>
    public IReadOnlyList<TournamentFighterFlight> TournamentFlights(long characterId, long shipId) =>
        _launched.Values.Where(x => x.CharacterId == characterId && x.ShipId == shipId)
            .OrderBy(x => x.FighterId).Select(x => new TournamentFighterFlight(x.FighterId, x.TypeId, x.TubeFlag)).ToArray();

    public void Dispose()
    {
        if (_timerToken.IsCancellationRequested) return;
        _timers.Cancel();
        _timers.Dispose();
        lock (_refuelGate) _refuels.Clear();
        if (_sim is not null)
        {
            _sim.Received -= OnReceived;
            _sim.Lost -= OnLost;
        }
    }

    public async ValueTask<PyValue> GetFightersForShipAsync(ServiceCall call)
    {
        if (ShipOf(call.Session) is not { } shipId || call.Session.CharacterId is not { } characterId)
        {
            throw MachoErrors.ThrowUserError(NoShipText);
        }
        if (_structureHostOf?.Invoke(call.Session) is not { } resolve)
            return await FighterStateAsync(call, characterId, shipId, characterId);

        var structure = await _ships.ReadFighterHostAsync(resolve, call.Cancellation);
        if (structure is null || structure.HostId != shipId)
            throw MachoErrors.ThrowUserError(NoShipText);
        if (structure.CanLaunch)
            await RebuildStructureAsync(call.Session, structure, call.Cancellation);
        return await _ships.WithFighterHostAsync(resolve, host => host is null || host.HostId != shipId
            ? throw MachoErrors.ThrowUserError(NoShipText)
            : FighterStateAsync(call, characterId, shipId, host.OwnerId), call.Cancellation);
    }

    private async ValueTask<PyValue> FighterStateAsync(ServiceCall call, long characterId, long shipId, long ownerId)
    {
        var inTubes = (await _ships.FightersOfShipAsync(shipId, call.Cancellation))
            .Where(i => i.OwnerId == ownerId && FighterTubes.IsTube(i.Flag))
            .OrderBy(i => i.Flag)
            .ToList();
        var system = _solarSystemOf(call.Session);
        var inSpace = new List<PyValue>();
        var slotStates = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var flight in _launched.Values.Where(s => s.CharacterId == characterId && s.OwnerId == ownerId && s.ShipId == shipId && s.SolarSystemId == system
                     && (!s.IsStructure || ReferenceEquals(s.Pilot, call.Session)))
                     .OrderBy(s => s.TubeFlag))
        {
            if (!FighterTubes.IsTube(flight.TubeFlag) || !_sizes.TryGetValue(flight.FighterId, out var members)) continue;
            var id = InventoryWire.Id(flight.FighterId);
            inSpace.Add(Py.Tuple(new PyInt(flight.TubeFlag), id, new PyInt(flight.TypeId), new PyInt(members)));
            slotStates.Add(new(id, SlotStates(flight)));
        }
        foreach (var item in inTubes)
        {
            lock (_refuelGate) RestoreRefuel(call.Session, item);
            call.Session.AfterResponse(() =>
            {
                lock (_refuelGate)
                {
                    if (_refuels.TryGetValue(item.Id, out var window) && window.ShipId == shipId && window.TubeFlag == item.Flag
                        && window.Start > 0 && ShipOf(call.Session) == shipId
                        && window.Remaining(_timeProvider) > TimeSpan.Zero)
                        NotifyRefuel(call.Session, item.Flag, window);
                }
            });
        }
        return new PyTuple([
            new PyList([.. inTubes.Select(i => FighterRow(i.Flag, i))]),
            new PyList(inSpace),
            new PyDict(slotStates),
        ]);
    }

    public async ValueTask<PyValue> LoadFightersToTubeAsync(ServiceCall call)
    {
        var (session, characterId, shipId) = Pilot(call);
        await FighterOwnerAsync(session, characterId, call.Cancellation);
        var tubeFlag = (int)WireRead.IntegerOrZero(call.Arg(1));
        var move = await _ships.LoadFighterToTubeAsync(characterId, shipId, WireRead.IntegerOrZero(call.Arg(0)), tubeFlag, call.Cancellation, _structureHostOf?.Invoke(session));
        if (move.Refusal == FighterMoveRefusal.TubeOccupied)
            throw MachoErrors.ThrowUserError("FighterTubeIsBusy", ("tubeNumber", new PyInt(FighterTubes.Ordinal(tubeFlag))));
        if (move.Refusal == FighterMoveRefusal.ClassSlotsFull)
            throw MachoErrors.ThrowUserError(MessageOf(move));
        if (!move.Accepted)
            return PyBool.False;
        var squadron = move.Change!.After;
        if (move.Remainder is { } remainder)
            ShipNotifications.SendItemChange(session, remainder, RowOf);
        ShipNotifications.SendItemChange(session, move.Change!, RowOf);
        NotifyLoadedTube(session, shipId, tubeFlag, squadron);
        return PyBool.True;
    }

    public async ValueTask<PyValue> UnloadTubeToFighterBayAsync(ServiceCall call)
    {
        var (session, characterId, shipId) = Pilot(call);
        await FighterOwnerAsync(session, characterId, call.Cancellation);
        var tubeFlag = (int)WireRead.IntegerOrZero(call.Arg(0));
        var move = await _ships.UnloadTubeToBayAsync(characterId, shipId, tubeFlag, call.Cancellation, _structureHostOf?.Invoke(session));
        if (!move.Accepted)
            return PyBool.False;
        ShipNotifications.SendItemChange(session, move.Change!, RowOf);
        lock (_refuelGate)
        {
            if (_refuels.TryGetValue(move.Change!.After.Id, out var window) && window.ShipId == shipId && window.TubeFlag == tubeFlag)
                window.TubeFlag = null;
            session.SendNotification("OnFighterTubeContentEmpty", "clientID", new PyInt(tubeFlag));
            NotifyTubeState(session, tubeFlag, "EMPTY");
        }
        return PyBool.True;
    }

    /// <summary>Each tube's squadron goes out of its tube into space: the answer names the tubes that did not launch, each with its reason.</summary>
    public async ValueTask<PyValue> LaunchFightersFromTubesAsync(ServiceCall call)
    {
        var (session, characterId, shipId) = Pilot(call);
        var structure = await AuthorizedStructureAsync(session, call.Cancellation);
        if (structure is null)
            return await LaunchTubesAsync(call, session, characterId, shipId, null);
        await _structureRebuildGate.WaitAsync(call.Cancellation);
        try { return await LaunchTubesAsync(call, session, characterId, shipId, structure); }
        finally { _structureRebuildGate.Release(); }
    }

    private async ValueTask<PyValue> LaunchTubesAsync(ServiceCall call, ClientSession session, long characterId, long shipId, FighterHost? structure)
    {
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var tube in IdsOf(call.Arg(0)))
        {
            var tubeFlag = (int)tube;
            var refusal = await LaunchFromTubeAsync(session, characterId, shipId, structure, tubeFlag, call.Cancellation);
            if (refusal is not null)
            {
                entries.Add(new(new PyInt(tubeFlag), refusal));
            }
        }
        return new PyDict(entries);
    }

    /// <summary>The squadrons out in space come back to their tubes: each that the simulation takes is told RECALLING; one that is not out is refused.</summary>
    public async ValueTask<PyValue> RecallFightersToTubesAsync(ServiceCall call)
    {
        var (session, characterId, shipId) = Pilot(call);
        var ownerId = await FighterOwnerAsync(session, characterId, call.Cancellation);
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        var sent = new List<long>();
        var ids = IdsOf(call.Arg(0));
        HashSet<long> local = _solarSystemOf(session) is { } system
            ? await _ships.FightersInSpaceByIdAsync(ownerId, shipId, system, ids, call.Cancellation) : [];
        foreach (var id in ids)
        {
            if (!local.Contains(id))
            {
                entries.Add(new(InventoryWire.Id(id), MachoErrors.UserErrorPayload(NotInSpaceText)));
            }
            else
            {
                sent.Add(id);
            }
        }
        if (sent.Count > 0)
        {
            var reply = await OrderAsync(session, SimFighterOrders.Recall, 0, 0, sent, call.Cancellation);
            foreach (var id in sent)
            {
                var reason = ReasonOf(reply, id);
                if (reason is null || reason.Length > 0)
                {
                    entries.Add(new(InventoryWire.Id(id), MachoErrors.UserErrorPayload(reason ?? NoSimulationText)));
                    continue;
                }
                entries.Add(new(InventoryWire.Id(id), PyNone.Instance));
                if (_launched.TryGetValue(id, out var squadron))
                {
                    _recalling[id] = squadron;
                    NotifyTubeState(session, squadron.TubeFlag, "RECALLING");
                }
            }
        }
        return new PyDict(entries);
    }

    /// <summary>
    /// Starts an ability slot of each squadron the pilot names (EVE.js <c>activateAbilitySlots</c>: the fighters, the slot and the target). Each is answered
    /// with what it did: nothing when it started, else the reason as a user error. The notice that it is running is queued after the answer.
    /// </summary>
    public ValueTask<PyValue> CmdActivateAbilitySlotsAsync(ServiceCall call) =>
        WithFighterControlAsync(call, (session, characterId, host) => ActivateAbilitySlotsAsync(call, session, characterId, host));

    private async ValueTask<PyValue> ActivateAbilitySlotsAsync(ServiceCall call, ClientSession session, long characterId, FighterHost? host)
    {
        var slot = (int)WireRead.IntegerOrZero(call.Arg(1));
        // a point-targeted ability (a LaunchBomb) names a point, any other names a target (the client's ActivateAbilitySlotsAtPoint and OnTarget)
        var point = PointOf(call.Arg(2));
        var target = point is null ? WireRead.IntegerOrZero(call.Arg(2)) : 0;
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        var ids = IdsOf(call.Arg(0)).ToArray();
        if (ids.Length == 0)
            return new PyDict(entries);
        var snapshot = host?.Snapshot ?? await _ships.LoadAsync(characterId, call.Cancellation);
        if (host is null && snapshot is not null && _prepareFlightDogma is not null)
            await _prepareFlightDogma(session, snapshot, call.Cancellation);
        foreach (var id in ids)
        {
            var refusal = await ActivateAbilityAsync(session, characterId, id, slot, target, point, snapshot, call.Cancellation);
            entries.Add(new(InventoryWire.Id(id), refusal is null ? PyNone.Instance : MachoErrors.UserErrorPayload(refusal)));
        }
        return new PyDict(entries);
    }

    /// <summary>Stops an ability slot that is running on each squadron the pilot names; the notice that it stopped is queued after the answer.</summary>
    public ValueTask<PyValue> CmdDeactivateAbilitySlotsAsync(ServiceCall call) =>
        WithFighterControlAsync(call, (session, characterId, _) => DeactivateAbilitySlotsAsync(call, session, characterId));

    private async ValueTask<PyValue> DeactivateAbilitySlotsAsync(ServiceCall call, ClientSession session, long characterId)
    {
        var slot = (int)WireRead.IntegerOrZero(call.Arg(1));
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var id in IdsOf(call.Arg(0)))
        {
            var refusal = await WithFighterGateAsync(id,
                () => DeactivateAbilityAsync(session, characterId, id, slot, call.Cancellation), call.Cancellation);
            entries.Add(new(InventoryWire.Id(id), refusal is null ? PyNone.Instance : MachoErrors.UserErrorPayload(refusal)));
        }
        return new PyDict(entries);
    }

    /// <summary>The id of a squadron's ability module in the simulation: the squadron's item id and its slot (the slots are 0 to 7).</summary>
    private static long ModuleIdOf(long fighterId, int slot) => fighterId * 8 + slot;

    private Task<string?> ActivateAbilityAsync(ClientSession session, long characterId, long fighterId, int slot, long target, double[]? point,
        ShipSnapshot? snapshot, CancellationToken cancellationToken) => WithFighterGateAsync(fighterId,
            () => ActivateAbilityCoreAsync(session, characterId, fighterId, slot, target, point, snapshot, cancellationToken), cancellationToken);

    private async Task<string?> ActivateAbilityCoreAsync(ClientSession session, long characterId, long fighterId, int slot, long target, double[]? point,
        ShipSnapshot? snapshot, CancellationToken cancellationToken)
    {
        if (_sim is null)
        {
            return NoSimulationText;
        }
        if (!_launched.TryGetValue(fighterId, out var squadron) || squadron.CharacterId != characterId || squadron.ShipId != ShipOf(session)
            || squadron.IsStructure && !ReferenceEquals(squadron.Pilot, session) || squadron.SquadronSession is not { } squadronSession
            || snapshot is null || snapshot.Ship.Id != squadron.ShipId)
        {
            return NotInSpaceText;
        }
        await _statics.EnsureTypesAsync([squadron.TypeId], cancellationToken).ConfigureAwait(false);
        if (_statics.Type(squadron.TypeId) is not { } type || FighterAbilityCatalogue.Default.Slot(squadron.TypeId, slot) is not { } entry
            || FighterAbilityCatalogue.Default.Ability(entry.AbilityId) is not { } ability)
        {
            return "That fighter has no such ability slot.";
        }
        if (SecurityRefusal(ability, squadron) is { } securityRefusal)
        {
            return securityRefusal;
        }
        // the bomb a LaunchBomb launches is the squadron type's own (its SDE attribute 2324); the blast reads its numbers
        var bombTypeId = (int)type.Attributes.GetValueOrDefault(FighterAbilityEffects.LaunchBombTypeAttribute, 0);
        if (bombTypeId > 0)
        {
            await _statics.EnsureTypesAsync([bombTypeId], cancellationToken).ConfigureAwait(false);
        }
        var bomb = bombTypeId > 0 ? _statics.Type(bombTypeId) : null;
        var state = _slots.GetOrAdd((fighterId, slot), _ => new AbilitySlot());
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        if (state.Begin(now, entry.Charges) is { } refused)
            return Describe(refused);
        var members = _sizes.GetValueOrDefault(fighterId, 1);
        var effectiveType = FighterTypeOf(snapshot, fighterId, type);
        var (effect, reason) = FighterAbilityEffects.Build(FighterAbilityEffects.EffectNameOf(ability.EffectFamily), effectiveType, _statics,
            ModuleIdOf(fighterId, slot), target, members, entry.CooldownSeconds, point, bomb);
        if (effect is null)
        {
            state.Cancel();
            return Describe(reason ?? UnsupportedEffectCode);
        }
        // the client's count (GetEffectRepeatCountForAbility): an ability with charges or a cooldown runs once, any other until it is stopped
        effect = effect with { Repeat = entry.Charges is null && entry.CooldownSeconds is null ? 1000 : 1 };
        CommandReply reply;
        try
        {
            reply = await _sim.ActivateAsync(squadronSession, effect, cancellationToken).ConfigureAwait(false);
        }
        catch (SimUnavailableException error)
        {
            state.Cancel();
            _log?.Invoke($"fighters: {error.Message}");
            return NoSimulationText;
        }
        catch
        {
            state.Cancel();
            throw;
        }
        if (!reply.Accepted)
        {
            state.Cancel();
            return Describe(reply.Reason ?? UnsupportedEffectCode);
        }
        state.Started(now, effect.DurationMs, entry.CooldownSeconds);
        ScheduleChargeUpdate(squadron, entry, state);
        var saved = state.Snapshot(now, entry.Charges);
        if (!await _ships.SetSquadronSlotAsync(squadron.OwnerId, squadron.FighterId, slot,
            new FighterSlotState(saved.Charges, saved.CooldownUntilMs, saved.NextChargeMs)).ConfigureAwait(false))
            throw new InvalidOperationException();
        QueueAbilityStarted(session, squadron, slot, state);
        return null;
    }

    /// <summary>
    /// The refusal of an ability the system's security class forbids (EVE.js <c>buildAbilitySecurityRestrictionError</c>: a high-security system refuses an ability
    /// flagged for high security, a low-security one one flagged for low security), or null. A system the catalogue does not know is not refused.
    /// </summary>
    private string? SecurityRefusal(FighterAbility ability, Launched squadron)
    {
        if (_securityOf is null || _solarSystemOf(squadron.Pilot) is not { } system || _securityOf(system) is not { } level)
        {
            return null;
        }
        var securityClass = Security.ClassFromLevel(level);
        if (Security.IsHighSecOrHigher(securityClass) && ability.DisallowInHighSec)
        {
            return ModuleRestrictions.CantInHighSecSpace;
        }
        return Security.IsLowSec(securityClass) && ability.DisallowInLowSec ? ModuleRestrictions.CantInEmpireSpace : null;
    }

    private async Task<string?> DeactivateAbilityAsync(ClientSession session, long characterId, long fighterId, int slot, CancellationToken cancellationToken)
    {
        if (_sim is null)
        {
            return NoSimulationText;
        }
        if (!_launched.TryGetValue(fighterId, out var squadron) || squadron.CharacterId != characterId || squadron.ShipId != ShipOf(session)
            || squadron.IsStructure && !ReferenceEquals(squadron.Pilot, session) || squadron.SquadronSession is not { } squadronSession)
        {
            return NotInSpaceText;
        }
        if (!_slots.TryGetValue((fighterId, slot), out var state) || !state.IsActive)
            return "That fighter ability is not currently active.";
        CommandReply reply;
        try
        {
            reply = await _sim.CommandAsync(squadronSession, SimCommands.Deactivate, [ModuleIdOf(fighterId, slot)], cancellationToken).ConfigureAwait(false);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"fighters: {error.Message}");
            return NoSimulationText;
        }
        if (!reply.Accepted)
            return "That fighter ability is not currently active.";
        var saved = state.Interrupt(_timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), session, () =>
        {
            if (_launched.GetValueOrDefault(fighterId) == squadron && _slots.GetValueOrDefault((fighterId, slot)) == state)
                NotifyAbilityStopped(squadron, slot);
        });
        await _ships.SetSquadronSlotAsync(squadron.OwnerId, fighterId, slot, saved).ConfigureAwait(false);
        return null;
    }

    private void OnAbilityEnded(ulong sessionId, long fighterId, int slot)
    {
        if (!_launched.TryGetValue(fighterId, out var squadron) || squadron.SquadronSession != sessionId
            || !_slots.TryGetValue((fighterId, slot), out var state))
            return;
        // A manual stop owns the reply and the paid deadline even when the end arrives first.
        _ = WithFighterGateAsync(fighterId, () =>
        {
            if (_launched.GetValueOrDefault(fighterId) == squadron && _slots.GetValueOrDefault((fighterId, slot)) == state)
                state.Stop(() => NotifyAbilityStopped(squadron, slot));
            return Task.FromResult(true);
        }, CancellationToken.None);
    }

    private void QueueAbilityStarted(ClientSession session, Launched squadron, int slot, AbilitySlot state)
    {
        bool Current() => _launched.GetValueOrDefault(squadron.FighterId) == squadron
            && _slots.GetValueOrDefault((squadron.FighterId, slot)) == state;
        state.QueueStart(session,
            () => { if (Current()) NotifyAbilityStarted(squadron, slot, state); },
            () => { if (Current()) NotifyAbilityStopped(squadron, slot); });
    }

    private static void NotifyAbilityStarted(Launched squadron, int slot, AbilitySlot state) =>
        squadron.Pilot.SendNotification("OnFighterAbilitySlotActivated", "clientID", InventoryWire.Id(squadron.FighterId), new PyInt(slot),
            state.ChargesLeftValue is { } left ? new PyInt(left) : PyNone.Instance, FileTimeOf(state.Run.Since),
            new PyInt((int)Math.Max(1, state.Run.DurationMs)), state.CooldownNotice(FileTimeOf));

    private static void NotifyAbilityStopped(Launched squadron, int slot) =>
        squadron.Pilot.SendNotification("OnFighterAbilitySlotDeactivated", "clientID", InventoryWire.Id(squadron.FighterId), new PyInt(slot), PyNone.Instance);

    /// <summary>The reason an ability's refusal code is said to the pilot.</summary>
    private static string Describe(string reason) => reason switch
    {
        "ALREADY_ACTIVE" => "That fighter ability is already active.",
        "FINISHING_CYCLE" => "That fighter ability is still finishing its cycle.",
        FighterAbilityEffects.PointRequired => "That fighter ability requires a target point.",
        FighterAbilityEffects.NoBomb => "That fighter has no bomb to launch.",
        "NO_COOLDOWN" => "That ability has no cooldown to jump on.",
        "TARGET_REQUIRED" => "That ability needs a target.",
        "NO_CHARGES" => "That ability has no charges left.",
        "COOLING_DOWN" or "MODULE_REACTIVATING" or "MJD_COOLDOWN" => "That ability is still cooling down.",
        "TARGET_NOT_FOUND" => "That target is no longer there.",
        "TARGET_NOT_LOCKED" => "That ability needs a locked target.",
        "TARGET_OUT_OF_RANGE" => "That target is out of the fighters' range.",
        _ => "The fighters cannot use that ability now.",
    };

    private const string UnsupportedEffectCode = "UNSUPPORTED_EFFECT";

    /// <summary>The filetime of a moment, as the client reads a notice's time.</summary>
    private static PyValue FileTimeOf(long unixMs) => new PyLong(Py.FileTimeFromUnixMs(unixMs));

    /// <summary>The state of one ability slot of a squadron: whether it runs, when it may run again, and the charges it has left.</summary>
    internal sealed class AbilitySlot
    {
        private readonly object _lock = new();
        private bool _active;
        private bool _announced;
        private long _activation;
        private long _activeSince;
        private double _duration;
        private long _cooldownUntil;
        private long _cooldownStart;
        private long _reactivateNotBefore;
        private int? _charges;
        private long _nextChargeMs;
        private long _rearmMs;
        private long _scheduledMs;

        public bool IsActive { get { lock (_lock) { return _active; } } }

        /// <summary>When the slot last started (Unix milliseconds) and how long a cycle of it takes.</summary>
        public (long Since, double DurationMs) Run { get { lock (_lock) { return (_activeSince, _duration); } } }

        /// <summary>The charges left, or null for a slot without charges.</summary>
        public int? ChargesLeftValue { get { lock (_lock) { return _charges; } } }

        public bool IsScheduled(long deadline)
        {
            lock (_lock) return _scheduledMs == deadline;
        }

        public long ScheduleDeadline()
        {
            lock (_lock)
            {
                if (_nextChargeMs == _scheduledMs) return 0;
                return _scheduledMs = _nextChargeMs;
            }
        }

        /// <summary>The charges left and the cooldown's end (Unix milliseconds, 0 for none), as the squadron's item keeps them.</summary>
        public (int? Charges, long CooldownUntilMs, long NextChargeMs) Snapshot(long now, FighterCharges? charges)
        {
            lock (_lock)
            {
                Refresh(now, charges);
                return (_charges, _cooldownUntil, _nextChargeMs);
            }
        }

        private void Refresh(long now, FighterCharges? magazine)
        {
            if (magazine is null) return;
            _charges ??= magazine.ChargeCount;
            _rearmMs = (long)Math.Round(magazine.RearmTimeSeconds * 1000);
            if (_rearmMs <= 0 || _charges >= magazine.ChargeCount) return;
            if (_nextChargeMs == 0) _nextChargeMs = now + _rearmMs;
            if (now < _nextChargeMs) return;
            var restored = 1 + (now - _nextChargeMs) / _rearmMs;
            _charges = (int)Math.Min(magazine.ChargeCount, _charges.Value + restored);
            _nextChargeMs = _charges == magazine.ChargeCount ? 0 : _nextChargeMs + restored * _rearmMs;
            _cooldownUntil = _nextChargeMs;
            _cooldownStart = _nextChargeMs > 0 ? _nextChargeMs - _rearmMs : 0;
        }

        /// <summary>A slot resumed from what its item kept: its charges, and a cooldown that may still run.</summary>
        public static AbilitySlot Resumed(int? charges, long cooldownUntilMs, long nextChargeMs, long reactivateNotBefore = 0) =>
            new() { _charges = charges, _cooldownUntil = cooldownUntilMs, _nextChargeMs = nextChargeMs, _reactivateNotBefore = reactivateNotBefore };

        /// <summary>Checks the slot may start now, and holds it (returns the refusal when it may not).</summary>
        public string? Begin(long now, FighterCharges? charges)
        {
            lock (_lock)
            {
                if (_active)
                {
                    return "ALREADY_ACTIVE";
                }
                if (now < _reactivateNotBefore)
                    return "FINISHING_CYCLE";
                if (charges is null && now < _cooldownUntil)
                {
                    return "COOLING_DOWN";
                }
                if (charges is not null)
                {
                    Refresh(now, charges);
                    if (_charges <= 0)
                    {
                        return "NO_CHARGES";
                    }
                }
                _active = true;
                _announced = false;
                _activation++;
                return null;
            }
        }

        /// <summary>The paid cycle precedes the cooldown or the start of charge recovery.</summary>
        public void Started(long now, double durationMs, double? cooldownSeconds)
        {
            lock (_lock)
            {
                _activeSince = now;
                _duration = durationMs;
                var cycleEnd = now + (long)Math.Ceiling(durationMs);
                if (_charges is { } left)
                {
                    _charges = left - 1;
                    _nextChargeMs = _rearmMs > 0 ? cycleEnd + _rearmMs : 0;
                }
                var delay = _charges is null ? (long)Math.Round((cooldownSeconds ?? 0) * 1000) : _rearmMs;
                _cooldownStart = delay > 0 ? cycleEnd : 0;
                _cooldownUntil = delay > 0 ? cycleEnd + delay : 0;
            }
        }

        /// <summary>The start was refused: the slot is as it was.</summary>
        public void Cancel()
        {
            lock (_lock)
            {
                _active = false;
            }
        }

        // fightersSvc marks the slot pending on reply. Send the accepted charge/cooldown first,
        // even when the simulation ended the ability before that reply reached the pilot.
        public void QueueStart(ClientSession session, Action started, Action stopped)
        {
            long activation;
            lock (_lock) activation = _activation;
            session.AfterResponse(() =>
            {
                lock (_lock)
                {
                    if (activation != _activation) return;
                    if (_announced) return;
                    started();
                    _announced = true;
                    if (!_active) stopped();
                }
            });
        }

        public FighterSlotState Interrupt(long now, ClientSession session, Action stopped)
        {
            lock (_lock)
            {
                var elapsed = Math.Max(0, now - _activeSince);
                var cycle = Math.Floor(elapsed / _duration) + 1;
                _reactivateNotBefore = _activeSince + (long)Math.Ceiling(cycle * _duration);
                if (_charges is null && _cooldownUntil > _cooldownStart)
                {
                    _cooldownUntil = now + (_cooldownUntil - _cooldownStart);
                    _cooldownStart = now;
                }
                var generation = _activation;
                Stop(() => session.AfterResponse(() =>
                {
                    lock (_lock)
                        if (generation == _activation) stopped();
                }));
                return new FighterSlotState(_charges, _cooldownUntil, _nextChargeMs, _reactivateNotBefore);
            }
        }

        public void Stop(Action? stopped = null)
        {
            lock (_lock)
            {
                if (!_active) return;
                _active = false;
                if (_announced) stopped?.Invoke();
            }
        }

        /// <summary>The cooldown the notice tells, as the reference's pair of times, or none when the slot has none running.</summary>
        public PyValue CooldownNotice(Func<long, PyValue> filetime)
        {
            lock (_lock)
            {
                return _cooldownUntil > _cooldownStart && _cooldownStart > 0
                    ? new PyList([filetime(_cooldownStart), filetime(_cooldownUntil)])
                    : PyNone.Instance;
            }
        }
    }

    /// <summary>The squadrons out in space are given the movement order: stop, orbit, follow or fly to a point.</summary>
    public async ValueTask<PyValue> ExecuteMovementCommandOnFightersAsync(ServiceCall call)
    {
        var (session, characterId, shipId) = Pilot(call);
        var ownerId = await FighterOwnerAsync(session, characterId, call.Cancellation);
        var ids = IdsOf(call.Arg(0));
        var local = ids.Count > 0 && _solarSystemOf(session) is { } system
            ? await _ships.FightersInSpaceByIdAsync(ownerId, shipId, system, ids, call.Cancellation) : [];
        var inSpace = ids.Where(local.Contains).ToArray();
        if (inSpace.Length == 0)
            return PyNone.Instance;
        var command = Eve.Macho.JsSemantics.StringValue(call.Arg(1)) ?? "";
        if (command == "GOTO_POINT")
        {
            return await GotoPointAsync(session, inSpace, call.Arg(2), call.Cancellation);
        }
        if (command is not ("STOP" or "ORBIT" or "FOLLOW"))
            return PyNone.Instance;
        var (code, target, range) = command switch
        {
            "STOP" => (SimFighterOrders.Stop, 0L, 0.0),
            "ORBIT" => (SimFighterOrders.Orbit, WireRead.IntegerOrZero(call.Arg(2)), NumberOf(call.Arg(3), DefaultOrbitMeters)),
            _ => (SimFighterOrders.Follow, WireRead.IntegerOrZero(call.Arg(2)), NumberOf(call.Arg(3), 0)),
        };
        var reply = await OrderAsync(session, code, target, range, inSpace, call.Cancellation);
        CheckMovementReply(session, inSpace, reply);
        return PyNone.Instance;
    }

    /// <summary>Send the selected squadrons to a point and cancel recall for those that moved.</summary>
    private async Task<PyValue> GotoPointAsync(ClientSession session, IReadOnlyList<long> fighters, PyValue pointValue, CancellationToken cancellationToken)
    {
        if (_sim is null || PointOf(pointValue) is not { } point || !point.All(double.IsFinite))
            return PyNone.Instance;
        CommandReply? reply;
        try
        {
            reply = await _sim.FighterGotoPointAsync((ulong)session.SessionId, fighters, point, cancellationToken).ConfigureAwait(false);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"fighters: {error.Message}");
            return PyNone.Instance;
        }
        CheckMovementReply(session, fighters, reply);
        return PyNone.Instance;
    }

    private void CheckMovementReply(ClientSession session, IReadOnlyList<long> fighters, CommandReply? reply)
    {
        foreach (var id in fighters)
        {
            if (ReasonOf(reply, id) == "" && _recalling.TryRemove(id, out var recalled)
                && _launched.GetValueOrDefault(id) == recalled)
                NotifyTubeState(session, recalled.TubeFlag, "INSPACE");
        }
    }

    /// <summary>
    /// The squadron out in space is let go: it stays in space under nobody (the simulation releases it and the host is told of it, as the reference does).
    /// A squadron that is not out in space is refused with that reason.
    /// </summary>
    public async ValueTask<PyValue> CmdAbandonFighterAsync(ServiceCall call)
    {
        var (session, characterId, shipId) = Pilot(call);
        var ownerId = await FighterOwnerAsync(session, characterId, call.Cancellation);
        if (ownerId == characterId)
            return await AbandonFighterAsync(call, session, characterId, ownerId, shipId);
        await _structureRebuildGate.WaitAsync(call.Cancellation);
        try { return await AbandonFighterAsync(call, session, characterId, ownerId, shipId); }
        finally { _structureRebuildGate.Release(); }
    }

    private async ValueTask<PyValue> AbandonFighterAsync(ServiceCall call, ClientSession session, long characterId, long ownerId, long shipId)
    {
        var id = WireRead.IntegerOrZero(call.Arg(0));
        if (await SquadronInSpaceAsync(session, ownerId, id, call.Cancellation) is null)
            return PyBool.False;
        var reply = await OrderAsync(session, SimFighterOrders.Abandon, 0, 0, [id], call.Cancellation);
        if (ReasonOf(reply, id) != "")
            return PyBool.False;
        if (ownerId != characterId)
        {
            await _ships.SetSquadronAbandonedAsync(ownerId, id, shipId);
            if (_launched.TryGetValue(id, out var flight))
                DetachStructureFighter(flight);
        }
        else if (_launched.TryGetValue(id, out var squadron))
            await ReleaseAsync(squadron);
        else if (!_abandoned.ContainsKey(id))
            await _ships.SetSquadronAbandonedAsync(ownerId, id, shipId);
        return PyBool.True;
    }

    /// <summary>Recovers an abandoned squadron into the requested hold or launch tube after the simulation accepts the scoop.</summary>
    public async ValueTask<PyValue> CmdScoopAbandonedFighterFromSpaceAsync(ServiceCall call)
    {
        var (session, characterId, shipId) = Pilot(call);
        var ownerId = await FighterOwnerAsync(session, characterId, call.Cancellation);
        var flag = (int)WireRead.IntegerOrZero(call.Arg(1));
        if (flag is not (CharacterShips.CargoFlag or CharacterShips.FleetHangarFlag or CharacterShips.FighterBayFlag)
            && !FighterTubes.IsTube(flag))
        {
            return PyBool.False;
        }
        var id = WireRead.IntegerOrZero(call.Arg(0));
        if (_sim is null || !_abandoned.TryGetValue(id, out var squadron)
            || _solarSystemOf(session) is not { } system || squadron.SolarSystemId != system
            || (squadron.IsStructure || ownerId != characterId)
                && (squadron.ShipId != shipId || squadron.OwnerId != ownerId))
            return PyBool.False;

        ScoopSize pending;
        lock (_fighterSizesLock)
        {
            pending = new ScoopSize(_sizes.GetValueOrDefault(id));
            if (!_scoopSizes.TryGetValue(id, out var scoops))
                _scoopSizes.Add(id, scoops = []);
            scoops.Add(pending);
        }
        int? RemainingMembers()
        {
            lock (_fighterSizesLock)
            {
                var size = pending.Value;
                return size > 0 ? size : null;
            }
        }
        try
        {
            var move = await _ships.ScoopFighterAsync(characterId, shipId, id, squadron.OwnerId, system, flag, async () =>
            {
                var reply = await OrderAsync(session, SimFighterOrders.Scoop, 0, 0, [id], CancellationToken.None);
                return ReasonOf(reply, id) == "";
            }, call.Cancellation, _structureHostOf?.Invoke(session), RemainingMembers);
            if (!move.Accepted)
            {
                if (move.Refusal == FighterMoveRefusal.BayFull && flag == CharacterShips.FighterBayFlag)
                    throw MachoErrors.ThrowUserError("NotEnoughFighterBaySpace");
                return PyBool.False;
            }
            _abandoned.TryRemove(id, out _);
            var taken = move.Change!.After;
            ShipNotifications.SendItemChange(session, move.Change!, RowOf);
            if (FighterTubes.IsTube(flag))
            {
                NotifyLoadedTube(session, shipId, flag, taken);
            }
            return PyBool.True;
        }
        finally
        {
            lock (_fighterSizesLock)
            {
                var scoops = _scoopSizes[id];
                scoops.Remove(pending);
                if (scoops.Count == 0) _scoopSizes.Remove(id);
            }
        }
    }

    /// <summary>
    /// Takes a squadron out of its tube and sends it out into space: the database moves it first, then the simulation launches it; a launch the simulation
    /// refuses is put back in its tube. Null when the squadron went out, else the reason it did not.
    /// </summary>
    private async Task<PyValue?> LaunchFromTubeAsync(ClientSession session, long characterId, long shipId, FighterHost? structure, int tubeFlag, CancellationToken cancellationToken)
    {
        var ownerId = structure?.OwnerId ?? characterId;
        if (structure is { CanLaunch: false })
            return MachoErrors.UserErrorPayload(NoShipText);
        if (_sim is null)
        {
            return MachoErrors.UserErrorPayload(NoSimulationText);
        }
        if (!FighterTubes.IsTube(tubeFlag))
        {
            return MachoErrors.UserErrorPayload("That is not a fighter launch tube.");
        }
        if ((await _ships.FightersOfShipAsync(shipId, cancellationToken)).FirstOrDefault(i => i.Flag == tubeFlag && i.OwnerId == ownerId) is not { } inTube)
        {
            return MachoErrors.UserErrorPayload(EmptyTubeText);
        }
        if (structure is not null && _structureLandings.TryGetValue(inTube.Id, out var landing))
            await landing.Completion.WaitAsync(cancellationToken);
        lock (_refuelGate)
        {
            RestoreRefuel(session, inTube);
            if (_refuels.TryGetValue(inTube.Id, out var refuel) && (refuel.Start == 0 || refuel.Remaining(_timeProvider) > TimeSpan.Zero))
                return MachoErrors.UserErrorPayload("FighterTubeIsBusy",
                    [new(new PyStr("tubeNumber"), new PyInt(FighterTubes.Ordinal(tubeFlag)))]);
        }
        if (_solarSystemOf(session) is not { } system)
        {
            return MachoErrors.UserErrorPayload(NoSolarSystemText);
        }
        var move = await _ships.LaunchFighterFromTubeAsync(characterId, shipId, tubeFlag, system, cancellationToken, _structureHostOf?.Invoke(session));
        if (!move.Accepted)
        {
            return MachoErrors.UserErrorPayload(MessageOf(move));
        }
        var squadron = move.Change!.After;
        // The inventory move is committed, so settle the launch or return the item even if the RPC disconnects.
        var snapshot = structure?.Snapshot ?? await _ships.LoadAsync(characterId, CancellationToken.None);
        if (snapshot is null || _statics.Type(squadron.TypeId) is not { } type)
        {
            await _ships.TakeFighterIntoTubeAsync(characterId, shipId, squadron.Id, tubeFlag, system,
                resolveHost: RecoveryOf(session, characterId, ownerId, shipId, system));
            return MachoErrors.UserErrorPayload(NoShipText);
        }

        if (structure is null && _prepareFlightDogma is not null)
            await _prepareFlightDogma(session, snapshot, CancellationToken.None);
        var character = snapshot.Character;
        // the squadron's health is that of all its members together: each member is as tough as one ship of the type (the simulation loses a member as
        // its points run out, and tells the size)
        var members = SquadronMembers(squadron, type);
        var hull = FighterHull(snapshot, squadron, type, members);
        var launching = new Launched(squadron.Id, squadron.TypeId, characterId, squadron.OwnerId,
            character.CorporationId, character.AllianceId ?? 0, character.FactionId ?? 0, shipId, system, tubeFlag, session);
        var state = FighterFlightState.Read(squadron.CustomInfo);
        if (structure is not null) BeginStructureFlight(launching, members);
        SimSpawnReply? reply = null;
        try
        {
            reply = await _sim.LaunchFighterAsync(new SimLaunchFighter(SimClient.NextRequestId(), (ulong)session.SessionId, hull, type.GraphicId, 1.0, members)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is SimUnavailableException or SimDuplicateRequestException)
        {
            _log?.Invoke($"fighters: {error.Message}");
        }
        if (reply?.Session is null)
        {
            if (structure is not null)
                CancelStructureFlight(launching);
            _log?.Invoke($"fighters: the simulation did not launch fighter {squadron.Id}: {reply?.Error ?? "no answer"}");
            await _ships.TakeFighterIntoTubeAsync(characterId, shipId, squadron.Id, tubeFlag, system,
                resolveHost: RecoveryOf(session, characterId, ownerId, shipId, system));
            return MachoErrors.UserErrorPayload(reply?.Error == "IN_WARP" ? "ShipInWarp" : reply?.Error ?? NoSimulationText);
        }

        var launched = launching with { SquadronSession = reply.Session };
        if (structure is not null && !_launched.TryUpdate(squadron.Id, launched, launching))
            return null;
        if (structure is null)
        {
            _launched[squadron.Id] = launched;
            _sizes[squadron.Id] = members;
        }
        var slotStates = Resume(launched, state);
        ShipNotifications.SendItemChange(session, move.Change!, RowOf);
        // the order of the reference: the tube is empty, the squadron is added to its controller, and the tube is in space
        session.SendNotification("OnFighterTubeContentEmpty", "clientID", new PyInt(tubeFlag));
        session.SendNotification("OnFighterAddedToController", "clientID",
            InventoryWire.Id(squadron.Id), new PyInt(squadron.TypeId), new PyInt(tubeFlag),
            new PyInt(members), slotStates);
        NotifyTubeState(session, tubeFlag, "INSPACE");
        return null;
    }

    private void OnReceived(SimMessage message)
    {
        try
        {
            switch (message)
            {
                case SimFighterLanded landed:
                    QueueLanding(landed);
                    break;
                case SimFighterReleased released when _launched.TryGetValue(released.FighterId, out var squadron):
                    if (!squadron.IsStructure)
                        Background(() => ReleaseAsync(squadron), $"fighter {squadron.FighterId} release");
                    else if ((ulong)squadron.Pilot.SessionId == released.SessionId)
                        DetachStructureFighter(squadron);
                    break;
                case SimFighterSize size when _launched.TryGetValue(size.FighterId, out var squadron):
                    RecordFighterSize(size.FighterId, size.Size);
                    Background(() => ResizeAsync(squadron, size.Size), $"fighter {size.FighterId} size");
                    break;
                // a squadron let go loses members too: its item keeps the size it has now (nobody is told, as nobody controls it)
                case SimFighterSize size when _abandoned.TryGetValue(size.FighterId, out var abandoned):
                    RecordFighterSize(size.FighterId, size.Size);
                    Background(() => _ships.SetSquadronSizeAsync(abandoned.OwnerId, size.FighterId, size.Size), $"fighter {size.FighterId} size");
                    break;
                case SimModuleEnded ended:
                    OnAbilityEnded(ended.SessionId, ended.ModuleId / 8, (int)(ended.ModuleId % 8));
                    break;
                case SimDestroyed destroyed when _launched.TryRemove(destroyed.ShipId, out var lost):
                    Background(() => LoseAsync(lost), $"fighter {destroyed.ShipId} destroyed");
                    break;
                case SimDestroyed destroyed when _abandoned.TryRemove(destroyed.ShipId, out var abandoned):
                    Background(() => LoseAsync(abandoned, controlled: false), $"fighter {destroyed.ShipId} destroyed");
                    break;
            }
        }
        catch (Exception error)
        {
            _log?.Invoke($"fighters: a message of the simulation could not be handled: {error}");
        }
    }

    private void RecordFighterSize(long fighterId, int size)
    {
        lock (_fighterSizesLock)
        {
            _sizes[fighterId] = size;
            if (_scoopSizes.TryGetValue(fighterId, out var scoops))
                foreach (var scoop in scoops)
                    scoop.Value = scoop.Value > 0 ? Math.Min(scoop.Value, size) : size;
        }
    }

    private void QueueLanding(SimFighterLanded landed)
    {
        var id = landed.FighterId;
        while (_launched.TryGetValue(id, out var squadron))
        {
            if (squadron.IsStructure && (ulong)squadron.Pilot.SessionId != landed.SessionId)
                return;
            var completion = squadron.IsStructure
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            // Publish the reservation before removing the active flight so rebuild cannot spawn it again.
            if (completion is not null && !_structureLandings.TryAdd(id, (squadron.ShipId, completion.Task)))
                return;
            void Settled()
            {
                if (completion is null) return;
                completion.TrySetResult();
                _structureLandings.TryRemove(new KeyValuePair<long, (long, Task)>(id, (squadron.ShipId, completion.Task)));
            }
            if (!_launched.TryRemove(new KeyValuePair<long, Launched>(id, squadron)))
            {
                Settled();
                continue;
            }
            _recalling.TryRemove(id, out _);
            var remaining = _sizes.GetValueOrDefault(id);
            Background(async () =>
            {
                try { await LandAsync(squadron, remaining, Settled); }
                finally { Settled(); }
            }, $"fighter {id} landing");
            return;
        }
    }

    private void DetachStructureFighter(Launched squadron)
    {
        if (!_launched.TryRemove(new KeyValuePair<long, Launched>(squadron.FighterId, squadron))) return;
        _recalling.TryRemove(squadron.FighterId, out _);
        _abandoned[squadron.FighterId] = squadron;
        if (squadron.SquadronSession is not null && IsCurrentPilot(squadron))
            ReleasedTo(squadron);
    }

    private bool IsCurrentPilot(Launched flight) =>
        !flight.IsStructure || (ShipOf(flight.Pilot) == flight.ShipId && !flight.Pilot.IsClosed
            && (_sessionOfStructure is null || ReferenceEquals(_sessionOfStructure(flight.ShipId), flight.Pilot)));

    private void BeginStructureFlight(Launched flight, int members)
    {
        _sizes[flight.FighterId] = members;
        _launched[flight.FighterId] = flight;
    }

    private void CancelStructureFlight(Launched flight)
    {
        if (_launched.TryRemove(new KeyValuePair<long, Launched>(flight.FighterId, flight))
            && !_abandoned.ContainsKey(flight.FighterId))
            Forget(flight.FighterId);
    }

    /// <summary>The simulation lost: the squadrons out in space are no longer its (their items stay in space, as the drones' do).</summary>
    private void OnLost()
    {
        _launched.Clear();
        _recalling.Clear();
        _abandoned.Clear();
        lock (_fighterSizesLock) _sizes.Clear();
        _slots.Clear();
    }

public (long CharacterId, int TypeId, int SolarSystemId, long CorporationId, long AllianceId, long WarFactionId)? DamageOwnerOf(long fighterId)
    {
        if (fighterId <= 0)
            return null;
        if (_launched.TryGetValue(fighterId, out var launched))
            return (launched.CharacterId, launched.TypeId, launched.SolarSystemId, launched.CorporationId, launched.AllianceId, launched.WarFactionId);
        if (_abandoned.TryGetValue(fighterId, out var abandoned))
            return (abandoned.CharacterId, abandoned.TypeId, abandoned.SolarSystemId, abandoned.CorporationId, abandoned.AllianceId, abandoned.WarFactionId);
        return null;
    }

    /// <summary>The ability slots of a squadron as its item kept them (a cooldown that still runs is still running).</summary>
    private PyTuple Resume(Launched squadron, FighterFlightState? state)
    {
        foreach (var (slot, stored) in state?.Slots ?? [])
            if (int.TryParse(slot, out var number))
                _slots[(squadron.FighterId, number)] = AbilitySlot.Resumed(stored.Charges, stored.CooldownUntilMs,
                    stored.NextChargeMs, stored.ReactivateNotBeforeMs);
        var states = SlotStates(squadron);
        foreach (var entry in FighterAbilityCatalogue.Default.SlotsOf(squadron.TypeId))
            if (_slots.TryGetValue((squadron.FighterId, entry.SlotId), out var slot))
                ScheduleChargeUpdate(squadron, entry, slot);
        return states;
    }

    private void ScheduleChargeUpdate(Launched squadron, FighterAbilitySlot entry, AbilitySlot slot)
    {
        var deadline = slot.ScheduleDeadline();
        if (deadline == 0) return;
        Background(async () =>
        {
            await WaitForDeadlineAsync(deadline);
            if (_launched.GetValueOrDefault(squadron.FighterId) != squadron ||
                _slots.GetValueOrDefault((squadron.FighterId, entry.SlotId)) != slot ||
                !slot.IsScheduled(deadline)) return;
            var states = SlotStates(squadron);
            squadron.Pilot.SendNotification("OnFighterAddedToController", "clientID", InventoryWire.Id(squadron.FighterId),
                new PyInt(squadron.TypeId), new PyInt(squadron.TubeFlag), new PyInt(_sizes.GetValueOrDefault(squadron.FighterId, 1)), states);
            ScheduleChargeUpdate(squadron, entry, slot);
        }, "charge refresh");
    }

    private PyTuple SlotStates(Launched squadron)
    {
        var charges = new List<KeyValuePair<PyValue, PyValue>>();
        var cooldowns = new List<KeyValuePair<PyValue, PyValue>>();
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var entry in FighterAbilityCatalogue.Default.SlotsOf(squadron.TypeId))
        {
            if (_slots.TryGetValue((squadron.FighterId, entry.SlotId), out var slot))
            {
                var stored = slot.Snapshot(now, entry.Charges);
                var key = new PyInt(entry.SlotId);
                if (stored.Charges is { } count)
                    charges.Add(new(key, new PyInt(count)));
                if (stored.CooldownUntilMs > now)
                {
                    var seconds = entry.Charges?.RearmTimeSeconds ?? entry.CooldownSeconds;
                    var start = seconds is > 0 ? stored.CooldownUntilMs - (long)Math.Round(seconds.Value * 1000) : now;
                    cooldowns.Add(new(key, Py.Tuple(FileTimeOf(start), FileTimeOf(stored.CooldownUntilMs))));
                }
            }
            else if (entry.Charges is { } magazine)
                charges.Add(new(new PyInt(entry.SlotId), new PyInt(magazine.ChargeCount)));
        }
        return Py.Tuple(new PyDict(charges), new PyDict(cooldowns));
    }

    /// <summary>
    /// The pilot's ship came into space again: the squadrons its character has out in the solar system are taken up again, as the simulation holds none of
    /// them after a restart. One launched from this ship is controlled by it again; one let go is let go again. Its charges and cooldowns come back from its item.
    /// </summary>
    public async Task RebuildAsync(ClientSession session, long characterId)
    {
        if (_sim is null || ShipOf(session) is not { } shipId || _solarSystemOf(session) is not { } system)
        {
            return;
        }
        if (_structureHostOf?.Invoke(session) is { } resolver)
        {
            if (await _ships.ReadFighterHostAsync(resolver, CancellationToken.None) is { CanLaunch: true } structure)
                await RebuildStructureAsync(session, structure, CancellationToken.None);
            return;
        }
        foreach (var squadron in await _ships.FightersInSpaceAsync(characterId, system))
        {
            await WithFighterGateAsync(squadron.Id, async () =>
            {
                if (_launched.ContainsKey(squadron.Id) || _abandoned.ContainsKey(squadron.Id))
                    return false;
                var current = await _ships.ItemAsync(squadron.Id, CancellationToken.None);
                if (current is not { Flag: CharacterShips.InSpaceFlag } || current.OwnerId != characterId
                    || current.LocationId != system)
                    return false;
                await RelaunchAsync(session, characterId, shipId, system, current);
                return true;
            }, CancellationToken.None);
        }
    }

    private async Task RebuildStructureAsync(ClientSession session, FighterHost structure, CancellationToken token)
    {
        if (_sim is null || structure.Snapshot is not { } snapshot) return;
        await _structureRebuildGate.WaitAsync(token);
        try
        {
            await Task.WhenAll(_structureLandings.Values.Where(landing => landing.HostId == structure.HostId)
                .Select(landing => landing.Completion)).WaitAsync(token);
            if (ShipOf(session) != structure.HostId
                || _sessionOfStructure is not null && !ReferenceEquals(_sessionOfStructure(structure.HostId), session))
                return;
            foreach (var item in await _ships.FightersInSpaceAsync(structure.OwnerId, structure.SolarSystemId, token, structure.HostId))
            {
                await WithFighterGateAsync(item.Id, async () =>
                {
                    if (_launched.ContainsKey(item.Id) || _structureLandings.ContainsKey(item.Id))
                        return false;
                    var current = await _ships.ItemAsync(item.Id, token);
                    if (current is not { Flag: CharacterShips.InSpaceFlag } || current.OwnerId != structure.OwnerId
                        || current.LocationId != structure.SolarSystemId || FighterFlightState.Read(current.CustomInfo) is not { } flight
                        || flight.Ship != structure.HostId || flight.Abandoned && _abandoned.ContainsKey(item.Id))
                        return false;
                    await RelaunchAsync(session, snapshot.Character.Id, structure.HostId, structure.SolarSystemId, current, snapshot);
                    return true;
                }, token);
            }
        }
        finally { _structureRebuildGate.Release(); }
    }

    private async Task RelaunchAsync(ClientSession session, long characterId, long shipId, int system, Item squadron, ShipSnapshot? structure = null)
    {
        await _statics.EnsureTypesAsync([squadron.TypeId]);
        if (_statics.Type(squadron.TypeId) is not { } type || (structure ?? await _ships.LoadAsync(characterId)) is not { } snapshot)
        {
            return;
        }
        var members = SquadronMembers(squadron, type);
        var state = FighterFlightState.Read(squadron.CustomInfo);
        var controlled = state is { Abandoned: false } && state.Ship == shipId;
        if (controlled && structure is null && _prepareFlightDogma is not null)
            await _prepareFlightDogma(session, snapshot, CancellationToken.None);
        var hull = FighterHull(snapshot, squadron, type, members, controlled);
        var tube = state?.Tube ?? 0;
        var launching = new Launched(
            squadron.Id, squadron.TypeId, characterId, squadron.OwnerId,
            snapshot.Character.CorporationId, snapshot.Character.AllianceId ?? 0, snapshot.Character.FactionId ?? 0,
            state?.Ship ?? shipId, system, tube, session);
        var pending = structure is not null && controlled;
        if (pending) BeginStructureFlight(launching, members);
        SimSpawnReply? reply = null;
        try
        {
            reply = await _sim!.LaunchFighterAsync(new SimLaunchFighter(SimClient.NextRequestId(), (ulong)session.SessionId, hull, type.GraphicId, 1.0, members));
        }
        catch (Exception error) when (error is SimUnavailableException or SimDuplicateRequestException)
        {
            _log?.Invoke($"fighters: {error.Message}");
        }
        if (reply?.Session is null)
        {
            if (pending) CancelStructureFlight(launching);
            _log?.Invoke($"fighters: fighter {squadron.Id} was not taken up again: {reply?.Error ?? "no answer"}");
            return;
        }
        var launched = launching with { SquadronSession = reply.Session };
        if (pending)
        {
            if (_launched.TryUpdate(squadron.Id, launched, launching))
            {
                _abandoned.TryRemove(squadron.Id, out _);
                var slotStates = Resume(launched, state);
                session.SendNotification("OnFighterAddedToController", "clientID", InventoryWire.Id(squadron.Id),
                    new PyInt(squadron.TypeId), new PyInt(tube), new PyInt(members), slotStates);
            }
            return;
        }
        _sizes[squadron.Id] = members;
        if (controlled)
        {
            _launched[squadron.Id] = launched;
            var slotStates = Resume(launched, state);
            session.SendNotification("OnFighterAddedToController", "clientID", InventoryWire.Id(squadron.Id), new PyInt(squadron.TypeId), new PyInt(tube),
                new PyInt(members), slotStates);
        }
        else
        {
            var release = await OrderAsync(session, SimFighterOrders.Abandon, 0, 0, [squadron.Id], CancellationToken.None);
            if (ReasonOf(release, squadron.Id) == "") _abandoned[squadron.Id] = launched;
            else _log?.Invoke($"fighters: fighter {squadron.Id} could not be released after rebuilding");
        }
    }

    internal static TypeDef FighterTypeOf(ShipSnapshot snapshot, long fighterId, TypeDef type)
    {
        snapshot.World.Add(new DogmaItem(fighterId, type.TypeId, snapshot.Character.Id, snapshot.Ship.Id, CharacterShips.FighterBayFlag));
        return type with { Attributes = snapshot.World.Attributes(fighterId) };
    }

    internal static SimShip FighterHull(ShipSnapshot snapshot, Item squadron, TypeDef type, int members, bool controlled = true)
    {
        if (controlled)
            type = FighterTypeOf(snapshot, squadron.Id, type);
        var character = snapshot.Character;
        var hull = SimShips.OfType(squadron.Id, type) with
        {
            OwnerId = squadron.OwnerId,
            CorporationId = (int)character.CorporationId,
            AllianceId = (int)(character.AllianceId ?? 0),
            WarFactionId = (int)(character.FactionId ?? 0),
        };
        return hull.Vitals is { } vitals ? hull with
        {
            Vitals = vitals with
            {
                ShieldCapacity = vitals.ShieldCapacity * members,
                ArmorHp = vitals.ArmorHp * members,
                StructureHp = vitals.StructureHp * members,
            },
        } : hull;
    }

    /// <summary>A squadron that is no longer the host's (destroyed) keeps no size and no ability state.</summary>
    private void Forget(long fighterId)
    {
        _sizes.TryRemove(fighterId, out _);
        foreach (var key in _slots.Keys.Where(key => key.Fighter == fighterId).ToList())
        {
            _slots.TryRemove(key, out _);
        }
    }

    /// <summary>A squadron out in space lost members: the item keeps the members it has, and the pilot is told the size (the reference's notice).</summary>
    private async Task ResizeAsync(Launched squadron, int size)
    {
        if (await _ships.SetSquadronSizeAsync(squadron.OwnerId, squadron.FighterId, size).ConfigureAwait(false)
            && _launched.GetValueOrDefault(squadron.FighterId) == squadron && _sizes.GetValueOrDefault(squadron.FighterId) == size)
            squadron.Pilot.SendNotification("OnInSpaceSquadronSizeChanged", "clientID", InventoryWire.Id(squadron.FighterId), new PyInt(size));
    }

    /// <summary>
    /// A squadron was destroyed: its item is deleted and the pilot is told it is gone from its controller and its tube is empty (the drone path deletes
    /// the item the same way, and the client is told it went to the junkyard).
    /// </summary>
    private async Task LoseAsync(Launched squadron, bool controlled = true)
    {
        _abandoned.TryRemove(squadron.FighterId, out _);
        _recalling.TryRemove(squadron.FighterId, out _);
        Forget(squadron.FighterId);
        if (await _ships.RemoveFighterAsync(squadron.OwnerId, squadron.FighterId).ConfigureAwait(false) is not { } removed)
        {
            return;
        }
        if (!IsCurrentPilot(squadron)) return;
        await _statics.EnsureTypesAsync([removed.TypeId]).ConfigureAwait(false);
        ShipNotifications.SendItemChange(squadron.Pilot, new ItemChanged(removed with { LocationId = Junkyard }, removed.LocationId, removed.Flag, removed.Quantity), RowOf);
        // a squadron that was let go was already removed from its controller and its tube is already empty
        if (controlled)
        {
            ReleasedTo(squadron);
        }
    }

    private int SquadronMembers(Item squadron, TypeDef type)
    {
        var limit = FighterTubes.MaxSquadronSize(name => _statics.AttributeId(name) is { } id ? type.Attributes.GetValueOrDefault(id) : 0);
        return (int)Math.Clamp(FighterTubes.InventorySize(squadron.Singleton, squadron.Quantity), 1, limit > 0 ? limit : 64);
    }

    private static void NotifyRefuel(ClientSession pilot, int tube, Refuel window) =>
        pilot.SendNotification("OnFighterTubeTaskStatus", "clientID", new PyInt(tube), new PyStr("REFUELLING"),
            FileTimeOf(window.Start), FileTimeOf(window.End), PyNone.Instance);

    private static void NotifyTubeContent(ClientSession session, int tubeFlag, Item squadron) =>
        session.SendNotification("OnFighterTubeContentUpdate", "clientID",
            new PyInt(tubeFlag), InventoryWire.Id(squadron.Id), new PyInt(squadron.TypeId),
            new PyInt((int)FighterTubes.InventorySize(squadron.Singleton, squadron.Quantity)));

    private void NotifyLoadedTube(ClientSession session, long shipId, int tubeFlag, Item squadron)
    {
        lock (_refuelGate)
        {
            RestoreRefuel(session, squadron);
            if (_refuels.TryGetValue(squadron.Id, out var window) && window.Start > 0 && window.Remaining(_timeProvider) > TimeSpan.Zero)
            {
                window.ShipId = shipId;
                window.TubeFlag = tubeFlag;
                NotifyRefuel(session, tubeFlag, window);
            }
            else
            {
                NotifyTubeState(session, tubeFlag, "READY");
            }
            NotifyTubeContent(session, tubeFlag, squadron);
        }
    }

    // Called under the refuel lock. Reads and launches may arrive in either order after login.
    private void RestoreRefuel(ClientSession session, Item squadron)
    {
        if (_refuels.ContainsKey(squadron.Id) ||
            FighterFlightState.Read(squadron.CustomInfo) is not { RefuelStartedMs: > 0 } state)
            return;
        var remaining = state.RefuelUntilMs - Math.Max(state.RefuelStartedMs, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        if (remaining <= 0)
            return;
        var window = new Refuel(squadron.LocationId, squadron.Flag)
        {
            Start = state.RefuelStartedMs,
            End = state.RefuelUntilMs,
            Timestamp = _timeProvider.GetTimestamp(),
            Duration = TimeSpan.FromMilliseconds(remaining),
        };
        _refuels.Add(squadron.Id, window);
        Background(() => FinishRefuelAsync(squadron.Id, squadron.OwnerId, session, window), $"fighter {squadron.Id} refuelling");
    }

    /// <summary>A landed squadron can launch again when its type's refuelling interval expires.</summary>
    private async Task LandAsync(Launched squadron, int remainingMembers, Action settled)
    {
        var duration = _statics.AttributeId("fighterRefuelingTime") is { } id
            ? (long)(_statics.Type(squadron.TypeId)?.Attributes.GetValueOrDefault(id) ?? 0) : 0;
        var window = new Refuel(squadron.ShipId, squadron.TubeFlag);
        if (duration > 0)
            lock (_refuelGate) _refuels[squadron.FighterId] = window;
        try
        {
            await LandAndRefuelAsync(squadron, remainingMembers, window, duration, settled);
        }
        finally
        {
            lock (_refuelGate)
                if (_refuels.GetValueOrDefault(squadron.FighterId) == window)
                    _refuels.Remove(squadron.FighterId);
        }
    }

    private async Task LandAndRefuelAsync(Launched squadron, int remainingMembers, Refuel window, long duration, Action settled)
    {
        var start = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var timestamp = _timeProvider.GetTimestamp();
        var move = await _ships.TakeFighterIntoTubeAsync(squadron.CharacterId, squadron.ShipId, squadron.FighterId, squadron.TubeFlag,
            squadron.SolarSystemId, remainingMembers: remainingMembers, refuelStartedMs: start, refuelUntilMs: start + duration,
            resolveHost: RecoveryOf(squadron.Pilot, squadron.CharacterId, squadron.OwnerId, squadron.ShipId, squadron.SolarSystemId));
        if (!move.Accepted)
        {
            // the tube is not free, so the squadron stays out, and the pilot may recall it again
            _log?.Invoke($"fighters: fighter {squadron.FighterId} did not land: {MessageOf(move)}");
            if (!squadron.IsStructure)
                _launched[squadron.FighterId] = squadron;
            return;
        }
        lock (_refuelGate)
        {
            if (duration > 0)
            {
                window.Start = start;
                window.End = window.Start + duration;
                window.Timestamp = timestamp;
                window.Duration = TimeSpan.FromMilliseconds(duration);
            }
            if (IsCurrentPilot(squadron))
            {
                var pilot = squadron.Pilot;
                NotifyTubeState(pilot, squadron.TubeFlag, "LANDING");
                if (!squadron.IsStructure || squadron.SquadronSession is not null)
                    NotifyRemoved(squadron);
                ShipNotifications.SendItemChange(pilot, move.Change!, RowOf);
                NotifyTubeContent(pilot, squadron.TubeFlag, move.Change!.After);
                if (duration > 0) NotifyRefuel(pilot, squadron.TubeFlag, window);
                else NotifyTubeState(pilot, squadron.TubeFlag, "READY");
            }
        }
        if (squadron.IsStructure)
        {
            _abandoned.TryRemove(squadron.FighterId, out _);
            Forget(squadron.FighterId);
        }
        settled();
        if (duration > 0)
            await FinishRefuelAsync(squadron.FighterId, squadron.OwnerId, squadron.Pilot, window);
    }

    private async Task FinishRefuelAsync(long fighterId, long ownerId, ClientSession original, Refuel window)
    {
        TimeSpan remaining;
        while ((remaining = window.Remaining(_timeProvider)) > TimeSpan.Zero)
            await Task.Delay(remaining, _timeProvider, _timerToken);
        _timerToken.ThrowIfCancellationRequested();
        await _ships.ClearFighterRefuelAsync(ownerId, fighterId, window.Start, window.End);
        lock (_refuelGate)
        {
            if (_refuels.GetValueOrDefault(fighterId) != window) return;
            _refuels.Remove(fighterId);
            var pilot = ownerId != original.CharacterId ? _sessionOfStructure?.Invoke(window.ShipId) ?? original
                : _sessionOfCharacter is not null && original.CharacterId is { } characterId ? _sessionOfCharacter(characterId) : original;
            if (window.TubeFlag is { } tube && pilot is { IsClosed: false } && ShipOf(pilot) == window.ShipId)
                NotifyTubeState(pilot, tube, "READY");
        }
    }

    private async Task ReleaseAsync(Launched squadron)
    {
        await _ships.SetSquadronAbandonedAsync(squadron.OwnerId, squadron.FighterId, squadron.ShipId);
        if (!_launched.TryRemove(new KeyValuePair<long, Launched>(squadron.FighterId, squadron))) return;
        _recalling.TryRemove(squadron.FighterId, out _);
        _abandoned[squadron.FighterId] = squadron;
        ReleasedTo(squadron);
    }

    /// <summary>A squadron that was let go is no longer the pilot's: its tube is empty and the pilot is told it is removed from its controller.</summary>
    private static void ReleasedTo(Launched squadron)
    {
        NotifyRemoved(squadron);
        NotifyTubeState(squadron.Pilot, squadron.TubeFlag, "EMPTY");
    }

    private static void NotifyRemoved(Launched squadron) =>
        squadron.Pilot.SendNotification("OnFighterRemovedFromController", "clientID", InventoryWire.Id(squadron.FighterId), new PyInt(squadron.TubeFlag));

    private void Background(Func<Task> work, string what) => _ = Task.Run(async () =>
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_timerToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            _log?.Invoke($"fighters: {what} failed: {error.Message}");
        }
    });

    private async Task WaitForDeadlineAsync(long deadline)
    {
        long remaining;
        while ((remaining = deadline - _timeProvider.GetUtcNow().ToUnixTimeMilliseconds()) > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(remaining), _timeProvider, _timerToken);
        _timerToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Gives the squadrons of the pilot an order and answers what the simulation said of it: null when there is no simulation to ask (or it cannot be reached),
    /// else the answer.
    /// </summary>
    private async Task<CommandReply?> OrderAsync(ClientSession session, byte command, long target, double range, IReadOnlyList<long> fighters, CancellationToken cancellationToken)
    {
        if (_sim is null)
        {
            return null;
        }
        try
        {
            return await _sim.FighterOrderAsync((ulong)session.SessionId, command, target, fighters, range, cancellationToken).ConfigureAwait(false);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"fighters: {error.Message}");
            return null;
        }
    }

    /// <summary>What the simulation said of a squadron: null when it did not answer, "" when it took the order, else the player's reason.</summary>
    private static string? ReasonOf(CommandReply? reply, long fighterId) =>
        reply?.Fighters.FirstOrDefault(result => result.FighterId == fighterId) is { } answer
            ? answer.Reason switch
            {
                "" => "",
                "NOT_CONTROLLED" => NotInSpaceText,
                "NO_TARGET" => "That target is not in space.",
                "NOT_ABANDONED" => "That fighter is not let go in space.",
                "NOT_YOURS" => "That fighter was launched from another ship.",
                "TOO_FAR" => "That fighter is too far away to be scooped back into your ship.",
                var other => other,
            }
            : null;

    /// <summary>The squadron as the database has it when it is the pilot's and out in the pilot's solar system (else null).</summary>
    private async Task<Item?> SquadronInSpaceAsync(ClientSession session, long ownerId, long fighterId, CancellationToken cancellationToken)
    {
        if (_solarSystemOf(session) is not { } system || await _ships.ItemAsync(fighterId, cancellationToken) is not { } item)
        {
            return null;
        }
        await _statics.EnsureTypesAsync([item.TypeId], cancellationToken);
        return item.OwnerId == ownerId && item.LocationId == system && item.Flag == CharacterShips.InSpaceFlag
            && ShipOf(session) is { } shipId && FighterFlightState.Read(item.CustomInfo)?.IsAssignedTo(shipId) == true
            && _statics.Type(item.TypeId)?.CategoryId == CharacterShips.FighterCategory
            ? item
            : null;
    }

    private (ClientSession Session, long CharacterId, long ShipId) Pilot(ServiceCall call)
    {
        _requireMoveSettled?.Invoke(call.Session);
        if (call.Session.CharacterId is not { } characterId || ShipOf(call.Session) is not { } shipId)
        {
            throw MachoErrors.ThrowUserError(NoShipText);
        }
        return (call.Session, characterId, shipId);
    }

    private async ValueTask<PyValue> WithFighterControlAsync(ServiceCall call, Func<ClientSession, long, FighterHost?, ValueTask<PyValue>> order)
    {
        var (session, characterId, _) = Pilot(call);
        if (_structureHostOf?.Invoke(session) is not { } resolve)
            return await order(session, characterId, null);
        return await _ships.WithFighterHostAsync(resolve, host => host is null
            ? throw MachoErrors.ThrowUserError(NoShipText) : order(session, characterId, host), call.Cancellation);
    }

    private async ValueTask<long> FighterOwnerAsync(ClientSession session, long characterId, CancellationToken cancellationToken) =>
        (await AuthorizedStructureAsync(session, cancellationToken))?.OwnerId ?? characterId;

    private async ValueTask<FighterHost?> AuthorizedStructureAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (_structureHostOf?.Invoke(session) is not { } resolve)
            return null;
        return await _ships.ReadFighterHostAsync(resolve, cancellationToken) ?? throw MachoErrors.ThrowUserError(NoShipText);
    }

    private FighterHostResolver? RecoveryOf(ClientSession pilot, long characterId, long ownerId, long hostId, int system) =>
        ownerId == characterId ? null : _structureRecoveryOf?.Invoke(hostId, ownerId, system) ?? _structureHostOf?.Invoke(pilot);

    private static long? ShipOf(ClientSession session) => session.GetInt("shipid");

    /// <summary>The tube's state notice: the state name, then the times (none for a state without a timer) and no error.</summary>
    private static void NotifyTubeState(ClientSession session, int tubeFlag, string state) =>
        session.SendNotification("OnFighterTubeTaskStatus", "clientID", new PyInt(tubeFlag), new PyStr(state), PyNone.Instance, PyNone.Instance, PyNone.Instance);

    private static string MessageOf(FighterMove move) => move.Refusal switch
    {
        FighterMoveRefusal.NoShip => NoShipText,
        FighterMoveRefusal.NotInBay => "That squadron is not in your ship's fighter bay.",
        FighterMoveRefusal.NotInSpace => NotInSpaceText,
        FighterMoveRefusal.NotASquadron => "That item is not a fighter squadron.",
        FighterMoveRefusal.NoSuchTube => "That is not a fighter launch tube.",
        FighterMoveRefusal.TubeOccupied => "That launch tube already holds a squadron.",
        FighterMoveRefusal.TubeEmpty => EmptyTubeText,
        FighterMoveRefusal.NoSlotForClass => "Your ship has no launch slots for that squadron class.",
        FighterMoveRefusal.ClassSlotsFull => "Your ship's launch slots for that squadron class are full.",
        FighterMoveRefusal.TubesFull => "All of your ship's launch tubes are full.",
        FighterMoveRefusal.BayFull => $"There is not enough room in the fighter bay: {move.Available} m3 is free and {move.Volume} m3 is needed.",
        _ => throw new ArgumentOutOfRangeException(nameof(move)),
    };

    private static PyValue FighterRow(int flag, Item squadron) => new PyTuple([
        new PyInt(flag),
        InventoryWire.Id(squadron.Id),
        new PyInt(squadron.TypeId),
        new PyInt((int)FighterTubes.InventorySize(squadron.Singleton, squadron.Quantity)),
    ]);

    private ItemRow RowOf(Item item) => ItemRows.Of(item, _statics);

    /// <summary>The ids a call names, as the drone orders read them (lists, tuples, sets), each once.</summary>
    private static IReadOnlyList<long> IdsOf(PyValue value) => SpaceDrones.IdsOf(value);

    private static double NumberOf(PyValue value, double fallback) => value switch
    {
        PyReal real => real.Value,
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        _ => fallback,
    };

    /// <summary>The point a GOTO_POINT names: three numbers in a tuple or a list (metres), or null when it is not three numbers.</summary>
    private static double[]? PointOf(PyValue value)
    {
        var parts = (value switch
        {
            PyTuple tuple => tuple.Items.ToArray(),
            PyList list => list.Items.ToArray(),
            _ => null,
        });
        if (parts is not { Length: 3 } || !parts.All(part => part is PyReal or PyInt or PyLong))
        {
            return null;
        }
        return parts.Select(part => NumberOf(part, 0)).ToArray();
    }
}
