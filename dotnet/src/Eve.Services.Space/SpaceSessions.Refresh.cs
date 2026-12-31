using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Ships;
using Eve.Services.Ships;
using Eve.Space;
using Eve.Services.Space.Effects;

namespace Eve.Services.Space;

/// <summary>
/// The effects a pilot's modules run, refreshed while they run (FP-C4b and FP-C5). An overheat changes what an overheated module runs with (its overload bonus), and a
/// tracking computer that starts, stops, goes offline or overheats changes the numbers of the turrets it projects onto. The host rebuilds each running effect from the ship
/// as it flies (<see cref="ModulePackages"/>, the activation's own builder) and sends the simulation what changed (<see cref="SimUpdateEffect"/>); the simulation applies it at the
/// start of the effect's next cycle, as it applies an overheat.
/// </summary>
public sealed partial class SpaceSessions
{
    /// <summary>Raised when a reloading gun of a ship the session flies has no round left for its next cycle (<see cref="ISpaceRounds.GunRanDry"/>).</summary>
    public event Action<SpentGun>? GunRanDry;

    /// <summary>
    /// An effect a module runs: what it was asked for (what a refresh rebuilds it from), the key of the numbers the simulation holds (the encoded update, without the rounds the
    /// simulation spends), and what the gun does at the end of a round (whether it reloads from its hold, and the rounds a cycle takes).
    /// </summary>
    private sealed record RunningModule(
        string EffectName, long TargetId, int Repeat, IReadOnlyList<double>? Aim, IReadOnlyList<double>? AimEnd, byte[] Key, bool Reloads, long PerCycle, int ChargeTypeId,
        Guid Generation, double DurationMs, bool Stopping = false, bool Confirmed = false)
    {
        // Shared by refreshes of this activation; reloads update it on the ordered charge lane.
        public sealed class LoadedCrystal(long itemId) { public long ItemId { get; set; } = itemId; }
        public LoadedCrystal? Crystal { get; init; }
        public double RemoteMultiplier { get; init; } = 1;

        public static RunningModule Of(string effectName, long targetId, int repeat, IReadOnlyList<double>? aim, IReadOnlyList<double>? aimEnd, SimEffect effect)
        {
            var turretCharge = effect.Turret?.Charge;
            var actionCharge = effect.Action as SimAction.Charged;
            return new RunningModule(
                effectName, targetId, repeat, aim, aimEnd, SimCodec.Encode(UpdateOf(0, effect.ModuleId, effect)),
                turretCharge?.Reloads == true,
                turretCharge?.PerCycle ?? actionCharge?.ChargePerCycle ?? 0,
                turretCharge?.TypeId ?? actionCharge?.ChargeTypeId ?? 0, Guid.NewGuid(), effect.DurationMs);
        }
    }

    /// <summary>The refresh of a running effect: the numbers the simulation applies at its next cycle. The rounds are the simulation's (it spends them), so none is sent.</summary>
    private static SimUpdateEffect UpdateOf(ulong sessionId, long moduleId, SimEffect effect) =>
        new(sessionId, moduleId, effect.DurationMs, effect.CapacitorNeed,
            effect.Turret is { } turret ? turret with { Charge = turret.Charge is { } charge ? charge with { Rounds = 0 } : null } : null,
            effect.OnChanges, effect.Action is SimAction.Charged charged ? charged with { Charges = 0 } : effect.Action,
            effect.FallbackCapacitorNeed, effect.Off);

