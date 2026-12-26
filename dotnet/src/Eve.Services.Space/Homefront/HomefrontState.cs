namespace Eve.Services.Space.Homefront;

/// <summary>The pilot whose fleet an operation belongs to: the first through its gate.</summary>
public sealed record HomefrontClaim(long CharacterId, long ClaimedAtMs);

/// <summary>What a pilot did in an operation. A pilot who did enough is paid when it is completed.</summary>
public sealed class HomefrontWork
{
    public double Damage { get; set; }
    public double Repair { get; set; }
    public double TargetDamage { get; set; }

    /// <summary>When the pilot had done enough, in the operation's time.</summary>
    public long? QualifiedAtMs { get; set; }
}

/// <summary>A place for one hostile: the ship that has it, or when the next one comes (in the operation's time).</summary>
public sealed class HomefrontShip
{
    public string Role { get; set; } = "";
    public long ShipId { get; set; }
    public string? Profile { get; set; }
    public Dictionary<long, double>? Hits { get; set; }
    public double Travelled { get; set; }
    public bool Attacked { get; set; }
    public Eve.Space.SimCondition Condition { get; set; } = Eve.Space.SimCondition.Full;
    public long ConditionAt { get; set; }
    public int ArrayIndex { get; set; }
    public long DueMs { get; set; }

    /// <summary>When the ship leaves by itself, in the operation's time (null: it stays).</summary>
    public long? LeavesMs { get; set; }
}

/// <summary>What was paid at the completion.</summary>
public sealed record HomefrontPayout(long Each, IReadOnlyList<long> Pilots);

public sealed class HomefrontArray
{
    public long ItemId { get; set; }
    public double Charge { get; set; } = 1;
}

public sealed class HomefrontNode
{
    public long ItemId { get; set; }
    public long UntilMs { get; set; }
    public bool Destroyed { get; set; }
}

public sealed record HomefrontCache(long ItemId, int TypeId, double[] Offset, IReadOnlyList<Eve.Ships.WreckContent> Loot)
{
    public bool Destroyed { get; set; }
    public Eve.Space.SimCondition Health { get; set; } = Eve.Space.SimCondition.Full;
    public long HealthAt { get; set; }
}

/// <summary>The state of one operation, kept as the data of its content instance.</summary>
public sealed class HomefrontState
{
    public long DungeonId { get; set; }
    public int SolarSystemId { get; set; }
    public double[] Origin { get; set; } = [0, 0, 0];

    /// <summary>The place of the operation in the population: when it ends another one of its dungeon takes it.</summary>
    public int Slot { get; set; }

    /// <summary>When the first pilot was in the operation room (null: nobody has come, and nothing runs).</summary>
    public long? StartedMs { get; set; }

    /// <summary>The operation's own time. It stands still while the host is down.</summary>
    public long ElapsedMs { get; set; }
    public long LastTickMs { get; set; }
    public long? EmptySinceMs { get; set; }
    public HomefrontClaim? Claim { get; set; }
    public List<HomefrontShip> Ships { get; set; } = [];
    public HashSet<long> ResearchWrecks { get; set; } = [];
    public int Salvaged { get; set; }
    public long NextArrivalMs { get; set; }
    public int CiviliansHarmed { get; set; }
    public int Escaped { get; set; }
    public int AttackerWaves { get; set; }
    public Dictionary<long, HomefrontWork> Work { get; set; } = [];

    public long TargetId { get; set; }
    public bool RestoringTarget { get; set; }
    public bool TargetDestroyed { get; set; }
    public Eve.Space.SimCondition Health { get; set; } = Eve.Space.SimCondition.Full;
    public long HealthAt { get; set; }
    public List<HomefrontNode> Nodes { get; set; } = [];
    public List<HomefrontArray> Arrays { get; set; } = [];
    public long DreadId { get; set; }
    public double Charge { get; set; }
    public long? SiegeUntilMs { get; set; }
    public int Shots { get; set; }

    public int Wave { get; set; }
    public string? Weather { get; set; }
    public List<HomefrontCache> Caches { get; set; } = [];
    public string Phase { get; set; } = "Default";
    public long PhaseEndMs { get; set; }
    public Dictionary<long, long> ArtifactRocks { get; set; } = [];
    public List<long> RockOrder { get; set; } = [];

    public int Rock { get; set; }
    public long RockId { get; set; }
    public long RockUnits { get; set; }

    /// <summary>The container the freight of a raid goes into, and how many pieces have come into it.</summary>
    public long ContainerId { get; set; }
    public long Delivered { get; set; }

    /// <summary>What came of it (null while it runs): <see cref="HomefrontRules.Done"/>, or why it failed.</summary>
    public string? Outcome { get; set; }
    public HomefrontPayout? Payout { get; set; }
}
