namespace Eve.Host.MercenaryDens;

/// <summary>The states of an orbital that is reinforced once, when its shield is first empty (the client's <c>orbitalSkyhook/const.py</c>). 0 is not yet online.</summary>
public static class OrbitalState
{
    public const int Offline = 0;
    public const int ShieldVulnerable = 210;
    public const int ArmorReinforce = 211;
    public const int ArmorVulnerable = 212;
    public const int HullVulnerable = 214;
}

/// <summary>What is left of an orbital's layers, each from 0 to 1.</summary>
public readonly record struct OrbitalLayers(double Shield, double Armor, double Hull);

/// <summary>An orbital skyhook a corporation deployed at a planet.</summary>
public sealed record Skyhook(
    long ItemId, int SolarSystemId, long PlanetId, int PlanetTypeId, long CorporationId, long AllianceId, double[] Position, double Radius, long OnlineAtMs, long Workforce) : IDeployedOrbital
{
    public int State { get; init; }
    public long TimerStartMs { get; init; }
    public long TimerEndMs { get; init; }

    /// <summary>The last time it was shot, or its reinforcement ended: it repairs itself a while after that.</summary>
    public long QuietSinceMs { get; init; }

    /// <summary>The state whose attack the owner was told of: one notice for each layer.</summary>
    public int AttackToldState { get; init; }

    public Eve.Space.SimStructureCheckpoint? DamageCheckpoint { get; init; }
    public SkyhookReagentStock? ReagentStock { get; init; }
    public SkyhookSilo? Silo { get; init; }
    public bool? ProductionPaused { get; init; }
    public Eve.Services.Planets.OrbitalSettings? Settings { get; init; }

    public bool Online => State != OrbitalState.Offline;
    public bool Producing => Online && ProductionPaused != true;
}

/// <summary>
/// The rules of a skyhook (EveJS <c>planetOrbitalReinforcement.js</c>, <c>planetOrbitalState.js</c>): online half an hour after it is deployed; when its shield is empty its armor is
/// reinforced for 36 hours and until the owner's hour of the day; it repairs itself after 15 minutes in which nobody shot it.
/// </summary>
public static class SkyhookRules
{
    public const int TypeId = Eve.Planets.Customs.SkyhookTypeId, GroupId = 4736, WreckTypeId = 83844;
    public const long ReinforceMs = 129_600_000;
    public const int DefaultExitHour = 12;
    public const long RepairMs = 900_000;
    private const long HourMs = 3_600_000, DayMs = 24 * HourMs;

    /// <summary>The first time after the reinforcement that is within an hour of the owner's hour (UTC); <paramref name="roll"/> is from 0 to 1.</summary>
    public static long ExitAt(long nowMs, int exitHour, double roll)
    {
        var earliest = nowMs + ReinforceMs;
        var candidate = earliest / DayMs * DayMs + Math.Clamp(exitHour, 0, 23) * HourMs + (long)Math.Round((roll * 2 - 1) * HourMs);
        while (candidate < earliest)
            candidate += DayMs;
        return candidate;
    }

    /// <summary>The skyhook after a hit; <paramref name="emptied"/> is the layer the hit emptied (1 shield, 2 armor, 0 none).</summary>
    public static Skyhook Hit(Skyhook hook, int emptied, long nowMs, int exitHour, double roll) => (hook.State, emptied) switch
    {
        (OrbitalState.ShieldVulnerable, 1) => hook with
        {
            State = OrbitalState.ArmorReinforce, TimerStartMs = nowMs, TimerEndMs = ExitAt(nowMs, exitHour, roll), QuietSinceMs = nowMs,
            DamageCheckpoint = null,
        },
        (OrbitalState.ArmorVulnerable, 2) => hook with { State = OrbitalState.HullVulnerable, QuietSinceMs = nowMs, DamageCheckpoint = null },
        (OrbitalState.ShieldVulnerable or OrbitalState.ArmorVulnerable or OrbitalState.HullVulnerable, _) => hook with { QuietSinceMs = nowMs },
        _ => hook,
    };

