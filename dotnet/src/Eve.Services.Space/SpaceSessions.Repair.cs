using Eve.Marshal;
using Eve.Services;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

/// <summary>
/// Nanite paste repair of a ship's modules in space: the start (<c>InitiateModuleRepair</c>) checks what the simulation and the pilot's state allow, the stop
/// (<c>StopModuleRepair</c>) takes the record out, and the rules and the paste are the ship's (<see cref="CharacterShips"/>). A repair is refused while a module
/// </summary>
public sealed partial class SpaceSessions
{
    internal Func<long, long, IReadOnlyDictionary<long, double>, Task>? HeatWriter { get; set; }

    private void RecordHeatDamage(SimNotify notify, Pilot pilot)
    {
        if (notify.Name != "OnModuleAttributeChanges"
            || MarshalCodec.Decode(notify.Args) is not PyTuple { Items: [PyList changes] })
            return;

        var damage = new Dictionary<long, double>();
        foreach (var change in changes.Items)
        {
            if (change is not PyTuple { Items: [_, _, PyInt or PyLong, PyInt { Value: 3 }, _, PyReal next, PyReal previous, ..] } row
                || !double.IsFinite(next.Value) || !double.IsFinite(previous.Value) || next.Value <= previous.Value)
                continue;

            var moduleId = row.Items[2] is PyLong item ? item.Value : ((PyInt)row.Items[2]).Value;
            if (moduleId > 0 && moduleId != pilot.ShipId)
                damage[moduleId] = damage.GetValueOrDefault(moduleId) + (next.Value - previous.Value);
        }
        if (damage.Count == 0)
            return;

        _charges.EnqueueHeat(notify.SessionId, pilot.CharacterId, pilot.ShipId, damage);
    }

    public async Task<ModuleRepairStart?> StartRepairAsync(ClientSession session, IReadOnlyList<long> moduleIds, CancellationToken cancellationToken)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot) || session.CharacterId is not { } characterId || !IsInSpace(session))
        {
            return null;
        }
        var startedMs = _nowUnixMs();
        var completion = new TaskCompletionSource<ModuleRepairStart?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _charges.EnqueueHeatWork(id, async () =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                completion.SetResult(_pilots.GetValueOrDefault(id) == pilot && IsInSpace(session)
                    ? await StartRepairsAsync(pilot, characterId, moduleIds, startedMs, cancellationToken)
                    : null);
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        });
        return await completion.Task;
    }

    private async Task<ModuleRepairStart> StartRepairsAsync(Pilot pilot, long characterId, IReadOnlyList<long> moduleIds,
        long startedMs, CancellationToken cancellationToken)
    {
        var started = new List<long>();
        var missing = new List<long>();
        var failed = new List<long>();
        long inCargo = -1;
        var reserved = pilot.Repairs.Values.Sum(repair => repair.PasteUnits);
        foreach (var moduleId in moduleIds.Distinct())
        {
            if (pilot.Repairs.ContainsKey(moduleId))
            {
                started.Add(moduleId);
                continue;
            }
            if (pilot.ActiveModules.ContainsKey(moduleId))
            {
                failed.Add(moduleId);
                continue;
            }
            if (await _ships.QuoteRepairAsync(characterId, moduleId, cancellationToken) is not { Incapacitated: false } quote)
            {
                failed.Add(moduleId);
                continue;
            }
            inCargo = inCargo < 0 ? await _ships.PasteInCargoAsync(characterId, pilot.ShipId, cancellationToken) : inCargo;
            // the paste the repairs asked for at the start is held back for them, so a second module is not promised the same paste
            if (inCargo - reserved < quote.PasteUnits)
            {
                missing.Add(moduleId);
                continue;
            }
            if (pilot.Overheated.ContainsKey(moduleId))
            {
                await _sim.SetModuleOverheatAsync((ulong)pilot.Session.SessionId, moduleId, false, cancellationToken);
                pilot.Overheated.TryRemove(moduleId, out _);
            }
            reserved += quote.PasteUnits;
            pilot.Repairs[moduleId] = new ModuleRepairRecord(moduleId, pilot.ShipId, startedMs, quote.RateHpPerMinute,
                quote.DamageHp, quote.PasteUnits, quote.PastePerHp);
            started.Add(moduleId);
        }
        return new ModuleRepairStart(started, missing, failed);
    }

    public async Task<ModuleRepairRecord?> EndRepairAsync(ClientSession session, long moduleId, CancellationToken cancellationToken,
        Func<ModuleRepairRecord, CancellationToken, Task>? settle = null)
    {
        RequirePublicMoveSettled(session);
        var sessionId = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(sessionId, out var pilot) || !pilot.Repairs.ContainsKey(moduleId))
            return null;

        var stoppedMs = _nowUnixMs();
        var completion = new TaskCompletionSource<ModuleRepairRecord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _charges.EnqueueHeatWork(sessionId, async () =>
        {
            try
            {
                if (!pilot.Repairs.TryGetValue(moduleId, out var record))
                {
                    completion.SetResult(null);
                    return;
                }

                // Acknowledge the stored damage before reducing it, while later heat writes wait on this lane.
                if (await FlownShipAsync(pilot, cancellationToken) is { } before && _sim.IsConnected)
                    await _sim.SetHeatProfileAsync(sessionId, SimShips.HeatProfileOf(before, _statics), cancellationToken);
                if (settle is not null)
                    await settle(record, cancellationToken);
                else
                    await FinishRepairAsync(pilot, record, stoppedMs, cancellationToken);
                pilot.Repairs.TryRemove(moduleId, out _);
                try
                {
                    if (_sim.IsConnected && await FlownShipAsync(pilot, CancellationToken.None) is { } after)
                        await _sim.SetHeatProfileAsync(sessionId, SimShips.HeatProfileOf(after, _statics), CancellationToken.None);
                }
                catch (Exception error)
                {
                    _log?.Invoke($"the heat profile of ship {record.ShipId} could not be refreshed after repair: {error.Message}");
                }

                completion.SetResult(record);
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        });
        return await completion.Task;
    }

    /// <summary>
    /// The pilot leaves the ship (a jump, a dock, a board, an eject or a log off): the repairs under way end with what they mended by now, and the paste for it
    /// </summary>
    private async Task CancelRepairsAsync(Pilot pilot, CancellationToken cancellationToken)
    {
        await _charges.FlushHeatAsync((ulong)pilot.Session.SessionId).WaitAsync(cancellationToken);
        foreach (var repair in pilot.Repairs.Keys.ToList())
        {
            if (!pilot.Repairs.TryRemove(repair, out var record))
            {
                continue;
            }
            await FinishRepairAsync(pilot, record, _nowUnixMs(), cancellationToken);
        }
    }

    private async Task FinishRepairAsync(Pilot pilot, ModuleRepairRecord record, long stoppedMs, CancellationToken cancellationToken)
    {
        var terms = new CharacterShips.RepairTerms(record.ModuleId, record.ShipId, record.StartedMs,
            record.RateHpPerMinute, record.DamageHp, record.PastePerHp);
        if (await _ships.FinishRepairAsync(pilot.CharacterId, terms, stoppedMs, cancellationToken) is AmmoChanged changed
            && changed.Events.Any(change => change is RepairPasteShortage))
        {
            pilot.Session.SendNotification("OnRemoteMessage", "clientID",
                new PyStr("NotEnoughRepairMaterialToFinishAllRepairs"), PyNone.Instance);
        }
    }
}
