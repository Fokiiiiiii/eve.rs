using Eve.Marshal;
using Eve.Services.Space.Homefront;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    internal bool ObjectiveDeathPending(long itemId) => _pendingNpcKills.ContainsKey(itemId);

    public int? HomefrontSystemOf(long itemId) =>
        _npcShips.TryGetValue(itemId, out var npc) && npc.Objective is not null ? npc.SolarSystemId : null;

    internal Task<long> ReserveObjectiveIdAsync(CancellationToken token) =>
        _bounties?.NextNpcShipIdAsync(token) ?? Task.FromResult(NpcIdBase + Interlocked.Increment(ref _npcs));

    internal async Task PlaceObjectivesAsync(HomefrontState state, HomefrontOperation operation, double[] center, CancellationToken token)
    {
        var target = operation.Target;
        var role = operation.Family switch
        {
            HomefrontRules.EmergencyAid => "homefront aid",
            HomefrontRules.SuspiciousSignal => HomefrontRules.Vulnerable(state) ? "homefront signal" : "homefront shielded",
            HomefrontRules.DreadAssault => "homefront base",
            _ => throw new InvalidOperationException("Unexpected objective family."),
        };
        await PlaceAsync(state.TargetId, target, role, state.Shots);
        for (var i = 0; i < state.Nodes.Count; i++)
            await PlaceAsync(state.Nodes[i].ItemId, operation.HackTargets[i], "homefront inert");
        if (state.DreadId > 0)
        {
            await PlaceAsync(state.DreadId, new HomefrontObject(operation.DreadTypeId, [0, 0, 0]),
                state.SiegeUntilMs is null ? "homefront charging" : "homefront inert");
            if (state.Shots >= HomefrontRules.TotalShots)
                _sim.Destroy(state.TargetId, new SimCredit(0, 0, 0, 0));
        }

        async Task PlaceAsync(long id, HomefrontObject item, string behavior, int shots = 0)
        {
            if (_npcShips.TryGetValue(id, out var current) && current.Objective == behavior && current.Shots == shots)
                return;
            await _statics.EnsureTypesAsync([item.TypeId], token);
            var type = _statics.Type(item.TypeId) ?? throw new InvalidOperationException($"Missing objective type {item.TypeId}.");
            var ship = SimShips.OfType(id, type);
            var vitals = ship.Vitals!;
            var condition = SimCondition.Full;
            if (id == state.TargetId)
            {
                condition = state.Health;
                if (operation.Family == HomefrontRules.SuspiciousSignal)
                    vitals = new SimVitals(0, 0, 350_000, SimResonances.None);
                else if (operation.Family == HomefrontRules.DreadAssault)
                {
                    var total = vitals.ShieldCapacity + vitals.ArmorHp + vitals.StructureHp;
                    var damage = total * shots / HomefrontRules.TotalShots;
                    double Taken(double hp) => hp > 0 ? Math.Clamp(damage / hp, 0, 1) : 0;
                    var shield = 1 - Taken(vitals.ShieldCapacity);
                    damage -= vitals.ShieldCapacity;
                    var armor = Taken(vitals.ArmorHp);
                    damage -= vitals.ArmorHp;
                    condition = new SimCondition(Taken(vitals.StructureHp), armor, shield, 1);
                }
                if (vitals.StructureHp <= 0)
                    throw new InvalidOperationException($"Objective {item.TypeId} has no hull.");
            }
            ship = ship with
            {
                MaxVelocity = 0, Vitals = vitals, Condition = condition, ShieldRechargeMs = 0,
                CapacitorCapacity = 0, CapacitorRechargeSeconds = 0,
            };
            double[] position = [center[0] + item.Offset[0], center[1] + item.Offset[1], center[2] + item.Offset[2]];
            var spawn = new SimSpawn(NextSpawnRequest(), SimSceneKey.SolarSystem(state.SolarSystemId), ship, 0, position, [0, 0, 0],
                [1, 0, 0], behavior, SimNpcIdentity.Default with { Hull = true, HostWreck = true });
            var npc = new NpcShip(null, type.TypeId, state.SolarSystemId, Objective: behavior, Shots: shots);
            if (await SpawnAsync(spawn, behavior, token, npc: npc) is null)
                throw new InvalidOperationException($"Could not place objective {id}.");
        }
    }

    internal async Task<double> DrainPerSecondAsync(long shipId, long dreadId, CancellationToken token)
    {
        if (!_npcShips.TryGetValue(shipId, out var npc) || _statics.Type(npc.TypeId) is not { } type)
            return 0;
        // npcBehaviorEnergyNeutralizer, with the duration, optimal and falloff of this hull.
        if (!type.EffectIds.Contains(6756) || _statics.AttributeId("behaviorEnergyNeutralizerDuration") is not { } durationId)
            return 0;
        var duration = type.Attributes.GetValueOrDefault(durationId);
        if (duration <= 0 || SessionsInSystem(npc.SolarSystemId).FirstOrDefault() is not { } observer
            || await PositionOfAsync(observer, shipId, token) is not { } from || await PositionOfAsync(observer, dreadId, token) is not { } to)
            return 0;
        var distance = Math.Sqrt(Math.Pow(from.X - to.X, 2) + Math.Pow(from.Y - to.Y, 2) + Math.Pow(from.Z - to.Z, 2))
            - (from.Radius ?? 0) - (to.Radius ?? 0);
        var beyond = distance - type.Attributes.GetValueOrDefault(2520);
        var falloff = type.Attributes.GetValueOrDefault(2521);
        var share = beyond <= 0 ? 1 : beyond > falloff ? 0 : Math.Pow(0.5, Math.Pow(beyond / falloff, 2));
        return share * type.Attributes.GetValueOrDefault(Effects.ModuleAttributes.EnergyNeutralizerAmount) * 1000 / duration;
    }

    internal static HomefrontChange DecodeObjectiveChange(ReadOnlyMemory<byte> args)
    {
        if (MarshalCodec.Decode(args) is not PyTuple
            { Items: [PyInt system, var item, var source, PyReal amount, var at, PyReal damage, PyReal armor, PyReal shield] })
            throw new InvalidDataException("Invalid Homefront objective notification.");
        return new HomefrontChange((int)system.Value, ReadEffectInteger(item), ReadEffectInteger(source), amount.Value,
            ReadEffectInteger(at), new SimCondition(damage.Value, armor.Value, shield.Value, 1));
    }

    private void RecordObjectiveChange(SimServiceNotify message)
    {
        var change = DecodeObjectiveChange(message.Args);
        Announce(HomefrontChange.Topic, change, $"ship:{change.ItemId}");
    }
}
