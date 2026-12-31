using System.Collections.Concurrent;
using Eve.Dogma;
using Eve.Scheduler;
using Eve.Fitting;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Dogma;

/// <summary>
/// Ammunition in space. A pilot who loads a gun waits for the reload time of the module (the reference: <c>_queuePendingModuleReload</c> and
/// <c>_completePendingModuleReload</c> of <c>dogmaService.js</c>, the recording <c>oracle/fixtures/scenarios/reload.json</c>): the client is told at once that the module will be
/// ready at a moment (its <c>nextActivationTime</c>) and that a charge is being loaded; when the time has run the rounds move from the hold into the module and the client is told what
/// changed, last that the module is ready. An unload takes no time. The rounds of a gun that runs are in the simulation (<see cref="ISpaceRounds"/>); the inventory follows what it says.
/// A reload that is waiting when the host stops is not done (nothing moved yet: the rounds are in the hold).
/// </summary>
public sealed partial class DogmaIMService
{
    /// <summary>Reloads in progress, with any new dry shot fired as the simulation resumed the module.</summary>
    private readonly ConcurrentDictionary<long, SpentGun?> _reloads = new();

    private static PyValue NextActivation(long characterId, long moduleId, long fileTime, long next, long previous) => Py.Tuple(
        new PyStr("OnModuleAttributeChange"), InventoryWire.Id(characterId), InventoryWire.Id(moduleId), new PyInt(AmmoRules.NextActivationTimeAttribute), new PyLong(fileTime),
        new PyLong(next), new PyLong(previous), new PyLong(fileTime));