    /// <summary>The skyhook as it is at a time: online, out of its reinforcement, or repaired. The same object when nothing is due.</summary>
    public static Skyhook Advance(Skyhook hook, long nowMs)
    {
        if (hook.State == OrbitalState.Offline)
            return hook.OnlineAtMs <= nowMs ? hook with { State = OrbitalState.ShieldVulnerable, DamageCheckpoint = null } : hook;
        if (hook.State == OrbitalState.ArmorReinforce && hook.TimerEndMs <= nowMs)
            hook = hook with { State = OrbitalState.ArmorVulnerable, QuietSinceMs = hook.TimerEndMs, TimerStartMs = 0, TimerEndMs = 0, DamageCheckpoint = null };
        return hook.State is OrbitalState.ArmorVulnerable or OrbitalState.HullVulnerable && hook.QuietSinceMs + RepairMs <= nowMs
            ? hook with { State = OrbitalState.ShieldVulnerable, AttackToldState = 0, DamageCheckpoint = null }
            : hook;
    }
}

/// <summary>An operation of a den: a site its owner can start and clear.</summary>
public sealed record DenActivity(Guid Id, int DungeonId, long ExpiresMs, bool Started = false);

/// <summary>A mercenary den a character deployed at a skyhook.</summary>
public sealed record MercenaryDen(
    long ItemId, int TypeId, int SolarSystemId, long PlanetId, int PlanetTypeId, long SkyhookId, long CharacterId, long CorporationId, long AllianceId, double[] Position,
    long ActivateAtMs, long PlanetWorkforce, long NextActivitiesMs) : IDeployedOrbital
{
    public bool Active { get; init; }
    public int State { get; init; } = OrbitalState.ShieldVulnerable;
    public long TimerStartMs { get; init; }
    public long TimerEndMs { get; init; }
    public double Shield { get; init; } = 1;
    public long ShieldAtMs { get; init; }
    public long AttackToldMs { get; init; }
    public int Development { get; init; }
    public int Anarchy { get; init; }

    /// <summary>When the two levels were reached; since then they grow, unless the growth is paused.</summary>
    public long DevelopmentAtMs { get; init; }
    public long AnarchyAtMs { get; init; }
    public bool Paused { get; init; } = true;
    public long PausedAtMs { get; init; }
    public long Infomorphs { get; init; }
    public long InfomorphTickMs { get; init; }
    public DenActivity[] Activities { get; init; } = [];
}

/// <summary>A stage of a den's development or anarchy: the levels from <see cref="Lower"/> to <see cref="Upper"/>.</summary>
public readonly record struct DenStage(int Stage, int Lower, int Upper);

/// <summary>An operation as the client and the den know it: its dungeon and what clearing it does.</summary>
public sealed record DenOperation(int DungeonId, int DevelopmentImpact, int AnarchyImpact, int InfomorphBonus);

/// <summary>The rules of a mercenary den (EveJS <c>mercenaryDenState.js</c>, <c>mercenaryDenRuntime.js</c>).</summary>
public static class MercenaryDenRules
{
    public const int GroupId = 4810, SkillTypeId = 85233, WreckTypeId = 86175, InfomorphTypeId = 85746, TemperatePlanetTypeId = 11;
    public const int MaximumDens = 5;
    public const double SkyhookRangeMeters = 10_000, DropDistanceMeters = 1_250, DenSpacingMeters = 1_000_000, TowerSpacingMeters = 100_000, ExtractionRangeMeters = 3_000;
    public const long ActivationMs = 600_000, ReinforceMs = 86_400_000, ReinforceJitterMs = 21_600_000, AttackNoticeMs = 60_000;
    public const double AttackNoticeShield = 0.95, ExtractionShield = 0.5, RepairedShield = 0.999;
    public const int MaximumLevel = 100, LevelSeconds = 17_280, InfomorphTickSeconds = 3_600, InfomorphCapacity = 30_000;
    public const int ActivityCapacity = 3;
    public const long ActivityMs = 2 * 3_600_000L, ActivityStepMs = 15 * 60_000L, ActivitiesEveryMs = 6 * 3_600_000L;

