using Eve.Fitting;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    private static string CombatLogoffTimerKey(long shipId) => $"space:combat-logoff:{shipId}";

    internal async Task<long?> CombatLogoffUntilAsync(long characterId)
    {
        if (CrimewatchStateOf is not { } readState)
            return null;
        try
        {
            var state = await readState(characterId, CancellationToken.None).ConfigureAwait(false);
            var until = Math.Max(state.PvpUntilMs, state.NpcUntilMs);
            return until > _nowUnixMs() ? until : null;
        }
        catch (Exception error)
        {
            _log?.Invoke($"combat logoff timer of character {characterId} could not be read: {error.Message}");
            return null;
        }
    }

    private async Task<(ShipSnapshot? Snapshot, CombatLogoffLocks.Lease? Gate)> LockSelectedShipForRestoreAsync(
        long characterId, CancellationToken cancellationToken)
    {
        while (await _ships.SelectedShipIdAsync(characterId, cancellationToken).ConfigureAwait(false) is { } shipId)
        {
            var gate = await _combatLogoffGates.AcquireAsync(shipId, cancellationToken).ConfigureAwait(false);
            try
            {
                if (await _ships.SelectedShipIdAsync(characterId, cancellationToken).ConfigureAwait(false) == shipId)
                {
                    var snapshot = await _ships.LoadAsync(characterId, cancellationToken).ConfigureAwait(false);
                    if (snapshot is null || snapshot.Ship.Id == shipId)
                        return (snapshot, gate);
                }
            }
            catch
            {
                gate.Dispose();
                throw;
            }
            gate.Dispose();
        }
        return (null, null);
    }

    private async Task DetachCombatLogoffShipForEntryAsync(SpaceItem state, CancellationToken cancellationToken)
    {
        if (state.Kind != SpaceItemKind.CombatLogoffShip)
            return;

        var removed = await _sim.RemoveUnpilotedShipAsync(
            new SimRemoveUnpilotedShip(NextSpawnRequest(), SimSceneKey.SolarSystem(state.SolarSystemId), state.ItemId),
            cancellationToken).ConfigureAwait(false);
        // After a simulation restart, the subsequent SimEnter rebuilds the scene from the saved pose.
        if (removed.Error is not null && !removed.Error.Equals("SCENE_NOT_LOADED", StringComparison.Ordinal))
            throw new InvalidOperationException($"The simulation could not restore the combat-logoff hull: {removed.Error}.");
    }

    internal async Task ExpireCombatLogoffShipAsync(SpaceItem due)
    {
        if (due.Kind != SpaceItemKind.CombatLogoffShip || _spaceItems is null)
            return;

        using (await _combatLogoffGates.AcquireAsync(due.ItemId, CancellationToken.None).ConfigureAwait(false))
        {
            var current = await _spaceItems.GetAsync(due.ItemId).ConfigureAwait(false);
            if (current is not { Kind: SpaceItemKind.CombatLogoffShip } || current.ExpiresAtMs > _nowUnixMs())
                return;

            if (await CombatLogoffUntilAsync(current.CharacterId).ConfigureAwait(false) is { } extendedUntil)
            {
                await _spaceItems.SaveAsync(current with { ExpiresAtMs = extendedUntil }).ConfigureAwait(false);
                return;
            }

            var removed = await _sim.RemoveUnpilotedShipAsync(
                new SimRemoveUnpilotedShip(NextSpawnRequest(), SimSceneKey.SolarSystem(current.SolarSystemId), current.ItemId),
                CancellationToken.None).ConfigureAwait(false);
            if (removed.Error is not null && !removed.Error.Equals("SCENE_NOT_LOADED", StringComparison.Ordinal))
                throw new InvalidOperationException($"combat-logoff ship {current.ItemId} could not be removed: {removed.Error}");

            await _spaceItems.SaveAsync(current with
            {
                Kind = SpaceItemKind.ActiveShip,
                ExpiresAtMs = long.MaxValue,
            }).ConfigureAwait(false);
            _ejectedShips.TryRemove(current.ItemId, out _);
        }
    }

    internal async Task<bool> RestoreCombatLogoffShipAsync(SpaceItem state, CancellationToken cancellationToken)
    {
        if (state.Kind != SpaceItemKind.CombatLogoffShip || _spaceItems is null)
            return false;

        using (await _combatLogoffGates.AcquireAsync(state.ItemId, cancellationToken).ConfigureAwait(false))
        {
            if (_pilots.Values.Any(pilot => pilot.ShipId == state.ItemId && pilot.SolarSystemId == state.SolarSystemId))
                return true;

            var persisted = await FindOfflineCombatLogoffShipAsync(
                state.CharacterId, state.SolarSystemId, state.ItemId, cancellationToken).ConfigureAwait(false);
            if (persisted is null)
                return false;

            var stagingSessionId = UnpilotedRestorationSessionId(persisted.ItemId);
            // A Host can stop between the synthetic entry and its Ejected leave. Finish that transition first;
            // if it had already completed, the simulator treats this as an unknown session.
            _sim.Leave(stagingSessionId, LeaveWhy.Ejected);

            if (_pilots.Values.FirstOrDefault(pilot => pilot.SolarSystemId == persisted.SolarSystemId) is { } observer &&
                await PositionOfAsync(observer.Session, persisted.ItemId, cancellationToken).ConfigureAwait(false) is not null)
                return true;

            var snapshot = await _ships.LoadAsync(persisted.CharacterId, cancellationToken).ConfigureAwait(false);
            if (snapshot is null || snapshot.Ship.Id != persisted.ItemId || snapshot.Character.ShipId != persisted.ItemId ||
                snapshot.Character.SolarSystemId != persisted.SolarSystemId || snapshot.Ship.LocationId != persisted.SolarSystemId ||
                snapshot.Ship.Flag != CharacterShips.InSpaceFlag)
                return false;

            return await EnterUnpilotedHullAsync(persisted, snapshot, stagingSessionId, cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task RestoreEjectedHullAsync(SpaceItem state, CancellationToken cancellationToken)
    {
        using var claim = await _combatLogoffGates.AcquireAsync(state.ItemId, cancellationToken).ConfigureAwait(false);
        if (_spaceItems is null ||
            await _spaceItems.GetAsync(state.ItemId, cancellationToken).ConfigureAwait(false) is not
                { Kind: SpaceItemKind.EjectedShip } persisted || persisted.SolarSystemId != state.SolarSystemId ||
            await LoadEjectedHullAsync(persisted, cancellationToken).ConfigureAwait(false) is not { } snapshot)
            return;

        var stagingSessionId = UnpilotedRestorationSessionId(persisted.ItemId);
        _sim.Leave(stagingSessionId, LeaveWhy.Ejected);
        var abandoned = EjectedHullOwner(persisted, snapshot);
        if (_ejectedShips.ContainsKey(persisted.ItemId) &&
            _pilots.Values.FirstOrDefault(pilot => pilot.SolarSystemId == persisted.SolarSystemId) is { } observer &&
            await PositionOfAsync(observer.Session, persisted.ItemId, cancellationToken).ConfigureAwait(false) is not null)
            return;

        FittingRules.RemovePilotModifiersAndRevalidate(snapshot.World, _statics, persisted.CharacterId, persisted.ItemId,
            snapshot.Skills.Select(skill => ShipSnapshot.SkillItemId(persisted.CharacterId, skill.TypeId)),
            snapshot.Fitted.Select(module => module.Id));
        _ejectedShips[persisted.ItemId] = abandoned;
        var entered = false;
        try
        {
            entered = await EnterUnpilotedHullAsync(persisted, snapshot, stagingSessionId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!entered)
                _ejectedShips.TryRemove(new KeyValuePair<long, EjectedShip>(persisted.ItemId, abandoned));
        }
    }

    private async Task<ShipSnapshot?> LoadEjectedHullAsync(SpaceItem state, CancellationToken cancellationToken)
    {
        var snapshot = await _ships.LoadShipAsync(state.CharacterId, state.ItemId, cancellationToken).ConfigureAwait(false);
        return snapshot is not null && snapshot.Character.ShipId != state.ItemId &&
               snapshot.Ship.OwnerId == state.CharacterId && snapshot.Ship.LocationId == state.SolarSystemId &&
               snapshot.Ship.Flag == CharacterShips.InSpaceFlag && _statics.Type(snapshot.Ship.TypeId)?.CategoryId == 6
            ? snapshot : null;
    }

    private static EjectedShip EjectedHullOwner(SpaceItem state, ShipSnapshot snapshot) =>
        new(state.CharacterId, state.CorporationId, snapshot.Ship.TypeId, state.SolarSystemId,
            OwnerAllianceId: state.AllianceId, OwnerWarFactionId: state.WarFactionId);

    private async Task<bool> EnterUnpilotedHullAsync(
        SpaceItem persisted, ShipSnapshot snapshot, ulong stagingSessionId, CancellationToken cancellationToken)
    {
        await SyncBuffsAsync(snapshot.World, snapshot.Ship.Id, cancellationToken).ConfigureAwait(false);
        var ship = await PilotShipSpecAsync(snapshot, cancellationToken);
        string? refusal;
        try
        {
            await PrepareSolarSystemAsync(persisted.SolarSystemId, cancellationToken).ConfigureAwait(false);
            refusal = await _sim.EnterAsync(new SimEnter(
                stagingSessionId, SimSceneKey.SolarSystem(persisted.SolarSystemId), EnterHow.InSpace, 0,
                ship, persisted.Position, persisted.Direction), cancellationToken).ConfigureAwait(false);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"unpiloted ship {persisted.ItemId} could not be restored to the simulation: {error.Message}");
            return false;
        }

        if (refusal is not null)
        {
            if (refusal.StartsWith("ALREADY_IN_SPACE", StringComparison.Ordinal))
            {
                _sim.Leave(stagingSessionId, LeaveWhy.Ejected);
                return true;
            }
            _log?.Invoke($"unpiloted ship {persisted.ItemId} could not be restored to the simulation: {refusal}");
            return false;
        }

        try
        {
            TellEnteredBuffs(stagingSessionId, persisted.ItemId, _nowUnixMs());
            await _sim.SetHeatProfileAsync(stagingSessionId,
                SimShips.HeatProfileOf(snapshot, _statics), cancellationToken).ConfigureAwait(false);
        }
        catch (SimUnavailableException error)
        {
            _log?.Invoke($"heat profile restore for unpiloted ship {persisted.ItemId}: {error.Message}");
        }
        finally
        {
            _sim.Leave(stagingSessionId, LeaveWhy.Ejected);
        }
        return true;
    }

    private static ulong UnpilotedRestorationSessionId(long shipId)
    {
        const ulong stagingRange = 1UL << 60;
        if (shipId <= 0 || (ulong)shipId >= stagingRange)
            throw new ArgumentOutOfRangeException(nameof(shipId), "unpiloted ship id is outside its reserved simulation session range");
        return SimUnpilotedSessionBase + stagingRange + (ulong)shipId;
    }
}

internal sealed class CombatLogoffLocks
{
    internal sealed class Entry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    internal sealed class Lease(CombatLogoffLocks owner, long shipId, Entry entry) : IDisposable
    {
        private Entry? _entry = entry;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _entry, null) is not { } held)
                return;
            held.Semaphore.Release();
            owner.DropUser(shipId, held);
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<long, Entry> _entries = new();

    internal int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public async ValueTask<Lease> AcquireAsync(long shipId, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(shipId, out entry!))
                _entries.Add(shipId, entry = new Entry());
            entry.Users++;
        }
        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Lease(this, shipId, entry);
        }
        catch
        {
            DropUser(shipId, entry);
            throw;
        }
    }

    private void DropUser(long shipId, Entry entry)
    {
        lock (_gate)
        {
            if (--entry.Users != 0)
                return;
            _entries.Remove(shipId);
            entry.Semaphore.Dispose();
        }
    }
}