    /// <summary>Whatever a notification to a session that is gone cannot do is nothing: what was done to the character's items stands.</summary>
    private static void Tell(Action tell)
    {
        try
        {
            tell();
        }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException or IOException)
        {
        }
    }

    public async Task<bool> ChangeStaffAmmoAsync(ClientSession session, long shipId, long moduleId,
        long? chargeId, CancellationToken token)
    {
        if (session.CharacterId is not { } owner || session.GetInt("shipid") != shipId) return false;
        if (session.DockedLocationId is { } location)
        {
            var result = chargeId is { } stack
                ? await ships.LoadAmmoAsync(owner, shipId, [moduleId], [stack], location, token)
                : await ships.UnloadAmmoAsync(owner, shipId, [moduleId], location, Eve.Inventory.ItemFlags.Hangar, null, token);
            TellAmmo(session, owner, result);
            return result is AmmoChanged { Events.Count: > 0 };
        }
        if (rounds is null) return false;
        if (chargeId is null)
            return await UnloadInSpaceAsync(session, owner, shipId, [moduleId], shipId, CharacterShips.CargoFlag, null, token) is PyList;
        return await LoadInSpaceAsync(session, owner, shipId, [moduleId], [chargeId.Value], shipId, token);
    }

    public async Task ClearFittedChargesAsync(ClientSession session, long shipId, int flag, CancellationToken token)
    {
        if (session.CharacterId is not { } owner || session.GetInt("shipid") != shipId)
            return;

        bool Busy(long moduleId) => _reloads.ContainsKey(moduleId)
            || modules?.ActiveEffects(session, shipId)?[moduleId]
                .Any(effect => statics.Effect(effect.EffectId)?.Category != EffectDef.Overload) == true;

        var outcome = await ships.ClearFittedChargesAsync(owner, shipId, flag, Busy, token);
        if (outcome is ShipRefused)
            throw MachoErrors.ThrowUserError("CustomNotify",
                ("notify", new PyStr("Stop the module and finish its reload before clearing charges.")));
        TellAmmo(session, owner, outcome);
        if (outcome is AmmoChanged { Events.Count: > 0 } && session.DockedLocationId is null && modules is not null)
            await modules.RefreshShipAsync(session, CancellationToken.None);
    }

    public async Task<(bool Handled, bool Accepted, long ChargeItemId)> TopUpFittedChargeInSpaceAsync(
        ClientSession session, long shipId, int slot, IReadOnlyList<long> stackIds, long sourceId, long? quantity,
        CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId || session.GetInt("shipid") != shipId)
            return (false, false, 0);

        long? sourceOwner = null;
        if (sourceId != shipId)
        {
            if (ammoContainerSourceOwner is not { } resolveOwner ||
                (sourceOwner = await resolveOwner(session, characterId, shipId, sourceId, cancellationToken)) is null)
                return (false, false, 0);
        }
        var (plan, loadedId, refusal) = await ships.PlanInventoryChargeReloadAsync(characterId, shipId, slot, stackIds, sourceId, quantity,
            sourceOwner, cancellationToken);
        if (refusal is not null)
            throw ShipErrors.Of(refusal, statics);
        if (plan is null)
            return (loadedId > 0, loadedId > 0, loadedId);
        if (!await QueueReloadAsync(session, characterId, [plan]))
            return (true, false, 0);

        if (plan.ReloadMs <= 0 && loadedId == 0 && await ships.LoadAsync(characterId, cancellationToken) is { } snapshot)
            loadedId = snapshot.Charges.FirstOrDefault(item => item.Flag == slot)?.Id ?? 0;
        return (true, true, loadedId);
    }

    private async Task<bool> LoadInSpaceAsync(
        ClientSession session, long characterId, long shipId, IReadOnlyList<long> moduleIds, IReadOnlyList<long> chargeItemIds, long ammoLocationId,
        CancellationToken cancellationToken, long? sourceOwnerId = null)
    {
        var accepted = false;
        var (plans, refusal) = await ships.PlanManualReloadsAsync(characterId, shipId, moduleIds, chargeItemIds,
            ammoLocationId, cancellationToken, sourceOwnerId);
        if (refusal is not null)
            throw ShipErrors.Of(refusal, statics);
        foreach (var group in plans.GroupBy(plan => plan.BankModuleIds.Count == 0 ? plan.ModuleId : plan.BankModuleIds[0]))
        {
            accepted |= await QueueReloadAsync(session, characterId, group.ToArray());
        }
        return accepted;
    }

    private async Task<bool> QueueReloadAsync(ClientSession session, long characterId, ReloadPlan[] plans, bool automatic = false)
    {
        IReadOnlyList<long> ids = plans[0].BankModuleIds.Count == 0 ? [plans[0].ModuleId] : plans[0].BankModuleIds;
        lock (_reloads)
        {
            if (ids.Any(_reloads.ContainsKey))
                return false;
            foreach (var id in ids)
                _reloads[id] = null;
        }

        async Task<bool> CompleteAsync(long? readyAt)
        {
            var changed = false;
            try
            {
                // Finish each adjustment on the charge lane before the next member measures the remaining stacks.
                foreach (var plan in plans)
                    changed |= await ReloadAsync(session, characterId, plan, CancellationToken.None, automatic).ConfigureAwait(false);
                return changed;
            }
            finally
            {
                SpentGun? spent = null;
                lock (_reloads)
                {
                    foreach (var id in ids)
                        if (_reloads.TryRemove(id, out var dry) && dry is not null && rounds?.IsCurrent(dry) == true)
                            spent = dry;
                }
                if (readyAt is { } ready)
                {
                    var finished = Py.FileTimeFromUnixMs(nowUnixMs());
                    Tell(() => session.SendNotification("OnModuleAttributeChanges", "clientID", new PyList(
                        plans.Select(plan => NextActivation(characterId, plan.ModuleId, finished, 0, ready)).ToArray())));
                }
                // Planning one member reloads the entire bank.
                if (spent is not null) OnGunRanDry(spent);
            }
        }

        var delay = automatic && plans.All(plan => plan.SourceItemIds.Count == 0) ? 0 : plans.Max(plan => plan.ReloadMs);
        if (delay <= 0)
            return await CompleteAsync(null);

        var now = Py.FileTimeFromUnixMs(nowUnixMs());
        var ready = Py.FileTimeFromUnixMs(nowUnixMs() + delay);
        Tell(() =>
        {
            foreach (var plan in plans)
            {
                session.SendNotification("OnModuleAttributeChanges", "clientID", new PyList([NextActivation(characterId, plan.ModuleId, now, ready, 0)]));
                session.SendNotification("OnChargeBeingLoadedToModule", "charid", new PyList([InventoryWire.Id(plan.ModuleId)]), new PyInt(plan.ChargeTypeId), new PyInt(delay));
            }
        });
        _timers.Set($"dogma.reload:{ids[0]}", TimeSpan.FromMilliseconds(delay), async () =>
        {
            try
            {
                await CompleteAsync(ready).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                log?.Invoke($"the reload of module {ids[0]} could not be done: {error.Message}");
            }
        });
        return true;
    }

    /// <summary>
    /// The rounds move from the hold into the module and the client is told what changed.
    /// A gun that runs is given what the simulation adds to the rounds it has; one the hold could not give all of gives the rest back.
    /// </summary>
    private async Task<bool> ReloadAsync(ClientSession session, long characterId, ReloadPlan plan, CancellationToken cancellationToken, bool automatic = false)
    {
        ShipOutcome outcome = new NothingHappened();
        var answered = false;
        var adjusted = GunRounds.Idle;
        try
        {
            if (plan.SourceLocationId is { } sourceLocationId && sourceLocationId != plan.ShipId
                && (ammoContainerSourceOwner is not { } resolveOwner
                    || await resolveOwner(session, characterId, plan.ShipId, sourceLocationId, cancellationToken) != plan.SourceOwnerId))
            {
                return false;
            }
            if (await ships.ReloadRoomAsync(characterId, plan, cancellationToken) is { } room)
            {
                var wear = rounds is null ? null : await ships.CrystalWearForReloadAsync(characterId, plan, cancellationToken);
                // This adjustment answers any earlier dry shot. A shot from the resumed cycle needs its own answer.
                _reloads[plan.ModuleId] = null;
                outcome = rounds is null
                    ? await ships.CompleteReloadAsync(characterId, plan, GunRounds.Idle, cancellationToken)
                    : await rounds.AdjustAsync(
                        session, plan.ModuleId, plan.ChargeTypeId,
                        new RoundsChange.Add(room.Capacity, room.Available, wear),
                        gun =>
                        {
                            answered = true;
                            adjusted = gun;
                            return ships.CompleteReloadAsync(characterId, plan, gun, cancellationToken);
                        }, cancellationToken);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            log?.Invoke($"the reload of module {plan.ModuleId} could not be done: {error.Message}");
        }
        finally
        {
            Tell(() => TellAmmo(session, characterId, outcome));
            var shortfall = outcome is Reloaded settled ? settled.Shortfall
                : adjusted.Running ? adjusted.After - adjusted.Before : 0;
            if (shortfall > 0)
                rounds?.GiveBack(session, plan.ModuleId, shortfall);
            // a gun the simulation holds for its load is answered even when nothing came into it (FP-C8)
            if (automatic && !answered)
            {
                await AnswerEmptyAsync(session, plan.ModuleId, CancellationToken.None).ConfigureAwait(false);
            }
        }
        if (outcome is Reloaded reloaded)
            await RefreshGuidanceAfterAmmoChangeAsync(session, reloaded.Changed).ConfigureAwait(false);
        return outcome is Reloaded { Changed.Events.Count: > 0 };
    }

    /// <summary>1 once this service listens to the guns that run dry (<see cref="ListeningForDryGuns"/>).</summary>
    private int _listeningForDryGuns;

    /// <summary>
    /// Listens to the guns of the ships that run dry (FP-C8, <see cref="ISpaceRounds.GunRanDry"/>), once, when the service has its rounds. Returns the service, so the
    /// composition that gives it its rounds can say so in one expression.
    /// </summary>
    public DogmaIMService ListeningForDryGuns()
    {
        if (rounds is not null && Interlocked.Exchange(ref _listeningForDryGuns, 1) == 0)
        {
            rounds.GunRanDry += OnGunRanDry;
        }
        return this;
    }

    /// <summary>
    /// A reloading gun of a ship the pilot flies has no round left for its next cycle (FP-C8, <see cref="ISpaceRounds.GunRanDry"/>): the rounds of its kind are loaded from the
    /// hold the way a pilot's load in space is (the reload time first), and the simulation resumes the gun with them. With nothing of the kind to load, the simulation is
    /// answered with none and the gun stops.
    /// </summary>
    private async Task ReloadEmptiedGunAsync(SpentGun gun, CancellationToken cancellationToken)
    {
        if (_reloads.ContainsKey(gun.ModuleId))
            return;

        IReadOnlyList<ReloadPlan> plans;
        while (true)
        {
            try
            {
                plans = await ships.PlanReloadsAsync(gun.CharacterId, gun.ShipId, [gun.ModuleId], [], gun.ShipId, cancellationToken, gun.ChargeTypeId);
                break;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                log?.Invoke($"the gun {gun.ModuleId} that ran dry could not plan its reload: {error.Message}");
                if (rounds is null || !rounds.IsCurrent(gun)) return;
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                if (!rounds.IsCurrent(gun)) return;
            }
        }
        if (rounds is null || !rounds.IsCurrent(gun)) return;
        if (plans.Count > 0)
        {
            await QueueReloadAsync(gun.Session, gun.CharacterId, plans.ToArray(), automatic: true);
            return;
        }
        if (!_reloads.ContainsKey(gun.ModuleId))
            await AnswerEmptyAsync(gun.Session, gun.ModuleId, cancellationToken);
    }

    /// <summary>The simulation is told that the gun takes no rounds (a load of nothing): the gun that waited for them stops.</summary>
    private Task AnswerEmptyAsync(ClientSession session, long moduleId, CancellationToken cancellationToken) =>
        rounds is null
            ? Task.CompletedTask
            : rounds.AdjustAsync(session, moduleId, 0, new RoundsChange.Add(0, 0), _ => Task.FromResult(true), cancellationToken);

    /// <summary>The handler of <see cref="ISpaceRounds.GunRanDry"/>: the load runs apart from the link that raised it.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<SpentGun, byte> _dryPlanning = new();

    private void OnGunRanDry(SpentGun gun)
    {
        lock (_reloads)
        {
            if (_reloads.ContainsKey(gun.ModuleId))
            {
                _reloads[gun.ModuleId] = gun;
                return;
            }
        }
        if (!_dryPlanning.TryAdd(gun, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await ReloadEmptiedGunAsync(gun, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                log?.Invoke($"the gun {gun.ModuleId} that ran dry could not be reloaded: {error.Message}");
            }
            finally
            {
                _dryPlanning.TryRemove(gun, out _);
            }
        });
    }

    /// <summary>What the modules hold goes to the hold at once; a gun that runs gives what the simulation took out of its rounds.</summary>
    private async Task<PyValue> UnloadInSpaceAsync(
        ClientSession session, long characterId, long shipId, IReadOnlyList<long> moduleIds, long location, int? flag, long? quantity, CancellationToken cancellationToken)
    {
        var adjusted = new Dictionary<long, GunRounds>();
        ShipOutcome outcome;
        try
        {
            foreach (var moduleId in moduleIds.Distinct())
            {
                adjusted[moduleId] = await rounds!.AdjustAsync(
                    session, moduleId, 0, new RoundsChange.Remove(quantity ?? 0),
                    gun => Task.FromResult(gun), cancellationToken);
            }
            outcome = await ships.UnloadAmmoInSpaceBatchAsync(characterId, shipId, moduleIds, location, flag, quantity, adjusted, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            await RestoreUnloadedRoundsAsync(session, adjusted);
            throw;
        }
        catch (Exception error)
        {
            await RestoreUnloadedRoundsAsync(session, adjusted);
            log?.Invoke($"the requested ammunition could not be unloaded: {error.Message}");
            return None;
        }
        if (outcome is ShipRefused refused)
        {
            await RestoreUnloadedRoundsAsync(session, adjusted);
            throw ShipErrors.Of(refused, statics);
        }
        if (outcome is not AmmoChanged changed)
        {
            await RestoreUnloadedRoundsAsync(session, adjusted);
            return None;
        }
        TellAmmo(session, characterId, outcome);
        await RefreshGuidanceAfterAmmoChangeAsync(session, changed).ConfigureAwait(false);
        return UnloadedItemIds(outcome, location, flag);
    }

    private async Task RefreshGuidanceAfterAmmoChangeAsync(ClientSession session, AmmoChanged changed)
    {
        if (modules is null || !changed.Events.OfType<ModuleAttributesChanged>().Any(e => e.Changes.Any(c =>
                statics.Attribute(c.AttributeId)?.Name is "missileVelocityBonus" or "explosionDelayBonus" or "aoeVelocityBonus" or "aoeCloudSizeBonus")))
            return;

        try
        {
            await modules.RefreshShipAsync(session, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            log?.Invoke($"missile guidance could not be refreshed after a script change: {error.Message}");
        }
    }

    /// <summary>The database refused the grouped unload after the simulation removed rounds, so put the same rounds back into each running gun.</summary>
    private async Task RestoreUnloadedRoundsAsync(ClientSession session, IReadOnlyDictionary<long, GunRounds> adjusted)
    {
        if (rounds is null)
        {
            return;
        }
        foreach (var (moduleId, gun) in adjusted)
        {
            var removed = gun.Before - gun.After;
            if (!gun.Running || removed <= 0)
            {
                continue;
            }
            try
            {
                var restored = await rounds.AdjustAsync(session, moduleId, gun.ChargeTypeId, new RoundsChange.Add(gun.Before, removed, gun.RemovedWear),
                    result => Task.FromResult(result), CancellationToken.None);
                if (restored.Running && restored.After - restored.Before != removed)
                    log?.Invoke($"module {moduleId} restored {restored.After - restored.Before} of {removed} removed rounds");
            }
            catch (Exception error)
            {
                log?.Invoke($"the {removed} rounds removed from module {moduleId} could not be restored: {error.Message}");
            }
        }
    }
}
