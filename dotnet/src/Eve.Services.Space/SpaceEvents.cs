using Eve.Npc;

namespace Eve.Services.Space;

/// <summary>An NPC the host spawned was destroyed (for the objectives of a mission, a kill record): who dealt the last blow, what the NPC was and where.</summary>
/// <param name="FinalBlowCharacterId">The character of the pilot whose ship took the last of the NPC's hull; 0 when nobody did (an NPC did, or something else).</param>
/// <param name="NpcTypeId">The type of the NPC's ship.</param>
/// <param name="Profile">What the NPC was authored as (<see cref="NpcProfile.Id"/> names it).</param>
/// <param name="SolarSystemId">The solar system it was destroyed in.</param>
/// <param name="ShipId">The id its ship had in the scene.</param>
public sealed record NpcKill(long FinalBlowCharacterId, int NpcTypeId, NpcProfile Profile, int SolarSystemId, long ShipId);

public sealed record ShipDamageEvent(long CharacterId, long SolarSystemId, int VictimTypeId, long VictimId,
    long CorporationId, long AllianceId, long FactionId, double Amount, int Method = 26, long? StartedMs = null, long ShipId = 0)
{
    public const string Topic = "ship.damage_applied";
}

/// <summary>What destroyed a pilot's ship, as far as the host can tell.</summary>
public enum ShipLossCause
{
    /// <summary>The pilot destroyed it itself (<c>/suicide</c>, the self-destruct of the client).</summary>
    SelfDestruct,

    /// <summary>The last blow was an NPC's.</summary>
    Npc,

    /// <summary>The last blow was another pilot's.</summary>
    Player,

    /// <summary>Nobody is known to have dealt it.</summary>
    Unknown,

    /// <summary>CONCORD enforced a criminal offense by destroying the ship.</summary>
    Concord,
}

/// <summary>A pilot's ship (not its capsule) was destroyed in space: whose it was, what it was and where (for an insurance payout, a kill record).</summary>
/// <param name="CharacterId">The pilot.</param>
/// <param name="ShipId">The ship's item id (the item is gone: what it held went into a wreck or was destroyed).</param>
/// <param name="ShipTypeId">The type of the ship.</param>
/// <param name="Cause">What destroyed it.</param>
/// <param name="SolarSystemId">The solar system it was destroyed in.</param>
/// <param name="KillerCharacterId">The character of the pilot who dealt the last blow (0 unless <see cref="Cause"/> is <see cref="ShipLossCause.Player"/>).</param>
/// <summary>An item included in a ship or capsule loss value, as it was: its type and quantity.</summary>
public sealed record ShipLossItem(int TypeId, long Quantity);

/// <param name="Contents">What the ship held when it was destroyed (its modules and cargo, destroyed or in the wreck); the loss value of the ship is its base price and these.</param>
public sealed record ShipLoss(long CharacterId, long ShipId, int ShipTypeId, ShipLossCause Cause, int SolarSystemId, long KillerCharacterId,
    IReadOnlyList<ShipLossItem>? Contents = null)
{
    public long OccurredAtFiletime { get; init; }
}

/// <summary>An attacker aggregated by ship and weapon for one player's destruction.</summary>
/// <param name="WarFactionId">The pilot's effective war faction from the damage-time session; null for old or non-pilot records.</param>
public sealed record ShipKillmailAttacker(
    long? CharacterId, long CorporationId, long AllianceId, long FactionId,
    long SourceShipId, int ShipTypeId, int WeaponTypeId, double DamageDone,
    double? SecurityStatus, long LastHitOrder, long? WarFactionId = null);

/// <summary>HP restored in one dungeon room, with the fleet at the time of the repair.</summary>
internal sealed record IncursionRepair(long InstanceId, long CharacterId, long FleetId, long TargetId, double Amount)
{
    public const string Topic = "space.dungeon.repaired";
}

/// <summary>A pilot on the grid of a destroyed NPC, as the pilot was then.</summary>
/// <param name="AidedCharacterId">Only present on older queued deaths. New repairs are recorded at the time of the effect.</param>
public sealed record NpcGridPilot(long CharacterId, bool Capsule, bool Cloaked, long AidedCharacterId);

/// <summary>A destroyed NPC with those who hurt it and those who were there.</summary>
public sealed record SettledNpcDeath(long ShipId, int SolarSystemId, long OccurredAtMs, bool HasKiller, IReadOnlyList<ShipKillmailAttacker> Attackers,
    IReadOnlyList<NpcGridPilot> OnGrid);

/// <summary>The durable input captured at a ship's destruction boundary.</summary>
/// <param name="VictimWarFactionId">The victim's effective war faction at destruction; null for an older event without this snapshot.</param>
public sealed record ShipKillmailEvent(
    long? CharacterId, long CorporationId, long AllianceId, long FactionId,
    long ShipId, int ShipTypeId, int SolarSystemId, long OccurredAtMs,
    double DamageTaken, long KillerShipId,
    IReadOnlyList<ShipKillmailAttacker> Attackers,
    IReadOnlyList<Eve.Ships.ShipDeathItem> Items,
    decimal? BountyClaimed = null,
    long? VictimWarFactionId = null,
    IReadOnlyList<long>? BountySharers = null,
    bool SelfDestructed = false)
{
    public const string Topic = "ship.killmail.created";
}

/// <summary>A pilot's capsule was destroyed in space: whose it was, where, who dealt the last blow and which implants were destroyed.</summary>
/// <param name="CharacterId">The pilot.</param>
/// <param name="CapsuleId">The capsule's item id (the item is gone).</param>
/// <param name="SolarSystemId">The solar system it was destroyed in.</param>
/// <param name="Cause">What destroyed it (<see cref="ShipLossCause.Player"/> when another pilot dealt the last blow).</param>
/// <param name="KillerCharacterId">The character of that pilot (0 unless <see cref="Cause"/> is <see cref="ShipLossCause.Player"/>).</param>
/// <param name="Contents">The implants destroyed with the capsule; non-destructible implants are not included.</param>
public sealed record PodLoss(long CharacterId, long CapsuleId, int SolarSystemId, ShipLossCause Cause, long KillerCharacterId,
    IReadOnlyList<ShipLossItem>? Contents = null)
{
    public long OccurredAtFiletime { get; init; }
}

/// <summary>
/// The topics a module of a ship announces its start and stop on, and the siege mode (a siege module's start and stop). Nothing subscribes yet; the names are
/// the contract for the subscribers that will (missions, crimewatch), so they are kept as they are.
/// </summary>
public static class ShipModeTopics
{
    public const string ModuleStarted = "ship.module.started";
    public const string ModuleStopped = "ship.module.stopped";
    public const string SiegeEntered = "ship.siege.entered";
    public const string SiegeLeft = "ship.siege.left";
}

/// <summary>A module of a pilot's ship started or stopped (the siege topics carry the same payload).</summary>
public sealed record ShipModeEvent(long CharacterId, long ShipId, long ModuleId, int ModuleTypeId, int SolarSystemId);
