using Eve.Dogma;
using Eve.Ships;
using Eve.Services.Space.Effects;
using Eve.Space;

namespace Eve.Services.Space;

/// <summary>
/// The buffs of the ships in space, kept by the host (track C8): a ship's buff inputs are written to the record (<c>ship_buffs</c>) when they change, a restart
/// restores them when the ship is next synced, and a ship that enters a grid (undock, login in space, a gate jump) is told the state it carries.
/// </summary>
public sealed partial class SpaceSessions
{
    /// <summary>The host's record of the ships' buff inputs. Null keeps the buffs in memory only.</summary>
    public PgShipBuffStore? BuffStore { get; set; }

    /// <summary>Loads a flown ship's active buff effects into the dogma world used by dogmaIM, as the space simulation already does.</summary>
    public async ValueTask<ShipSnapshot?> PrepareSpaceDogmaAsync(ClientSession session, ShipSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (!IsInSpace(session) || session.GetInt("shipid") != snapshot.Ship.Id)
        {
            return snapshot;
        }
        if (_pilots.TryGetValue((ulong)session.SessionId, out var pilot) && !IsStructureObserver(session)
            && pilot.CharacterId == snapshot.Character.Id && pilot.ShipId == snapshot.Ship.Id)
            await ApplyFlownShipDogmaAsync(pilot, snapshot, cancellationToken);
        else
            await SyncBuffsAsync(snapshot.World, snapshot.Ship.Id, cancellationToken);
        return snapshot;
    }

    /// <summary>The ship's world carries its buffs: the ones a restart dropped are restored from the record first, then the world is synced with them.</summary>
    internal async Task SyncBuffsAsync(Eve.Dogma.DogmaWorld world, long shipId, CancellationToken cancellationToken, int? enteringPublicSystem = null)
    {
        var now = _nowUnixMs();
        await RestoreBuffsAsync(shipId, now, cancellationToken);

        var effects = new List<Eve.Dogma.EffectDef>(Buffs.EffectsOf(shipId, now));
        effects.AddRange(enteringPublicSystem is { } systemId ? SystemEnvironment?.Invoke(systemId) ?? [] : EnvironmentOf(shipId));
        world.SetBuffs(shipId, effects);
    }

    /// <summary>
    /// A ship that the registry holds no buffs for has its record's inputs restored (a restart dropped them). A record that cannot be read is logged, and the ship
    /// goes on without its buffs.
    /// </summary>
    internal async Task RestoreBuffsAsync(long shipId, double nowMs, CancellationToken cancellationToken)
    {
        if (BuffStore is null || Buffs.StateOf(shipId, nowMs).Count > 0 || !Buffs.MarkRestored(shipId))
        {
            return;
        }
        IReadOnlyList<ShipBuffRecord> records;
        try
        {
            records = await BuffStore.LoadAsync(shipId, nowMs, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Buffs.UnmarkRestored(shipId);
            _log?.Invoke($"the buffs of ship {shipId} were not restored: {error.Message}");
            return;
        }
        foreach (var record in records)
        {
            if (PanicBuffs.CollectionOf(_statics, record.CollectionId) is { } collection)
            {
                Buffs.Restore(shipId, collection, record.Value, record.ExpiresAtMs);
            }
        }
    }

    /// <summary>Keeps the ship's buff inputs of <paramref name="nowMs"/> in the record (nothing is kept without a store).</summary>
    internal async Task KeepBuffsAsync(long shipId, double nowMs)
    {
        if (BuffStore is null)
        {
            return;
        }
        try
        {
            await BuffStore.SaveAsync(shipId, [.. Buffs.InputsOf(shipId, nowMs).Where(input => input.CollectionId != BreacherDisplay.Id).Select(input => new ShipBuffRecord(input.CollectionId, input.Value, input.ExpiresAtMs))]);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the buffs of ship {shipId} were not kept: {error.Message}");
        }
    }

    /// <summary>Takes the buff inputs whose time is up out of the record (the containers' sweep).</summary>
    internal async Task PruneBuffRecordAsync(double nowMs)
    {
        if (BuffStore is null)
        {
            return;
        }
        try
        {
            await BuffStore.PruneAsync(nowMs);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the expired buffs were not taken out of the record: {error.Message}");
        }
    }

    // Rust already applies attribute 6257 for this cycle. DBuff 2600 only drives the HUD.
    private static readonly BuffCollection BreacherDisplay = new(2600, "BPDC Damage Received Percentage", true, []);

    internal static void ApplyBreacherControl(ShipBuffs buffs, long shipId, SimEffect effect, long now)
    {
        var strength = effect.OnChanges.Single(change => change.ItemId == effect.ModuleId && change.AttributeId == 6257);
        buffs.Apply(shipId, BreacherDisplay, strength.Value, now, effect.DurationMs);
    }

    /// <summary>A ship that enters a grid is told the buffs it carries (the simulation tells its pilot the state, OnDbuffUpdated). Nothing is sent without a buff.</summary>
    internal void TellEnteredBuffs(ulong sessionId, long shipId, double nowMs) =>
        TellBuffState(sessionId, shipId, nowMs, includeEmpty: false);

    internal void TellBuffState(ulong sessionId, long shipId, double nowMs, bool includeEmpty)
    {
        var entries = Buffs.StateOf(shipId, nowMs)
            .Select(state => new SimBuffEntry(state.CollectionId, state.Value, Math.Max(0d, state.ExpiresAtMs - nowMs)))
            .ToArray();
        if (includeEmpty || entries.Length > 0)
        {
            _sim.BuffState(sessionId, shipId, entries);
        }
    }
}
