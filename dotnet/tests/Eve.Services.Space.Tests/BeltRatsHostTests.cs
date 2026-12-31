using Eve.Marshal;
using Eve.Npc;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>A pilot's warp ends at a belt: the director rolls and the rats of the belt come into space around it (<c>maybeSpawnAsteroidBeltRatsForArrival</c> of the reference).</summary>
public class BeltRatsHostTests
{
    private const long Belt = 40_009_256;
    private const int GuristasNullSecSystem = 30_001_261;
    private static readonly double[] BeltPosition = [3_000_000, -40_000, 12_000_000];

    private static readonly BeltRatConfig Always = BeltRatConfig.Reference with { ChanceHighSec = 1, ChanceLowSec = 1, ChanceNullSec = 1, SpecialsEnabled = false };

    private static async Task<(Rig Rig, ClientSession Session)> InSpaceAsync(BeltRatConfig? rats, NpcAuthority? authority = null)
    {
        var rig = await Rig.CreateAsync(beltRats: rats, npcAuthority: authority);
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new Eve.Marshal.PyLong(session.GetInt("shipid")!.Value), Eve.Marshal.PyBool.False);
        return (rig, session);
    }

    private static double Distance(IReadOnlyList<double> a, IReadOnlyList<double> b) => Math.Sqrt(a.Zip(b, (x, y) => (x - y) * (x - y)).Sum());

    private static async Task JumpToGuristasNullSecAsync(Rig rig, ClientSession session)
    {
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, 1, GuristasNullSecSystem, 2));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid2") == GuristasNullSecSystem);
    }

    [PgFact]
    public async Task A_guristas_commander_arrival_uses_its_special_pool_and_spawns_even_when_the_ordinary_roll_is_zero()
    {
        var source = NpcAuthority.Load();
        var standard = Assert.IsType<NpcProfile>(source.Profile("parity_guristas_missile_frigate"));
        var commander = Assert.IsType<NpcProfile>(source.Profile("parity_dread_guristas_assassin"));
        var pools = source.Pools.Where(pool => !pool.Derived && pool.Id is not ("guristas" or "guristas_deadspace")).ToList();
        pools.Add(new NpcPool("guristas", "Guristas Standard Hostiles", [], "npc", [new NpcPoolEntry(standard.Id, 1)]));
        pools.Add(new NpcPool("guristas_deadspace", "Guristas Commander Hostiles", ["dread guristas"], "npc", [new NpcPoolEntry(commander.Id, 1)]));
        var authority = new NpcAuthority(source.Profiles, [], pools).WithPirateRegions([new KeyValuePair<int, string>(10000015, "guristas")]);
        var config = BeltRatConfig.Reference with
        {
            ChanceHighSec = 0,
            ChanceLowSec = 0,
            ChanceNullSec = 0,
            RollCooldownMs = 0,
            RespawnCooldownMs = 0,
            HaulerChance = 0,
            CommanderChance = 1,
            OfficerChance = 0,
            CapitalChance = 0,
        };
        var (rig, session) = await InSpaceAsync(config, authority);
        await using var _ = rig;
        await JumpToGuristasNullSecAsync(rig, session);

        rig.Sim.Say(new SimArrived((ulong)session.SessionId, Belt, BeltPosition));
        await Rig.UntilAsync(() => rig.Log.Any(line => line.Contains(" commander rats", StringComparison.Ordinal)));

        Assert.Equal(commander.ShipTypeId, Assert.Single(rig.Sim.Heard.OfType<SimSpawn>()).Ship.TypeId);
    }

    [PgFact]
    public async Task A_capital_belt_spawn_uses_its_SDE_hull_weapon_and_the_solar_system_limit_blocks_a_second_belt()
    {
        var config = BeltRatConfig.Reference with
        {
            ChanceHighSec = 0,
            ChanceLowSec = 0,
            ChanceNullSec = 0,
            RollCooldownMs = 0,
            RespawnCooldownMs = 0,
            HaulerChance = 0,
            CommanderChance = 0,
            OfficerChance = 0,
            CapitalChance = 1,
        };
        var (rig, session) = await InSpaceAsync(config);
        await using var _ = rig;
        await JumpToGuristasNullSecAsync(rig, session);

        var authority = NpcAuthority.Load();
        var expectedDreadTypes = authority.Pool("capital_npc_guristas")!.Entries
            .Select(entry => authority.Profile(entry.ProfileId)!)
            .Where(profile => profile.CapitalClassId == "dreadnought")
            .Select(profile => profile.ShipTypeId)
            .ToHashSet();
        rig.Sim.Say(new SimArrived((ulong)session.SessionId, Belt, BeltPosition));
        await Rig.UntilAsync(() => rig.Log.Any(line => line.Contains(" capital rats", StringComparison.Ordinal)));

        var spawn = Assert.Single(rig.Sim.Heard.OfType<SimSpawn>());
        Assert.Contains(spawn.Ship.TypeId, expectedDreadTypes);
        Assert.NotEmpty(spawn.Identity.Weapons);

        var second = await rig.Space.BeltArrivalAsync((ulong)session.SessionId, Belt + 1, BeltPosition);

        Assert.Equal(BeltOutcome.CapitalSystemLimit, second!.Outcome);
        Assert.Single(rig.Sim.Heard.OfType<SimSpawn>());
    }

    [PgFact]
    public async Task An_arrival_that_rolls_a_group_brings_it_into_space_around_the_belt_not_around_the_ship()
    {
        var (rig, session) = await InSpaceAsync(Always);
        await using var _ = rig;

        var decision = await rig.Space.BeltArrivalAsync((ulong)session.SessionId, Belt, BeltPosition);

        Assert.Equal(BeltOutcome.Spawn, decision!.Outcome);
        var plan = decision.Plan!;
        var spawns = rig.Sim.Heard.OfType<SimSpawn>().ToList();
        Assert.Equal(plan.Profiles.Count, spawns.Count);
        Assert.All(spawns, spawn =>
        {
            Assert.Equal(0, spawn.AnchorShipId);
            Assert.Equal("belt rat", spawn.Behavior);
            Assert.Equal(0, spawn.Ship.CharacterId);
            // 30 km from the belt, plus or minus 8 km, plus 1.25 km for each one before it (at most 12 km)
            var away = Distance(spawn.Position, BeltPosition);
            Assert.InRange(away, 22_000 - 1, 30_000 + 8_000 + 12_000 + 1);
        });
        Assert.Equal(plan.Profiles.Select(p => p.ShipTypeId).Order(), spawns.Select(s => s.Ship.TypeId).Order());
        Assert.Equal(plan.Profiles.Count, spawns.Select(s => s.Ship.ShipId).Distinct().Count());
    }

    [PgFact]
    public async Task A_belt_that_has_its_group_is_not_given_another_and_one_whose_scene_was_made_anew_is()
    {
        // no cooldowns, so that only a group that is there can keep another from coming
        var (rig, session) = await InSpaceAsync(Always with { RollCooldownMs = 0, RespawnCooldownMs = 0 });
        await using var _ = rig;
        var id = (ulong)session.SessionId;

        Assert.Equal(BeltOutcome.Spawn, (await rig.Space.BeltArrivalAsync(id, Belt, BeltPosition))!.Outcome);
        var first = rig.Sim.Heard.OfType<SimSpawn>().Count();
        Assert.Equal(BeltOutcome.ActiveGroupPresent, (await rig.Space.BeltArrivalAsync(id, Belt, BeltPosition))!.Outcome);
        Assert.Equal(first, rig.Sim.Heard.OfType<SimSpawn>().Count());
        // another belt has none
        Assert.Equal(BeltOutcome.Spawn, (await rig.Space.BeltArrivalAsync(id, Belt + 1, BeltPosition))!.Outcome);

        // the pilot docks and undocks again: the scene of the system is made anew, and the rats of the old one are not in it
        rig.Sim.Say(new SimDocked(id, Rig.Station, SimCondition.Full));
        await Rig.UntilAsync(() => session.GetInt("stationid") == Rig.Station);
        // the last pilot left: the simulation discards the scene and reports each tracked ship gone
        foreach (var spawn in rig.Sim.Heard.OfType<SimSpawn>().ToList())
            rig.Sim.Say(new SimDamageableEntityRemoved(spawn.Scene.LocationId, spawn.Ship.ShipId));
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new Eve.Marshal.PyLong(session.GetInt("shipid")!.Value), Eve.Marshal.PyBool.False);
        Assert.Equal(BeltOutcome.Spawn, (await rig.Space.BeltArrivalAsync(id, Belt, BeltPosition))!.Outcome);
    }

    [PgFact]
    public async Task The_rats_of_a_belt_that_were_killed_leave_it_free_for_the_respawn_cooldown_to_decide()
    {
        var (rig, session) = await InSpaceAsync(Always with { RollCooldownMs = 0 });
        await using var _ = rig;
        var id = (ulong)session.SessionId;

        await rig.Space.BeltArrivalAsync(id, Belt, BeltPosition);
        var rats = rig.Sim.Heard.OfType<SimSpawn>().ToList();
        foreach (var rat in rats)
        {
            rig.Sim.Say(new SimDestroyed(0, rat.Ship.ShipId, 0, [0, 0, 0], [1, 0, 0], 40, 0));
        }
        // a rat that is destroyed is off the host's books as the simulation says so: the belt has no group, and only the cooldown of the last one is left
        var again = await rig.Space.BeltArrivalAsync(id, Belt, BeltPosition);
        Assert.Equal(BeltOutcome.RespawnCooldown, again!.Outcome);
        rig.Now += 1_200_001;
        Assert.Equal(BeltOutcome.Spawn, (await rig.Space.BeltArrivalAsync(id, Belt, BeltPosition))!.Outcome);
    }

    [PgFact]
    public async Task A_roll_that_misses_a_switched_off_director_and_a_pilot_who_is_not_in_space_bring_nothing()
    {
        var (rig, session) = await InSpaceAsync(Always with { ChanceHighSec = 0, ChanceLowSec = 0, ChanceNullSec = 0 });
        await using var _ = rig;
        Assert.Equal(BeltOutcome.ChanceMiss, (await rig.Space.BeltArrivalAsync((ulong)session.SessionId, Belt, BeltPosition))!.Outcome);
        Assert.Null(await rig.Space.BeltArrivalAsync(42, Belt, BeltPosition));
        Assert.Empty(rig.Sim.Heard.OfType<SimSpawn>());

        var (off, offSession) = await InSpaceAsync(Always with { Enabled = false });
        await using var _off = off;
        Assert.Equal(BeltOutcome.Disabled, (await off.Space.BeltArrivalAsync((ulong)offSession.SessionId, Belt, BeltPosition))!.Outcome);

        var (none, noneSession) = await InSpaceAsync(null);
        await using var _none = none;
        Assert.Null(await none.Space.BeltArrivalAsync((ulong)noneSession.SessionId, Belt, BeltPosition));
        Assert.Empty(off.Sim.Heard.OfType<SimSpawn>().Concat(none.Sim.Heard.OfType<SimSpawn>()));
    }

    [PgFact]
    public async Task A_scene_unavailable_belt_spawn_is_reported_without_log_spam()
    {
        var (rig, session) = await InSpaceAsync(Always);
        await using var _ = rig;
        rig.Sim.SpawnAnswer = new SimSpawnReply(0, null, "NO_SCENE 30000142:0:0");

        var decision = await rig.Space.BeltArrivalAsync((ulong)session.SessionId, Belt, BeltPosition);

        Assert.Equal(BeltOutcome.SpawnFailed, decision!.Outcome);
        Assert.Single(rig.Sim.Heard.OfType<SimSpawn>());
        Assert.DoesNotContain(rig.Log, line => line.Contains("NO_SCENE", StringComparison.Ordinal));
    }

    [PgFact]
    public async Task What_the_simulation_says_of_an_arrival_is_dealt_with()
    {
        var (rig, session) = await InSpaceAsync(Always);
        await using var _ = rig;

        rig.Sim.Say(new SimArrived((ulong)session.SessionId, Belt, BeltPosition));

        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimSpawn>().Any());
        Assert.All(rig.Sim.Heard.OfType<SimSpawn>(), spawn => Assert.Equal("belt rat", spawn.Behavior));
        // an arrival of a session that is not in space is no one's
        rig.Sim.Say(new SimArrived(99, Belt + 5, BeltPosition));
        await Task.Delay(50);
        Assert.DoesNotContain(rig.Log, line => line.Contains("could not be dealt with"));
    }

    [PgFact]
    public async Task An_occupied_belt_is_rolled_again_while_the_same_pilot_stays_in_space()
    {
        var (rig, session) = await InSpaceAsync(Always);
        await using var _ = rig;
        var id = (ulong)session.SessionId;
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var ship = session.GetInt("shipid")!.Value;
        SimServiceNotify Occupied(int location, long shipId) => new(id, "npc", "BeltOccupied",
            MarshalCodec.Encode(Py.Tuple(new PyInt(location), new PyLong(shipId), new PyLong(Belt),
                new PyReal(BeltPosition[0]), new PyReal(BeltPosition[1]), new PyReal(BeltPosition[2]))));
        rig.Sim.Say(Occupied(system, ship));
        await Rig.UntilAsync(() => rig.Log.Count(line => line.Contains(" rats (", StringComparison.Ordinal)) == 1);
        var rats = rig.Sim.Heard.OfType<SimSpawn>().ToArray();
        Assert.NotEmpty(rats);
        foreach (var rat in rats)
            rig.Sim.Say(new SimDamageableEntityRemoved(system, rat.Ship.ShipId));

        rig.Now += Always.RespawnCooldownMs;
        rig.Sim.Say(Occupied(system, ship + 1));
        rig.Sim.Say(Occupied(system + 1, ship));
        rig.Sim.Say(Occupied(system, ship));
        await Rig.UntilAsync(() => rig.Log.Count(line => line.Contains(" rats (", StringComparison.Ordinal)) == 2);
        Assert.All(rig.Sim.Heard.OfType<SimSpawn>(), spawn => Assert.Equal(system, spawn.Scene.LocationId));
    }

    [Fact]
    public void The_environment_changes_what_the_reference_has_and_a_value_that_is_not_one_is_not_taken()
    {
        static BeltRatConfig Config(params (string, string)[] values) => BeltRatConfig.FromEnvironment(name => values.Where(v => v.Item1 == name).Select(v => v.Item2).FirstOrDefault());
        Assert.Equal(BeltRatConfig.Reference, Config());
        Assert.False(Config(("EVE_BELT_RATS", "off")).Enabled);
        Assert.False(Config(("EVE_BELT_RATS", "0")).Enabled);
        Assert.False(Config(("EVE_BELT_RATS", "False")).Enabled);
        Assert.True(Config(("EVE_BELT_RATS", "on")).Enabled);
        var sure = Config(("EVE_BELT_RAT_CHANCE", "1"), ("EVE_BELT_RAT_ROLL_COOLDOWN_MS", "0"), ("EVE_BELT_RAT_RESPAWN_COOLDOWN_MS", "5000.5"));
        Assert.Equal((1d, 1d, 1d, 0L, 5000L), (sure.ChanceHighSec, sure.ChanceLowSec, sure.ChanceNullSec, sure.RollCooldownMs, sure.RespawnCooldownMs));
        var specials = Config(
            ("EVE_BELT_RAT_SPECIALS", "off"),
            ("EVE_BELT_RAT_HAULER_CHANCE", "0.07"),
            ("EVE_BELT_RAT_COMMANDER_CHANCE", "0.08"),
            ("EVE_BELT_RAT_OFFICER_CHANCE", "0.0009"),
            ("EVE_BELT_RAT_OFFICER_MAX_SECURITY", "-0.6"),
            ("EVE_BELT_RAT_OFFICER_REQUIRE_HOME_REGION", "false"),
            ("EVE_BELT_RAT_CAPITAL_ENABLED", "0"),
            ("EVE_BELT_RAT_CAPITAL_CHANCE", "0.0003"),
            ("EVE_BELT_RAT_CAPITAL_MAX_SECURITY", "-0.2"),
            ("EVE_BELT_RAT_CAPITAL_CLASSES", "dread,titan"),
            ("EVE_BELT_RAT_CAPITAL_MAX_ACTIVE_GROUPS_PER_SYSTEM", "0"),
            ("EVE_BELT_RAT_HAULER_MIN_COUNT", "3"),
            ("EVE_BELT_RAT_HAULER_MAX_COUNT", "5"));
        Assert.Equal((false, 0.07, 0.08, 0.0009, -0.6, false, false, 0.0003, -0.2, "dread,titan", 0, 3, 5),
            (specials.SpecialsEnabled, specials.HaulerChance, specials.CommanderChance, specials.OfficerChance, specials.OfficerMaxSecurity,
                specials.OfficerRequireHomeRegion, specials.CapitalEnabled, specials.CapitalChance, specials.CapitalMaxSecurity, specials.CapitalClasses,
                specials.CapitalMaxActiveGroupsPerSystem, specials.HaulerMinCount, specials.HaulerMaxCount));
        Assert.Equal(BeltRatConfig.Reference, Config(("EVE_BELT_RAT_CHANCE", "2"), ("EVE_BELT_RAT_ROLL_COOLDOWN_MS", "-1"), ("EVE_BELT_RAT_RESPAWN_COOLDOWN_MS", "soon")));
        Assert.Equal(BeltRatConfig.Reference, Config(("EVE_BELT_RAT_CHANCE", "NaN")));
    }
}