    public static readonly IReadOnlyList<DenStage> Stages = [new(1, 0, 19), new(2, 20, 39), new(3, 40, 69), new(4, 70, 99), new(5, 100, 100)];

    public static int StageOf(int level) => Stages.Last(stage => level >= stage.Lower).Stage;

    /// <summary>The workforce of the planet the den takes from its skyhook at a stage of its anarchy.</summary>
    public static long WorkforceTaken(long planetWorkforce, int anarchyStage) =>
        (long)Math.Round(planetWorkforce * (anarchyStage switch { 3 => 0.1, 4 => 0.2, 5 => 0.4, _ => 0d }));

    internal static long WorkforceTaken(MercenaryDen den) =>
        den.Active ? WorkforceTaken(den.PlanetWorkforce, StageOf(den.Anarchy)) : 0;

    internal static IReadOnlyDictionary<long, long> WorkforceBySkyhook(IEnumerable<MercenaryDen> dens, long systemId, long nowMs) =>
        dens.Where(den => den.SolarSystemId == systemId && (den.Active || den.ActivateAtMs <= nowMs))
            .GroupBy(den => den.SkyhookId)
            .ToDictionary(group => group.Key, group => group.Sum(den => WorkforceAt(den, nowMs)));

    internal static long WorkforceAt(MercenaryDen den, long nowMs)
    {
        if (!den.Active && den.ActivateAtMs > nowMs)
            return 0;
        var (level, at, resume) = WorkforceGrowth(den);
        var anarchy = resume > nowMs ? level : Grow(level, at, false, nowMs).Level;
        return WorkforceTaken(den.PlanetWorkforce, StageOf(anarchy));
    }

    internal static IEnumerable<long> WorkforceChanges(MercenaryDen den, long afterMs, long throughMs)
    {
        var (level, started, resume) = WorkforceGrowth(den);
        if (resume > throughMs || den.PlanetWorkforce <= 0)
            yield break;
        foreach (var stage in Stages)
        {
            if (stage.Stage < 3 || stage.Lower <= level)
                continue;
            var at = Math.Max(resume, started + (stage.Lower - level) * LevelSeconds * 1000L);
            if (at > afterMs && at <= throughMs)
                yield return at;
        }
    }

    private static (int Level, long StartedMs, long ResumeMs) WorkforceGrowth(MercenaryDen den)
    {
        var started = den.Active ? den.AnarchyAtMs : den.ActivateAtMs;
        var paused = den.Active && den.Paused || den.State == OrbitalState.ArmorReinforce;
        if (!paused)
            return (den.Anarchy, started, 0);
        if (den.State != OrbitalState.ArmorReinforce || den.TimerEndMs <= 0)
            return (den.Anarchy, started, long.MaxValue);
        var resume = Math.Max(den.ActivateAtMs, den.TimerEndMs);
        return (den.Anarchy, started + Math.Max(0, resume - den.PausedAtMs), resume);
    }

    /// <summary>The fewest and the most infomorphs an hour gives at a stage of the development.</summary>
    public static (int Lower, int Upper) InfomorphBand(int developmentStage)
    {
        var bonus = 1 + (Math.Clamp(developmentStage, 1, 5) - 1) * 0.05;
        return ((int)Math.Round(65 * bonus), (int)Math.Round(100 * bonus));
    }

    private static (int Level, long AtMs) Grow(int level, long atMs, bool paused, long nowMs)
    {
        if (paused || nowMs <= atMs)
            return (level, atMs);
        var units = (nowMs - atMs) / (LevelSeconds * 1000L);
        return level + units >= MaximumLevel ? (MaximumLevel, nowMs) : ((int)(level + units), atMs + units * LevelSeconds * 1000L);
    }

