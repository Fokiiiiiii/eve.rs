using System.Text.Json;

namespace Eve.Modding;

/// <summary>
/// The events of the server a mod can rely on. The bus carries more topics than these; the others belong to one feature and may change without a new <see cref="ModApi.Version"/>.
/// </summary>
public static class GameTopics
{
    /// <summary>An NPC was destroyed: <see cref="NpcKilledEvent"/>.</summary>
    public const string NpcKilled = "npc.killed";

    /// <summary>A ship, a capsule or an NPC was destroyed and has a kill record: <see cref="ShipDestroyedEvent"/>. A pilot's loss has a <c>CharacterId</c>.</summary>
    public const string ShipDestroyed = "ship.killmail.created";

    /// <summary>A character accepted an agent's mission: <see cref="AgentMissionEvent"/>.</summary>
    public const string MissionAccepted = "agents.mission.accepted";

    /// <summary>A character completed an agent's mission: <see cref="AgentMissionEvent"/>.</summary>
    public const string MissionCompleted = "agents.mission.completed";

    /// <summary>An industry job was installed, became ready, or was delivered or cancelled: <see cref="IndustryJobEvent"/>.</summary>
    public const string IndustryJobChanged = "industry.job.changed";

    /// <summary>A structure entered another state or upkeep: <see cref="StructureStateEvent"/>.</summary>
    public const string StructureStateChanged = "structure.state_changed";

    /// <summary>A structure was hit: <see cref="StructureAttackedEvent"/>.</summary>
    public const string StructureAttacked = "structure.under_attack";

    /// <summary>A standing between two owners changed: <see cref="RelationEvent"/>.</summary>
    public const string StandingChanged = "relation.standing.changed";

    /// <summary>The security status of a character changed: <see cref="RelationEvent"/>; the subject is the character.</summary>
    public const string SecurityStatusChanged = "relation.security_status.changed";

    /// <summary>A war began or its terms changed: <see cref="RelationEvent"/>; the subject is the aggressor.</summary>
    public const string WarChanged = "relation.war.changed";

    /// <summary>A war ended: <see cref="RelationEvent"/>.</summary>
    public const string WarEnded = "relation.war.ended";

    /// <summary>
    /// The topic of the start or end of content (<see cref="IModContent"/>): <paramref name="outcome"/> is <c>started</c>, <c>completed</c>, <c>failed</c>, <c>expired</c> or
    /// <c>abandoned</c>. The payload is a <see cref="ContentEvent"/>.
    /// </summary>
    public static string Content(string kind, string outcome) => $"content.{kind}.{outcome}";
}

/// <param name="CharacterId">Who dealt the last blow; 0 when no pilot did.</param>
/// <param name="TypeId">The type of the NPC's ship.</param>
/// <param name="Profile">The name of the NPC's definition on the server.</param>
/// <param name="Site">The instance of the site the NPC belonged to, or null.</param>
/// <param name="Bounty">The bounty of the NPC in ISK; 0 when it has none.</param>
public sealed record NpcKilledEvent(long CharacterId, int TypeId, string Profile, int SolarSystemId, long ShipId, long? Site, decimal Bounty = 0);

/// <param name="CharacterId">The pilot who lost the ship; null for an NPC.</param>
public sealed record ShipDestroyedEvent(long? CharacterId, long CorporationId, long AllianceId, long FactionId, long ShipId, int ShipTypeId, int SolarSystemId, long OccurredAtMs,
    double DamageTaken, long KillerShipId, IReadOnlyList<ShipAttacker> Attackers, bool SelfDestructed = false)
{
    /// <summary>The attacker who dealt the last blow, or null.</summary>
    public ShipAttacker? FinalBlow => Attackers.Where(attacker => attacker.SourceShipId == KillerShipId).MaxBy(attacker => attacker.LastHitOrder);
}

/// <param name="CharacterId">The attacking pilot; null for an NPC.</param>
public sealed record ShipAttacker(long? CharacterId, long CorporationId, long AllianceId, long FactionId, long SourceShipId, int ShipTypeId, int WeaponTypeId, double DamageDone, long LastHitOrder);

public sealed record AgentMissionEvent(long CharacterId, long AgentId, long MissionId);

/// <param name="Status">The client's job status: 1 installed, 2 paused, 3 ready, 101 delivered, 102 cancelled, 103 reverted.</param>
public sealed record IndustryJobEvent(long JobId, long OwnerId, long BlueprintId, long InstallerId, int Status, long SuccessfulRuns);

/// <param name="Removal"><c>unanchored</c> or <c>destroyed</c> when the structure is gone, else null.</param>
public sealed record StructureStateEvent(long StructureId, int SolarSystemId, int State, int Upkeep, int PreviousState, int PreviousUpkeep, string? Removal);

public sealed record StructureAttackedEvent(long StructureId, int SolarSystemId, int TypeId, long OwnerCorporationId, int State);

public sealed record RelationEvent(string Kind, long Subject, long Object, double? OldValue, double? NewValue, string? Reason);

/// <param name="Definition">The id of the <see cref="Eve.Content.ContentDefinition"/>.</param>
/// <param name="Data">What was given to <c>IModContent.StartAsync</c>.</param>
public sealed record ContentEvent(long InstanceId, string Kind, string Definition, long Owner, string? Reason, JsonElement Data);
