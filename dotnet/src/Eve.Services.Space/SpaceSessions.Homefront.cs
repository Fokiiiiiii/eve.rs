using System.Collections.Concurrent;
using Eve.Content;
using Eve.Dogma;
using Eve.Marshal;
using Eve.Npc;
using Eve.Services.Space.Homefront;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    private sealed record HomefrontField(long InstanceId, double[] Center, int WeatherId, IReadOnlyList<EffectDef> Effects, HashSet<long> Ships, bool WarpBlocked);
    private readonly ConcurrentDictionary<int, HomefrontField> _homefrontFields = new();

    internal async Task SyncHomefrontFieldAsync(long instanceId, HomefrontState state, double[] center, AbyssalWeatherTypeDefinition? weather,
        bool warpBlocked, IReadOnlyList<HomefrontPilot> pilots, CancellationToken token)
    {
        var system = state.SolarSystemId;
        var previous = _homefrontFields.GetValueOrDefault(system);
        var residents = _pilots.Values.Where(pilot => pilot.SolarSystemId == system && pilot.SimulationScene.InstanceId == 0).ToArray();
        HomefrontField? next = null;
        if (weather is null)
        {
            if (previous is null || previous.InstanceId != instanceId || !_homefrontFields.TryRemove(new(system, previous)))
                return;
        }
        else
        {
            var effects = previous?.WeatherId == weather.TypeId ? previous.Effects
                : weather.Effects.Select(effect => _statics.BuffCollections[effect.CollectionId].EffectFor(effect.Value)).ToArray();
            var ships = residents.Where(pilot => pilots.Any(p => p.CharacterId == pilot.CharacterId && p.InShip
                && p.Position is { } position && HomefrontRules.WithinField(center, position))).Select(pilot => pilot.ShipId).ToHashSet();
            next = new HomefrontField(instanceId, center, weather.TypeId, effects, ships, warpBlocked);
            _homefrontFields[system] = next;
        }
        foreach (var pilot in residents)
        {
            var oldWeather = previous?.Ships.Contains(pilot.ShipId) == true ? previous.WeatherId : 0;
            var newWeather = next?.Ships.Contains(pilot.ShipId) == true ? next.WeatherId : 0;
            if (oldWeather != newWeather)
                await BuffedAsync(pilot.Session, token);
        }
        if (next is null || residents.FirstOrDefault() is not { } observer)
            return;
        foreach (var ship in state.Ships)
        {
            if (!_npcShips.TryGetValue(ship.ShipId, out var npc) || npc.WeatherBaseline is not { } baseline
                || await PositionOfAsync(observer.Session, ship.ShipId, token) is not { } at)
                continue;
            var id = HomefrontRules.WithinField(center, [at.X, at.Y, at.Z]) ? next.WeatherId : 0;
            if (id == npc.WeatherId)
                continue;
            var update = id == 0 ? baseline : ApplyNpcWeather(baseline, next.Effects);
            var reply = await _sim.SpawnAsync(update with { RequestId = NextSpawnRequest(), Behavior = "homefront weather" }, token);
            if (reply.Session is not null)
                _npcShips.TryUpdate(ship.ShipId, npc with { WeatherId = id }, npc);
        }
    }

    internal bool ObjectiveDeathPending(long itemId) => _pendingNpcKills.ContainsKey(itemId);

    public int? HomefrontSystemOf(long itemId) =>
        _npcShips.TryGetValue(itemId, out var npc) && npc.Objective is not null ? npc.SolarSystemId : null;

    internal Task<long> ReserveObjectiveIdAsync(CancellationToken token) =>
        _bounties?.NextNpcShipIdAsync(token) ?? Task.FromResult(NpcIdBase + Interlocked.Increment(ref _npcs));

    internal async Task PlaceObjectivesAsync(HomefrontState state, HomefrontOperation operation, double[] center, CancellationToken token)
    {
        if (operation.Family == HomefrontRules.ArtifactRecovery)
        {
            foreach (var cache in state.Caches.Where(cache => !cache.Destroyed && !_pendingNpcKills.ContainsKey(cache.ItemId)))
                await PlaceAsync(cache.ItemId, new HomefrontObject(cache.TypeId, cache.Offset), "homefront signal", cache: cache);
            return;
        }
        if (operation.Family == HomefrontRules.SalvageResearch)
        {
            var node = state.Nodes.Single();
            if (node.UntilMs == 0)
                await PlaceAsync(node.ItemId, operation.HackTargets.Single(), "homefront inert");
            else if (!node.Destroyed)
                await ArmWerpostAsync(state, node.ItemId, operation.HackTargets.Single(), center, token);
            return;
        }
        if (operation.Family == HomefrontRules.TrafficStop)
        {
            foreach (var visitor in state.Ships.Where(ship => ship.Profile is not null))
            {
                if (_pendingNpcKills.ContainsKey(visitor.ShipId)
                    || (_npcShips.TryGetValue(visitor.ShipId, out var resident) && resident.Fleeing == visitor.Attacked))
                    continue;
                var profile = Npcs!.Authority.Profile(visitor.Profile!)!;
                await _statics.EnsureTypesAsync([profile.ShipTypeId], token);
                var type = _statics.Type(profile.ShipTypeId)!;
                var hull = SimShips.OfType(visitor.ShipId, type);
                var speed = hull.MaxVelocity;
                var travelled = visitor.Travelled;
                var ship = hull with { MaxVelocity = visitor.Attacked ? 2 * speed : speed, Condition = visitor.Condition };
                var behavior = visitor.Attacked ? "homefront fleeing" : "homefront traffic";
                var spawn = new SimSpawn(NextSpawnRequest(), SimSceneKey.SolarSystem(state.SolarSystemId), ship, 0,
                    [center[0] + travelled, center[1], center[2]], [0, 0, 0], [1, 0, 0], behavior,
                    SimNpcIdentity.Default with { HostWreck = true });
                var npc = new NpcShip(profile, type.TypeId, state.SolarSystemId, TrafficRole: visitor.Role, Fleeing: visitor.Attacked);
                if (await SpawnAsync(spawn, behavior, token, npc: npc) is null)
                    throw new InvalidOperationException($"Could not place hauler {visitor.ShipId}.");
            }
            return;
        }
        if (state.Arrays.Count > 0)
        {
            for (var i = 0; i < state.Arrays.Count; i++)
            {
                var angle = Math.Tau * i / HomefrontRules.ArrayCount;
                var item = operation.Objectives.Count == HomefrontRules.ArrayCount ? operation.Objectives[i]
                    : new HomefrontObject(HomefrontRules.ArrayTypeId, [12_000 * Math.Cos(angle), 0, 12_000 * Math.Sin(angle)]);
                await PlaceAsync(state.Arrays[i].ItemId, item, "homefront array");
            }
            return;
        }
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
            await PlaceAsync(state.DreadId, new HomefrontObject(operation.DreadTypeId, operation.DreadOffset ?? [0, 0, 0]),
                state.SiegeUntilMs is null ? "homefront charging" : "homefront inert");
            if (state.Shots >= HomefrontRules.TotalShots)
                _sim.Destroy(state.TargetId, new SimCredit(0, 0, 0, 0));
        }

        async Task PlaceAsync(long id, HomefrontObject item, string behavior, int shots = 0, HomefrontCache? cache = null)
        {
            if (_npcShips.TryGetValue(id, out var current) && current.Objective == behavior && current.Shots == shots)
                return;
            await _statics.EnsureTypesAsync([item.TypeId], token);
            var type = _statics.Type(item.TypeId) ?? throw new InvalidOperationException($"Missing objective type {item.TypeId}.");
            var ship = SimShips.OfType(id, type);
            var vitals = ship.Vitals!;
            var condition = SimCondition.Full;
            if (cache is not null)
            {
                condition = cache.Health;
                vitals = new SimVitals(0, 0, HomefrontRules.CacheHull, SimResonances.None);
            }
            else if (id == state.TargetId)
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
                CapacitorCapacity = behavior == "homefront array" ? Math.Max(1_000, ship.CapacitorCapacity) : 0, CapacitorRechargeSeconds = 0,
            };
            double[] position = [center[0] + item.Offset[0], center[1] + item.Offset[1], center[2] + item.Offset[2]];
            var spawn = new SimSpawn(NextSpawnRequest(), SimSceneKey.SolarSystem(state.SolarSystemId), ship, 0, position, [0, 0, 0],
                [1, 0, 0], behavior, SimNpcIdentity.Default with { Hull = true, HostWreck = true });
            var npc = new NpcShip(null, type.TypeId, state.SolarSystemId, Objective: behavior, Shots: shots);
            if (await SpawnAsync(spawn, behavior, token, npc: npc) is null)
                throw new InvalidOperationException($"Could not place objective {id}.");
        }
    }

    private async Task ArmWerpostAsync(HomefrontState state, long id, HomefrontObject post, double[] center, CancellationToken token)
    {
        var guard = state.Ships.FirstOrDefault(ship => ship.Role == "guard" && _npcShips.ContainsKey(ship.ShipId));
        if (_npcShips.TryGetValue(id, out var current))
        {
            if (guard is not null && current.GuardTarget == guard.ShipId)
                return;
            await RemoveAsync([id], token);
        }
        if (guard is null || SessionsInSystem(state.SolarSystemId).FirstOrDefault() is not { } observer
            || await PositionOfAsync(observer, guard.ShipId, token) is not { } anchor)
            return;
        await EnsureNpcTypesAsync([post.TypeId], token);
        var type = _statics.Type(post.TypeId)!;
        var weapon = NpcArmament.HullWeapon(type, id, _statics)
            ?? throw new InvalidOperationException($"No Werpost armament for type {post.TypeId}.");
        var ship = SimShips.OfType(id, type) with { MaxVelocity = 0, MaxTargetRange = 250_000, MaxLockedTargets = 1 };
        var identity = SimNpcIdentity.Default with { Weapons = [weapon], AggressionRange = 250_000, HostWreck = true };
        // The fixed-target spawn takes an offset from its target, not the dungeon anchor.
        double[] offset = [center[0] + post.Offset[0] - anchor.X, center[1] + post.Offset[1] - anchor.Y, center[2] + post.Offset[2] - anchor.Z];
        var spawn = new SimSpawn(NextSpawnRequest(), SimSceneKey.SolarSystem(state.SolarSystemId), ship, guard.ShipId,
            offset, [0, 0, 0], [1, 0, 0], "concord response", identity);
        var npc = new NpcShip(null, type.TypeId, state.SolarSystemId, Objective: "homefront werpost", GuardTarget: guard.ShipId);
        if (await SpawnAsync(spawn, "homefront werpost", token, npc: npc) is null)
            throw new InvalidOperationException($"Could not activate Werpost {id}.");
    }

    internal async Task TrackTrafficAsync(HomefrontState state, double[] center, CancellationToken token)
    {
        if (SessionsInSystem(state.SolarSystemId).FirstOrDefault() is not { } observer)
            return;
        foreach (var visitor in state.Ships.Where(ship => ship.Profile is not null))
        {
            if (!_npcShips.TryGetValue(visitor.ShipId, out var npc) || _statics.Type(npc.TypeId) is not { } type
                || await PositionOfAsync(observer, visitor.ShipId, token) is not { } position)
                continue;
            // Without an authored destination use the normal 90-second flight distance.
            // A web delays crossing it, and the pilot can still intercept the fleeing hull.
            visitor.Travelled = position.X - center[0];
            var transit = Math.Max(100, type.Attributes.GetValueOrDefault(37)) * HomefrontRules.HaulerStayMs / 1000;
            if (visitor.Travelled >= transit - 1_000)
                visitor.LeavesMs = state.ElapsedMs;
        }
    }

    private void RecordTrafficCharge(SimServiceNotify message)
    {
        if (MarshalCodec.Decode(message.Args) is PyTuple { Items: [var item, PyReal charge] }
            && double.IsFinite(charge.Value))
        {
            var id = ReadEffectInteger(item);
            if (_npcShips.TryGetValue(id, out var npc) && npc.TrafficRole is not null)
                _npcShips.TryUpdate(id, npc with { ScannedCharge = charge.Value }, npc);
        }
    }

    internal (int TypeId, string Role, double? Charge)? TrafficOf(int system, long id) =>
        _npcShips.TryGetValue(id, out var npc) && npc.SolarSystemId == system && npc.TrafficRole is { } role
            ? (npc.TypeId, role, npc.ScannedCharge) : null;

    // Removal notices retire the live NPC before the departure reply arrives. Keep the receipt until the director commits.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> _departedHomefrontHaulers = new();

    internal async Task<bool> TryDepartHaulerAsync(int solarSystemId, long shipId, CancellationToken token)
    {
        if (_departedHomefrontHaulers.TryGetValue(shipId, out var departedFrom) && departedFrom == solarSystemId)
            return true;
        if (!_npcShips.TryGetValue(shipId, out var npc) || npc.SolarSystemId != solarSystemId)
            return false;

        var reply = await _sim.CommandAsync(SimClient.NextRequestId(), SimCommands.DepartNpcIfNotTackled, [solarSystemId, shipId], token);
        if (reply.Accepted)
            _departedHomefrontHaulers[shipId] = solarSystemId;
        else if (reply.Reason == "NO_SHIP_IN_SPACE")
            ForgetSpawnedShip(solarSystemId, shipId);
        return reply.Accepted;
    }

    internal void ForgetDepartedHaulers(IReadOnlyList<long> ids)
    {
        foreach (var id in ids)
            if (_departedHomefrontHaulers.TryRemove(id, out var solarSystemId))
                ForgetSpawnedShip(solarSystemId, id);
    }

    internal async Task<double> SupportPerSecondAsync(long shipId, long arrayId, CancellationToken token)
    {
        if (!_npcShips.TryGetValue(shipId, out var npc) || _statics.Type(npc.TypeId) is not { } type
            || _statics.Type(HomefrontRules.ArrayTypeId) is not { } array
            || type.EffectIds.Select(_statics.Effect).FirstOrDefault(e => e?.Name == "npcBehaviorRemoteCapacitorTransmitter") is not { } effect)
            return 0;
        var duration = type.Attributes.GetValueOrDefault(effect.DurationAttributeId);
        var amount = type.Attributes.GetValueOrDefault(Effects.ModuleAttributes.PowerTransferAmount);
        var capacity = Math.Max(1_000, array.Attributes.GetValueOrDefault(Effects.ModuleAttributes.CapacitorCapacity));
        return duration <= 0 ? 0 : amount * 1000 / duration / capacity
            * await ProjectedShareAsync(npc.SolarSystemId, shipId, arrayId, type.Attributes.GetValueOrDefault(effect.RangeAttributeId),
                type.Attributes.GetValueOrDefault(effect.FalloffAttributeId), token);
    }

    private async Task<double> ProjectedShareAsync(int system, long shipId, long targetId, double optimal, double falloff, CancellationToken token)
    {
        if (SessionsInSystem(system).FirstOrDefault() is not { } observer
            || await PositionOfAsync(observer, shipId, token) is not { } from || await PositionOfAsync(observer, targetId, token) is not { } to)
            return 0;
        var distance = Math.Sqrt(Math.Pow(from.X - to.X, 2) + Math.Pow(from.Y - to.Y, 2) + Math.Pow(from.Z - to.Z, 2))
            - (from.Radius ?? 0) - (to.Radius ?? 0);
        var beyond = distance - optimal;
        return beyond <= 0 ? 1 : beyond > falloff ? 0 : Math.Pow(0.5, Math.Pow(beyond / falloff, 2));
    }

    internal static HomefrontChange DecodeObjectiveChange(ReadOnlyMemory<byte> args) => DecodeObjectiveChange(args, out _);

    private static HomefrontChange DecodeObjectiveChange(ReadOnlyMemory<byte> args, out long pocketId)
    {
        if (MarshalCodec.Decode(args) is not PyTuple
            { Items: [PyInt system, var item, var source, PyReal amount, var at, PyReal damage, PyReal armor, PyReal shield, ..] } tuple
            || tuple.Items.Count > 9)
            throw new InvalidDataException("Invalid Homefront objective notification.");
        pocketId = tuple.Items.Count == 9 ? ReadEffectInteger(tuple.Items[8]) : 0;
        return new HomefrontChange((int)system.Value, ReadEffectInteger(item), ReadEffectInteger(source), amount.Value,
            ReadEffectInteger(at), new SimCondition(damage.Value, armor.Value, shield.Value, 1));
    }

    private readonly object _objectiveChangesSync = new();
    private Task _objectiveChanges = Task.CompletedTask;

    public Func<long, long, int, long?>? HomefrontRepairInstance { get; set; }

    private void RecordObjectiveChange(SimServiceNotify message)
    {
        var change = DecodeObjectiveChange(message.Args);
        if (message.SessionId < SimNpcSessionBase)
        {
            if (!_pilots.TryGetValue(message.SessionId, out var target) || target.ShipId != change.ItemId
                || HomefrontRepairInstance?.Invoke(change.CharacterId, target.CharacterId, change.SystemId) is not { } instanceId)
                return;
            change = change with { RepairInstanceId = instanceId };
        }
        QueueObjectiveChange(HomefrontChange.Topic, change, $"ship:{change.ItemId}");
    }

    private void QueueObjectiveChange(string topic, object payload, string key)
    {
        if (Events is not { } bus)
            return;

        // A charge and a drain do not commute when the reservoir is empty or full.
        lock (_objectiveChangesSync)
        {
            var previous = _objectiveChanges;
            var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _objectiveChanges = published.Task;
            Background(async () =>
            {
                try
                {
                    await previous;
                    await bus.PublishAsync(topic, payload, key);
                }
                finally
                {
                    published.SetResult();
                }
            });
        }
    }
}
