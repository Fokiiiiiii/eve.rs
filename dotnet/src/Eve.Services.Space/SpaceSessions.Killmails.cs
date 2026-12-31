using System.Collections.Concurrent;
using Eve.Marshal;
using Eve.Macho;
using Eve.Npc;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    private const long KillmailDamageLedgerTtlMs = 30 * 60 * 1000;
    private const int KillmailDamageLedgerCapacity = 16_384;

    private sealed class DamageContribution(
        long? characterId, long corporationId, long allianceId, long factionId,
        long sourceShipId, int shipTypeId, int weaponTypeId, double? securityStatus, long? warFactionId)
    {
        public long? CharacterId { get; } = characterId;
        public long CorporationId { get; } = corporationId;
        public long AllianceId { get; } = allianceId;
        public long FactionId { get; } = factionId;
        public long SourceShipId { get; } = sourceShipId;
        public int ShipTypeId { get; } = shipTypeId;
        public int WeaponTypeId { get; } = weaponTypeId;
        public double? SecurityStatus { get; } = securityStatus;
        public long? WarFactionId { get; } = warFactionId;
        public double DamageDone { get; set; }
        public long LastHitOrder { get; set; }
    }

    private sealed class DamageLedger
    {
        public long LastUpdatedMs { get; set; }
        public int SolarSystemId { get; set; }
        public double DamageTaken { get; set; }
        public Dictionary<(long? CharacterId, long CorporationId, long SourceShipId, int WeaponTypeId), DamageContribution> Attackers { get; } = [];
    }

    private readonly ConcurrentDictionary<long, DamageLedger> _killmailDamage = new();
    private long _killmailDamageOrder;
    private int _killmailDamageCleanupCounter;

    public Func<IReadOnlyList<ShipDamageEvent>, Task>? PublishProjectHitsAsync { get; set; }
    private readonly Dictionary<long, Dictionary<ShipDamageEvent, ShipDamageEvent>> _projectHits = [];
    private readonly string _projectHitTimer = $"space.project.hits:{Guid.NewGuid()}";

    internal IncursionRepair? RecordProjectRepair(SimServiceNotify message)
    {
        var repair = DecodeObjectiveChange(message.Args, out var pocketId);
        if (!_pilots.TryGetValue(message.SessionId, out var pilot) || pilot.ShipId != repair.ItemId ||
            pilot.SolarSystemId != repair.SystemId || repair.CharacterId <= 0 || repair.CharacterId == pilot.CharacterId ||
            !double.IsFinite(repair.Amount) || repair.Amount <= 0) return null;
        CollectProjectHit(new(repair.CharacterId, repair.SystemId, pilot.TypeId, pilot.CharacterId,
            pilot.Session.GetInt("corpid") ?? 0, pilot.Session.GetInt("allianceid") ?? 0, WarFactionOf(pilot.Session),
            repair.Amount, message.Method == "RemoteArmorRepaired" ? 32 : 33, _nowUnixMs(), pilot.ShipId));

        var instance = SpaceContainers.PocketInstanceId(pocketId);
        if (instance <= 0 || pilot.Session.GetInt("fleetid") is not (> 0 and var fleet)) return null;
        var source = _pilots.Values.FirstOrDefault(p => p.CharacterId == repair.CharacterId && p.SimulationScene == pilot.SimulationScene);
        return source?.Session.GetInt("fleetid") == fleet
            ? new IncursionRepair(instance, repair.CharacterId, fleet, pilot.CharacterId, repair.Amount)
            : null;
    }

    private void CollectProjectHit(ShipDamageEvent hit)
    {
        if (PublishProjectHitsAsync is null) return;
        lock (_projectHits)
        {
            if (_projectHits.Count == 0)
                _timers.Set(_projectHitTimer, TimeSpan.FromSeconds(2), () => FlushProjectHits());
            if (!_projectHits.TryGetValue(hit.ShipId, out var target))
                _projectHits.Add(hit.ShipId, target = []);
            var key = hit with { Amount = 0, StartedMs = null };
            target[key] = target.TryGetValue(key, out var previous)
                ? previous with { Amount = previous.Amount + hit.Amount }
                : hit;
        }
    }

    private void FlushProjectHits(long? shipId = null)
    {
        lock (_projectHits)
        {
            if (_projectHits.Count == 0 || PublishProjectHitsAsync is not { } publish) return;
            ShipDamageEvent[] hits;
            if (shipId is { } id)
            {
                if (!_projectHits.Remove(id, out var target)) return;
                hits = [.. target.Values];
            }
            else
            {
                hits = [.. _projectHits.Values.SelectMany(target => target.Values)];
                _projectHits.Clear();
            }
            if (_projectHits.Count == 0) _timers.Cancel(_projectHitTimer);
            Background(() => publish(hits));
        }
    }

    private void RecordKillmailDamage(SimNotify notify, Pilot pilot, PyTuple? args)
    {
        if (notify.Name != "OnDamageMessage" ||
            args is not { Items.Count: 1 } ||
            args.Items[0] is not PyDict damage)
            return;

        PyValue? attackType = null, targetValue = null, sourceValue = null;
        PyValue? weaponValue = null, damageValue = null, ownerValue = null;
        foreach (var (key, value) in damage.Entries)
        {
            if (attackType is null && DamageTextIs(key, "attackType", "attackType"u8)) attackType = value;
            else if (targetValue is null && DamageTextIs(key, "target", "target"u8)) targetValue = value;
            else if (sourceValue is null && DamageTextIs(key, "source", "source"u8)) sourceValue = value;
            else if (weaponValue is null && DamageTextIs(key, "weapon", "weapon"u8)) weaponValue = value;
            else if (damageValue is null && DamageTextIs(key, "damage", "damage"u8)) damageValue = value;
            else if (ownerValue is null && DamageTextIs(key, "owner", "owner"u8)) ownerValue = value;
        }

        static long Integer(PyValue? value) => value switch
        {
            PyLong integer => integer.Value,
            PyInt or PyReal => (long)JsSemantics.NumberValue(value),
            _ => 0,
        };

        var targetShipId = Integer(targetValue);
        var sourceShipId = Integer(sourceValue);
        var weaponTypeId = checked((int)Integer(weaponValue));
        var amount = damageValue is PyInt or PyReal ? JsSemantics.NumberValue(damageValue) : 0;
        if (targetShipId <= 0 || !double.IsFinite(amount) || amount <= 0)
            return;

        // The victim receives incoming damage; the shooter supplies the record when the victim is an NPC.
        var victimIsThisPilot = targetShipId == pilot.ShipId;
        var trackedNpcVictim = _npcShips.TryGetValue(targetShipId, out var trackedNpc);
        if (!victimIsThisPilot && !trackedNpcVictim && (attackType is null || !DamageTextIs(attackType, "me", "me"u8)))
            return;

        var sourcePilot = _pilots.Values.FirstOrDefault(candidate => candidate.ShipId == sourceShipId);
        if (sourcePilot is null &&
            StructureDamageDroneOwnerOf?.Invoke(sourceShipId) is { } drone &&
            drone.SolarSystemId == pilot.SolarSystemId &&
            _pilots.Values.FirstOrDefault(candidate => candidate.CharacterId == drone.CharacterId &&
                candidate.SimulationScene == pilot.SimulationScene) is { } controller)
        {
            sourcePilot = controller;
            sourceShipId = controller.ShipId;
            weaponTypeId = drone.TypeId;
        }

        if (!victimIsThisPilot && !trackedNpcVictim &&
            (sourceShipId != pilot.ShipId || _pilots.Values.Any(candidate => candidate.ShipId == targetShipId)))
            return;

        var ownerId = ownerValue is PyTuple { Items: [_, var id, ..] } ? id switch
        {
            PyInt number => number.Value,
            PyLong integer => integer.Value,
            _ => 0,
        } : 0;
        var npc = _npcShips.TryGetValue(sourceShipId, out var npcShip) ? npcShip.Profile : null;
        var registration = sourcePilot is null && npc is null &&
            _simDamageableEntities.TryGetValue(sourceShipId, out var registered) &&
            registered.SolarSystemId == pilot.SolarSystemId ? registered : null;
        long? characterId = npc is null
            ? sourcePilot?.CharacterId
            : null;
        // The wire's UE_OWNERID is an owner fallback, not proof that this is a
        // character. Match EveJS: identified pilots use their character row;
        // otherwise retain the owner as corporation identity without inventing
        // a character ID for an NPC or other untracked entity.
        var corporationId = npc is { CorporationId: > 0 }
            ? npc.CorporationId
            : sourcePilot is not null
                ? sourcePilot.Session.GetInt("corpid") ?? sourcePilot.Session.GetInt("corporationID") ?? 0
                : registration is { CorporationId: > 0 } ? registration.CorporationId
                : registration is { OwnerId: > 0 } ? registration.OwnerId
                : Math.Max(0, ownerId);
        var allianceId = npc?.AllianceId ?? registration?.AllianceId ??
            (sourcePilot?.Session.GetInt("allianceid") ?? sourcePilot?.Session.GetInt("allianceID") ?? 0);
        var factionId = npc?.FactionId ?? 0;
        long? warFactionId = sourcePilot is null ? null : WarFactionOf(sourcePilot.Session);
        var shipTypeId = npc?.ShipTypeId ?? sourcePilot?.TypeId ?? registration?.TypeId ?? 0;
        var securityStatus = npc?.SecurityStatus;

        var now = _nowUnixMs();
        var solarSystemId = trackedNpcVictim ? trackedNpc!.SolarSystemId : pilot.SolarSystemId;
        if ((trackedNpc?.Objective == "homefront signal" || trackedNpc?.TrafficRole is not null) && characterId is > 0)
            Announce(Homefront.HomefrontChange.Topic,
                new Homefront.HomefrontChange(solarSystemId, targetShipId, characterId.Value, amount, 0, null), $"ship:{targetShipId}");
        var ledger = _killmailDamage.GetOrAdd(targetShipId, _ => new DamageLedger
        {
            LastUpdatedMs = now,
            SolarSystemId = solarSystemId,
        });
        lock (ledger)
        {
            if (now - ledger.LastUpdatedMs > KillmailDamageLedgerTtlMs)
            {
                ledger.Attackers.Clear();
                ledger.DamageTaken = 0;
            }
            ledger.LastUpdatedMs = now;
            ledger.SolarSystemId = solarSystemId;
            ledger.DamageTaken += amount;
            if ((characterId is > 0 || corporationId > 0) && sourceShipId > 0)
            {
                var key = (characterId, characterId is > 0 ? 0 : corporationId, sourceShipId, weaponTypeId);
                if (!ledger.Attackers.TryGetValue(key, out var attacker))
                {
                    attacker = new DamageContribution(
                        characterId, corporationId, allianceId, factionId,
                        sourceShipId, shipTypeId, weaponTypeId, securityStatus, warFactionId);
                    ledger.Attackers.Add(key, attacker);
                }
                attacker.DamageDone += amount;
                attacker.LastHitOrder = Interlocked.Increment(ref _killmailDamageOrder);
            }
        }

        if (characterId is > 0 && (victimIsThisPilot || trackedNpcVictim) && sourceShipId != targetShipId)
        {
            var target = trackedNpc?.Profile;
            CollectProjectHit(new ShipDamageEvent(characterId.Value, solarSystemId, target?.ShipTypeId ?? pilot.TypeId,
                trackedNpcVictim ? 0 : pilot.CharacterId, target?.CorporationId ?? pilot.Session.GetInt("corpid") ?? 0,
                target?.AllianceId ?? pilot.Session.GetInt("allianceid") ?? 0, target?.FactionId ?? WarFactionOf(pilot.Session),
                amount, StartedMs: now, ShipId: targetShipId));
        }

        if (Interlocked.Increment(ref _killmailDamageCleanupCounter) % 256 == 0)
            CleanupKillmailDamage(now);
    }

    private static long WarFactionOf(ClientSession session) =>
        session.GetInt("warfactionid") ?? session.GetInt("warFactionID") ?? 0;

    public Func<long, CancellationToken, Task<IReadOnlyList<long>>>? ReadBountySharersAsync { get; set; }
    public Func<NpgsqlConnection, NpgsqlTransaction, ShipKillmailEvent, CancellationToken, Task<ShipKillmailEvent>>? ReservePlayerBountyAsync { get; set; }

    private async Task PublishShipKillmailAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ShipKillmailEvent loss,
        CancellationToken cancellationToken)
    {
        if (Events is not { } events)
            return;
        if (ReservePlayerBountyAsync is { } reserve)
            loss = await reserve(connection, transaction, loss, cancellationToken);
        await events.PublishOnceInTransactionAsync(connection, transaction, ShipKillmailEvent.Topic, loss,
            $"ship:{loss.ShipId}", cancellationToken);
    }

    private async Task<IReadOnlyList<long>> CaptureBountySharersAsync(long killerShipId, IReadOnlyList<ShipKillmailAttacker> attackers)
    {
        var final = attackers.Where(attacker => attacker.SourceShipId == killerShipId)
            .MaxBy(attacker => attacker.LastHitOrder);
        if (final?.CharacterId is not > 0 || Events is null)
            return [];
        var hunter = final.CharacterId.Value;
        return ReadBountySharersAsync is { } read ? await read(hunter, CancellationToken.None) : [hunter];
    }

    internal void ForgetKillmailDamage(long targetId) => _killmailDamage.TryRemove(targetId, out _);

    internal IReadOnlyList<ShipKillmailAttacker> TakeKillmailAttackers(
        long victimShipId, long killerShipId, out double damageTaken, out int solarSystemId, bool consume = true)
    {
        damageTaken = 0;
        solarSystemId = 0;
        var ledger = consume
            ? (_killmailDamage.TryRemove(victimShipId, out var removed) ? removed : null)
            : _killmailDamage.GetValueOrDefault(victimShipId);
        if (ledger is null)
            return DescribeFinalAttacker(killerShipId) is { } finalOnly ? [finalOnly] : [];

        List<ShipKillmailAttacker> attackers;
        lock (ledger)
        {
            var now = _nowUnixMs();
            if (now - ledger.LastUpdatedMs > KillmailDamageLedgerTtlMs)
                return DescribeFinalAttacker(killerShipId) is { } finalOnly ? [finalOnly] : [];
            solarSystemId = ledger.SolarSystemId;
            damageTaken = ledger.DamageTaken;
            attackers = ledger.Attackers.Values.Select(attacker => new ShipKillmailAttacker(
                    attacker.CharacterId, attacker.CorporationId, attacker.AllianceId, attacker.FactionId,
                    attacker.SourceShipId, attacker.ShipTypeId, attacker.WeaponTypeId,
                    attacker.DamageDone, attacker.SecurityStatus, attacker.LastHitOrder, attacker.WarFactionId))
                .ToList();
        }

        if (killerShipId > 0 && attackers.All(attacker => attacker.SourceShipId != killerShipId) &&
            DescribeFinalAttacker(killerShipId) is { } finalAttacker)
            attackers.Add(finalAttacker);
        return attackers.OrderByDescending(attacker => attacker.DamageDone)
            .ThenBy(attacker => attacker.LastHitOrder)
            .ToArray();
    }

    private ShipKillmailAttacker? DescribeFinalAttacker(long shipId)
    {
        if (shipId <= 0)
            return null;
        if (_npcShips.TryGetValue(shipId, out var npc) && npc.Profile is { } profile)
            return new ShipKillmailAttacker(null, profile.CorporationId, profile.AllianceId, profile.FactionId,
                shipId, profile.ShipTypeId, 0, 0, profile.SecurityStatus, long.MaxValue);
        if (_pilots.Values.FirstOrDefault(candidate => candidate.ShipId == shipId) is { } pilot)
            return new ShipKillmailAttacker(pilot.CharacterId, 0, 0, 0, shipId, pilot.TypeId, 0, 0, null, long.MaxValue,
                WarFactionOf(pilot.Session));
        return null;
    }

    private void CleanupKillmailDamage(long nowMs)
    {
        foreach (var (shipId, ledger) in _killmailDamage)
        {
            lock (ledger)
            {
                if (nowMs - ledger.LastUpdatedMs > KillmailDamageLedgerTtlMs)
                    _killmailDamage.TryRemove(new KeyValuePair<long, DamageLedger>(shipId, ledger));
            }
        }
        while (_killmailDamage.Count > KillmailDamageLedgerCapacity)
        {
            var oldest = _killmailDamage.OrderBy(pair => pair.Value.LastUpdatedMs).FirstOrDefault();
            if (oldest.Key <= 0 || !_killmailDamage.TryRemove(oldest))
                break;
        }
    }
}