    /// <summary>
    /// Stops the modules of a pilot's ship that its buffs block (activationBlocked, 1349: the disallowed weapons of a fleet grant): each running one is deactivated as
    /// its pilot asked, and the simulation ends it at the end of its cycle (track C6).
    /// </summary>
    public async Task EndBlockedModulesAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot) || await ModuleShipAsync(pilot, cancellationToken) is not { } snapshot)
        {
            return;
        }
        foreach (var (moduleId, running) in pilot.RunningModules.ToArray())
        {
            if (snapshot.World.Get(moduleId, Eve.Services.Space.Effects.ModuleAttributes.ActivationBlocked) > 0)
            {
                await DeactivateAsync(session, moduleId, running.EffectName, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Tells the simulation that a ship's numbers changed through its buffs (a command burst's, protocol 43): the ship is sent again, and the modules it runs are
    /// refreshed (their numbers change while they run). Nothing is sent for a pilot who is not in space.
    /// </summary>
    public async Task BuffedAsync(ClientSession session, CancellationToken cancellationToken)
    {
        if (!_pilots.TryGetValue((ulong)session.SessionId, out var pilot))
        {
            return;
        }
        var sessionId = (ulong)session.SessionId;
        await RefreshDogmaAsync(sessionId, pilot, cancellationToken, RefreshKind.Buffs);
    }

    /// <summary>The dogma cache is updated with the ship and module values that the buff changed.</summary>
    private void TellBuffedDogmaAttributes(ClientSession session, ShipSnapshot snapshot, SimShip ship)
    {
        var info = new Eve.Services.Dogma.DogmaInfo(_statics);
        var fileTime = Py.FileTimeFromUnixMs(_nowUnixMs());
        var changes = info.ShipAttributes(snapshot)
            .Where(attribute => attribute.Key != Eve.Services.Dogma.DogmaInfo.Quantity)
            .Select(attribute => Eve.Services.Ships.ShipNotifications.AttributeChange(
                snapshot.Character.Id, snapshot.Ship.Id, attribute.Key, fileTime, null, attribute.Key switch
                {
                    Effects.ModuleAttributes.Mass => ship.Mass,
                    Effects.ModuleAttributes.MaxVelocity => ship.MaxVelocity,
                    Effects.ModuleAttributes.SignatureRadius => ship.SignatureRadius,
                    _ => attribute.Value,
                }))
            .Concat(snapshot.Fitted.SelectMany(module => info.ModuleAttributes(snapshot, module.Id)
                .Where(attribute => attribute.Key != Eve.Services.Dogma.DogmaInfo.Quantity)
                .Select(attribute => Eve.Services.Ships.ShipNotifications.AttributeChange(
                    snapshot.Character.Id, module.Id, attribute.Key, fileTime, null, attribute.Value))))
            .Concat(snapshot.Charges.SelectMany(charge => info.ChargeAttributes(snapshot, charge)
                .Where(attribute => attribute.Key is ModuleAttributes.EmDamage or ModuleAttributes.ExplosiveDamage
                    or ModuleAttributes.KineticDamage or ModuleAttributes.ThermalDamage)
                .Select(attribute => ShipNotifications.AttributeChange(
                    snapshot.Character.Id, Eve.Services.Dogma.DogmaInfo.ChargeKey(snapshot, charge),
                    attribute.Key, fileTime, null, attribute.Value))))
            .ToArray();
        if (changes.Length > 0)
        {
            session.SendNotification("OnModuleAttributeChanges", "clientID", new PyList(changes));
        }
    }

    private async Task RefreshRunningAsync(Pilot pilot, ulong sessionId, ShipSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (pilot.RunningModules.IsEmpty) return;
        foreach (var (moduleId, running) in pilot.RunningModules.ToArray())
        {
            if (snapshot.World.Item(moduleId) is null)
            {
                await OfflineAsync(pilot.Session, moduleId, cancellationToken);
                continue;
            }
            var made = ModulePackages.Of(snapshot, _statics, moduleId, running.EffectName, running.TargetId, running.Repeat, running.Aim, running.AimEnd, AutoReloadsOf(pilot));
            if (made.Effect is not { } effect || (running.Stopping && effect.Off is null))
            {
                continue;
            }
            if (running.RemoteMultiplier < 1)
                effect = effect with { Action = RemoteResistance.Apply(effect.Action, running.RemoteMultiplier) };
            var update = UpdateOf(sessionId, moduleId, effect);
            var key = SimCodec.Encode(update with { SessionId = 0 });
            if (key.AsSpan().SequenceEqual(running.Key))
            {
                continue;
            }
            var turretCharge = effect.Turret?.Charge;
            var actionCharge = effect.Action as SimAction.Charged;
            var refreshed = running with
            {
                Key = key,
                DurationMs = effect.DurationMs,
                Reloads = turretCharge?.Reloads == true,
                PerCycle = turretCharge?.PerCycle ?? actionCharge?.ChargePerCycle ?? 0,
                ChargeTypeId = turretCharge?.TypeId ?? actionCharge?.ChargeTypeId ?? 0
            };
            if (!pilot.RunningModules.TryUpdate(moduleId, refreshed, running)) continue;
            try
            {
                RememberGuidanceChargeKeys(pilot, snapshot, running.EffectName);
                await _sim.UpdateEffectAsync(update, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                pilot.RunningModules.TryUpdate(moduleId, running, refreshed);
                throw;
            }
        }
    }

    private static void RememberGuidanceChargeKeys(Pilot pilot, ShipSnapshot snapshot, string effectName)
    {
        if (string.Equals(effectName, DogmaModifierEffect.MissileGuidance, StringComparison.OrdinalIgnoreCase))
            pilot.GuidanceChargeKeys = snapshot.Charges.ToDictionary(charge => charge.Id,
                charge => Py.Tuple(InventoryWire.Id(snapshot.Ship.Id), new PyInt(charge.Flag), new PyInt(charge.TypeId)));
    }

    // The simulation identifies dogma items by ID. Godma stores loaded charges as sublocations.
    internal static PyList AddressGuidanceChargeChanges(PyList changes, IReadOnlyDictionary<long, PyTuple> keys)
    {
        PyValue[]? forwarded = null;
        for (var i = 0; i < changes.Items.Count; i++)
        {
            if (changes.Items[i] is not PyTuple { Items.Count: 8 } line
                || line.Items[3] is not PyInt { Value: ModuleAttributes.MaxVelocity or ModuleAttributes.ExplosionDelay
                    or ModuleAttributes.AoeVelocity or ModuleAttributes.AoeCloudSize }
                || !keys.TryGetValue(ReadEffectInteger(line.Items[2]), out var key))
                continue;

            forwarded ??= changes.Items.ToArray();
            var fields = line.Items.ToArray();
            fields[2] = key;
            forwarded[i] = new PyTuple(fields);
        }
        return forwarded is null ? changes : new PyList(forwarded);
    }
}
