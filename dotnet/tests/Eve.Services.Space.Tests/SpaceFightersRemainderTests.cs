using System.Diagnostics;
using System.Text.Json;
using Eve.Characters;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space.Effects;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The fighter paths of the remainder (ADR 0015) through the host, against the database and the fake simulation: a kamikaze's detonation, a fighter's
/// missiles, the charges and cooldowns of an ability that survive a restart, a squadron let go whose size is written back to its item, and the squadrons
/// out in space taken up again. The squadrons are items in space: the restart paths need no launch tubes.
/// </summary>
public sealed class SpaceFightersRemainderTests
{
    private const int SolarSystem = 30_000_142;
    private const long Target = 980_050_000_077;
    private const int Templar = 23_055; // slot 0 AttackM, slot 1 microwarpdrive, slot 2 missiles
    private const int Shadow = 2_948; // slot 2 kamikaze
    private const int Archon = 23_757;

    private static ServiceCall Call(string method, ClientSession session, params PyValue[] args) =>
        new() { Method = method, Args = args, Session = session };

    /// <summary>The sentence of a refusal, which goes to the client as its small notice (a sentence as the key would be a full-screen error).</summary>
    private static string UserMessage(PyValue payload)
    {
        var arguments = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(payload).Header).Items[1]).Items;
        Assert.Equal("CustomNotify", Assert.IsType<PyStr>(arguments[0]).Value);
        return Assert.IsType<PyStr>(Assert.Single(Assert.IsType<PyDict>(arguments[1]).Entries).Value).Value;
    }

    private static void AssertBusyTube(PyValue payload, int tubeNumber)
    {
        var arguments = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(payload).Header).Items[1]).Items;
        Assert.Equal(new PyStr("FighterTubeIsBusy"), arguments[0]);
        var value = Assert.Single(Assert.IsType<PyDict>(arguments[1]).Entries);
        Assert.Equal(new PyStr("tubeNumber"), value.Key);
        Assert.Equal(new PyInt(tubeNumber), value.Value);
    }

    private static SpaceFighters Host(FakeSim sim, Rig rig, TimeProvider? timeProvider = null) =>
        new(sim, rig.Ships, rig.Statics, _ => SolarSystem, timeProvider: timeProvider);

    private sealed class FighterClock(Rig rig) : TimeProvider
    {
        public long WallOffset { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(rig.Now + WallOffset);
        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => rig.Now;
    }

    /// <summary>A squadron item of the pilot, out in the solar system (as a launch leaves it).</summary>
    private static Task<long> SquadronInSpaceAsync(Rig rig, long owner, int type, long quantity)
        => CreateSquadronAsync(rig, owner, type, quantity, SolarSystem, CharacterShips.InSpaceFlag);

    private static async Task<long> CreateSquadronAsync(Rig rig, long owner, int type, long quantity, long location, int flag)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await rig.Items.CreateAsync(connection, transaction, new NewItem(type, owner, location, flag, quantity, false));
        await transaction.CommitAsync();
        return id;
    }

    private static bool IsTubeStatus(Events.Event notice, string state, int tube = 159) =>
        notice.Name == "OnFighterTubeTaskStatus" && Events.Number(notice.Args[0]) == tube
        && JsSemantics.PlainText(notice.Args[1]) == state;

    [Fact]
    public void Fighter_hull_applies_owner_and_fitting_modifiers_before_scaling_squadron_health()
    {
        const int speed = 37, shield = 263, bonusAttribute = 900_001;
        const int hullType = 900_100, fighterType = 900_101, moduleType = 900_102, skillType = 900_103;
        const long owner = 1, carrier = 2, fighter = 3, module = 4, skill = 5;
        var velocityBonus = new EffectDef(1, "ownerFighterSpeed", EffectDef.Passive,
            [new Modifier(ModifierFunc.OwnerRequiredSkill, "charID", Operation.PostPercent, speed, bonusAttribute, SkillTypeId: skillType)]);
        var shieldBonus = new EffectDef(2, "fittingFighterShield", EffectDef.Passive,
            [new Modifier(ModifierFunc.LocationRequiredSkill, "shipID", Operation.PostPercent, shield, bonusAttribute, SkillTypeId: skillType)]);
        var type = new TypeDef(fighterType, 1, CharacterShips.FighterCategory,
            new Dictionary<int, double> { [speed] = 250, [shield] = 800, [182] = skillType }, []);
        var statics = new DogmaStatic([], [velocityBonus, shieldBonus],
        [
            new TypeDef(hullType, 1, 6, new Dictionary<int, double>(), []), type,
            new TypeDef(skillType, 1, 16, new Dictionary<int, double> { [bonusAttribute] = 20 }, [velocityBonus.Id]),
            new TypeDef(moduleType, 1, 7, new Dictionary<int, double> { [bonusAttribute] = 25 }, [shieldBonus.Id]),
        ]);
        var world = new DogmaWorld(statics, owner, carrier);
        world.Add(new DogmaItem(owner, 1373, owner, carrier, ShipSnapshot.PilotFlag, ItemState.Online));
        world.Add(new DogmaItem(carrier, hullType, owner, SolarSystem));
        world.Add(new DogmaItem(skill, skillType, owner, owner, ShipSnapshot.SkillFlag));
        world.Add(new DogmaItem(module, moduleType, owner, carrier, 19, ItemState.Online));
        var character = new Character(owner, 1, string.Empty, 0, 1, 1, 1, 1, 1373, 1, null, null,
            Rig.Station, Rig.Station, SolarSystem, 20_000_001, 10_000_001, carrier, DateTimeOffset.UnixEpoch, null, null);
        var ship = new Item(carrier, hullType, owner, SolarSystem, 0, 1, true, null);
        var snapshot = new ShipSnapshot { Character = character, Ship = ship, Fitted = [], Skills = [], World = world };
        var squadron = new Item(fighter, fighterType, owner, SolarSystem, CharacterShips.InSpaceFlag, 3, false, null);

        var hull = SpaceFighters.FighterHull(snapshot, squadron, type, 3);

        Assert.Equal(300, hull.MaxVelocity);
        Assert.Equal(3000, hull.Vitals!.ShieldCapacity);
    }

    [Fact]
    public void Templar_missiles_use_both_the_fighter_skill_and_the_carrier_bonus()
    {
        const int nidhoggur = 24483, carrierSkill = 24314, fightersSkill = 23069;
        const int hullBonus = 2371, skillBonus = 292, multiplier = 2130, emDamage = 2131, duration = 2182;
        const long owner = 1, carrier = 2, fighter = 3, carrierSkillItem = 4, fightersSkillItem = 5;
        var carrierScale = new EffectDef(6586, "skillMultiplierShipBonusCarrierMinmatar", EffectDef.Passive,
            [new Modifier(ModifierFunc.Item, "shipID", Operation.PreMul, hullBonus, DogmaWorld.SkillLevel)]);
        var fightersScale = new EffectDef(152, "skillBoostDamageMultiplierBonus", EffectDef.Passive,
            [new Modifier(ModifierFunc.Item, "itemID", Operation.PreMul, skillBonus, DogmaWorld.SkillLevel)]);
        var carrierDamage = new EffectDef(6602, "shipBonusCarrierM1FighterDamage", EffectDef.Passive,
            [new Modifier(ModifierFunc.OwnerRequiredSkill, "charID", Operation.PostPercent, multiplier, hullBonus, SkillTypeId: fightersSkill)]);
        var fightersDamage = new EffectDef(6560, "skillBonusFighters", EffectDef.Passive,
            [new Modifier(ModifierFunc.OwnerRequiredSkill, "charID", Operation.PostPercent, multiplier, skillBonus, SkillTypeId: fightersSkill)]);
        var missiles = new EffectDef(6431, "fighterAbilityMissiles", EffectDef.Target, []) { DurationAttributeId = duration };
        var type = new TypeDef(Templar, 1, CharacterShips.FighterCategory,
            new Dictionary<int, double> { [multiplier] = 1, [emDamage] = 178.5, [duration] = 14_000, [183] = fightersSkill }, [missiles.Id]);
        var statics = new DogmaStatic([], [carrierScale, fightersScale, carrierDamage, fightersDamage, missiles],
        [
            new TypeDef(nidhoggur, 547, 6, new Dictionary<int, double> { [hullBonus] = 5 }, [carrierDamage.Id]), type,
            new TypeDef(carrierSkill, 1, 16, new Dictionary<int, double>(), [carrierScale.Id]),
            new TypeDef(fightersSkill, 1, 16, new Dictionary<int, double> { [skillBonus] = 5 }, [fightersScale.Id, fightersDamage.Id]),
        ]);
        var world = new DogmaWorld(statics, owner, carrier);
        world.Add(new DogmaItem(owner, 1373, owner, carrier));
        world.Add(new DogmaItem(carrier, nidhoggur, owner, SolarSystem));
        world.Add(new DogmaItem(carrierSkillItem, carrierSkill, owner, owner));
        world.Add(new DogmaItem(fightersSkillItem, fightersSkill, owner, owner));
        world.SetValue(carrierSkillItem, DogmaWorld.SkillLevel, 4);
        world.SetValue(fightersSkillItem, DogmaWorld.SkillLevel, 4);
        var character = new Character(owner, 1, string.Empty, 0, 1, 1, 1, 1, 1373, 1, null, null,
            Rig.Station, Rig.Station, SolarSystem, 0, 0, carrier, DateTimeOffset.UnixEpoch, null, null);
        var snapshot = new ShipSnapshot
        {
            Character = character, Ship = new Item(carrier, nidhoggur, owner, SolarSystem, 0, 1, true, null),
            Fitted = [], Skills = [], World = world,
        };

        var effective = SpaceFighters.FighterTypeOf(snapshot, fighter, type);
        var (effect, refusal) = FighterAbilityEffects.Build(missiles.Name, effective, statics, 8 * fighter + 2, Target, 3, null);
        Assert.Null(refusal);
        Assert.Equal(14_000, Assert.IsType<SimEffect>(effect).DurationMs);
        var shot = Assert.IsType<SimAction.FighterMissile>(effect!.Action);
        Assert.Equal(771.12, shot.Damage[0], 8);
        Assert.All(shot.Damage.Skip(1), damage => Assert.Equal(0, damage));
    }

    [Fact]
    public void Stored_control_state_distinguishes_abandonment_from_the_launch_origin()
    {
        var legacy = FighterFlightState.Read(StateOf(10, (2, 1, 0)))!;
        Assert.False(legacy.Abandoned);
        var released = FighterFlightState.Read((legacy with { Abandoned = true }).Write())!;
        Assert.True(released.Abandoned);
        Assert.Equal((10L, 159, 1), (released.Ship, released.Tube, released.Slots["2"].Charges.GetValueOrDefault()));
    }

    [PgFact]
    public async Task Structure_fighters_keep_their_corporation_inventory_through_control_transfer_and_restart()
    {
        const int astrahus = 35_832;
        const long structure = 1_040_000_000_001;
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: Archon);
        var first = await rig.SessionAsync(pilot);
        var next = await rig.SessionAsync(pilot, id: 2);
        var denied = await rig.SessionAsync(pilot, id: 3);
        foreach (var session in new[] { first, next, denied })
        {
            session.Set("shipid", new PyLong(structure));
            session.Set("structureid", new PyLong(structure));
        }
        var personal = (await rig.Ships.LoadAsync(pilot.CharacterId))!;
        var owner = personal.Character.CorporationId;
        var standupTypes = FighterAbilityCatalogue.Default.TypeIds.Order().ToArray();
        await rig.Statics.EnsureTypesAsync([astrahus, .. standupTypes]);
        var hull = rig.Statics.Type(astrahus)!;
        var standupLight = rig.Statics.AttributeId("fighterSquadronIsStandupLight")!.Value;
        var type = standupTypes.Select(rig.Statics.Type)
            .First(candidate => candidate?.Attributes.GetValueOrDefault(standupLight) > 0)!;
        var structureItem = personal.Ship with { Id = structure, TypeId = astrahus, OwnerId = owner, LocationId = SolarSystem };
        var world = new DogmaWorld(rig.Statics, pilot.CharacterId, structure, structure);
        world.Add(ItemDogma.Of(structureItem, pilot.CharacterId, SolarSystem, 0));
        var snapshot = new ShipSnapshot
        {
            Character = personal.Character, Ship = structureItem, Fitted = [], Skills = [], World = world,
        };
        var host = new FighterHost(structure, owner, SolarSystem, id => hull.Attributes.GetValueOrDefault(id),
            CharacterShips.StructureFighterBayCapacity(rig.Statics, astrahus), IsStructure: true, Snapshot: snapshot);
        var active = first;
        FighterHostResolver Resolve(ClientSession session) =>
            (_, _, _) => ValueTask.FromResult<FighterHost?>(ReferenceEquals(session, active) ? host : null);
        SpaceFighters Provider(FakeSim sim) => new(sim, rig.Ships, rig.Statics, _ => SolarSystem,
            structureHostOf: Resolve, structureRecoveryOf: (_, _, _) => (_, _, _) => ValueTask.FromResult<FighterHost?>(host),
            sessionOfStructure: _ => active);
        var fighter = await CreateSquadronAsync(rig, owner, type.TypeId, 2, structure, CharacterShips.FighterBayFlag);
        var other = await SquadronInSpaceAsync(rig, owner, type.TypeId, 3);
        await rig.Ships.SetSquadronStateAsync(owner, other, StateOf(structure + 1));
        var sim = new FakeSim();
        using (var fighters = Provider(sim))
        {
            await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await fighters.GetFightersForShipAsync(Call("GetFightersForShip", denied)));
            await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await fighters.LoadFightersToTubeAsync(Call("LoadFightersToTube", denied, new PyLong(fighter), new PyInt(159))));
            Assert.Equal(PyBool.True, await fighters.LoadFightersToTubeAsync(Call("LoadFightersToTube", first, new PyLong(fighter), new PyInt(159))));
            var launch = Assert.IsType<PyDict>(await fighters.LaunchFightersFromTubesAsync(
                Call("LaunchFightersFromTubes", first, new PyList([new PyInt(159)]))));
            Assert.Empty(launch.Entries);
            Assert.Equal(owner, Assert.Single(sim.Heard.OfType<SimLaunchFighter>()).Ship.OwnerId);
            Assert.Collection(Events.Of(first).Where(notice => notice.Name.StartsWith("OnFighter") && !IsTubeStatus(notice, "READY")),
                notice => Assert.Equal("OnFighterTubeContentUpdate", notice.Name),
                notice => Assert.Equal("OnFighterTubeContentEmpty", notice.Name),
                notice => Assert.Equal("OnFighterAddedToController", notice.Name),
                notice => Assert.True(IsTubeStatus(notice, "INSPACE")));

            sim.Deliver(new SimFighterReleased((ulong)first.SessionId, fighter, [90_000, 0, 0]));
            active = next;
            await fighters.RebuildAsync(next, pilot.CharacterId);
            Assert.Equal(2, sim.Heard.OfType<SimLaunchFighter>().Count());
            Assert.Equal(fighter, Assert.Single(await rig.Ships.FightersInSpaceAsync(owner, SolarSystem, hostId: structure)).Id);
        }

        var afterRestart = new FakeSim();
        using var restarted = Provider(afterRestart);
        await restarted.RebuildAsync(next, pilot.CharacterId);
        Assert.Equal(fighter, Assert.Single(afterRestart.Heard.OfType<SimLaunchFighter>()).Ship.ShipId);
        var state = Events.Items(await restarted.GetFightersForShipAsync(Call("GetFightersForShip", next)));
        var flight = Events.Items(Assert.Single(Assert.IsType<PyList>(state[1]).Items)).Select(Events.Number);
        Assert.Equal(new long[] { 159, fighter, type.TypeId, 2 }, flight);
        var recall = Assert.IsType<PyDict>(await restarted.RecallFightersToTubesAsync(Call(
            "RecallFightersToTubes", next, new PyList([new PyLong(fighter), new PyLong(other)]))));
        Assert.IsType<PyNone>(recall.Entries.Single(entry => Events.Number(entry.Key) == fighter).Value);
        Assert.Equal("That fighter is not in space.", UserMessage(recall.Entries.Single(entry => Events.Number(entry.Key) == other).Value));
        Assert.Equal(new[] { fighter }, Assert.Single(afterRestart.Heard.OfType<SimFighterOrder>()).FighterIds);

        afterRestart.Deliver(new SimFighterLanded((ulong)next.SessionId, fighter));
        await WaitAsync(async () => (await rig.Items.GetAsync(fighter))?.LocationId == structure);
        var returned = Assert.Single(await rig.Ships.FightersOfShipAsync(structure));
        Assert.Equal((fighter, owner, 159, 2L), (returned.Id, returned.OwnerId, returned.Flag, returned.Quantity));
        Assert.Empty(await rig.Ships.FightersInSpaceAsync(owner, SolarSystem, hostId: structure));
        Assert.Equal(other, Assert.Single(await rig.Ships.FightersInSpaceAsync(owner, SolarSystem, hostId: structure + 1)).Id);
    }

    [PgFact]
    public async Task Loading_an_occupied_tube_reports_its_ordinal_and_keeps_both_squadrons_in_place()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: Archon);
        var session = await rig.SessionAsync(pilot);
        using var fighters = Host(new FakeSim(), rig);
        const int tube = 160;
        var loaded = await CreateSquadronAsync(rig, pilot.CharacterId, Templar, 1, pilot.ShipId, tube);
        var spare = await CreateSquadronAsync(rig, pilot.CharacterId, Templar, 1, pilot.ShipId, CharacterShips.FighterBayFlag);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => fighters.LoadFightersToTubeAsync(
            Call("LoadFightersToTube", session, new PyLong(spare), new PyInt(tube))).AsTask());

        AssertBusyTube(error.Error.Payload, 2);
        Assert.Equal(tube, (await rig.Items.GetAsync(loaded))!.Flag);
        Assert.Equal(CharacterShips.FighterBayFlag, (await rig.Items.GetAsync(spare))!.Flag);
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task Loading_and_changing_squadron_types_announces_ready_before_content()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: Archon);
        var session = await rig.SessionAsync(pilot);
        using var fighters = Host(new FakeSim(), rig);
        foreach (var type in new[] { Templar, 23_057 })
        {
            var id = await CreateSquadronAsync(rig, pilot.CharacterId, type, 2, pilot.ShipId, CharacterShips.FighterBayFlag);
            await fighters.LoadFightersToTubeAsync(Call("LoadFightersToTube", session, new PyLong(id), new PyInt(159)));
            var notices = Events.Of(session).Where(e => IsTubeStatus(e, "READY") || e.Name == "OnFighterTubeContentUpdate").ToArray();
            Assert.Equal(new[] { "OnFighterTubeTaskStatus", "OnFighterTubeContentUpdate" }, notices.Select(e => e.Name));
            Assert.Equal(id, Events.Number(notices[1].Args[1]));
            Assert.Equal(PyBool.True, await fighters.UnloadTubeToFighterBayAsync(
                Call("UnloadTubeToFighterBay", session, new PyInt(159))));
        }
    }

    [PgFact]
    public async Task Launch_and_rebuild_use_the_carrier_bonus_to_fighter_velocity()
    {
        const int nidhoggur = 24_483, minmatarCarrier = 24_314;
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: nidhoggur);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, pilot.CharacterId, [new Eve.Skills.CharacterSkill(minmatarCarrier, 4, 0)]);
            await transaction.CommitAsync();
        }
        var session = await rig.SessionAsync(pilot);
        await CreateSquadronAsync(rig, pilot.CharacterId, Templar, 2, pilot.ShipId, 159);
        var sim = new FakeSim();
        using (var fighters = Host(sim, rig))
        {
            var result = await fighters.LaunchFightersFromTubesAsync(Call("LaunchFightersFromTubes", session, new PyList([new PyInt(159)])));
            Assert.Empty(Assert.IsType<PyDict>(result).Entries);
        }
        using var restarted = Host(sim, rig);
        await restarted.RebuildAsync(session, pilot.CharacterId);
        var launches = sim.Heard.OfType<SimLaunchFighter>().ToArray();
        Assert.Equal(2, launches.Length);
        Assert.All(launches, launch => Assert.Equal(916.3, launch.Ship.MaxVelocity, 5));
        Assert.NotEqual(launches[0].RequestId, launches[1].RequestId);
    }

    [PgFact]
    public async Task A_fighter_whose_spawn_cannot_register_is_returned_to_its_tube_for_retry()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: Archon);
        var session = await rig.SessionAsync(pilot);
        var fighter = await CreateSquadronAsync(rig, pilot.CharacterId, Templar, 2, pilot.ShipId, 159);
        var sim = new FakeSim { RejectFighterLaunchRegistration = true };
        using var fighters = Host(sim, rig);
        var call = Call("LaunchFightersFromTubes", session, new PyList([new PyInt(159)]));

        Assert.Single(Assert.IsType<PyDict>(await fighters.LaunchFightersFromTubesAsync(call)).Entries);
        var returned = (await rig.Items.GetAsync(fighter))!;
        Assert.Equal((pilot.ShipId, 159), (returned.LocationId, returned.Flag));
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnFighterAddedToController");

        sim.RejectFighterLaunchRegistration = false;
        Assert.Empty(Assert.IsType<PyDict>(await fighters.LaunchFightersFromTubesAsync(call)).Entries);
        Assert.Single(Events.Of(session), e => e.Name == "OnFighterAddedToController");
        var launches = sim.Heard.OfType<SimLaunchFighter>().ToArray();
        Assert.Equal(2, launches.Length);
        Assert.NotEqual(launches[0].RequestId, launches[1].RequestId);
    }

    [PgFact]
    public async Task Movement_cancels_recall_only_for_squadrons_that_took_the_order()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var first = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        var second = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 2);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, first, StateOf(pilot.ShipId));
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, second, new FighterFlightState(pilot.ShipId, 160, []).Write());
        var sim = new FakeSim();
        using var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);
        var ids = new PyList([new PyLong(first), new PyLong(second)]);
        await fighters.RecallFightersToTubesAsync(Call("RecallFightersToTubes", session, ids));
        Assert.Equal(2, Events.Of(session).Count(e => IsTubeStatus(e, "RECALLING") || IsTubeStatus(e, "RECALLING", 160)));

        sim.FighterAnswer = (_, _, _, _) => new CommandReply(true, 0, null)
        {
            Fighters = [new(second, "NO_TARGET"), new(first, "")],
        };
        Assert.IsType<PyNone>(await fighters.ExecuteMovementCommandOnFightersAsync(
            Call("ExecuteMovementCommandOnFighters", session, new PyList([new PyLong(second), new PyLong(first)]), new PyStr("ORBIT"), new PyLong(Target))));
        Assert.Single(Events.Of(session, clear: false), e => IsTubeStatus(e, "INSPACE"));
        Assert.DoesNotContain(Events.Of(session), e => IsTubeStatus(e, "INSPACE", 160));

        await fighters.ExecuteMovementCommandOnFightersAsync(Call("ExecuteMovementCommandOnFighters", session,
            new PyList([new PyLong(second)]), new PyStr("GOTO_POINT"), Py.Tuple(new PyInt(10), new PyInt(20), new PyInt(30))));
        Assert.Single(Events.Of(session), e => IsTubeStatus(e, "INSPACE", 160));
        sim.FighterAnswer = null;
        await fighters.RecallFightersToTubesAsync(Call("RecallFightersToTubes", session, ids));
        Assert.Single(Events.Of(session), e => IsTubeStatus(e, "RECALLING"));
    }

    [PgFact]
    public async Task Refuelling_follows_the_landed_squadron_and_finishes_on_the_current_connection()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: Archon);
        var session = await rig.SessionAsync(pilot);
        var fighter = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, fighter, StateOf(pilot.ShipId));
        var spare = await CreateSquadronAsync(rig, pilot.CharacterId, Templar, 2, pilot.ShipId, CharacterShips.FighterBayFlag);
        var sim = new FakeSim();
        using var fighters = new SpaceFighters(sim, rig.Ships, rig.Statics, _ => SolarSystem,
            sessionOfCharacter: rig.CharacterSessions.Of, timeProvider: new FighterClock(rig));
        await fighters.RebuildAsync(session, pilot.CharacterId);
        sim.Say(new SimFighterSize((ulong)session.SessionId, fighter, 2));
        sim.Say(new SimFighterSize((ulong)session.SessionId, fighter, 1));
        sim.Say(new SimFighterLanded((ulong)session.SessionId, fighter));
        await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(e => IsTubeStatus(e, "REFUELLING")));
        var landing = Events.Of(session).SkipWhile(e => !IsTubeStatus(e, "LANDING")).ToArray();
        Assert.Equal(new[] { "OnFighterTubeTaskStatus", "OnFighterRemovedFromController", "OnItemChange",
            "OnFighterTubeContentUpdate", "OnFighterTubeTaskStatus" }, landing.Select(e => e.Name));
        var landed = landing[3];
        Assert.Equal(1, Events.Number(landed.Args[3]));
        Assert.Equal(1, (await rig.Items.GetAsync(fighter))!.Quantity);

        await fighters.UnloadTubeToFighterBayAsync(Call("UnloadTubeToFighterBay", session, new PyInt(159)));
        await fighters.LoadFightersToTubeAsync(Call("LoadFightersToTube", session, new PyLong(spare), new PyInt(159)));
        Assert.Single(Events.Of(session), e => IsTubeStatus(e, "READY"));
        await fighters.LoadFightersToTubeAsync(Call("LoadFightersToTube", session, new PyLong(fighter), new PyInt(160)));
        var reloaded = Assert.Single(Events.Of(session), e => IsTubeStatus(e, "REFUELLING", 160));

        var current = await rig.SessionAsync(pilot, id: 2);
        await fighters.GetFightersForShipAsync(Call("GetFightersForShip", current));
        current.RunAfterResponse();
        var reconnected = Assert.Single(Events.Of(current), e => IsTubeStatus(e, "REFUELLING", 160));
        Assert.Equal(Events.Number(reloaded.Args[3]), Events.Number(reconnected.Args[3]));
        var launch = Call("LaunchFightersFromTubes", current, new PyList([new PyInt(159), new PyInt(160)]));
        var blocked = Assert.Single(Assert.IsType<PyDict>(await fighters.LaunchFightersFromTubesAsync(launch)).Entries);
        Assert.Equal(160, Events.Number(blocked.Key));
        AssertBusyTube(blocked.Value, 2);
        rig.Now += (Events.Number(reloaded.Args[3]) - Events.Number(reloaded.Args[2])) / TimeSpan.TicksPerMillisecond;
        await Rig.UntilAsync(() => Events.Of(current, clear: false).Any(e => IsTubeStatus(e, "READY", 160)));
        Assert.DoesNotContain(Events.Of(session), e => IsTubeStatus(e, "READY", 160));
    }

    [PgFact]
    public async Task An_abandoned_squadron_stays_uncontrolled_after_rebuilding_with_a_replacement_in_its_tube()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: Archon);
        var session = await rig.SessionAsync(pilot);
        var abandoned = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, abandoned, StateOf(pilot.ShipId, (2, 1, 0)));
        var sim = new FakeSim();
        using (var fighters = Host(sim, rig))
        {
            await fighters.RebuildAsync(session, pilot.CharacterId);
            await fighters.CmdAbandonFighterAsync(Call("CmdAbandonFighter", session, new PyLong(abandoned)));
            sim.Say(new SimFighterReleased((ulong)session.SessionId, abandoned, [0, 0, 0]));
            await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(e => e.Name == "OnFighterRemovedFromController"));
            await CreateSquadronAsync(rig, pilot.CharacterId, Templar, 2, pilot.ShipId, 159);
        }

        var reconnected = await rig.SessionAsync(pilot, id: 2);
        var fresh = new FakeSim();
        using var restarted = Host(fresh, rig);
        await restarted.RebuildAsync(reconnected, pilot.CharacterId);
        Assert.Equal(SimFighterOrders.Abandon, Assert.Single(fresh.Heard.OfType<SimFighterOrder>()).Command);
        Assert.DoesNotContain(Events.Of(reconnected), e => e.Name == "OnFighterAddedToController");
        var state = Events.Items(await restarted.GetFightersForShipAsync(Call("GetFightersForShip", reconnected)));
        Assert.Single(Assert.IsType<PyList>(state[0]).Items);
        Assert.Empty(Assert.IsType<PyList>(state[1]).Items);
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abandoned_fighters_transfer_to_the_recovering_pilot_only_after_simulation_accepts(bool foreign)
    {
        const int orca = 28_606;
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: orca);
        var session = await rig.SessionAsync(pilot);
        var owner = foreign ? await rig.NewCharacterAsync("Fighter Owner", account: 2, shipTypeId: orca) : pilot;
        var ownerSession = foreign ? await rig.SessionAsync(owner, id: 2) : session;
        var sim = new FakeSim();
        using var fighters = Host(sim, rig);
        IService service = new FighterMgrService { Provider = fighters };

        foreach (var flag in new[] { CharacterShips.CargoFlag, CharacterShips.FleetHangarFlag })
        {
            var fighterId = await SquadronInSpaceAsync(rig, owner.CharacterId, Templar, 1);
            await fighters.RebuildAsync(ownerSession, owner.CharacterId);
            var call = Call("CmdScoopAbandonedFighterFromSpace", session, new PyLong(fighterId), new PyInt(flag));

            using var cancellation = new CancellationTokenSource();
            var cancelAfterMove = new ServiceCall
            {
                Method = call.Method,
                Session = session,
                Args = call.Args,
                Cancellation = cancellation.Token,
            };
            sim.FighterAnswer = (_, command, _, ids) =>
            {
                Assert.Equal(SimFighterOrders.Scoop, command);
                cancellation.Cancel();
                return new CommandReply(true, 0, null)
                {
                    Fighters = [.. ids.Select(id => new SimFighterResult(id, "TOO_FAR"))],
                };
            };
            Assert.Equal(PyBool.False, await service.CallAsync(cancelAfterMove));
            var released = Assert.IsType<Item>(await rig.Items.GetAsync(fighterId));
            Assert.Equal((owner.CharacterId, (long)SolarSystem, CharacterShips.InSpaceFlag),
                (released.OwnerId, released.LocationId, released.Flag));
            Assert.DoesNotContain(Events.Of(session), notice => notice.Name == "OnItemChange");

            sim.FighterAnswer = null;
            Assert.Equal(PyBool.True, await service.CallAsync(call));
            var recovered = Assert.IsType<Item>(await rig.Items.GetAsync(fighterId));
            Assert.Equal((pilot.CharacterId, pilot.ShipId, flag), (recovered.OwnerId, recovered.LocationId, recovered.Flag));
            var notice = Assert.Single(Events.Of(session), notice => notice.Name == "OnItemChange");
            var changes = Assert.IsType<PyDict>(notice.Args[1]);
            if (foreign)
                Assert.Contains(changes.Entries, entry => Events.Number(entry.Key) == 2 && Events.Number(entry.Value) == owner.CharacterId);
        }
    }

    [PgFact]
    public async Task Non_finite_fighter_points_are_ignored_without_movement_or_notification()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var fighter = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, fighter, StateOf(pilot.ShipId));
        var sim = new FakeSim();
        using var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);
        Events.Of(session);
        foreach (var value in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            for (var axis = 0; axis < 3; axis++)
            {
                var coordinates = new[] { 10.0, 20.0, 30.0 };
                coordinates[axis] = value;
                var call = Call("ExecuteMovementCommandOnFighters", session, new PyList([new PyLong(fighter)]),
                    new PyStr("GOTO_POINT"), new PyTuple([.. coordinates.Select(coordinate => (PyValue)new PyReal(coordinate))]));
                Assert.IsType<PyNone>(await fighters.ExecuteMovementCommandOnFightersAsync(call));
            }
        }
        Assert.Empty(sim.Heard.OfType<SimFighterGotoPoint>());
        Assert.Empty(Events.Of(session));
        var valid = Call("ExecuteMovementCommandOnFighters", session, new PyList([new PyLong(fighter)]),
            new PyStr("GOTO_POINT"), new PyTuple([new PyReal(10), new PyReal(20), new PyReal(30)]));
        Assert.IsType<PyNone>(await fighters.ExecuteMovementCommandOnFightersAsync(valid));
        Assert.Single(sim.Heard.OfType<SimFighterGotoPoint>());
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scoop_commits_the_survivors_reported_during_confirmation(bool foreign)
    {
        const int orca = 28_606;
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: orca);
        var session = await rig.SessionAsync(pilot);
        var owner = foreign ? await rig.NewCharacterAsync(Guid.NewGuid().ToString("N")[..12], account: 2, shipTypeId: orca) : pilot;
        var ownerSession = foreign ? await rig.SessionAsync(owner, id: 2) : session;
        var fighterId = await SquadronInSpaceAsync(rig, owner.CharacterId, Templar, 4);
        await rig.Ships.SetSquadronStateAsync(owner.CharacterId, fighterId, StateOf(owner.ShipId + 1));
        var sim = new FakeSim();
        using var fighters = Host(sim, rig);
        await fighters.RebuildAsync(ownerSession, owner.CharacterId);
        sim.FighterAnswer = (_, command, _, ids) =>
        {
            Assert.Equal(SimFighterOrders.Scoop, command);
            sim.Say(new SimFighterSize(0, fighterId, 2));
            sim.LoseLink();
            return new CommandReply(true, 0, null)
            {
                Fighters = [.. ids.Select(id => new SimFighterResult(id, ""))],
            };
        };
        var call = Call("CmdScoopAbandonedFighterFromSpace", session, new PyLong(fighterId), new PyInt(CharacterShips.CargoFlag));
        Assert.Equal(PyBool.True, await fighters.CmdScoopAbandonedFighterFromSpaceAsync(call));
        var recovered = Assert.IsType<Item>(await rig.Items.GetAsync(fighterId));
        Assert.Equal((pilot.CharacterId, pilot.ShipId, CharacterShips.CargoFlag, 2L),
            (recovered.OwnerId, recovered.LocationId, recovered.Flag, recovered.Quantity));
        using var restarted = Host(new FakeSim(), rig);
        await restarted.RebuildAsync(session, pilot.CharacterId);
        Assert.Equal(2, (await rig.Items.GetAsync(fighterId))!.Quantity);
    }

    /// <summary>The state a squadron keeps on its item: the ship it came from, and its ability slots (charges and cooldown end in Unix milliseconds).</summary>
    private static string StateOf(long ship, params (int Slot, int? Charges, long CooldownUntilMs)[] slots) => JsonSerializer.Serialize(new
    {
        Ship = ship,
        Tube = 159,
        Slots = slots.ToDictionary(slot => slot.Slot.ToString(), slot => new { Charges = slot.Charges, CooldownUntilMs = slot.CooldownUntilMs }),
    });

    /// <summary>Waits (up to five seconds) for a condition the host reaches in the background.</summary>
    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 100 && !await condition(); attempt++)
        {
            await Task.Delay(50);
        }
    }

    [PgFact]
    public async Task Reload_uses_the_controlling_ship_tubes_and_restored_charge_state()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var first = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 2);
        var second = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, first, StateOf(pilot.ShipId, (2, 1, 0)));
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, second,
            JsonSerializer.Serialize(new { Ship = pilot.ShipId, Tube = 160, Slots = new Dictionary<string, object>() }));
        using var fighters = Host(new FakeSim(), rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);
        var result = Events.Items(await fighters.GetFightersForShipAsync(Call("GetFightersForShip", session)));
        var rows = Assert.IsType<PyList>(result[1]).Items.Select(row => Events.Items(row).Select(Events.Number).ToArray()).ToArray();
        Assert.Equal(new long[] { 159, first, Templar, 2 }, rows[0]);
        Assert.Equal(new long[] { 160, second, Templar, 3 }, rows[1]);
        var states = Assert.IsType<PyDict>(result[2]).Entries.Single(e => Events.Number(e.Key) == first).Value;
        Assert.Equal(1, Events.Number(Assert.Single(Assert.IsType<PyDict>(Events.Items(states)[0]).Entries).Value));
        session.Set("shipid", new PyLong(pilot.ShipId + 1));
        var changed = Events.Items(await fighters.GetFightersForShipAsync(Call("GetFightersForShip", session)));
        Assert.Empty(Assert.IsType<PyList>(changed[1]).Items);
        Assert.Empty(Assert.IsType<PyDict>(changed[2]).Entries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_ability_ending_on_either_side_of_the_reply_finishes_idle_and_can_restart(bool early)
    {
        var session = new ClientSession();
        var slot = new SpaceFighters.AbilitySlot();
        var states = new List<bool>();
        void Start() => states.Add(true);
        void Stop() => states.Add(false);

        Assert.Null(slot.Begin(1000, null));
        if (early) slot.Stop(Stop);
        slot.Started(1000, 2000, null);
        slot.QueueStart(session, Start, Stop);
        Assert.Empty(states);
        session.RunAfterResponse();
        if (!early) slot.Stop(Stop);
        Assert.Equal([true, false], states);
        Assert.False(slot.IsActive);

        Assert.Null(slot.Begin(4000, null));
        slot.Started(4000, 2000, null);
        slot.QueueStart(session, Start, Stop);
        session.RunAfterResponse();
        Assert.Equal([true, false, true], states);
        Assert.True(slot.IsActive);
    }

    [Fact]
    public void A_late_reply_cannot_restart_an_old_slot_or_stop_its_replacement()
    {
        var old = new ClientSession();
        var current = new ClientSession();
        var slot = new SpaceFighters.AbilitySlot();
        var states = new List<bool>();
        Assert.Null(slot.Begin(1000, null));
        slot.Started(1000, 2000, null);
        slot.QueueStart(old, () => states.Add(true), () => states.Add(false));
        slot.Stop(() => states.Add(false));
        Assert.Null(slot.Begin(4000, null));
        slot.Started(4000, 2000, null);
        slot.QueueStart(current, () => states.Add(true), () => states.Add(false));
        current.RunAfterResponse();
        old.RunAfterResponse();
        Assert.Equal([true], states);
        Assert.True(slot.IsActive);
    }

    [Fact]
    public void Stopping_a_repeating_fighter_ability_clears_it_once_and_keeps_the_current_cycle_deadline()
    {
        var session = new ClientSession();
        var slot = new SpaceFighters.AbilitySlot();
        Assert.Null(slot.Begin(1000, null));
        slot.Started(1000, 2000, null);
        var events = new List<string>();
        slot.QueueStart(session, () => events.Add("start"), () => events.Add("stop"));
        session.RunAfterResponse();
        var saved = slot.Interrupt(5500, session, () => events.Add("stop"));
        slot.Stop(() => events.Add("duplicate"));
        Assert.False(slot.IsActive);
        Assert.Equal(["start"], events);
        session.RunAfterResponse();
        Assert.Equal(["start", "stop"], events);
        Assert.Equal(7000, saved.ReactivateNotBeforeMs);
        var resumed = SpaceFighters.AbilitySlot.Resumed(saved.Charges, saved.CooldownUntilMs, saved.NextChargeMs, saved.ReactivateNotBeforeMs);
        Assert.Equal("FINISHING_CYCLE", resumed.Begin(6999, null));
        Assert.Null(resumed.Begin(7000, null));
    }

    [Fact]
    public void Fighter_cooldown_starts_at_cycle_end_and_rearming_does_not_block_remaining_charges()
    {
        var slot = new SpaceFighters.AbilitySlot();
        Assert.Null(slot.Begin(1000, null));
        slot.Started(1000, 2000, 5);
        slot.Stop();
        Assert.Equal(8000, slot.Snapshot(3000, null).CooldownUntilMs);
        Assert.Equal("COOLING_DOWN", slot.Begin(7999, null));
        Assert.Null(slot.Begin(8000, null));

        var charges = new Effects.FighterCharges(3, 5);
        var missiles = new SpaceFighters.AbilitySlot();
        Assert.Null(missiles.Begin(1000, charges));
        missiles.Started(1000, 2000, null);
        missiles.Stop();
        var window = Assert.IsType<PyList>(missiles.CooldownNotice(t => new PyLong(t)));
        Assert.Equal([3000L, 8000L], window.Items.Select(Events.Number));
        Assert.Equal(8000, missiles.ScheduleDeadline());
        Assert.Null(missiles.Begin(3000, charges));
        missiles.Started(3000, 2000, null);
        Assert.Equal(10000, missiles.ScheduleDeadline());
        Assert.False(missiles.IsScheduled(8000));
        Assert.Equal(10000, missiles.Snapshot(5000, charges).NextChargeMs);
        Assert.Equal(1, missiles.Snapshot(9999, charges).Charges);
        Assert.Equal(2, missiles.Snapshot(10000, charges).Charges);
    }

    [Fact]
    public void Charge_rearm_preserves_partial_intervals_and_caps_at_the_magazine_size()
    {
        var charges = new Effects.FighterCharges(3, 5);
        var full = new SpaceFighters.AbilitySlot();
        Assert.Null(full.Begin(1000, charges));
        full.Started(1000, 2000, null);
        Assert.Equal(2, full.Snapshot(7999, charges).Charges);
        Assert.Equal(3, full.Snapshot(8000, charges).Charges);
        var slot = SpaceFighters.AbilitySlot.Resumed(0, 0, 6000);
        Assert.Equal("NO_CHARGES", slot.Begin(5999, charges));
        Assert.Null(slot.Begin(6000, charges));
        slot.Started(6000, 100, null);
        slot.Stop();
        Assert.Equal(0, slot.Snapshot(11099, charges).Charges);
        Assert.Equal(1, slot.Snapshot(11100, charges).Charges);
        Assert.Equal(2, slot.Snapshot(16100, charges).Charges);
        Assert.Equal(3, slot.Snapshot(30000, charges).Charges);
        Assert.Equal(0, slot.Snapshot(30000, charges).NextChargeMs);
    }

    [PgFact]
    public async Task A_restarted_fighter_service_honors_the_original_refuel_deadline_before_the_first_tube_read()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: Archon);
        var session = await rig.SessionAsync(pilot);
        var fighter = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 2);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, fighter, StateOf(pilot.ShipId));
        var sim = new FakeSim();
        var clock = new FighterClock(rig);
        using (var first = new SpaceFighters(sim, rig.Ships, rig.Statics, _ => SolarSystem, timeProvider: clock))
        {
            await first.RebuildAsync(session, pilot.CharacterId);
            sim.Say(new SimFighterLanded((ulong)session.SessionId, fighter));
            await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(e => IsTubeStatus(e, "REFUELLING")));
        }
        var original = Assert.Single(Events.Of(session), e => IsTubeStatus(e, "REFUELLING"));
        var current = await rig.SessionAsync(pilot, id: 2);
        using var restarted = new SpaceFighters(sim, rig.Ships, rig.Statics, _ => SolarSystem, timeProvider: clock);
        var launch = Call("LaunchFightersFromTubes", current, new PyList([new PyInt(159)]));
        rig.Now += 1_000;
        var blocked = Assert.IsType<PyDict>(await restarted.LaunchFightersFromTubesAsync(launch));
        AssertBusyTube(Assert.Single(blocked.Entries).Value, 1);
        await restarted.GetFightersForShipAsync(Call("GetFightersForShip", current));
        current.RunAfterResponse();
        var replay = Assert.Single(Events.Of(current), e => IsTubeStatus(e, "REFUELLING"));
        Assert.Equal(original.Args[2], replay.Args[2]);
        Assert.Equal(original.Args[3], replay.Args[3]);
        clock.WallOffset = -60_000;
        rig.Now += 4_000;
        Assert.Empty(Assert.IsType<PyDict>(await restarted.LaunchFightersFromTubesAsync(launch)).Entries);
    }

    [PgFact]
    public async Task Landing_blocks_relaunch_until_the_notified_refuelling_deadline()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var fighter = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 2);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, fighter, StateOf(pilot.ShipId));
        var sim = new FakeSim();
        using var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);
        sim.Say(new SimFighterLanded((ulong)session.SessionId, fighter));
        await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(e => IsTubeStatus(e, "REFUELLING")));
        var call = Call("LaunchFightersFromTubes", session, new PyList([new PyInt(159)]));
        var blocked = Assert.IsType<PyDict>(await fighters.LaunchFightersFromTubesAsync(call));
        AssertBusyTube(Assert.Single(blocked.Entries).Value, 1);
        Assert.Single(sim.Heard.OfType<SimLaunchFighter>());
        var status = Assert.Single(Events.Of(session, clear: false), e => IsTubeStatus(e, "REFUELLING"));
        var elapsed = Events.Number(status.Args[3]) - Events.Number(status.Args[2]);
        Assert.Equal(5000 * TimeSpan.TicksPerMillisecond, elapsed);
        await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(e => IsTubeStatus(e, "READY")));
        var ready = Assert.IsType<PyDict>(await fighters.LaunchFightersFromTubesAsync(call));
        Assert.Empty(ready.Entries);
        Assert.Equal(2, sim.Heard.OfType<SimLaunchFighter>().Count());
    }

    [PgFact]
    public async Task Recall_and_movement_batch_only_local_owned_fighters()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var first = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 2);
        var second = await SquadronInSpaceAsync(rig, pilot.CharacterId, Shadow, 1);
        var otherType = await SquadronInSpaceAsync(rig, pilot.CharacterId, 34, 1);
        var otherHost = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 1);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, otherHost, StateOf(pilot.ShipId + 1));
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, first, StateOf(pilot.ShipId));
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, second, new FighterFlightState(pilot.ShipId, 160, []).Write());
        var sim = new FakeSim();
        using var fighters = Host(sim, rig);
        var ids = new PyList([new PyInt(second), new PyInt(otherType), new PyInt(otherHost), new PyInt(first)]);
        using var recall = new Activity("recall squadrons").Start();
        var inventoryReads = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.ParentId == recall.Id && activity.GetTagItem("db.query.text") is string query &&
                    query.Contains(".items ", StringComparison.OrdinalIgnoreCase))
                    Interlocked.Increment(ref inventoryReads);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var result = Assert.IsType<PyDict>(await fighters.RecallFightersToTubesAsync(Call("RecallFightersToTubes", session, ids)));
        Assert.Equal(1, inventoryReads);
        Assert.Equal(4, result.Entries.Count);
        Assert.Equal("That fighter is not in space.", UserMessage(result.Entries.Single(e => Events.Number(e.Key) == otherType).Value));
        Assert.Equal("That fighter is not in space.", UserMessage(result.Entries.Single(e => Events.Number(e.Key) == otherHost).Value));
        Assert.Equal(new[] { second, first }, Assert.Single(sim.Heard.OfType<SimFighterOrder>()).FighterIds);
        inventoryReads = 0;
        await fighters.ExecuteMovementCommandOnFightersAsync(Call("ExecuteMovementCommandOnFighters", session, ids, new PyStr("STOP")));
        Assert.Equal(1, inventoryReads);
        Assert.Equal(new[] { second, first }, sim.Heard.OfType<SimFighterOrder>().Last().FighterIds);
    }

    [PgFact]
    public async Task A_kamikaze_squadron_closes_in_on_its_target_and_its_detonation_destroys_the_squadron_item()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        var squadron = await SquadronInSpaceAsync(rig, pilot.CharacterId, Shadow, 2);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, squadron, StateOf(pilot.ShipId));
        var sim = new FakeSim();
        var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);

        var reply = await fighters.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(squadron)]), new PyInt(2), new PyInt(Target)));
        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(reply).Entries).Value);

        var activated = Assert.Single(sim.Heard.OfType<SimActivate>());
        var kamikaze = Assert.IsType<SimAction.Kamikaze>(activated.Effect.Action);
        Assert.Equal(4, kamikaze.Damage.Count);
        Assert.True(kamikaze.Damage.Sum() > 0 && kamikaze.RangeMeters > 0, "the detonation carries the squadron's damage and its range");

        // the squadron is destroyed by its own detonation: its item leaves space
        sim.Say(new SimDestroyed(1UL << 62, squadron, 0, [0, 0, 0], [1, 0, 0], 6, 0));
        await WaitAsync(async () => (await rig.Ships.FightersInSpaceAsync(pilot.CharacterId, SolarSystem)).All(item => item.Id != squadron));
        Assert.DoesNotContain(await rig.Ships.FightersInSpaceAsync(pilot.CharacterId, SolarSystem), item => item.Id == squadron);
    }

    [PgFact]
    public async Task A_squadron_fires_its_missiles_as_missiles_with_a_reach_and_an_explosion_and_not_as_a_doomsday()
    {
        const int nidhoggur = 24483, carrierSkill = 24314, fightersSkill = 23069;
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: nidhoggur);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, pilot.CharacterId,
                [new Eve.Skills.CharacterSkill(carrierSkill, 4, 0), new Eve.Skills.CharacterSkill(fightersSkill, 4, 0)]);
            await transaction.CommitAsync();
        }
        var session = await rig.SessionAsync(pilot);
        var squadron = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, squadron, StateOf(pilot.ShipId));
        var sim = new FakeSim();
        var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);

        // slot 2 is the missiles, slot 0 the attack missile (AttackM)
        foreach (var slot in new[] { 0, 2 })
        {
            var reply = await fighters.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(squadron)]), new PyInt(slot), new PyInt(Target)));
            Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(reply).Entries).Value);
        }

        session.RunAfterResponse();
        var ids = new PyList([new PyInt(squadron)]);
        var repeat = Call("CmdActivateAbilitySlots", session, ids, new PyInt(2), new PyInt(Target));
        var active = await fighters.CmdActivateAbilitySlotsAsync(repeat);
        Assert.Equal("That fighter ability is already active.", UserMessage(Assert.Single(Assert.IsType<PyDict>(active).Entries).Value));
        session.RunAfterResponse();
        Assert.Equal(2, Events.Of(session).Count(e => e.Name == "OnFighterAbilitySlotActivated"));

        var stop = Call("CmdDeactivateAbilitySlots", session, ids, new PyInt(2));
        var stopped = await fighters.CmdDeactivateAbilitySlotsAsync(stop);
        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(stopped).Entries).Value);
        var flight = sim.Heard.OfType<SimActivate>().First().SessionId;
        sim.Say(new SimModuleEnded(flight, squadron * 8 + 2, SimModuleEndReasons.Done));
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnFighterAbilitySlotDeactivated");
        session.RunAfterResponse();
        var deactivated = Assert.Single(Events.Of(session), e => e.Name == "OnFighterAbilitySlotDeactivated");
        Assert.Equal(3, deactivated.Args.Length);
        Assert.Equal((squadron, 2L), (Events.Number(deactivated.Args[0]), Events.Number(deactivated.Args[1])));
        Assert.IsType<PyNone>(deactivated.Args[2]);
        var again = await fighters.CmdActivateAbilitySlotsAsync(repeat);
        Assert.Equal("That fighter ability is still finishing its cycle.", UserMessage(Assert.Single(Assert.IsType<PyDict>(again).Entries).Value));
        var idle = await fighters.CmdDeactivateAbilitySlotsAsync(stop);
        Assert.Equal("That fighter ability is not currently active.", UserMessage(Assert.Single(Assert.IsType<PyDict>(idle).Entries).Value));
        session.RunAfterResponse();
        Assert.DoesNotContain(Events.Of(session), e => e.Name is "OnFighterAbilitySlotActivated" or "OnFighterAbilitySlotDeactivated");
        var missiles = sim.Heard.OfType<SimActivate>().Select(activate => activate.Effect.Action).ToList();
        Assert.Equal(2, missiles.Count);
        // the gun (slot 0) fires until it is stopped, the missiles (slot 2, with charges) once
        Assert.Equal([1000, 1], sim.Heard.OfType<SimActivate>().Select(activate => activate.Effect.Repeat));
        foreach (var action in missiles)
        {
            var missile = Assert.IsType<SimAction.FighterMissile>(action);
            Assert.Equal(4, missile.Damage.Count);
            Assert.True(missile.ReachMeters > 0 && missile.ExplosionRadius > 0, "a missile has a reach and an explosion");
        }
        Assert.Equal(421.2, Assert.IsType<SimAction.FighterMissile>(missiles[0]).Damage[0], 8);
        Assert.Equal(771.12, Assert.IsType<SimAction.FighterMissile>(missiles[1]).Damage[0], 8);
    }

    [PgFact]
    public async Task A_cancelled_ability_request_releases_the_slot_for_another_attempt()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var fighter = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, fighter, StateOf(pilot.ShipId));
        var sim = new FakeSim { ActivateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);
        using var cancel = new CancellationTokenSource();
        var call = new ServiceCall
        {
            Method = "CmdActivateAbilitySlots", Session = session, Cancellation = cancel.Token,
            Args = [new PyList([new PyLong(fighter)]), new PyInt(0), new PyInt(Target)]
        };
        var pending = fighters.CmdActivateAbilitySlotsAsync(call).AsTask();
        await Rig.UntilAsync(() => sim.Heard.OfType<SimActivate>().Any());
        cancel.Cancel();
        sim.ActivateGate.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        var retry = await fighters.CmdActivateAbilitySlotsAsync(Call(call.Method, session, call.Args.ToArray()));
        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(retry).Entries).Value);
        Assert.Equal(2, sim.Heard.OfType<SimActivate>().Count());
    }

    [PgFact]
    public async Task Rebuild_waits_for_accepted_ability_state_after_simulation_loss()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(pilot);
        var fighter = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        var clock = new FighterClock(rig);
        var cooldown = rig.Now + 3_600_000;
        await rig.Statics.EnsureTypesAsync([Templar], CancellationToken.None);
        var nextCharge = rig.Now + (long)rig.Statics.Type(Templar)!.Attributes[2182] + 4_000;
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, fighter, StateOf(pilot.ShipId, (1, null, cooldown), (2, 1, 0)));
        var sim = new FakeSim();
        using var fighters = Host(sim, rig, clock);
        await fighters.RebuildAsync(session, pilot.CharacterId);
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var rowLock = new Npgsql.NpgsqlCommand($"SELECT id FROM \"{rig.InventorySchema}\".items WHERE id = $1 FOR UPDATE", connection, transaction);
        rowLock.Parameters.AddWithValue(fighter);
        Assert.NotNull(await rowLock.ExecuteScalarAsync());
        sim.ActivateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activation = fighters.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session,
            new PyList([new PyLong(fighter)]), new PyInt(2), new PyInt(Target))).AsTask();
        await Rig.UntilAsync(() => sim.Heard.OfType<SimActivate>().Any());
        sim.LoseLink();
        sim.IsConnected = true;
        var rebuilding = fighters.RebuildAsync(session, pilot.CharacterId);
        sim.ActivateGate.SetResult();
        using var lockTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var waiting = rig.Source.CreateCommand("""
            SELECT EXISTS (
                SELECT 1 FROM pg_locks WHERE NOT granted AND $1 = ANY(pg_blocking_pids(pid))
            )
            """);
        waiting.Parameters.AddWithValue(connection.ProcessID);
        while (await waiting.ExecuteScalarAsync(lockTimeout.Token) is false)
            await Task.Delay(10, lockTimeout.Token);
        Assert.False(activation.IsCompleted);
        Assert.False(rebuilding.IsCompleted);
        Assert.Single(sim.Heard.OfType<SimLaunchFighter>());
        await transaction.CommitAsync();

        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(await activation).Entries).Value);
        await rebuilding;
        Assert.Equal(2, sim.Heard.OfType<SimLaunchFighter>().Count());
        var persisted = FighterFlightState.Read((await rig.Items.GetAsync(fighter))!.CustomInfo)!;
        Assert.Equal(0, persisted.Slots["2"].Charges);
        Assert.Equal(nextCharge, persisted.Slots["2"].NextChargeMs);
        Assert.Equal(cooldown, persisted.Slots["1"].CooldownUntilMs);
        Assert.False(await rig.Ships.SetSquadronSlotAsync(pilot.CharacterId + 1, fighter, 2, new FighterSlotState(1, 0)));

        var fire = Call("CmdActivateAbilitySlots", session, new PyList([new PyLong(fighter)]), new PyInt(2), new PyInt(Target));
        var afterRebuild = await fighters.CmdActivateAbilitySlotsAsync(fire);
        Assert.Equal("That ability has no charges left.", UserMessage(Assert.Single(Assert.IsType<PyDict>(afterRebuild).Entries).Value));

        using var restarted = Host(new FakeSim(), rig, clock);
        await restarted.RebuildAsync(session, pilot.CharacterId);
        rig.Now = nextCharge - 1;
        var refused = await restarted.CmdActivateAbilitySlotsAsync(fire);
        Assert.Equal("That ability has no charges left.", UserMessage(Assert.Single(Assert.IsType<PyDict>(refused).Entries).Value));
        rig.Now = nextCharge;
        var rearmed = await restarted.CmdActivateAbilitySlotsAsync(fire);
        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(rearmed).Entries).Value);
    }

    [PgFact]
    public async Task An_ability_keeps_its_charges_and_its_cooldown_across_a_restart()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        var squadron = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        // one charge left in the missiles
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, squadron, StateOf(pilot.ShipId, (2, 1, 0)));
        var clock = new FighterClock(rig);
        var sim = new FakeSim();
        using var first = Host(sim, rig, clock);
        await first.RebuildAsync(session, pilot.CharacterId);
        var added = Assert.Single(Events.Of(session), e => e.Name == "OnFighterAddedToController");
        Assert.Equal(5, added.Args.Length);
        var states = Assert.IsType<PyTuple>(added.Args[4]).Items;
        Assert.Equal(2, states.Count);
        var charge = Assert.Single(Assert.IsType<PyDict>(states[0]).Entries);
        Assert.Equal((2L, 1L), (Events.Number(charge.Key), Events.Number(charge.Value)));
        Assert.Empty(Assert.IsType<PyDict>(states[1]).Entries);
        var fired = await first.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(squadron)]), new PyInt(2), new PyInt(Target)));
        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(fired).Entries).Value);
        // the host keeps the spent charge on the item
        await WaitAsync(async () => (await rig.Items.GetAsync(squadron))?.CustomInfo?.Contains("\"Charges\":0") == true);

        // a host restart: a new host takes the squadron up again, and the missiles are out of charges
        using var second = Host(sim, rig, clock);
        await second.RebuildAsync(session, pilot.CharacterId);
        var refused = await second.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(squadron)]), new PyInt(2), new PyInt(Target)));
        Assert.Equal("That ability has no charges left.", UserMessage(Assert.Single(Assert.IsType<PyDict>(refused).Entries).Value));

        // a cooldown that was running before the restart still runs after it
        var cooling = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 1);
        var hourFromNow = rig.Now + 3_600_000;
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, cooling, StateOf(pilot.ShipId, (1, null, hourFromNow)));
        Events.Of(session);
        using var third = Host(sim, rig, clock);
        await third.RebuildAsync(session, pilot.CharacterId);
        var resumed = Assert.Single(Events.Of(session), e => e.Name == "OnFighterAddedToController" && Events.Number(e.Args[0]) == cooling);
        var cooldown = Assert.Single(Assert.IsType<PyDict>(Events.Items(resumed.Args[4])[1]).Entries);
        Assert.Equal(1, Events.Number(cooldown.Key));
        Assert.Equal(Py.FileTimeFromUnixMs(hourFromNow), Events.Number(Events.Items(cooldown.Value)[1]));
        var cooled = await third.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(cooling)]), new PyInt(1), new PyInt(Target)));
        Assert.Equal("That ability is still cooling down.", UserMessage(Assert.Single(Assert.IsType<PyDict>(cooled).Entries).Value));
    }

    [PgFact]
    public async Task A_squadron_let_go_that_loses_members_keeps_its_new_size_on_its_item()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        // the squadron came from another ship, so the pilot's ship does not control it: it is let go on the restart
        var squadron = await SquadronInSpaceAsync(rig, pilot.CharacterId, Shadow, 4);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, squadron, StateOf(pilot.ShipId + 1));
        var sim = new FakeSim();
        var fighters = Host(sim, rig);
        await fighters.RebuildAsync(session, pilot.CharacterId);
        var order = Assert.Single(sim.Heard.OfType<SimFighterOrder>());
        Assert.Equal(SimFighterOrders.Abandon, order.Command);

        sim.Say(new SimFighterReleased(order.SessionId, squadron, [0, 0, 0]));
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnFighterRemovedFromController");
        sim.Say(new SimFighterSize(0, squadron, 2));

        await WaitAsync(async () => (await rig.Items.GetAsync(squadron))?.Quantity == 2);
        Assert.Equal(2, (await rig.Items.GetAsync(squadron))!.Quantity);
    }

    [PgFact]
    public async Task A_restarted_host_takes_up_the_controlled_squadrons_and_lets_go_the_others()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fighter Pilot");
        var session = await rig.SessionAsync(pilot);
        var mine = await SquadronInSpaceAsync(rig, pilot.CharacterId, Templar, 3);
        var others = await SquadronInSpaceAsync(rig, pilot.CharacterId, Shadow, 2);
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, mine, StateOf(pilot.ShipId));
        await rig.Ships.SetSquadronStateAsync(pilot.CharacterId, others, StateOf(pilot.ShipId + 1));
        var sim = new FakeSim();
        var fighters = Host(sim, rig);

        await fighters.RebuildAsync(session, pilot.CharacterId);

        var launches = sim.Heard.OfType<SimLaunchFighter>().Select(launch => launch.SquadronSize).OrderBy(size => size).ToList();
        Assert.Equal(new[] { 2, 3 }, launches);
        Assert.Single(sim.Heard.OfType<SimFighterOrder>(), order => order.Command == SimFighterOrders.Abandon);
        // the controlled squadron answers its abilities again
        var reply = await fighters.CmdActivateAbilitySlotsAsync(Call("CmdActivateAbilitySlots", session, new PyList([new PyInt(mine)]), new PyInt(2), new PyInt(Target)));
        Assert.IsType<PyNone>(Assert.Single(Assert.IsType<PyDict>(reply).Entries).Value);
    }
}
