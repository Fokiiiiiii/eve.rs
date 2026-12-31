using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;
using Eve.Universe;

namespace Eve.Services.Space.Tests;

/// <summary>
/// lit by its fleet in another system within range, takes its fuel and sets its cooldown; a field that is not lit, a field of another fleet and a drive that cools
/// down are refused, and the fuel and the fatigue are written together or not at all.
/// </summary>
public class CynoJumpHostTests
{
    private const int Revelation = 19720, Helium = 16274, FuelBayFlag = CharacterShips.FuelBayFlag;
    private const long Field = 4_250_000_000_000_201, OtherField = 4_250_000_000_000_202;
    private const int Origin = 30100032, Destination = 30100099;

    private const int Wormhole = 31_000_500, Pochven = 30_003_500;
    private const long Minute = 60_000, Spool = 300_000;

    /// <summary>
    /// The origin is low-security in this catalogue (the rig's station system is high-security, and a capital does not jump from there), and the destination is one
    /// light year off along x (the test's own geometry).
    /// </summary>
    private static SolarSystemCatalog Systems(double distance = 1) => new([
        new SolarSystemInfo(Origin, "Test Origin", 1, 1, -0.5, 0, 0, 0, 0),
        new SolarSystemInfo(Destination, "Test Destination", 1, 1, -0.4, 0, distance * SolarSystemCatalog.MetersPerLightYear, 0, 0),
        new SolarSystemInfo(Wormhole, "Test Wormhole", 1, 11_000_001, -0.99, 0, 0, SolarSystemCatalog.MetersPerLightYear, 0),
        new SolarSystemInfo(Pochven, "Test Pochven", 1, 10_000_070, -0.9, 0, 0, 0, SolarSystemCatalog.MetersPerLightYear),
    ]);

    /// <summary>A spool of the jump to Destination that takes the given fuel, ending as the drive would end it from now.</summary>
    private static JumpSpool SpoolOf(Rig rig, long characterId, long ship, long quantity) =>
        new(characterId, ship, Field, Destination, rig.Now + (long)Spool, Helium, quantity, JumpFatigueState.None);

    private static SpaceJumpDrive Drive(Rig rig, Func<long, ClientSession?>? sessionOf = null, SolarSystemCatalog? systemCatalog = null, string? spoolSchema = null) => new(
        rig.Ships, rig.Statics, rig.Deployed, new PgJumpFatigueStore(rig.Source, rig.SpaceSchema), new PgJumpSpoolStore(rig.Source, spoolSchema ?? rig.SpaceSchema), systemCatalog ?? Systems(), rig.Skills, rig.Source, rig.Space,
        rig.FleetStore, () => rig.Now, null, sessionOf);