    /// <summary>What an hour gives: drawn from the den and the hour, so the same hour always gives the same.</summary>
    private static int Drawn(long denId, long tickMs, int stage)
    {
        var (lower, upper) = InfomorphBand(stage);
        return lower + (int)(new Random(HashCode(denId, tickMs)).NextDouble() * (upper - lower + 1));
    }

    private static int HashCode(long denId, long tickMs) => unchecked((int)(denId * 397 ^ tickMs ^ tickMs >> 32));

    /// <summary>The shield at a time, from what it was when it was last known: it recharges as every shield does.</summary>
    public static double ShieldAt(MercenaryDen den, double rechargeMs, long nowMs)
    {
        if (den.State == OrbitalState.ArmorReinforce)
            return 0;
        if (rechargeMs <= 0 || nowMs <= den.ShieldAtMs)
            return den.Shield;
        var root = 1 + (Math.Sqrt(Math.Clamp(den.Shield, 0, 1)) - 1) * Math.Exp(-5 * (nowMs - den.ShieldAtMs) / rechargeMs);
        return root * root;
    }

    /// <summary>
    /// The den as it is at a time: activated, out of its reinforcement, its levels and infomorphs grown, its old operations gone and new ones made. The same object when nothing is due.
    /// </summary>
    public static MercenaryDen Advance(MercenaryDen den, long nowMs, IReadOnlyList<DenOperation> operations)
    {
        if (!den.Active)
        {
            if (den.ActivateAtMs > nowMs)
                return den;
            den = den with { Active = true, Paused = den.State == OrbitalState.ArmorReinforce, DevelopmentAtMs = den.ActivateAtMs, AnarchyAtMs = den.ActivateAtMs, InfomorphTickMs = den.ActivateAtMs };
        }
        if (den.State == OrbitalState.ArmorReinforce && den.TimerEndMs <= nowMs)
        {
            den = Resume(den with { State = OrbitalState.ArmorVulnerable, Shield = 0, ShieldAtMs = den.TimerEndMs, TimerStartMs = 0, TimerEndMs = 0 }, den.TimerEndMs);
        }
        // the infomorphs of each hour are drawn at the stage the development had then
        var tickMs = InfomorphTickSeconds * 1000L;
        if (den.InfomorphTickMs + tickMs <= nowMs)
        {
            var (tick, count) = (den.InfomorphTickMs, den.Infomorphs);
            for (; tick + tickMs <= nowMs && count < InfomorphCapacity; tick += tickMs)
                count += Drawn(den.ItemId, tick + tickMs, StageOf(Grow(den.Development, den.DevelopmentAtMs, den.Paused, tick + tickMs).Level));
            tick += (nowMs - tick) / tickMs * tickMs;
            den = den with { Infomorphs = Math.Min(count, InfomorphCapacity), InfomorphTickMs = tick };
        }
        var development = Grow(den.Development, den.DevelopmentAtMs, den.Paused, nowMs);
        var anarchy = Grow(den.Anarchy, den.AnarchyAtMs, den.Paused, nowMs);
        if (development.Level != den.Development || anarchy.Level != den.Anarchy)
            den = den with { Development = development.Level, DevelopmentAtMs = development.AtMs, Anarchy = anarchy.Level, AnarchyAtMs = anarchy.AtMs };

        if (den.Activities.Any(activity => activity.ExpiresMs <= nowMs))
            den = den with { Activities = [.. den.Activities.Where(activity => activity.ExpiresMs > nowMs)] };
        if (den.NextActivitiesMs <= nowMs)
        {
            den = den with
            {
                NextActivitiesMs = den.NextActivitiesMs + ((nowMs - den.NextActivitiesMs) / ActivitiesEveryMs + 1) * ActivitiesEveryMs,
                Activities = den.Activities.Length > 0
                    ? den.Activities
                    : [.. operations.Take(ActivityCapacity).Select((operation, index) => new DenActivity(Guid.NewGuid(), operation.DungeonId, nowMs + ActivityMs + index * ActivityStepMs))],
            };
        }
        return den;
    }

