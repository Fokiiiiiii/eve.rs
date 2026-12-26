using System.Collections.Concurrent;
using Eve.Marshal;
using Eve.Macho;
using Eve.Npc;
using Eve.Space;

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

    private void RecordKillmailDamage(SimNotify notify, Pilot pilot)
    {
        if (notify.Name != "OnDamageMessage" ||
            MarshalCodec.Decode(notify.Args.ToArray()) is not PyTuple { Items.Count: 1 } args ||
            args.Items[0] is not PyDict damage)
            return;

        static string? Text(PyValue value) => JsSemantics.StringValue(value);
        PyValue? Value(string name) => damage.Entries
            .Where(entry => Text(entry.Key) == name)
            .Select(entry => entry.Value)
            .FirstOrDefault();
        long Integer(string name) => Value(name) is { } value && JsSemantics.IsNumber(value)
            ? (long)JsSemantics.NumberValue(value)
            : Value(name) is PyLong integer ? integer.Value : 0;
        double Number(string name) => Value(name) is { } value && JsSemantics.IsNumber(value)
            ? JsSemantics.NumberValue(value)
            : 0;
        long OwnerId()
        {
            if (Value("owner") is not PyTuple { Items.Count: >= 2 } owner)
                return 0;
            return owner.Items[1] is PyInt number ? number.Value
                : owner.Items[1] is PyLong big ? big.Value
                : 0;
        }

        var attackType = Value("attackType") is { } attackTypeValue ? Text(attackTypeValue) : null;
        var targetShipId = Integer("target");
        var sourceShipId = Integer("source");
        var weaponTypeId = checked((int)Integer("weapon"));
        var amount = Number("damage");
        if (targetShipId <= 0 || !double.IsFinite(amount) || amount <= 0)
            return;

        // The victim receives incoming damage; the shooter supplies the record when the victim is an NPC.
        var victimIsThisPilot = targetShipId == pilot.ShipId;
        var trackedNpcVictim = _npcShips.TryGetValue(targetShipId, out var trackedNpc);
        if (!victimIsThisPilot && !trackedNpcVictim && attackType != "me")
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

        var ownerId = OwnerId();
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
            Announce(ShipDamageEvent.Topic, new ShipDamageEvent(characterId.Value, solarSystemId, target?.ShipTypeId ?? pilot.TypeId,
                trackedNpcVictim ? 0 : pilot.CharacterId, target?.CorporationId ?? pilot.Session.GetInt("corpid") ?? 0,
                target?.AllianceId ?? pilot.Session.GetInt("allianceid") ?? 0, target?.FactionId ?? WarFactionOf(pilot.Session), amount),
                targetShipId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        if (Interlocked.Increment(ref _killmailDamageCleanupCounter) % 256 == 0)
            CleanupKillmailDamage(now);
    }

    private static long WarFactionOf(ClientSession session) =>
        session.GetInt("warfactionid") ?? session.GetInt("warFactionID") ?? 0;

    public Func<long, CancellationToken, Task<IReadOnlyList<long>>>? ReadBountySharersAsync { get; set; }

    private async Task<IReadOnlyList<long>> CaptureBountySharersAsync(long killerShipId, IReadOnlyList<ShipKillmailAttacker> attackers)
    {
        var final = attackers.Where(attacker => attacker.SourceShipId == killerShipId)
            .MaxBy(attacker => attacker.LastHitOrder);
        if (final?.CharacterId is not > 0 || Events is null)
            return [];
        var hunter = final.CharacterId.Value;
        return ReadBountySharersAsync is { } read ? await read(hunter, CancellationToken.None) : [hunter];
    }

    internal IReadOnlyList<ShipKillmailAttacker> TakeKillmailAttackers(
        long victimShipId, long killerShipId, out double damageTaken, out int solarSystemId)
    {
        damageTaken = 0;
        solarSystemId = 0;
        if (!_killmailDamage.TryRemove(victimShipId, out var ledger))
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