    [PgFact]
    public async Task Gate_arrival_updates_the_session_when_the_jump_drive_spool_table_is_unavailable()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 0);
        rig.Space.JumpDrive = Drive(rig, spoolSchema: rig.SpaceSchema + "_missing");
        Events.Of(session);

        rig.Sim.Say(new SimJumped((ulong)session.SessionId, Origin, 1, Destination, 2));
        await rig.Space.QuiesceAsync();

        Assert.Equal(Destination, session.GetInt("solarsystemid"));
        Assert.Equal(Destination, (await rig.Characters.GetAsync(character.CharacterId))!.SolarSystemId);
        Assert.Equal(Destination, (await rig.Items.GetAsync(ship))!.LocationId);
        Assert.Contains(Events.Of(session), e => e.Name == "OnJumpCloakUpdated");
    }

    private static async Task SetModuleStateAsync(Rig rig, long moduleId, Eve.Dogma.ItemState state)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Modules.SetAsync(connection, transaction, moduleId, state);
        await transaction.CommitAsync();
    }

    private static async Task SetFatigueAsync(Rig rig, long characterId, JumpFatigueState state)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).SaveAsync(connection, transaction, characterId, state);
        await transaction.CommitAsync();
    }

    /// <summary>The Rorqual (SDE 28352), the jump freighter's group 883 hull that the economizers fit, and the oxygen isotopes it burns (SDE 866 of the hull).</summary>
    private const int Rorqual = 28_352, Oxygen = 17_887;

    /// <summary>A jump drive hull (a Revelation by default) in space, with its fleet, its fuel in the fuel bay and the given fuel units.</summary>
    private static async Task<(ClientSession Session, Eve.Characters.Created Character, long Ship, string Bound)> JumperAsync(
        Rig rig, long fuel, int? lowSlot = null, int hull = Revelation, int fuelType = Helium, int? generator = null, long strontium = 0, int account = 1, string name = "Space Tester", int sessionId = 1)
    {
        var character = await rig.NewCharacterAsync(name: name, account: account, shipTypeId: hull);
        var ship = character.ShipId;
        if (lowSlot is not null)
        {
            var requirement = lowSlot == 11_295
                ? new Eve.Skills.CharacterSkill(3_394, 2, 0)
                : new Eve.Skills.CharacterSkill(21_610, 1, 0);
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId, [requirement]);
            await transaction.CommitAsync();
        }
        // the fuel goes into the fuel bay, and a module into a high slot, while the ship is docked, as the client moves them
        if (fuel > 0)
        {
            var stack = (await rig.Ships.GrantAsync(character.CharacterId, fuelType, fuel, singleton: false))!.Single().After;
            Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, stack.Id, Rig.Station, ship, FuelBayFlag, fuel));
        }
        if (lowSlot is { } module)
        {
            var fitted = (await rig.Ships.GrantAsync(character.CharacterId, module, 1, singleton: true))!.Single().After;
            var fit = await rig.Ships.MoveAsync(character.CharacterId, fitted.Id, Rig.Station, ship, Eve.Inventory.ItemFlags.LowSlot0, 1);
            Assert.True(fit is Eve.Ships.ShipChanged, fit is Eve.Ships.ShipRefused refused ? $"the low-slot module is refused: {refused.Reason} {refused.Fit}" : fit.ToString());
            await SetModuleStateAsync(rig, fitted.Id, Eve.Dogma.ItemState.Online);
        }
        if (generator is { } portal)
        {
            // a jump portal generator needs Jump Portal Generation at level one, and it fits a high slot
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await rig.Skills.GrantAsync(connection, transaction, character.CharacterId, [new Eve.Skills.CharacterSkill(24_562, 1, 0)]);
                await transaction.CommitAsync();
            }
            var fitted = (await rig.Ships.GrantAsync(character.CharacterId, portal, 1, singleton: true))!.Single().After;
            var fit = await rig.Ships.MoveAsync(character.CharacterId, fitted.Id, Rig.Station, ship, Eve.Inventory.ItemFlags.HiSlot0, 1);
            Assert.True(fit is Eve.Ships.ShipChanged, fit is Eve.Ships.ShipRefused refused ? $"the generator is refused: {refused.Reason} {refused.Fit}" : fit.ToString());
            await SetModuleStateAsync(rig, fitted.Id, Eve.Dogma.ItemState.Online);
        }
        if (strontium > 0)
        {
            var stack = (await rig.Ships.GrantAsync(character.CharacterId, 16_275, strontium, singleton: false))!.Single().After;
            Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, stack.Id, Rig.Station, ship, FuelBayFlag, strontium));
        }
        var session = await rig.SessionAsync(character, sessionId);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        rig.Space.Transitions.EndSessionChange((ulong)session.SessionId);
        await rig.BindBeyonceAsync(session);
        return (session, character, ship, oid);
    }

    /// <summary>The fleet a character is in, or a new one they lead (the login may already have put them in one).</summary>
    private static async Task FleetOfAsync(Rig rig, long characterId)
    {
        var fleet = await rig.FleetStore.FleetIdForCharacterAsync(characterId) ?? await rig.FleetStore.CreateAsync(characterId);
        Assert.True(fleet > 0);
    }

    private static async Task LightAsync(Rig rig, long field, long owner, long ship, int type = 21_094)
    {
        await rig.Deployed.SaveAsync(new DeployedRecord(
            field, "cyno_field", Destination, "Cynosural Field", type, 2_020, [SolarSystemCatalog.MetersPerLightYear, 0, 0], 250, owner, 0, 0, ship,
            rig.Now + 10 * Minute, ActivateAtMs: rig.Now));
    }

    [PgFact]
    public async Task A_drive_with_insufficient_capacitor_reports_the_need_and_charge_without_leaving()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        rig.Sim.CynoJumpAnswer = new CommandReply(false, 0, "NOT_ENOUGH_CAPACITOR")
        {
            JumpCapacitor = (9_500, 8_032.1234564),
        };

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Drive(rig).JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None));
        Assert.Equal("JumpNotEnoughCap", error.Error.UserErrorMessage);
        var arguments = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header).Items[1]).Items;
        var values = Assert.IsType<PyDict>(arguments[1]).Entries.ToDictionary(entry => Assert.IsType<PyStr>(entry.Key).Value, entry => entry.Value);
        Assert.Equal(new PyReal(9_500), values["need"]);
        Assert.Equal(new PyReal(8_032.123456), values["got"]);
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(JumpFatigueState.None, await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(character.CharacterId));
        Assert.DoesNotContain(Events.Of(session), entry => entry.Name is "OnJumpQueueUpdate" or "OnJumpTimersUpdated");
    }

    [PgFact]
    public async Task A_revelation_jumps_to_its_fleets_lit_field_pays_the_fuel_and_cools_down()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var drive = Drive(rig);
        rig.Sim.Heard.Clear();

        var answer = await drive.JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);

        // the spool is asked of the simulation: the field, its system, the drive's spool and the capacitor share (the Revelation's 95 %, no operation skill)
        var spool = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);
        Assert.Equal(SimCommands.CynoJump, spool.Code);
        Assert.Equal(new double[] { Field, Destination, Spool, 0.95 }, spool.Args.ToArray());
        Assert.IsType<PyTuple>(answer);
        var departure = Events.Of(session, clear: false)
            .Where(entry => entry.Name is "OnItemChange" or "OnJumpQueueUpdate").ToArray();
        Assert.Equal(new PyInt(480), Assert.Single(departure, entry => entry.Name == "OnJumpQueueUpdate").Args[4]);
        Assert.DoesNotContain(departure, entry => entry.Name == "OnItemChange");
        // one light year: 3 000 units of helium (the hull's 868), and the fatigue and the cooldown of two steps
        Assert.Equal(47_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        var fatigue = new PgJumpFatigueStore(rig.Source, rig.SpaceSchema);
        Assert.Equal(JumpFatigueState.None, await fatigue.GetAsync(character.CharacterId));
        Assert.DoesNotContain(Events.Of(session), entry => entry.Name == "OnJumpTimersUpdated");

        rig.Now += Spool;
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, Origin, 0, Destination, 0));
        await rig.Space.QuiesceAsync();

        Assert.Equal(Destination, session.GetInt("solarsystemid"));
        var state = await fatigue.GetAsync(character.CharacterId);
        Assert.Equal((rig.Now + 20 * Minute, rig.Now + 2 * Minute), (state.FatigueUntilMs, state.CooldownUntilMs));
        var notices = Events.Of(session).Where(entry => entry.Name is "OnItemChange" or "OnJumpTimersUpdated").ToArray();
        Assert.Equal(["OnItemChange", "OnItemChange", "OnJumpTimersUpdated"], notices.Select(entry => entry.Name));
        var timers = Assert.Single(notices, entry => entry.Name == "OnJumpTimersUpdated");
        Assert.Equal("clientID", timers.IdType);
        Assert.Equal(new PyValue[]
        {
            new PyLong(Py.FileTimeFromUnixMs(rig.Now + 2 * Minute)), new PyLong(Py.FileTimeFromUnixMs(rig.Now + 20 * Minute)), new PyLong(Py.FileTimeFromUnixMs(rig.Now)),
        }, timers.Args);
    }

    [PgFact]
    public async Task A_jump_at_the_v24_range_limit_is_allowed()
    {
        const double v24LightYearMeters = 9_460_000_000_000_000.0;

        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        await rig.Statics.EnsureTypesAsync([Revelation, JumpDriveRules.FuelConservationSkill], CancellationToken.None);
        var hull = rig.Statics.Type(Revelation)!;
        var range = hull.Attributes[JumpDriveRules.RangeAttribute];
        var fuelPerLightYear = hull.Attributes[JumpDriveRules.FuelPerLightYearAttribute];
        var conservation = rig.Statics.Type(JumpDriveRules.FuelConservationSkill)!;
        var conservationPerLevel = conservation.Attributes[JumpDriveRules.FuelBonusAttribute] / 100;
        var systems = new SolarSystemCatalog([
            new SolarSystemInfo(Origin, "Test Origin", 1, 1, -0.5),
            new SolarSystemInfo(Destination, "Test Destination", 1, 1, -0.4, X: range * v24LightYearMeters),
        ]);
        var beyonceOid = await rig.BindBeyonceAsync(session);
        rig.Space.JumpDrive = Drive(rig, systemCatalog: systems);
        rig.Sim.Heard.Clear();

        var answer = await rig.RegisteredCallAsync(session, beyonceOid, "CmdJumpToFleetModuleBeacon",
            new PyLong(character.CharacterId), new PyLong(Field), new PyInt(Destination));

        Assert.IsType<PyTuple>(answer);
        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);
        var lightYears = systems.LightYearsBetween(Origin, Destination)!.Value;
        var fuel = JumpDriveRules.FuelQuantity(lightYears, fuelPerLightYear, 0, conservationPerLevel, 0, 1.0);
        Assert.Equal(50_000 - fuel, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
    }

    [PgFact]
    public async Task A_jump_just_beyond_the_v24_range_is_refused_without_consuming_fuel_or_setting_fatigue()
    {
        const double v24LightYearMeters = 9_460_000_000_000_000.0;

        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        await rig.Statics.EnsureTypesAsync([Revelation], CancellationToken.None);
        var range = rig.Statics.Type(Revelation)!.Attributes[JumpDriveRules.RangeAttribute];
        var systems = new SolarSystemCatalog([
            new SolarSystemInfo(Origin, "Test Origin", 1, 1, -0.5),
            new SolarSystemInfo(Destination, "Test Destination", 1, 1, -0.4, X: range * 1.00001 * v24LightYearMeters),
        ]);
        var beyonceOid = await rig.BindBeyonceAsync(session);
        rig.Space.JumpDrive = Drive(rig, systemCatalog: systems);
        rig.Sim.Heard.Clear();

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(
            () => rig.RegisteredCallAsync(session, beyonceOid, "CmdJumpToFleetModuleBeacon",
                new PyLong(character.CharacterId), new PyLong(Field), new PyInt(Destination)));

        Assert.Contains("out of your jump drive's range", Texts(refused.Error.Payload));
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(JumpFatigueState.None, await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(character.CharacterId));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);
        Assert.DoesNotContain(Events.Of(session), timer => timer.Name == "OnJumpTimersUpdated");
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_spool_in_progress_is_kept_and_a_restart_refunds_its_fuel_and_restores_the_fatigue(bool shipMissing)
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var spools = new PgJumpSpoolStore(rig.Source, rig.SpaceSchema);
        var start = rig.Now;
        await Drive(rig).JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);

        // the spool is kept with its end, its fuel and the fatigue state it replaced
        var pending = Assert.Single(await spools.ListAsync());
        Assert.Equal((Field, Destination, start + (long)Spool), (pending.FieldId, pending.DestinationSystem, pending.EndsAtMs));
        Assert.Equal(JumpFatigueState.None, pending.Prior);
        Assert.Equal(47_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));

        var owner = (await rig.Characters.GetAsync(character.CharacterId))!;
        if (shipMissing)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Items.DeleteAsync(connection, transaction, ship);
            await transaction.CommitAsync();
        }
        await Task.WhenAll(Drive(rig).CancelInterruptedAsync(), Drive(rig).CancelInterruptedAsync());

        if (shipMissing)
        {
            Assert.Equal(3_000, (await rig.Items.InLocationAsync(owner.HomeStationId, character.CharacterId))
                .Where(item => item.TypeId == Helium && item.Flag == ItemFlags.Hangar).Sum(item => item.Quantity));
        }
        else
            Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(JumpFatigueState.None, await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(character.CharacterId));
        Assert.Empty(await spools.ListAsync());
    }

    [PgFact]
    public async Task A_completed_spool_is_forgotten_and_a_sweep_refunds_only_a_spool_the_simulation_lost()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var spools = new PgJumpSpoolStore(rig.Source, rig.SpaceSchema);
        var drive = Drive(rig);
        var start = rig.Now;
        await drive.JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);

        // within the grace after the spool ends the simulation may still be jumping the ship: nothing is taken back
        rig.Now = start + (long)Spool + 30_000;
        await drive.SweepAsync();
        Assert.Single(await spools.ListAsync());

        // the ship jumped: the spool is forgotten, and a later sweep has nothing to refund
        await drive.ArrivedAsync(character.CharacterId);
        rig.Now = start + (long)Spool + 120_000;
        await drive.SweepAsync();
        Assert.Empty(await spools.ListAsync());
        Assert.Equal(47_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));

        // a second spool the simulation lost (the pilot left before it ended) is refunded once the grace is over
        var second = rig.Now;
        await drive.JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);
        Assert.Equal(44_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        rig.Now = second + (long)Spool + 61_000;
        await drive.SweepAsync();
        Assert.Empty(await spools.ListAsync());
        Assert.Equal(47_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
    }

    [PgFact]
    public async Task A_jump_freighter_can_leave_highsec_and_pays_the_client_dogma_fuel_cost()
    {
        const int rhea = 28_844, nitrogen = 17_888;
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 10_000, hull: rhea, fuelType: nitrogen);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                [new(29_029, 5, 0), new(JumpDriveRules.FuelConservationSkill, 5, 0)]);
            await transaction.CommitAsync();
        }
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var systems = new SolarSystemCatalog([
            new SolarSystemInfo(Origin, "Test Origin", 1, 1, 0.9),
            new SolarSystemInfo(Destination, "Test Destination", 1, 1, 0.3,
                X: 0.903259 * SolarSystemCatalog.MetersPerLightYear),
        ]);

        await Drive(rig, systemCatalog: systems).JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);

        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);
        Assert.Equal(10_000 - 2_258, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, nitrogen));
    }

    [PgFact]
    public async Task A_cyno_arrival_does_not_report_a_jump_cloak()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var drive = Drive(rig);
        rig.Space.JumpDrive = drive;
        await drive.JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);
        Events.Of(session);

        rig.Sim.Say(new SimJumped((ulong)session.SessionId, Origin, 0, Destination, 0));
        await rig.Space.QuiesceAsync();

        Assert.Equal(Destination, session.GetInt("solarsystemid"));
        Assert.DoesNotContain(Events.Of(session), entry => entry.Name == "OnJumpCloakUpdated");
        await Drive(rig).CancelInterruptedAsync();
        Assert.Equal(47_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(Destination, (await rig.Items.GetAsync(ship))!.LocationId);
    }

    [PgFact]
    public async Task A_failed_spool_removal_rolls_back_arrival_before_restart_refunds_the_jump()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var drive = Drive(rig);
        rig.Space.JumpDrive = drive;
        await drive.JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);

        await using (var hide = rig.Source.CreateCommand($"ALTER TABLE {rig.SpaceSchema}.jump_spool RENAME TO unavailable_spool"))
            await hide.ExecuteNonQueryAsync();
        try
        {
            rig.Sim.Say(new SimJumped((ulong)session.SessionId, Origin, 0, Destination, 0));
            await rig.Space.QuiesceAsync();
            Assert.Equal(Origin, (await rig.Characters.GetAsync(character.CharacterId))!.SolarSystemId);
            Assert.Equal(Origin, (await rig.Items.GetAsync(ship))!.LocationId);
        }
        finally
        {
            await using var restore = rig.Source.CreateCommand($"ALTER TABLE {rig.SpaceSchema}.unavailable_spool RENAME TO jump_spool");
            await restore.ExecuteNonQueryAsync();
        }

        await Drive(rig).CancelInterruptedAsync();
        await Drive(rig).CancelInterruptedAsync();
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(JumpFatigueState.None, await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(character.CharacterId));
    }

    [PgFact]
    public async Task A_refunded_spool_leaves_the_online_pilots_timers_unchanged()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var drive = Drive(rig, id => id == character.CharacterId ? session : null);
        await drive.JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);
        Assert.DoesNotContain(Events.Of(session), entry => entry.Name == "OnJumpTimersUpdated");

        rig.Now += Spool + SpaceJumpDrive.SpoolGraceMs + 1;
        await drive.SweepAsync();
        await drive.SweepAsync();

        Assert.DoesNotContain(Events.Of(session), entry => entry.Name == "OnJumpTimersUpdated");
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
    }

    [PgFact]
    public async Task A_jump_floors_fractional_fuel_without_overcharging_a_whole_isotope()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var systems = new SolarSystemCatalog([
            new SolarSystemInfo(Origin, "Test Origin", 1, 1, -0.5, 0, 0, 0, 0),
            new SolarSystemInfo(Destination, "Test Destination", 1, 1, -0.4, 0, 1.0001 * SolarSystemCatalog.MetersPerLightYear, 0, 0),
        ]);

        await Drive(rig, systemCatalog: systems).JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);

        Assert.Equal(47_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
    }

    [PgFact]
    public async Task A_fitted_economizer_takes_its_share_of_the_fuel_before_the_rounding()
    {
        await using var rig = await Rig.CreateAsync();
        // a Limited Jump Drive Economizer (SDE 34122, a bonus of 4 percent) fitted in a low slot; the economizers fit only a Rorqual or a jump freighter (SDE 1298, 1299)
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, lowSlot: 34_122, hull: Rorqual, fuelType: Oxygen);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        await Drive(rig).JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);
        // one light year is 4 000 units of the Rorqual (SDE 868); level one of Jump Fuel Conservation takes 10 percent and the economizer 4 percent: 3 456
        Assert.Equal(50_000 - 3_456, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Oxygen));
    }

    /// <summary>The Avatar (SDE 11567), a Titan, and its Jump Portal Generator (SDE 23953): the bridging hull of the bridge tests.</summary>
    private const int Avatar = 11_567, PortalGenerator = 23_953, Ibis = 601;

    /// <summary>The bridges of a rig (the fleet and the simulation of the rig; no session is told of them).</summary>
    private static SpaceBridges Bridges(Rig rig, Func<long, ClientSession?>? sessionOf = null) => new(
        rig.Ships, rig.Modules, rig.Statics, rig.Deployed, new PgJumpFatigueStore(rig.Source, rig.SpaceSchema),
        new PgJumpSpoolStore(rig.Source, rig.SpaceSchema), rig.Scheduler, Systems(), rig.Skills, rig.Source, rig.Space,
        rig.FleetStore, () => rig.Now, null, sessionOf);

    [PgFact]
    public async Task A_structure_beacon_bridge_rechecks_the_jammer_before_passenger_fuel()
    {
        using var localTimers = Rig.CooldownElapsedTimers();
        await using var rig = await Rig.CreateAsync(localTimers: localTimers);
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar,
            fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId))!.Value;
        var (passenger, member, _, bound) = await JumperAsync(rig, fuel: 0, hull: Ibis,
            account: 2, name: nameof(CynoJumpHostTests), sessionId: 2);
        var wing = await rig.FleetStore.CreateWingAsync(fleet, character.CharacterId);
        var squad = await rig.FleetStore.CreateSquadAsync(fleet, character.CharacterId, wing);
        Assert.True(await rig.FleetStore.InviteAsync(fleet, character.CharacterId, member.CharacterId,
            wing, squad, Eve.Services.Space.FleetStore.Member));
        Assert.NotNull(await rig.FleetStore.JoinAsync(fleet, member.CharacterId));

        var bridge = Bridges(rig);
        var online = true;
        var jammerSince = rig.Now - Eve.Structures.StructureJammer.WarmupMs + 1_000;
        bridge.StructureBeaconAsync = (_, _) => ValueTask.FromResult<StructureBeaconInfo?>(
            new StructureBeaconInfo(PharoluxBeaconType, Destination, online));
        rig.Space.CynoJammedAsync = (_, _) => ValueTask.FromResult(
            Eve.Structures.StructureJammer.StateAt(jammerSince, rig.Now) == 0);
        await bridge.OpenStructureAsync(session, StructureBeacon, PharoluxBeaconType, Destination, CancellationToken.None);
        var initialFuel = await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium);

        rig.Now += 1_000;
        rig.Sim.Heard.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            bridge.JumpThroughAsync(passenger, ship, StructureBeacon, Destination, bound, CancellationToken.None));
        Assert.Equal(initialFuel, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.BridgeJump);

        online = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            bridge.JumpThroughAsync(passenger, ship, StructureBeacon, Destination, bound, CancellationToken.None));
        Assert.Equal(initialFuel, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.BridgeJump);

        online = true;
        jammerSince = rig.Now - Eve.Structures.StructureJammer.WarmupMs + 1;
        var checkedBeacon = false;
        bridge.StructureBeaconAsync = (_, _) =>
        {
            if (checkedBeacon)
                rig.Now++;
            checkedBeacon = true;
            return ValueTask.FromResult<StructureBeaconInfo?>(new StructureBeaconInfo(PharoluxBeaconType, Destination, true));
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            bridge.JumpThroughAsync(passenger, ship, StructureBeacon, Destination, bound, CancellationToken.None));
        Assert.Equal(initialFuel, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.BridgeJump);

        rig.Space.CynoJammedAsync = (_, _) => ValueTask.FromResult(false);
        await bridge.JumpThroughAsync(passenger, ship, StructureBeacon, Destination, bound, CancellationToken.None);
        Assert.True(await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium) < initialFuel);
        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.BridgeJump);

        var origin = (await rig.Characters.GetAsync(member.CharacterId))!.SolarSystemId;
        rig.Space.CynoJammedAsync = (_, _) => ValueTask.FromResult(true);
        rig.Sim.Deliver(new SimJumped((ulong)passenger.SessionId, origin, 0, Destination, 0));
        await rig.Space.QuiesceAsync();
        Assert.True(passenger.IsClosed);
        Assert.Equal(origin, (await rig.Characters.GetAsync(member.CharacterId))!.SolarSystemId);
        Assert.Equal(initialFuel, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        var restored = await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(member.CharacterId);
        Assert.Equal(0, restored.CooldownUntilMs);
    }

    [PgTheory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task A_titan_bridge_charges_for_completed_passage_and_refunds_interrupted_passage(
        bool countdownStoreUnavailable, bool interrupted, bool plated)
    {
        using var localTimers = Rig.CooldownElapsedTimers();
        await using var rig = await Rig.CreateAsync(localTimers: localTimers);
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId))!.Value;
        var (passengerSession, passengerCharacter, passengerShip, passengerOid) = await JumperAsync(
            rig, fuel: 0, hull: plated ? 603 : Ibis, account: 2, name: "Fleetmate", sessionId: 2,
            lowSlot: plated ? 11_295 : null);
        // a fleetmate joins by an invitation to a wing and a squad (the fleet tests' pattern)
        var wing = await rig.FleetStore.CreateWingAsync(fleet, character.CharacterId);
        var squad = await rig.FleetStore.CreateSquadAsync(fleet, character.CharacterId, wing);
        Assert.True(await rig.FleetStore.InviteAsync(fleet, character.CharacterId, passengerCharacter.CharacterId, wing, squad, Eve.Services.Space.FleetStore.Member));
        Assert.NotNull(await rig.FleetStore.JoinAsync(fleet, passengerCharacter.CharacterId));
        Assert.Equal(fleet, await rig.FleetStore.FleetIdForCharacterAsync(passengerCharacter.CharacterId));
        var bridges = Bridges(rig, id => id == character.CharacterId ? session : null);
        rig.Sim.Heard.Clear();

        await bridges.OpenAsync(session, Field, Destination, CancellationToken.None);

        // the field, its system, the bridge's minute, the Titan's hold of the same minute, and the module's 1 000 GJ of capacitor
        var opened = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.OpenBridge);
        Assert.Equal(new double[] { Field, Destination, 60_000, 60_000, 2_500, 1_000 }, opened.Args.ToArray());
        // the activation takes 450 Strontium (500 less 10 percent at Jump Portal Generation level one, SDE 1775)
        Assert.Equal(50, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275));
        Assert.Single(bridges.Open);

        // SDE 3396210: Merlin mass 997,000 kg plus 140,000 kg from the 200mm plate (796).
        // At one light year this costs ceil(5.1165) = 6, versus ceil(4.4865) = 5 without the plate.
        var expectedFuel = (long)Math.Ceiling((plated ? 997_000 + 140_000 : 1_163_000) * 1.5e-9 * 3_000);
        Events.Of(session);
        rig.Sim.Heard.Clear();
        // DistanceBetween measures the gap between both hulls. Place the passenger exactly at the limit.
        rig.Sim.PositionAnswers[ship] = [0, 0, 0];
        rig.Sim.PositionRadiusAnswers[ship] = 6_800;
        rig.Sim.PositionRadiusAnswers[passengerShip] = 50;
        rig.Sim.PositionAnswers[passengerShip] = [6_800 + 50 + 2_500, 0, 0];
        bool? competingDebit = null;
        rig.Sim.BridgeJumpHandler = async (_, cancellationToken) =>
        {
            competingDebit = await rig.Ships.DebitFuelAsync(character.CharacterId, ship, Helium, 50_000, cancellationToken);
            return rig.Sim.CynoJumpAnswer;
        };
        await using var unavailable = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: rig.SchedulerSchema + "_missing");
        if (countdownStoreUnavailable) rig.Space.TimedActions = unavailable;
        var answer = await bridges.JumpThroughAsync(passengerSession, ship, Field, Destination, passengerOid, CancellationToken.None);
        rig.Space.TimedActions = rig.Scheduler;
        Assert.IsType<PyTuple>(answer);
        Assert.False(competingDebit);
        var passage = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.BridgeJump);
        Assert.Equal(new double[] { ship, Field, Destination }, passage.Args.ToArray());
        Assert.Equal(50_000 - expectedFuel, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        var fuelChanged = Assert.Single(Events.Of(session), entry => entry.Name == "OnItemChange");
        var fuelRow = Assert.IsType<PyPackedRow>(fuelChanged.Args[0]).Fields().ToDictionary();
        Assert.Equal(50_000 - expectedFuel, Events.Number(fuelRow["quantity"]));
        Assert.Contains(Assert.IsType<PyDict>(fuelChanged.Args[1]).Entries,
            pair => pair.Key == new PyInt(9) && Events.Number(pair.Value) == 50_000);

        var state = await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(passengerCharacter.CharacterId);
        Assert.Equal((rig.Now + 20 * Minute, rig.Now + 2 * Minute), (state.FatigueUntilMs, state.CooldownUntilMs));
        // the passenger's client is told its jump timers as the GetTimers tuple: the activation, the fatigue, and when they were written (FILETIMEs)
        var timers = Assert.Single(Events.Of(passengerSession), timer => timer.Name == "OnJumpTimersUpdated");
        Assert.Equal("clientID", timers.IdType);
        Assert.Equal(new PyValue[]
        {
            new PyLong(Py.FileTimeFromUnixMs(rig.Now + 2 * Minute)), new PyLong(Py.FileTimeFromUnixMs(rig.Now + 20 * Minute)), new PyLong(Py.FileTimeFromUnixMs(rig.Now)),
        }, timers.Args);

        if (!interrupted)
        {
            rig.Sim.Say(new SimJumped((ulong)passengerSession.SessionId, Origin, 0, Destination, 0));
            await rig.Space.QuiesceAsync();
        }
        await Drive(rig).CancelInterruptedAsync();
        await Drive(rig).CancelInterruptedAsync();
        Assert.Empty(await new PgJumpSpoolStore(rig.Source, rig.SpaceSchema).ListAsync());
        Assert.Equal(interrupted ? Origin : Destination, (await rig.Items.GetAsync(passengerShip))!.LocationId);
        Assert.Equal(interrupted ? 50_000 : 50_000 - expectedFuel, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(0, await rig.Ships.FuelHeldAsync(passengerCharacter.CharacterId, passengerShip, Helium));
        Assert.Equal(interrupted ? JumpFatigueState.None : state,
            await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(passengerCharacter.CharacterId));
    }

    [PgFact]
    public async Task A_titan_bridge_reserves_its_activation_fuel_before_the_simulation_opens_it()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var bridges = Bridges(rig);
        bool? competingDebit = null;
        rig.Sim.OpenBridgeHandler = async (_, cancellationToken) =>
        {
            competingDebit = await rig.Ships.DebitFuelAsync(character.CharacterId, ship, 16_275, 100, cancellationToken);
            return rig.Sim.CynoJumpAnswer;
        };

        await bridges.OpenAsync(session, Field, Destination, CancellationToken.None);

        Assert.False(competingDebit);
        Assert.Equal(50, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275));
        Assert.Single(bridges.Open);
        rig.Space.Bridges = bridges;
        rig.Sim.Lose();
        await rig.Space.QuiesceAsync();
        Assert.Empty(bridges.Open);
        bridges.RegisterActivationRecovery();
        rig.Now += 120_000;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(50, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275));
    }

    [PgFact]
    public async Task A_portal_generator_cannot_open_a_second_bridge_while_its_first_bridge_is_active()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 1_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var bridges = Bridges(rig);

        await bridges.OpenAsync(session, Field, Destination, CancellationToken.None);
        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => bridges.OpenAsync(session, Field, Destination, CancellationToken.None));

        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.OpenBridge);
        Assert.Equal(550, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275));
        Assert.Single(bridges.Open);
    }

    [PgFact]
    public async Task A_bridge_owner_cannot_pass_the_bridging_ship_through_its_own_bridge()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var bridges = Bridges(rig);
        await bridges.OpenAsync(session, Field, Destination, CancellationToken.None);
        rig.Sim.Heard.Clear();

        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => bridges.JumpThroughAsync(session, ship, Field, Destination, null, CancellationToken.None));

        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.BridgeJump);
        Assert.Equal(50, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275));
    }

    [PgFact]
    public async Task A_bridge_passenger_must_be_within_2500_metres()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        var (passengerSession, passenger, passengerShip, _) = await JumperAsync(rig, fuel: 0, hull: Ibis, account: 2, name: "Bridge Passenger", sessionId: 2);
        var fleet = await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId) ?? await rig.FleetStore.CreateAsync(character.CharacterId);
        var wing = await rig.FleetStore.CreateWingAsync(fleet, character.CharacterId);
        var squad = await rig.FleetStore.CreateSquadAsync(fleet, character.CharacterId, wing);
        Assert.True(await rig.FleetStore.InviteAsync(fleet, character.CharacterId, passenger.CharacterId, wing, squad, Eve.Services.Space.FleetStore.Member));
        Assert.NotNull(await rig.FleetStore.JoinAsync(fleet, passenger.CharacterId));
        await LightAsync(rig, Field, character.CharacterId, ship);
        var bridges = Bridges(rig);
        await bridges.OpenAsync(session, Field, Destination, CancellationToken.None);
        rig.Sim.PositionAnswers[ship] = [0, 0, 0];
        rig.Sim.PositionRadiusAnswers[ship] = 6_800;
        rig.Sim.PositionRadiusAnswers[passengerShip] = 50;
        rig.Sim.PositionAnswers[passengerShip] = [6_800 + 50 + 2_501, 0, 0];
        rig.Sim.Heard.Clear();

        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => bridges.JumpThroughAsync(passengerSession, ship, Field, Destination, null, CancellationToken.None));

        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.BridgeJump);
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
    }

    [PgFact]
    public async Task A_titan_with_jump_portal_generation_five_can_open_its_bridge_with_250_strontium()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 0, hull: Avatar, generator: PortalGenerator, strontium: 250);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                [new(JumpDriveRules.JumpPortalGenerationSkill, 5, 0)]);
            await transaction.CommitAsync();
        }
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);

        await Bridges(rig).OpenAsync(session, Field, Destination, CancellationToken.None);

        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.OpenBridge);
        Assert.Equal(0, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275));
    }

    [PgFact]
    public async Task A_jump_portal_generator_must_be_online_before_the_ship_can_open_a_bridge()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        var generator = (await rig.Ships.FittedModulesAsync(character.CharacterId, ship)).Single(module => module.TypeId == PortalGenerator);
        await SetModuleStateAsync(rig, generator.ItemId, Eve.Dogma.ItemState.Offline);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        rig.Sim.Heard.Clear();

        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => Bridges(rig).OpenAsync(session, Field, Destination, CancellationToken.None));

        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.OpenBridge);
        Assert.Equal(500, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275));
    }

    [PgFact]
    public async Task An_offline_economizer_does_not_reduce_jump_drive_fuel()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, lowSlot: 34_122, hull: Rorqual, fuelType: Oxygen);
        var economizer = (await rig.Ships.FittedModulesAsync(character.CharacterId, ship)).Single(module => module.TypeId == 34_122);
        await SetModuleStateAsync(rig, economizer.ItemId, Eve.Dogma.ItemState.Offline);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);

        await Drive(rig).JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);

        Assert.Equal(46_400, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Oxygen));
    }

    [PgFact]
    public async Task An_interrupted_bridge_open_refunds_activation_fuel_once_even_if_the_refusal_arrives_late()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar,
            fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var bridges = Bridges(rig);
        bridges.RegisterActivationRecovery();
        rig.Sim.OpenBridgeHandler = async (_, token) =>
        {
            Assert.Equal(50, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275, token));
            rig.Now += 120_000;
            await rig.Scheduler.RunDueAsync();
            Assert.Equal(500, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275, token));
            return new CommandReply(false, 0, "WARP_DISRUPTED_BY_BUBBLE");
        };
        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => bridges.OpenAsync(session, Field, Destination, CancellationToken.None));
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(500, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275));
    }

    [PgFact]
    public async Task A_simulation_refusal_of_a_bridge_open_refunds_its_reserved_activation_fuel()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        rig.Sim.CynoJumpAnswer = new CommandReply(false, 0, "WARP_DISRUPTED_BY_BUBBLE");

        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => Bridges(rig).OpenAsync(session, Field, Destination, CancellationToken.None));

        Assert.Equal(500, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, 16_275));
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_expired_bridge_target_or_a_simulation_refusal_leaves_fuel_and_fatigue_intact(bool expiredTarget)
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId))!.Value;
        var (passengerSession, passenger, _, passengerOid) = await JumperAsync(rig, fuel: 0, hull: Ibis, account: 2, name: "Fleetmate", sessionId: 2);
        var wing = await rig.FleetStore.CreateWingAsync(fleet, character.CharacterId);
        var squad = await rig.FleetStore.CreateSquadAsync(fleet, character.CharacterId, wing);
        Assert.True(await rig.FleetStore.InviteAsync(fleet, character.CharacterId, passenger.CharacterId, wing, squad, Eve.Services.Space.FleetStore.Member));
        Assert.NotNull(await rig.FleetStore.JoinAsync(fleet, passenger.CharacterId));
        var bridges = Bridges(rig, id => id == character.CharacterId ? session : null);
        await bridges.OpenAsync(session, Field, Destination, CancellationToken.None);
        if (expiredTarget)
        {
            var field = (await rig.Deployed.GetAsync(Field))!;
            await rig.Deployed.SaveAsync(field with { ExpiresAtMs = rig.Now });
        }
        rig.Sim.CynoJumpAnswer = new CommandReply(false, 0, "WARP_DISRUPTED_BY_BUBBLE");
        rig.Sim.Heard.Clear();
        Events.Of(session);

        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => bridges.JumpThroughAsync(passengerSession, ship, Field, Destination, passengerOid, CancellationToken.None));

        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(JumpFatigueState.None, await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(passenger.CharacterId));
        Assert.DoesNotContain(Events.Of(passengerSession), timer => timer.Name == "OnJumpTimersUpdated");
        Assert.Single(bridges.Open);
        var fuelChanges = Events.Of(session).Where(entry => entry.Name == "OnItemChange").ToArray();
        if (expiredTarget)
        {
            Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.BridgeJump);
            Assert.Empty(fuelChanges);
        }
        else
        {
            Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.BridgeJump);
            Assert.Equal(2, fuelChanges.Length);
            var debit = Assert.IsType<PyPackedRow>(fuelChanges[0].Args[0]).Fields().ToDictionary();
            var refund = Assert.IsType<PyPackedRow>(fuelChanges[1].Args[0]).Fields().ToDictionary();
            Assert.Equal(ship, Events.Number(refund["locationID"]));
            Assert.Equal(50_000, Events.Number(debit["quantity"]) + Events.Number(refund["quantity"]));
        }
    }

    [PgFact]
    public async Task A_bridge_is_closed_when_its_minute_is_up_and_a_passenger_is_then_refused()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var bridges = Bridges(rig);
        await bridges.OpenAsync(session, Field, Destination, CancellationToken.None);
        Assert.Single(bridges.Open);

        rig.Now += 61_000;
        await bridges.SweepAsync();
        Assert.Empty(bridges.Open);
        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => bridges.JumpThroughAsync(session, ship, Field, Destination, oid, CancellationToken.None));
    }

    /// <summary>The Redeemer (SDE 22428), a Black Ops battleship, and its Covert Jump Portal Generator (SDE 28652): the conduit of the conduit tests.</summary>
    private const int Redeemer = 22_428, CovertGenerator = 28_652;

    /// <summary>The conduit service of a rig; the passenger's session is the one the fleet is told of.</summary>
    private static SpaceConduits Conduits(Rig rig, long passengerCharacter, ClientSession passengerSession) =>
        Conduits(rig, id => id == passengerCharacter ? passengerSession : null);

    private static SpaceConduits Conduits(Rig rig, Func<long, ClientSession?>? sessionOf = null, double distance = 1)
    {
        rig.Sim.ConduitJumpHandler ??= (command, _) => Task.FromResult(ArriveConduit(rig, command));
        return new(rig.Ships, rig.Modules, rig.Statics, rig.Deployed, new PgJumpFatigueStore(rig.Source, rig.SpaceSchema),
            Systems(distance), rig.Skills, rig.Source, rig.Space, rig.FleetStore, () => rig.Now, null, sessionOf);
    }

    private static ulong[] ConduitSessions(Rig rig, SimCommand command) =>
        command.Args.ToArray().Skip(4)
            .Select(ship => (ulong)rig.Space.SessionOfShip((long)ship)!.SessionId)
            .Prepend(command.SessionId).ToArray();

    private static CommandReply ArriveConduit(Rig rig, SimCommand command)
    {
        var reply = rig.Sim.CynoJumpAnswer;
        if (!reply.Accepted)
            return reply;

        var destination = (int)command.Args.ToArray()[1];
        foreach (var jumper in ConduitSessions(rig, command))
            rig.Sim.Say(new SimJumped(jumper, Origin, 0, destination, 0));
        return reply with { DestinationSystem = destination };
    }

    /// <summary>A fleetmate joins a fleet by an invitation to its wing and squad (the fleet tests' pattern).</summary>
    private static async Task JoinFleetAsync(Rig rig, long fleet, long leader, long character)
    {
        var wing = await rig.FleetStore.CreateWingAsync(fleet, leader);
        var squad = await rig.FleetStore.CreateSquadAsync(fleet, leader, wing);
        Assert.True(await rig.FleetStore.InviteAsync(fleet, leader, character, wing, squad, Eve.Services.Space.FleetStore.Member));
        Assert.NotNull(await rig.FleetStore.JoinAsync(fleet, character));
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_black_ops_conduit_takes_the_fleetmate_in_range_through_with_it_at_once(bool countdownStoreUnavailable)
    {
        using var timers = Rig.CooldownElapsedTimers();
        await using var rig = await Rig.CreateAsync(localTimers: timers);
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, hull: Redeemer, fuelType: Helium, generator: CovertGenerator);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId))!.Value;
        var (passengerSession, passengerCharacter, passengerShip, _) = await JumperAsync(rig, fuel: 0, hull: Redeemer, account: 2, name: "Fleetmate", sessionId: 2);
        await JoinFleetAsync(rig, fleet, character.CharacterId, passengerCharacter.CharacterId);
        var conduits = Conduits(rig, passengerCharacter.CharacterId, passengerSession);
        rig.Sim.Heard.Clear();

        await using var unavailable = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: rig.SchedulerSchema + "_missing");
        if (countdownStoreUnavailable) rig.Space.TimedActions = unavailable;
        await conduits.GroupJumpAsync(session, Field, Destination, oid, CancellationToken.None);
        rig.Space.TimedActions = rig.Scheduler;
        Assert.Contains(Events.Of(passengerSession), e => e.Name == "OnGroupJumpedPassenger");

        // the field, its system, the conduit's 10 km, and the passenger's ship: the anchor and the passenger leave at once
        var passage = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.ConduitJump);
        Assert.Equal(new double[] { Field, Destination, 10_000, 0.95, passengerShip }, passage.Args.ToArray());
        // one light year of the hull's 3131 (1 000 isotopes) comes from the anchor
        Assert.Equal(50_000 - 1_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        // the fatigue of one light year at a Black Ops' 0.25 (SDE 1971), for the anchor and for the passenger
        var (fatigueMs, cooldownMs) = JumpDriveRules.AfterJump(0, 0.25);
        var store = new PgJumpFatigueStore(rig.Source, rig.SpaceSchema);
        var anchorState = await store.GetAsync(character.CharacterId);
        var passengerState = await store.GetAsync(passengerCharacter.CharacterId);
        Assert.Equal((rig.Now + fatigueMs, rig.Now + cooldownMs), (anchorState.FatigueUntilMs, anchorState.CooldownUntilMs));
        Assert.Equal((rig.Now + fatigueMs, rig.Now + cooldownMs), (passengerState.FatigueUntilMs, passengerState.CooldownUntilMs));
    }

    [PgFact]
    public async Task A_bridge_does_not_survive_a_restart_of_the_host()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId))!.Value;
        var (passengerSession, passengerCharacter, _, passengerOid) = await JumperAsync(rig, fuel: 0, hull: Ibis, account: 2, name: "Fleetmate", sessionId: 2);
        await JoinFleetAsync(rig, fleet, character.CharacterId, passengerCharacter.CharacterId);
        await Bridges(rig).OpenAsync(session, Field, Destination, CancellationToken.None);

        // the host restarts: a new service holds no bridge, so the passage is refused
        var restarted = Bridges(rig);
        Assert.Empty(restarted.Open);
        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => restarted.JumpThroughAsync(passengerSession, ship, Field, Destination, passengerOid, CancellationToken.None));
    }

    /// <summary>The Rorqual (SDE 28352), its Industrial Jump Portal Generator (SDE 63140), an industrial cynosural field (SDE 52696) and a Porpoise (SDE 42244).</summary>
    private const int IndustrialGenerator = 63_140, IndustrialField = 52_696, Porpoise = 42_244;

    [PgFact]
    public async Task Rorqual_module_conduit_checks_the_lighter_and_generator_and_only_carries_industrial_passengers()
    {
        using var timers = Rig.CooldownElapsedTimers();
        await using var rig = await Rig.CreateAsync(localTimers: timers);
        var (session, pilot, ship, _) = await JumperAsync(rig, 50_000, hull: Rorqual, fuelType: Oxygen, generator: IndustrialGenerator);
        await FleetOfAsync(rig, pilot.CharacterId);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(pilot.CharacterId))!.Value;
        var (miner, passenger, passengerShip, _) = await JumperAsync(rig, 0, hull: Porpoise, account: 2, name: "Passenger", sessionId: 2);
        var (other, covert, _, _) = await JumperAsync(rig, 0, hull: Redeemer, account: 3, name: "Ineligible", sessionId: 3);
        await JoinFleetAsync(rig, fleet, pilot.CharacterId, passenger.CharacterId);
        await JoinFleetAsync(rig, fleet, pilot.CharacterId, covert.CharacterId);
        await LightAsync(rig, Field, pilot.CharacterId, ship, IndustrialField);
        rig.Space.Conduits = Conduits(rig, id => id == passenger.CharacterId ? miner : id == covert.CharacterId ? other : null);
        var bound = await rig.BindBeyonceAsync(session);
        var module = (await rig.Ships.FittedModulesAsync(pilot.CharacterId, ship)).Single(item => item.TypeId == IndustrialGenerator);
        rig.Sim.Heard.Clear();

        async Task Jump(long lighter) => await rig.RegisteredCallAsync(session, bound, "CmdGroupJumpToFleetModuleBeacon",
            new PyLong(lighter), new PyLong(Field), new PyInt(Destination));

        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => Jump(passenger.CharacterId));
        await SetModuleStateAsync(rig, module.ItemId, Eve.Dogma.ItemState.Offline);
        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => Jump(pilot.CharacterId));
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(pilot.CharacterId, ship, Oxygen));
        await SetModuleStateAsync(rig, module.ItemId, Eve.Dogma.ItemState.Online);
        await Jump(pilot.CharacterId);

        var jump = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.ConduitJump);
        Assert.Equal(new double[] { Field, Destination, 10_000, 0.95, passengerShip }, jump.Args.ToArray());
        Assert.Equal(45_000, await rig.Ships.FuelHeldAsync(pilot.CharacterId, ship, Oxygen));
        Assert.Contains(Events.Of(miner), e => e.Name == "OnGroupJumpedPassenger");
        Assert.DoesNotContain(Events.Of(other), e => e.Name == "OnGroupJumpedPassenger");
        Assert.Contains(Events.Of(session), e => e.Name == "OnGroupJumpAnchorActivated");
    }

    [PgFact]
    public async Task A_rorqual_bridges_to_an_industrial_field_and_a_porpoise_passes_through_for_the_isotopes_and_the_fatigue()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, hull: Rorqual, fuelType: Oxygen, generator: IndustrialGenerator);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship, IndustrialField);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId))!.Value;
        var (passengerSession, passengerCharacter, _, passengerOid) = await JumperAsync(rig, fuel: 0, hull: Porpoise, account: 2, name: "Fleetmate", sessionId: 2);
        var bridges = Bridges(rig);
        rig.Sim.Heard.Clear();

        await bridges.OpenAsync(session, Field, Destination, CancellationToken.None);

        var opened = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.OpenBridge);
        Assert.Equal(new double[] { Field, Destination, 20_000, 0, 2_500, 100 }, opened.Args.ToArray());
        Assert.Single(bridges.Open);
        await JoinFleetAsync(rig, fleet, character.CharacterId, passengerCharacter.CharacterId);
        passengerSession.Set("fleetid", new PyLong(fleet));
        var roster = (await rig.FleetStore.SnapshotAsync(fleet))!.Members;
        bridges.ReplayFleetBridges(passengerSession, fleet, roster);
        var bridge = Assert.Single(Events.Of(passengerSession), item => item.Name == "OnBridgeModeChange");
        Assert.Equal(new long[] { ship, Destination, Field }, bridge.Args.Take(3).Select(Events.Number));
        Assert.Equal(PyBool.True, bridge.Args[3]);

        // the Porpoise passes: the isotopes are the mass times 1e-9 (SDE 1001) times the Rorqual's 4 000 (SDE 868) for one light year; its fatigue at 0.1 (SDE 1971)
        await rig.Statics.EnsureTypesAsync([Porpoise], CancellationToken.None);
        var mass = rig.Statics.Type(Porpoise)!.Attributes[JumpDriveRules.MassAttribute];
        var expectedFuel = (long)Math.Ceiling(Math.Round(1 * mass * 1e-9 * 4_000, 6));
        await bridges.JumpThroughAsync(passengerSession, ship, Field, Destination, passengerOid, CancellationToken.None);
        Assert.Equal(50_000 - expectedFuel, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Oxygen));
        var (fatigueMs, cooldownMs) = JumpDriveRules.AfterJump(0, 0.1);
        var passengerState = await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(passengerCharacter.CharacterId);
        Assert.Equal((rig.Now + fatigueMs, rig.Now + cooldownMs), (passengerState.FatigueUntilMs, passengerState.CooldownUntilMs));
    }

    [PgFact]
    public async Task An_industrial_bridge_is_refused_for_a_standard_field()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Rorqual, fuelType: Oxygen, generator: IndustrialGenerator);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => Bridges(rig).OpenAsync(session, Field, Destination, CancellationToken.None));
    }

    [PgFact]
    public async Task A_field_lit_for_a_fleet_is_told_to_its_members_and_its_end_is_told_too()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        var drive = Drive(rig, characterId => characterId == character.CharacterId ? session : null);
        rig.Containers.FieldAnnounced = drive.AnnounceFieldAsync;
        Events.Of(session);

        rig.Sim.Say(new SimDeployed(
            Destination, Field, "Cynosural Field", 21_094, 2_020, [SolarSystemCatalog.MetersPerLightYear, 0, 0], 250, character.CharacterId, 0, 0, ship, 600_000));
        for (var wait = 0; wait < 200 && !Events.Of(session, clear: false).Any(e => e.Name == "OnFleetJumpBeaconModuleChange"); wait++)
        {
            await Task.Delay(25);
        }
        var lit = Events.Of(session).Single(e => e.Name == "OnFleetJumpBeaconModuleChange");
        Assert.Equal(
            new[] { character.CharacterId, Destination, Field, 21_094 },
            lit.Args.Take(4).Select(Events.Number).ToArray());
        Assert.True(lit.Args[4] is PyBool { Value: true }, "lit");

        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId))!.Value;
        var joining = await rig.NewCharacterAsync("Late fleet member", 2);
        var joiningSession = await rig.SessionAsync(joining, 2);
        await JoinFleetAsync(rig, fleet, character.CharacterId, joining.CharacterId);
        joiningSession.Set("fleetid", new PyLong(fleet));
        var roster = (await rig.FleetStore.SnapshotAsync(fleet))!.Members;
        var fieldRecord = (await rig.Deployed.GetAsync(Field))!;
        await rig.Deployed.SaveAsync(fieldRecord with { DeployableId = Field + 1, ExpiresAtMs = rig.Now - 1 });
        await rig.Deployed.SaveAsync(fieldRecord with
        {
            DeployableId = Field + 2,
            Kind = SpaceContainers.BeaconKind,
            ActivateAtMs = rig.Now - 1,
        });
        await drive.ReplayFleetFieldsAsync(joiningSession, fleet, roster, CancellationToken.None);
        var replayed = Events.Of(joiningSession);
        Assert.Equal(Field, Events.Number(Assert.Single(replayed, e => e.Name == "OnFleetJumpBeaconModuleChange").Args[2]));
        Assert.Equal(Field + 2, Events.Number(Assert.Single(replayed, e => e.Name == "OnFleetJumpBeaconDeployableChange").Args[0]));

        rig.Now += 600_001;
        await rig.Containers.SweepAsync();
        var gone = Events.Of(session).Last(e => e.Name == "OnFleetJumpBeaconModuleChange");
        Assert.True(gone.Args[4] is PyBool { Value: false }, "gone");
        Assert.Equal(Field, Events.Number(gone.Args[2]));
    }

    [PgFact]
    public async Task An_old_module_cyno_expiry_keeps_the_new_field_in_the_fleet_menu()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 0);
        await FleetOfAsync(rig, character.CharacterId);
        var drive = Drive(rig, id => id == character.CharacterId ? session : null);
        rig.Containers.FieldAnnounced = drive.AnnounceFieldAsync;
        await LightAsync(rig, OtherField, character.CharacterId, ship, JumpDriveRules.CovertFieldType);
        await drive.AnnounceFieldAsync((await rig.Deployed.GetAsync(OtherField))!, true);
        rig.Now += Minute;
        await LightAsync(rig, Field, character.CharacterId, ship, JumpDriveRules.CovertFieldType);
        await drive.AnnounceFieldAsync((await rig.Deployed.GetAsync(Field))!, true);
        Events.Of(session);

        rig.Now += 9 * Minute + 1;
        await rig.Containers.SweepAsync();

        var module = Assert.Single(Events.Of(session), entry => entry.Name == "OnFleetJumpBeaconModuleChange");
        Assert.Equal(Field, Events.Number(module.Args[2]));
        Assert.Equal(PyBool.True, module.Args[4]);
    }

    [PgFact]
    public async Task Fleet_initialization_replays_live_fields_and_bridges_for_a_late_joiner()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 0, hull: Avatar, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId))!.Value;
        await LightAsync(rig, Field, character.CharacterId, ship);
        await BeaconAsync(rig, OtherField, character.CharacterId, ship, 57_319, anchored: true);
        var bridge = Bridges(rig);
        await bridge.OpenAsync(session, Field, Destination, CancellationToken.None);
        var (lateSession, lateCharacter, _, _) = await JumperAsync(rig, fuel: 0, account: 2, name: "Fleetmate", sessionId: 2);
        await JoinFleetAsync(rig, fleet, character.CharacterId, lateCharacter.CharacterId);
        lateSession.Set("fleetid", new PyLong(fleet));
        var drive = Drive(rig);
        var service = new FleetObjectService(rig.FleetStore, () => rig.Now,
            memberSkillsForCharacter: (_, _) => Task.FromResult<IReadOnlyList<int>>([0, 0, 0]))
        {
            ReplayTravelStateAsync = async (recipient, fleetId, members, token) =>
            {
                await drive.ReplayFleetFieldsAsync(recipient, fleetId, members, token);
                bridge.ReplayFleetBridges(recipient, fleetId, members);
            },
        };
        var binding = Assert.IsType<PyTuple>(await service.MachoBindObject(new ServiceCall
        {
            Method = "MachoBindObject", Args = [new PyLong(fleet), PyNone.Instance], Session = lateSession,
        }));
        var oid = Rig.OidOf(binding.Items[0]);
        Events.Of(lateSession);

        Assert.NotSame(PyNone.Instance, await service.GetInitState(new ServiceCall
        {
            Method = "GetInitState", Args = [], Session = lateSession, BoundObjectId = oid,
        }));

        Assert.Equal(new[]
        {
            "OnBridgeModeChange", "OnFleetJumpBeaconDeployableChange", "OnFleetJumpBeaconModuleChange",
        }, Events.Of(lateSession).Select(entry => entry.Name).Order(StringComparer.Ordinal));
    }

    [PgFact]
    public async Task A_field_that_is_not_lit_or_not_of_the_fleet_is_refused_and_nothing_is_spooled()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        var drive = Drive(rig);
        rig.Sim.Heard.Clear();

        // no field of that id is lit
        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => drive.JumpToFieldAsync(session, OtherField, 0, Destination, oid, CancellationToken.None));

        // a field lit by a character who leads a fleet of their own: the jumper is in no fleet
        var lighter = await rig.NewCharacterAsync(name: "Lighter", account: 2);
        await rig.FleetStore.CreateAsync(lighter.CharacterId);
        await LightAsync(rig, OtherField, lighter.CharacterId, ship);
        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => drive.JumpToFieldAsync(session, OtherField, lighter.CharacterId, Destination, oid, CancellationToken.None));

        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
    }

    [PgFact]
    public async Task A_drive_that_is_cooling_down_is_refused_until_the_cooldown_has_passed()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        var drive = Drive(rig);
        // a jump that has just been made: its cooldown runs two minutes
        var fatigue = new PgJumpFatigueStore(rig.Source, rig.SpaceSchema);
        Assert.True(await rig.Ships.DebitJumpAsync(fatigue, new PgJumpSpoolStore(rig.Source, rig.SpaceSchema), SpoolOf(rig, character.CharacterId, ship, 1), new JumpFatigueState(rig.Now + 20 * Minute, rig.Now + 2 * Minute)));
        // the spool of that jump is over by the time the next one is asked for (the simulation would have jumped the ship)
        await new PgJumpSpoolStore(rig.Source, rig.SpaceSchema).ForgetAsync(character.CharacterId);
        rig.Sim.Heard.Clear();

        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => drive.JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);

        rig.Now += 3 * Minute;
        await drive.JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);
        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);
    }

    [PgFact]
    public async Task A_ship_short_of_the_fuel_for_the_jump_is_refused_with_nothing_spooled_or_taken()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 2_000);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        rig.Sim.Heard.Clear();

        // three thousand units are needed for one light year and two thousand are held
        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => Drive(rig).JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);
        Assert.Equal(2_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(JumpFatigueState.None, await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(character.CharacterId));
    }

    [PgFact]
    public async Task The_debit_takes_the_fuel_and_writes_the_fatigue_together_or_neither()
    {
        await using var rig = await Rig.CreateAsync();
        var (_, character, ship, _) = await JumperAsync(rig, fuel: 1_000);
        var fatigue = new PgJumpFatigueStore(rig.Source, rig.SpaceSchema);
        var next = new JumpFatigueState(rig.Now + 20 * Minute, rig.Now + 2 * Minute);

        Assert.False(await rig.Ships.DebitJumpAsync(fatigue, new PgJumpSpoolStore(rig.Source, rig.SpaceSchema), SpoolOf(rig, character.CharacterId, ship, 3_000), next));
        Assert.Equal(1_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(JumpFatigueState.None, await fatigue.GetAsync(character.CharacterId));

        Assert.True(await rig.Ships.DebitJumpAsync(fatigue, new PgJumpSpoolStore(rig.Source, rig.SpaceSchema), SpoolOf(rig, character.CharacterId, ship, 400), next));
        Assert.Equal(600, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(next, await fatigue.GetAsync(character.CharacterId));
    }

    /// past) or still waiting to anchor (the record the placement keeps: the activation is two minutes, a covert one a minute, after the drop).</summary>
    private static async Task BeaconAsync(Rig rig, long beacon, long owner, long ship, int type, bool anchored)
    {
        await rig.Deployed.SaveAsync(new DeployedRecord(
            beacon, "mobile_cyno_beacon", Destination, "Mobile Cynosural Beacon", type, 4_093, [SolarSystemCatalog.MetersPerLightYear, 0, 0], 100, owner, 0, 0, ship,
            rig.Now + 60 * Minute, anchored ? rig.Now - Minute : rig.Now + 2 * Minute));
    }

    [PgFact]
    public async Task A_revelation_jumps_to_an_anchored_beacon_of_its_fleet_as_it_does_to_a_field()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await BeaconAsync(rig, Field, character.CharacterId, ship, 57_319, anchored: true);
        rig.Sim.Heard.Clear();

        await Drive(rig).JumpToFieldAsync(session, Field, character.CharacterId, Destination, oid, CancellationToken.None);

        var spool = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);
        Assert.Equal(new double[] { Field, Destination, Spool, 0.95 }, spool.Args.ToArray());
        Assert.Equal(47_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
    }

    [PgFact]
    public async Task A_titan_bridge_opens_to_an_anchored_beacon_and_is_refused_while_the_beacon_is_still_anchoring()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await BeaconAsync(rig, Field, character.CharacterId, ship, 57_319, anchored: false);
        var bridges = Bridges(rig);
        rig.Sim.Heard.Clear();

        // not lit yet: refused by the host, and the simulation is not asked
        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => bridges.OpenAsync(session, Field, Destination, CancellationToken.None));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.OpenBridge);
        Assert.Empty(bridges.Open);

        await BeaconAsync(rig, Field, character.CharacterId, ship, 57_319, anchored: true);
        await bridges.OpenAsync(session, Field, Destination, CancellationToken.None);

        var opened = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.OpenBridge);
        Assert.Equal((double)Field, opened.Args.ToArray()[0]);
        Assert.Single(bridges.Open);
    }

    [PgFact]
    public async Task A_titan_bridge_is_refused_to_a_covert_beacon_which_only_a_black_ops_takes()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await BeaconAsync(rig, Field, character.CharacterId, ship, 59_630, anchored: true);
        rig.Sim.Heard.Clear();

        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => Bridges(rig).OpenAsync(session, Field, Destination, CancellationToken.None));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.OpenBridge);
    }

    [PgFact]
    public async Task A_black_ops_conduit_jumps_to_an_anchored_covert_beacon()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, hull: Redeemer, fuelType: Helium, generator: CovertGenerator);
        await FleetOfAsync(rig, character.CharacterId);
        await BeaconAsync(rig, Field, character.CharacterId, ship, 59_630, anchored: true);
        rig.Sim.Heard.Clear();

        await Conduits(rig).GroupJumpAsync(session, Field, Destination, oid, CancellationToken.None);

        var passage = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.ConduitJump);
        Assert.Equal((double)Field, passage.Args.ToArray()[0]);
        Assert.Equal(50_000 - 1_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        // the anchor pilot's client is told its jump timers as the GetTimers tuple, and the timers are those the debit wrote
        var stored = await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(character.CharacterId);
        var timers = Assert.Single(Events.Of(session), timer => timer.Name == "OnJumpTimersUpdated");
        Assert.Equal("clientID", timers.IdType);
        Assert.Equal(new PyValue[]
        {
            new PyLong(Py.FileTimeFromUnixMs(stored.CooldownUntilMs)), new PyLong(Py.FileTimeFromUnixMs(stored.FatigueUntilMs)), new PyLong(Py.FileTimeFromUnixMs(rig.Now)),
        }, timers.Args);
    }

    [PgFact]
    public async Task A_black_ops_conduit_tells_each_passenger_its_jump_timers_once_the_jump_is_taken()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, hull: Redeemer, fuelType: Helium, generator: CovertGenerator);
        await FleetOfAsync(rig, character.CharacterId);
        await BeaconAsync(rig, Field, character.CharacterId, ship, 59_630, anchored: true);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId))!.Value;
        var (passengerSession, passengerCharacter, _, _) = await JumperAsync(rig, fuel: 0, hull: Redeemer, account: 2, name: "Fleetmate", sessionId: 2);
        await JoinFleetAsync(rig, fleet, character.CharacterId, passengerCharacter.CharacterId);

        await Conduits(rig, passengerCharacter.CharacterId, passengerSession).GroupJumpAsync(session, Field, Destination, oid, CancellationToken.None);

        var passengerState = await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(passengerCharacter.CharacterId);
        var notices = Events.Of(passengerSession)
            .Where(entry => entry.Name is "OnJumpTimersUpdated" or "OnGroupJumpedPassenger").ToArray();
        Assert.Equal(["OnJumpTimersUpdated", "OnGroupJumpedPassenger"], notices.Select(entry => entry.Name));
        var timers = notices[0];
        Assert.Equal("clientID", timers.IdType);
        Assert.Equal(new PyValue[]
        {
            new PyLong(Py.FileTimeFromUnixMs(passengerState.CooldownUntilMs)), new PyLong(Py.FileTimeFromUnixMs(passengerState.FatigueUntilMs)), new PyLong(Py.FileTimeFromUnixMs(rig.Now)),
        }, timers.Args);
    }

    [PgTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_conduit_does_not_commit_fuel_fatigue_or_location_if_arrival_fails(bool industrial, bool interrupted)
    {
        await using var rig = await Rig.CreateAsync();
        var fuelType = industrial ? Oxygen : Helium;
        var (session, anchor, ship, _) = await JumperAsync(rig, 50_000, hull: industrial ? Rorqual : Redeemer,
            fuelType: fuelType, generator: industrial ? IndustrialGenerator : CovertGenerator);
        await FleetOfAsync(rig, anchor.CharacterId);
        await LightAsync(rig, Field, anchor.CharacterId, ship, industrial ? IndustrialField : 21_094);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(anchor.CharacterId))!.Value;
        var (passengerSession, passenger, passengerShip, _) = await JumperAsync(rig, 0,
            hull: industrial ? Porpoise : Redeemer, account: 2, name: "Passenger", sessionId: 2);
        await JoinFleetAsync(rig, fleet, anchor.CharacterId, passenger.CharacterId);
        rig.Space.Conduits = Conduits(rig, passenger.CharacterId, passengerSession);
        var bound = await rig.BindBeyonceAsync(session);
        var fatigue = new PgJumpFatigueStore(rig.Source, rig.SpaceSchema);
        var prior = new JumpFatigueState(rig.Now + 10 * Minute, rig.Now);
        await SetFatigueAsync(rig, anchor.CharacterId, prior);
        await SetFatigueAsync(rig, passenger.CharacterId, prior);
        var started = new TaskCompletionSource<SimCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sim.ConduitJumpHandler = (command, _) =>
        {
            started.TrySetResult(command);
            return Task.FromResult(rig.Sim.CynoJumpAnswer with { DestinationSystem = Destination });
        };

        var jump = rig.RegisteredCallAsync(session, bound, "CmdGroupJumpToFleetModuleBeacon",
            new PyLong(anchor.CharacterId), new PyLong(Field), new PyInt(Destination));
        var request = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var members = ConduitSessions(rig, request);
        Assert.Equal(2, members.Length);
        try
        {
            if (interrupted)
                rig.Sim.Say(new SimJumped(members[0], Origin, 0, Destination, 0));

            Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(anchor.CharacterId, ship, fuelType));
            Assert.Equal(prior, await fatigue.GetAsync(anchor.CharacterId));
            Assert.Equal(prior, await fatigue.GetAsync(passenger.CharacterId));
            Assert.Equal(Origin, (await rig.Items.GetAsync(ship))!.LocationId);
            Assert.Equal(Origin, (await rig.Items.GetAsync(passengerShip))!.LocationId);
        }
        finally
        {
            if (interrupted)
                rig.Sim.LoseLink();
            else
                foreach (var member in members)
                    rig.Sim.Say(new SimRefused(member, SimCommands.ConduitJump, "DESTINATION_UNAVAILABLE"));
        }

        await Assert.ThrowsAnyAsync<MachoWrappedException>(async () => await jump.WaitAsync(TimeSpan.FromSeconds(10)));
        await rig.Space.QuiesceAsync();
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(anchor.CharacterId, ship, fuelType));
        Assert.Equal(prior, await fatigue.GetAsync(anchor.CharacterId));
        Assert.Equal(prior, await fatigue.GetAsync(passenger.CharacterId));
        Assert.Equal(Origin, (await rig.Characters.GetAsync(anchor.CharacterId))!.SolarSystemId);
        Assert.Equal(Origin, (await rig.Characters.GetAsync(passenger.CharacterId))!.SolarSystemId);
        Assert.Equal(Origin, (await rig.Items.GetAsync(ship))!.LocationId);
        Assert.Equal(Origin, (await rig.Items.GetAsync(passengerShip))!.LocationId);
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnGroupJumpAnchorActivated");
        Assert.DoesNotContain(Events.Of(passengerSession), e => e.Name == "OnGroupJumpedPassenger");
    }

    [PgFact]
    public async Task Overlapping_Rorqual_conduits_move_the_passenger_once_and_charge_only_the_winner()
    {
        await using var rig = await Rig.CreateAsync();
        var (first, firstPilot, firstShip, _) = await JumperAsync(rig, 50_000, hull: Rorqual,
            fuelType: Oxygen, generator: IndustrialGenerator);
        var (second, secondPilot, secondShip, _) = await JumperAsync(rig, 50_000, hull: Rorqual,
            fuelType: Oxygen, generator: IndustrialGenerator, account: 2, name: "Second anchor", sessionId: 2);
        var (rider, passenger, passengerShip, _) = await JumperAsync(rig, 0,
            hull: Porpoise, account: 3, name: "Passenger", sessionId: 3);
        await FleetOfAsync(rig, firstPilot.CharacterId);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(firstPilot.CharacterId))!.Value;
        await JoinFleetAsync(rig, fleet, firstPilot.CharacterId, secondPilot.CharacterId);
        await JoinFleetAsync(rig, fleet, firstPilot.CharacterId, passenger.CharacterId);
        await LightAsync(rig, Field, firstPilot.CharacterId, firstShip, IndustrialField);

        var firstCommand = new TaskCompletionSource<SimCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fatigue = new PgJumpFatigueStore(rig.Source, rig.SpaceSchema);
        var now = rig.Now;
        await SetFatigueAsync(rig, passenger.CharacterId, new JumpFatigueState(now + 10 * Minute, now));
        rig.Space.Conduits = Conduits(rig, passenger.CharacterId, rider);
        var firstBound = await rig.BindBeyonceAsync(first);
        var secondBound = await rig.BindBeyonceAsync(second);
        rig.Sim.ConduitJumpHandler = (command, _) =>
        {
            if (command.SessionId != (ulong)first.SessionId)
                return Task.FromResult(ArriveConduit(rig, command));
            firstCommand.TrySetResult(command);
            return Task.FromResult(rig.Sim.CynoJumpAnswer with { DestinationSystem = Destination });
        };

        var winner = rig.RegisteredCallAsync(first, firstBound, "CmdGroupJumpToFleetModuleBeacon",
            new PyLong(firstPilot.CharacterId), new PyLong(Field), new PyInt(Destination));
        var request = await firstCommand.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var loser = rig.RegisteredCallAsync(second, secondBound, "CmdGroupJumpToFleetModuleBeacon",
            new PyLong(firstPilot.CharacterId), new PyLong(Field), new PyInt(Destination));
        try
        {
            // The first command has been accepted without arrival. Wait until the other host call is
            // trying to lock the same passenger before letting the simulation finish the first jump.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var connection = await rig.Source.OpenConnectionAsync(timeout.Token);
            await using var waiting = new Npgsql.NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND objsubid = 1
                    AND classid::bigint = ($1::bigint >> 32) AND objid::bigint = ($1::bigint & 4294967295)
                )
                """, connection);
            waiting.Parameters.Add(new Npgsql.NpgsqlParameter { Value = passenger.CharacterId });
            while (await waiting.ExecuteScalarAsync(timeout.Token) is not true)
                await Task.Delay(10, timeout.Token);
        }
        finally
        {
            ArriveConduit(rig, request);
        }

        await winner.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<MachoWrappedException>(async () => await loser.WaitAsync(TimeSpan.FromSeconds(10)));
        var command = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), item => item.Code == SimCommands.ConduitJump);
        Assert.Equal(new double[] { Field, Destination, 10_000, 0.95, passengerShip }, command.Args.ToArray());
        Assert.Equal(45_000, await rig.Ships.FuelHeldAsync(firstPilot.CharacterId, firstShip, Oxygen));
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(secondPilot.CharacterId, secondShip, Oxygen));
        Assert.Equal(JumpFatigueState.None, await fatigue.GetAsync(secondPilot.CharacterId));
        var (fatigueMs, cooldownMs) = JumpDriveRules.AfterJump(10 * Minute, 0.1);
        Assert.Equal(new JumpFatigueState(now + fatigueMs, now + cooldownMs, now), await fatigue.GetAsync(passenger.CharacterId));
        Assert.Equal(Destination, (await rig.Items.GetAsync(firstShip))!.LocationId);
        Assert.Equal(Origin, (await rig.Items.GetAsync(secondShip))!.LocationId);
        Assert.Equal(Destination, (await rig.Items.GetAsync(passengerShip))!.LocationId);
        Assert.Single(Events.Of(rider), e => e.Name == "OnGroupJumpedPassenger");
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_simulation_refusal_of_a_conduit_jump_preserves_fuel_and_prior_fatigue(bool lowCapacitor)
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, hull: Redeemer, fuelType: Helium, generator: CovertGenerator);
        await FleetOfAsync(rig, character.CharacterId);
        await BeaconAsync(rig, Field, character.CharacterId, ship, 59_630, anchored: true);
        var prior = new JumpFatigueState(rig.Now + 10 * Minute, rig.Now);
        var fatigue = new PgJumpFatigueStore(rig.Source, rig.SpaceSchema);
        await SetFatigueAsync(rig, character.CharacterId, prior);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(character.CharacterId))!.Value;
        var (passengerSession, passengerCharacter, _, _) = await JumperAsync(rig, fuel: 0, hull: Redeemer, account: 2, name: "Fleetmate", sessionId: 2);
        await JoinFleetAsync(rig, fleet, character.CharacterId, passengerCharacter.CharacterId);
        rig.Sim.CynoJumpAnswer = lowCapacitor
            ? new CommandReply(false, 0, "NOT_ENOUGH_CAPACITOR") { JumpCapacitor = (6500, 4200.5) }
            : new CommandReply(false, 0, "WARP_DISRUPTED_BY_BUBBLE");

        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Conduits(rig, passengerCharacter.CharacterId, passengerSession).GroupJumpAsync(session, Field, Destination, oid, CancellationToken.None));
        if (lowCapacitor)
        {
            Assert.Equal("JumpNotEnoughCap", refusal.Error.UserErrorMessage);
            var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(refusal.Error.Payload).Header);
            var args = Assert.IsType<PyTuple>(header.Items[1]);
            var values = Assert.IsType<PyDict>(args.Items[1]).Entries.ToDictionary(entry => Assert.IsType<PyStr>(entry.Key).Value, entry => entry.Value);
            Assert.Equal(new PyReal(6500), values["need"]);
            Assert.Equal(new PyReal(4200.5), values["got"]);
        }

        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(prior, await fatigue.GetAsync(character.CharacterId));
        Assert.DoesNotContain(Events.Of(session), timer => timer.Name == "OnJumpTimersUpdated");
        Assert.DoesNotContain(Events.Of(passengerSession), timer => timer.Name == "OnJumpTimersUpdated");
    }

    [PgFact]
    public async Task A_conduit_jump_is_refused_during_the_anchor_pilots_cooldown()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, hull: Redeemer, fuelType: Helium, generator: CovertGenerator);
        await FleetOfAsync(rig, character.CharacterId);
        await BeaconAsync(rig, Field, character.CharacterId, ship, 59_630, anchored: true);
        var fatigue = new PgJumpFatigueStore(rig.Source, rig.SpaceSchema);
        var prior = new JumpFatigueState(rig.Now + 10 * Minute, rig.Now + Minute);
        await SetFatigueAsync(rig, character.CharacterId, prior);
        rig.Sim.Heard.Clear();

        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => Conduits(rig).GroupJumpAsync(session, Field, Destination, oid, CancellationToken.None));

        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.ConduitJump);
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(prior, await fatigue.GetAsync(character.CharacterId));
    }

    [PgTheory]
    [InlineData(Porpoise, 10_000, true)]
    [InlineData(Redeemer, 0, false)]
    [InlineData(Porpoise, 10_001, false)]
    public async Task The_Rorqual_conduit_takes_only_industrial_passengers_in_range(int hull, double meters, bool included)
    {
        await using var rig = await Rig.CreateAsync();
        var (session, anchor, ship, oid) = await JumperAsync(rig, 5_000, hull: Rorqual, fuelType: Oxygen, generator: IndustrialGenerator);
        await FleetOfAsync(rig, anchor.CharacterId);
        await LightAsync(rig, Field, anchor.CharacterId, ship, IndustrialField);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(anchor.CharacterId))!.Value;
        var (passengerSession, passenger, passengerShip, _) = await JumperAsync(rig, 0, hull: hull, account: 2, name: "Passenger", sessionId: 2);
        await JoinFleetAsync(rig, fleet, anchor.CharacterId, passenger.CharacterId);
        rig.Sim.PositionRadiusAnswers[ship] = 1_000;
        rig.Sim.PositionRadiusAnswers[passengerShip] = 100;
        rig.Sim.PositionAnswers[passengerShip] = [1_000 + 100 + meters, 0, 0];

        await Conduits(rig, passenger.CharacterId, passengerSession).GroupJumpAsync(session, Field, Destination, oid, CancellationToken.None);

        var command = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), candidate => candidate.Code == SimCommands.ConduitJump);
        Assert.Equal(included ? new double[] { Field, Destination, 10_000, 0.95, passengerShip } : [Field, Destination, 10_000, 0.95], command.Args.ToArray());
        Assert.Equal(0, await rig.Ships.FuelHeldAsync(anchor.CharacterId, ship, Oxygen));
        var fatigue = new PgJumpFatigueStore(rig.Source, rig.SpaceSchema);
        var timers = JumpDriveRules.AfterJump(0, 0.1);
        var anchorState = await fatigue.GetAsync(anchor.CharacterId);
        Assert.Equal((rig.Now + timers.FatigueMs, rig.Now + timers.CooldownMs), (anchorState.FatigueUntilMs, anchorState.CooldownUntilMs));
        var passengerState = await fatigue.GetAsync(passenger.CharacterId);
        Assert.Equal(included ? rig.Now + timers.FatigueMs : 0, passengerState.FatigueUntilMs);
        Assert.Equal(included, Events.Of(passengerSession).Any(e => e.Name == "OnGroupJumpedPassenger"));
    }

    [PgTheory]
    [InlineData(7, 50_000, "out of your jump drive's range")]
    [InlineData(1, 4_999, "does not have enough jump fuel")]
    public async Task The_Rorqual_conduit_refuses_an_unreachable_or_unaffordable_jump(double distance, long fuel, string message)
    {
        await using var rig = await Rig.CreateAsync();
        var (session, anchor, ship, oid) = await JumperAsync(rig, fuel, hull: Rorqual, fuelType: Oxygen, generator: IndustrialGenerator);
        await FleetOfAsync(rig, anchor.CharacterId);
        await LightAsync(rig, Field, anchor.CharacterId, ship, IndustrialField);

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            Conduits(rig, distance: distance).GroupJumpAsync(session, Field, Destination, oid, CancellationToken.None));

        Assert.Contains(message, Texts(refused.Error.Payload));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.ConduitJump);
        Assert.Equal(fuel, await rig.Ships.FuelHeldAsync(anchor.CharacterId, ship, Oxygen));
        Assert.Equal(JumpFatigueState.None, await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(anchor.CharacterId));
    }

    [PgFact]
    public async Task The_carrier_conduit_uses_its_hull_limit_without_a_generator()
    {
        const int carrier = 23_757, frigate = 587;
        await using var rig = await Rig.CreateAsync();
        var (session, anchor, ship, oid) = await JumperAsync(rig, 3_000, hull: carrier);
        await FleetOfAsync(rig, anchor.CharacterId);
        await LightAsync(rig, Field, anchor.CharacterId, ship);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(anchor.CharacterId))!.Value;
        var wing = await rig.FleetStore.CreateWingAsync(fleet, anchor.CharacterId);
        var squad = await rig.FleetStore.CreateSquadAsync(fleet, anchor.CharacterId, wing);
        var passengers = new Dictionary<long, ClientSession>();
        for (var i = 2; i <= 7; i++)
        {
            var (passengerSession, passenger, _, _) = await JumperAsync(rig, 0, hull: frigate, account: i, name: $"Passenger {i}", sessionId: i);
            Assert.True(await rig.FleetStore.InviteAsync(fleet, anchor.CharacterId, passenger.CharacterId, wing, squad, Eve.Services.Space.FleetStore.Member));
            Assert.NotNull(await rig.FleetStore.JoinAsync(fleet, passenger.CharacterId));
            passengers.Add(passenger.CharacterId, passengerSession);
        }

        await Conduits(rig, id => passengers.GetValueOrDefault(id)).GroupJumpAsync(session, Field, Destination, oid, CancellationToken.None);

        var command = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), candidate => candidate.Code == SimCommands.ConduitJump);
        Assert.Equal(5, command.Args.Skip(4).Distinct().Count());
        Assert.Equal(5, passengers.Values.Count(member => Events.Of(member).Any(e => e.Name == "OnGroupJumpedPassenger")));
        Assert.Equal(0, await rig.Ships.FuelHeldAsync(anchor.CharacterId, ship, Helium));
    }

    [PgFact]
    public async Task A_conduit_leaves_a_passenger_who_left_after_the_fleet_snapshot()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, anchor, ship, oid) = await JumperAsync(rig, 5_000, hull: Rorqual, fuelType: Oxygen, generator: IndustrialGenerator);
        await FleetOfAsync(rig, anchor.CharacterId);
        await LightAsync(rig, Field, anchor.CharacterId, ship, IndustrialField);
        var fleet = (await rig.FleetStore.FleetIdForCharacterAsync(anchor.CharacterId))!.Value;
        var (passengerSession, passenger, _, _) = await JumperAsync(rig, 0, hull: Porpoise, account: 2, name: "Passenger", sessionId: 2);
        await JoinFleetAsync(rig, fleet, anchor.CharacterId, passenger.CharacterId);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conduits = Conduits(rig, id =>
        {
            if (id != passenger.CharacterId)
                return null;
            rig.Sim.PositionOfCommandStarted = started;
            rig.Sim.PositionOfCommandRelease = resume;
            return passengerSession;
        });
        var jump = conduits.GroupJumpAsync(session, Field, Destination, oid, CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.NotNull(await rig.FleetStore.LeaveAsync(fleet, passenger.CharacterId));
        }
        finally
        {
            resume.TrySetResult();
        }
        await jump;

        var command = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), candidate => candidate.Code == SimCommands.ConduitJump);
        Assert.Equal(new double[] { Field, Destination, 10_000, 0.95 }, command.Args.ToArray());
        Assert.DoesNotContain(Events.Of(passengerSession), e => e.Name == "OnGroupJumpedPassenger");
        Assert.Equal(JumpFatigueState.None, await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(passenger.CharacterId));
    }

    [PgFact]
    public async Task An_offline_covert_generator_cannot_start_a_conduit_jump()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000, hull: Redeemer, fuelType: Helium, generator: CovertGenerator);
        var generator = (await rig.Ships.FittedModulesAsync(character.CharacterId, ship)).Single(module => module.TypeId == CovertGenerator);
        await SetModuleStateAsync(rig, generator.ItemId, Eve.Dogma.ItemState.Offline);
        await FleetOfAsync(rig, character.CharacterId);
        await BeaconAsync(rig, Field, character.CharacterId, ship, 59_630, anchored: true);
        rig.Sim.Heard.Clear();

        await Assert.ThrowsAnyAsync<MachoWrappedException>(() => Conduits(rig).GroupJumpAsync(session, Field, Destination, oid, CancellationToken.None));

        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.ConduitJump);
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
    }

    [PgFact]
    public async Task A_beacon_that_anchors_is_told_to_its_fleet_and_its_end_is_told_too()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        rig.Containers.FieldAnnounced = Drive(rig, characterId => characterId == character.CharacterId ? session : null).AnnounceFieldAsync;
        await BeaconAsync(rig, Field, character.CharacterId, ship, 57_319, anchored: false);
        Events.Of(session);

        rig.Now += 2 * Minute;
        await rig.Containers.AnchorAsync(Field);

        var lit = Assert.Single(Events.Of(session));
        Assert.Equal("OnFleetJumpBeaconDeployableChange", lit.Name);
        Assert.Equal(new long[] { Field, Destination, Field, character.CharacterId }, lit.Args.Take(4).Select(Events.Number).ToArray());
        Assert.True(lit.Args[4] is PyBool { Value: true }, "lit");

        rig.Now += 60 * Minute + 1;
        await rig.Containers.SweepAsync();
        var gone = Assert.Single(Events.Of(session));
        Assert.Equal("OnFleetJumpBeaconDeployableChange", gone.Name);
        Assert.True(gone.Args[4] is PyBool { Value: false }, "gone");
    }

    [PgFact]
    public async Task A_titan_bridge_tells_its_opener_the_anchor_is_activated_with_no_passenger_yet()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await LightAsync(rig, Field, character.CharacterId, ship);
        Events.Of(session);

        await Bridges(rig).OpenAsync(session, Field, Destination, CancellationToken.None);

        var anchor = Assert.Single(Events.Of(session), e => e.Name == "OnGroupJumpAnchorActivated");
        Assert.Equal(new long[] { Destination, 0 }, anchor.Args.Select(Events.Number).ToArray());
    }

    /// <summary>Every text inside a wrapped error's payload, joined (the refusal's words).</summary>
    private static string Texts(PyValue value) => value switch
    {
        PyStr text => text.Value,
        PyWString text => text.Value,
        PyBytes text => System.Text.Encoding.UTF8.GetString(text.Value.Span),
        PyTuple tuple => string.Join("|", tuple.Items.Select(Texts)),
        PyList list => string.Join("|", list.Items.Select(Texts)),
        PyDict dict => string.Join("|", dict.Entries.SelectMany(entry => new[] { Texts(entry.Key), Texts(entry.Value) })),
        PyObjectEx ex => string.Join("|", new[] { Texts(ex.Header) }.Concat(ex.List.Select(Texts)).Concat(ex.Dict.SelectMany(entry => new[] { Texts(entry.Key), Texts(entry.Value) }))),
        PyObject obj => Texts(obj.Args),
        _ => "",
    };

    private static async Task FieldInAsync(Rig rig, long field, int system, long owner, long ship)
    {
        await rig.Deployed.SaveAsync(new DeployedRecord(
            field, "cyno_field", system, "Cynosural Field", 21_094, 2_020, [0, 0, SolarSystemCatalog.MetersPerLightYear], 250, owner, 0, 0, ship, rig.Now + 10 * Minute));
    }

    [PgFact]
    public async Task A_revelation_cannot_jump_into_wormhole_space_or_into_pochven_even_with_a_field_lit_there()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        await FleetOfAsync(rig, character.CharacterId);
        await FieldInAsync(rig, Field, Wormhole, character.CharacterId, ship);
        await FieldInAsync(rig, OtherField, Pochven, character.CharacterId, ship);
        var drive = Drive(rig);
        rig.Sim.Heard.Clear();

        var wormhole = await Assert.ThrowsAsync<MachoWrappedException>(() => drive.JumpToFieldAsync(session, Field, character.CharacterId, Wormhole, oid, CancellationToken.None));
        Assert.Contains("wormhole space", Texts(wormhole.Error.Payload));
        var pochven = await Assert.ThrowsAsync<MachoWrappedException>(() => drive.JumpToFieldAsync(session, OtherField, character.CharacterId, Pochven, oid, CancellationToken.None));
        Assert.Contains("Pochven", Texts(pochven.Error.Payload));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
    }

    [PgFact]
    public async Task A_titan_bridge_is_refused_into_pochven_and_nothing_is_opened()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, _) = await JumperAsync(rig, fuel: 50_000, hull: Avatar, fuelType: Helium, generator: PortalGenerator, strontium: 500);
        await FleetOfAsync(rig, character.CharacterId);
        await FieldInAsync(rig, OtherField, Pochven, character.CharacterId, ship);
        rig.Sim.Heard.Clear();

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => Bridges(rig).OpenAsync(session, OtherField, Pochven, CancellationToken.None));

        Assert.Contains("Pochven", Texts(refused.Error.Payload));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.OpenBridge);
    }

    /// <summary>A Pharolux cynosural beacon of a structure (SDE 35840) in the destination system, the target of a structure jump.</summary>
    private const long StructureBeacon = 1_000_000_050;
    private const int PharoluxBeaconType = 35_840;

    [PgFact]
    public async Task A_cold_structure_beacon_is_restored_before_spooling_and_a_failed_restore_takes_no_fuel()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        var drive = Drive(rig);
        var fatigue = new PgJumpFatigueStore(rig.Source, rig.SpaceSchema);
        var before = await fatigue.GetAsync(character.CharacterId);
        rig.Sim.Heard.Clear();

        rig.Space.PlaceStructuresAsync = (_, _) => Task.FromException(new SimUnavailableException("Restore interrupted."));
        await Assert.ThrowsAsync<SimUnavailableException>(() =>
            drive.JumpToStructureBeaconAsync(session, StructureBeacon, PharoluxBeaconType, Destination, oid, CancellationToken.None));
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Equal(Origin, session.GetInt("solarsystemid"));
        Assert.Equal(50_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        Assert.Equal(before, await fatigue.GetAsync(character.CharacterId));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);

        await StructureStore.MigrateAsync(rig.Source, rig.StructureSchema);
        var structures = new StructureStore(rig.Source, rig.StructureSchema);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await structures.CreateAsync(connection, transaction, new NewStructure(
                StructureBeacon, PharoluxBeaconType, Destination, 1_000_000, 2_000, 3_000, 0, 98_000_001, 0, "Test Beacon", ""));
            var snapshot = (await structures.GetAsync(connection, transaction, StructureBeacon, false))!.Snapshot;
            await structures.SaveAsync(connection, transaction, snapshot with { State = StructureState.ShieldVulnerable });
            await structures.SetServiceAsync(connection, transaction, StructureBeacon, StructureServiceIds.CynoBeacon, ServiceState.Online, rig.Now);
            await transaction.CommitAsync();
        }
        rig.Space.PlaceStructuresAsync = new SpaceStructureCynoBeacons(rig.Source, structures, rig.Statics, rig.Space).RestoreAsync;
        await drive.JumpToStructureBeaconAsync(session, StructureBeacon, PharoluxBeaconType, Destination, oid, CancellationToken.None);
        Assert.Collection(rig.Sim.Heard.Where(message => message is SimPlaceCynoBeacon or SimCommand { Code: SimCommands.CynoJump }),
            message => Assert.Equal(StructureBeacon, Assert.IsType<SimPlaceCynoBeacon>(message).DeployableId),
            message => Assert.Equal((double)StructureBeacon, Assert.IsType<SimCommand>(message).Args[0]));
    }

    [PgFact]
    public async Task A_revelation_jumps_to_an_accessible_structure_beacon_as_it_does_to_a_field()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, ship, oid) = await JumperAsync(rig, fuel: 50_000);
        var drive = Drive(rig);
        rig.Sim.Heard.Clear();

        // the host has checked the beacon, its service, the jammer and the access; the drive checks the ship, range, fuel and fatigue, then spools
        var answer = await drive.JumpToStructureBeaconAsync(session, StructureBeacon, PharoluxBeaconType, Destination, oid, CancellationToken.None);

        // the simulation is asked to jump to the beacon of the structure as to a field: the structure id, its system, the spool and the capacitor share
        var spool = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.CynoJump);
        Assert.Equal(new double[] { StructureBeacon, Destination, Spool, 0.95 }, spool.Args.ToArray());
        Assert.IsType<PyTuple>(answer);
        // one light year: 3 000 units of helium, and the fatigue and the cooldown of two steps
        Assert.Equal(47_000, await rig.Ships.FuelHeldAsync(character.CharacterId, ship, Helium));
        var state = await new PgJumpFatigueStore(rig.Source, rig.SpaceSchema).GetAsync(character.CharacterId);
        Assert.Equal((rig.Now + 20 * Minute, rig.Now + 2 * Minute), (state.FatigueUntilMs, state.CooldownUntilMs));
    }
}