    private static MercenaryDen Pause(MercenaryDen den, long nowMs)
    {
        var development = Grow(den.Development, den.DevelopmentAtMs, den.Paused, nowMs);
        var anarchy = Grow(den.Anarchy, den.AnarchyAtMs, den.Paused, nowMs);
        return den with
        {
            Development = development.Level, DevelopmentAtMs = development.AtMs, Anarchy = anarchy.Level, AnarchyAtMs = anarchy.AtMs, Paused = true, PausedAtMs = nowMs,
        };
    }

    private static MercenaryDen Resume(MercenaryDen den, long nowMs) => !den.Active ? den : den with
    {
        // what had grown towards the next level when it was paused still counts
        Paused = false,
        DevelopmentAtMs = den.DevelopmentAtMs + Math.Max(0, nowMs - den.PausedAtMs),
        AnarchyAtMs = den.AnarchyAtMs + Math.Max(0, nowMs - den.PausedAtMs),
        PausedAtMs = 0,
    };

    /// <summary>A den whose shield is whole again starts over: it is reinforced once more before it can be destroyed.</summary>
    public static MercenaryDen Recover(MercenaryDen den, double rechargeMs, long nowMs) =>
        den.State == OrbitalState.ArmorVulnerable && ShieldAt(den, rechargeMs, nowMs) >= RepairedShield
            ? den with { State = OrbitalState.ShieldVulnerable, Shield = 1, ShieldAtMs = nowMs }
            : den;

    /// <summary>The den after a hit; <paramref name="shieldEmptied"/>: the hit took the last of its shield. <paramref name="roll"/> is from 0 to 1.</summary>
    public static MercenaryDen Hit(MercenaryDen den, bool shieldEmptied, double shieldLeft, double rechargeMs, long nowMs, double roll)
    {
        den = Recover(den, rechargeMs, nowMs);
        if (den.State == OrbitalState.ShieldVulnerable && shieldEmptied)
        {
            return Pause(den, nowMs) with
            {
                State = OrbitalState.ArmorReinforce, Shield = 0, ShieldAtMs = nowMs, TimerStartMs = nowMs,
                TimerEndMs = nowMs + ReinforceMs + (long)Math.Round((roll * 2 - 1) * ReinforceJitterMs),
            };
        }
        return den.State == OrbitalState.ArmorReinforce ? den : den with { Shield = shieldEmptied ? 0 : Math.Clamp(shieldLeft, 0, 1), ShieldAtMs = nowMs };
    }

    /// <summary>The den after one of its operations is cleared, and what that changed; null when it has no such operation running.</summary>
    public static (MercenaryDen Den, DenOperation Applied)? Complete(MercenaryDen den, Guid activityId, long nowMs, IReadOnlyList<DenOperation> operations)
    {
        if (den.Activities.FirstOrDefault(activity => activity.Id == activityId) is not { Started: true } done || done.ExpiresMs <= nowMs
            || operations.FirstOrDefault(operation => operation.DungeonId == done.DungeonId) is not { } operation)
            return null;
        den = Advance(den, nowMs, operations);
        var development = Math.Clamp(den.Development + operation.DevelopmentImpact, 0, MaximumLevel);
        var anarchy = Math.Clamp(den.Anarchy + operation.AnarchyImpact, 0, MaximumLevel);
        var bonus = den.Development == MaximumLevel ? (int)Math.Min(InfomorphCapacity - den.Infomorphs, operation.InfomorphBonus) : 0;
        var after = den with
        {
            Development = development, Anarchy = anarchy, Infomorphs = den.Infomorphs + bonus, Activities = [.. den.Activities.Where(activity => activity.Id != activityId)],
        };
        return (after, new DenOperation(operation.DungeonId, development - den.Development, anarchy - den.Anarchy, bonus));
    }
}
