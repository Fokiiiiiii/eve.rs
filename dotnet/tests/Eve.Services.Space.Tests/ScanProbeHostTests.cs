using Eve.Dogma;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Space.Scanning;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The scanner probes (EVE.js <c>Handle_LaunchProbes</c> and <c>probeRuntimeState</c>): a probe launcher puts its probes in space on a ring around the ship and the
/// pilot is told each one; the pilot recalls one; a probe whose time is up leaves at the sweep; eight is the most a pilot controls, and a launcher with too few
/// probes or none is refused.
/// </summary>
public class ScanProbeHostTests
{
    private const int ProbeLauncher = 4258, CoreProbe = 30013, HighSlots = 27;
    private const long ProbeBase = 990_000_000_000;
    private const int ProbeSkill = 3412, ProbeSkillLevel = 5;

    /// <summary>A pilot in space with one probe launcher per entry of <paramref name="probesPerLauncher"/> fitted in free high slots (online), each loaded with that many core probes (a launcher holds eight).</summary>
    private static Task<(ClientSession Session, Eve.Characters.Created Character, long[] Launchers)> LaunchersInSpaceAsync(Rig rig, params long[] probesPerLauncher) =>
        LaunchersOfAsync(rig, ProbeLauncher, CoreProbe, probesPerLauncher);

    /// <summary>The same with the launcher and the probe of the types given (the expanded launcher and the combat probe find ships).</summary>
    private static async Task<(ClientSession Session, Eve.Characters.Created Character, long[] Launchers)> LaunchersOfAsync(Rig rig, int launcherType, int probeType, params long[] probesPerLauncher) =>
        await LaunchersForAsync(rig, await rig.NewCharacterAsync(), 1, launcherType, probeType, probesPerLauncher);

    private static async Task<(ClientSession Session, Eve.Characters.Created Character, long[] Launchers)> LaunchersForAsync(
        Rig rig, Eve.Characters.Created character, long sessionId, int launcherType, int probeType, params long[] probesPerLauncher)
    {
        // the launcher needs its skill at level five (the SDE's requiredSkill attribute 277 on type 4258, skill 3412)
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId, [new Eve.Skills.CharacterSkill(ProbeSkill, ProbeSkillLevel, 0)]);
            await transaction.CommitAsync();
        }
        var launchers = new long[probesPerLauncher.Length];
        for (var index = 0; index < probesPerLauncher.Length; index++)
        {
            var granted = (await rig.Ships.GrantAsync(character.CharacterId, launcherType, 1, singleton: true))!.Single().After;
            // the first high slot the ship has free (the starting ship has some of them fitted)
            var ship = await rig.Ships.LoadAsync(character.CharacterId) ?? throw new InvalidOperationException("no ship");
            var slot = Enumerable.Range(HighSlots, 8).First(flag => ship.Fitted.All(module => module.Flag != flag));
            var fitted = await rig.Ships.MoveAsync(character.CharacterId, granted.Id, Rig.Station, character.ShipId, slot, 1);
            Assert.True(fitted is Eve.Ships.ShipChanged, fitted.ToString());
            Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.SetOnlineAsync(character.CharacterId, character.ShipId, granted.Id, true));
            if (probesPerLauncher[index] > 0)
            {
                var stack = (await rig.Ships.GrantAsync(character.CharacterId, probeType, probesPerLauncher[index], singleton: false))!.Single().After;
                Assert.IsType<Eve.Ships.AmmoChanged>(await rig.Ships.LoadAmmoAsync(character.CharacterId, character.ShipId, [granted.Id], [stack.Id], Rig.Station));
            }
            launchers[index] = granted.Id;
        }
        var session = await rig.SessionAsync(character, sessionId);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        Events.Of(session);
        return (session, character, launchers);
    }

    /// <summary>A pilot in space whose one probe launcher holds <paramref name="probes"/> core probes.</summary>
    private static async Task<(ClientSession Session, Eve.Characters.Created Character, long Launcher)> LauncherInSpaceAsync(Rig rig, long probes)
    {
        var (session, character, launchers) = await LaunchersInSpaceAsync(rig, probes);
        return (session, character, launchers[0]);
    }

    private static List<SimPlaceProbe> Placed(Rig rig) => rig.Sim.Heard.OfType<SimPlaceProbe>().ToList();

    /// <summary>The loaded probes of the launcher: the quantity of the charge in it.</summary>
    private static async Task<long> LoadedAsync(Rig rig, Eve.Characters.Created character, long launcher)
    {
        var ship = await rig.Ships.LoadAsync(character.CharacterId) ?? throw new InvalidOperationException("no ship");
        return ship.ChargeOf(ship.Fitted.Single(m => m.Id == launcher))?.Quantity ?? 0;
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

    /// <summary>A field of a probe's key-value (the <c>util.KeyVal</c> the client is told).</summary>
    private static PyValue Field(PyValue keyVal, string name) =>
        ((PyDict)((PyObject)keyVal).Args).Entries.Single(e => JsSemantics.StringValue(e.Key) == name).Value;

    private static async Task<PyList> RecoverThroughScanMgrAsync(Eve.Services.Space.SpaceProbeScans scans, ClientSession session, IEnumerable<long> probeIds)
    {
        var args = new PyList([.. probeIds.Select(id => (PyValue)new PyLong(id))]);
        var result = await scans.HandleAsync("RecoverProbes", new Eve.Services.ServiceCall
        {
            Method = "RecoverProbes",
            Args = [args],
            Session = session,
            Cancellation = CancellationToken.None,
        });
        return Assert.IsType<PyList>(result);
    }

    [PgFact]
    public async Task A_system_whose_client_flags_forbid_scanning_refuses_the_launch_and_places_no_probe()
    {
        // the rig's station (60015249) is in system 30100032; the client's disallowScanning flag is set for that system here
        await using var rig = await Rig.CreateAsync(clientFlags: new Dictionary<int, Eve.Universe.ClientSystemFlags> { [30100032] = new(false, true) });
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 8);

        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None));

        Assert.Empty(Placed(rig));
    }

    [Theory]
    [InlineData(8, 0, 8)]
    [InlineData(8, 3, 5)]
    [InlineData(2, 3, 2)]
    [InlineData(8, 8, 0)]
    public void The_probe_launcher_button_uses_only_loaded_probes_and_free_slots(long loaded, int active, int expected) =>
        Assert.Equal(expected, SpaceProbes.ProbesToLaunch(loaded, active));

    [Theory]
    [InlineData(481)]
    [InlineData(1226)]
    public void The_probe_launcher_button_runs_one_untargeted_cycle_with_the_fitted_cost_and_duration(int group)
    {
        var effect = new EffectDef(101, "useMissiles", EffectDef.Activation, [])
        {
            DurationAttributeId = 51,
            DischargeAttributeId = 6,
        };
        var launcher = new TypeDef(ProbeLauncher, group, 7,
            new Dictionary<int, double> { [51] = 4_500, [6] = 3 }, [effect.Id]);
        var statics = new DogmaStatic([], [effect],
            [new TypeDef(587, 1, 6, new Dictionary<int, double>(), []), launcher]);
        var (snapshot, module) = ModuleRuleTests.FittedModule(statics, 587, ProbeLauncher);
        var result = ModulePackages.Of(snapshot, statics, module, "useMissiles", 0, 1_000);
        Assert.Null(result.Reason);
        var cycle = Assert.IsType<SimEffect>(result.Effect);
        Assert.Equal(1, cycle.Repeat);
        Assert.Equal(0, cycle.TargetId);
        Assert.Equal(4_500, cycle.DurationMs);
        Assert.Equal(3, cycle.CapacitorNeed);
        Assert.Null(cycle.Turret);
    }

    [Fact]
    public void Survey_ray_uses_the_first_global_surface_in_front_and_within_centre_range()
    {
        var origin = new WarpCoordinates(1, 100, 20, 30) { Direction = [2, 0, 0] };
        SimDirectionalTarget[] bodies =
        [
            Thing(1, 7, 14, 90, 20, 30, 1),
            Thing(2, 7, 14, 120, 26, 30, 5),
            Thing(3, 7, 14, 201, 20, 30, 90),
            Thing(4, 1, 587, 110, 20, 30, 2),
            Thing(5, 7, 14, 150, 20, 30, 1),
            Thing(6, 7, 14, 160, 20, 30, 20),
        ];
        Assert.Equal(6, SpaceProbes.SurveyIntersection(origin, [1, 0, 0], 100, bodies)?.Id);
        Assert.Null(SpaceProbes.SurveyIntersection(origin, [0, 0, 1], 100, bodies));
    }

    [PgFact]
    public async Task A_survey_spends_one_round_and_replays_the_launch_assay_before_removal()
    {
        await using var rig = await Rig.CreateAsync();
        var sde = new Eve.Sde.SdeReader(rig.Source);
        async Task<int> PublishedType(int group)
        {
            var rows = await sde.ReadByFieldAsync("types", "groupID", [group]);
            return checked((int)rows.Where(row => row.Doc.TryGetProperty("published", out var flag) && flag.GetBoolean())
                .Min(row => row.Key));
        }
        var launcherType = await PublishedType(1226);
        var chargeType = await PublishedType(492);
        var character = await rig.NewCharacterAsync();
        await rig.Statics.EnsureTypesAsync([launcherType, chargeType], CancellationToken.None);
        var launcher = rig.Statics.Type(launcherType)!;
        var skills = new[] { 182, 183, 184, 1285, 1289, 1290 }
            .Select(id => (int)launcher.Attributes.GetValueOrDefault(id)).Where(id => id > 0 && id != ProbeSkill)
            .Distinct().Select(id => new Eve.Skills.CharacterSkill(id, 5, 0)).ToArray();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId, skills);
            await transaction.CommitAsync();
        }
        var (session, _, launchers) = await LaunchersForAsync(rig, character, 1, launcherType, chargeType, 1);
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        var probes = rig.Space.Probes!;
        await probes.RestoreAsync(system);
        rig.Scheduler.Register("space.probes.sweep", (_, token) => probes.SweepAsync(token));
        const long moon = 40_000_001;
        rig.Sim.DirectionalAnswer = [Thing(moon, 7, 14, 10000, 0, 0, 100)];
        probes.MoonResources = (id, hit) =>
        {
            Assert.Equal((system, moon), (id, hit));
            return new Dictionary<long, double> { [45490] = 0.75, [45491] = 0.25 };
        };
        var result = await rig.Space.ActivateAsync(session, launchers[0], "useMissiles", 0, 1000, CancellationToken.None);
        Assert.Equal(ModuleResult.Done, result);
        Assert.Equal(0, await LoadedAsync(rig, character, launchers[0]));
        var ball = Assert.Single(Placed(rig));
        Assert.Equal(492, ball.GroupId);
        Assert.Equal(rig.Statics.Type(chargeType)!.Attributes[37], ball.Flight!.Velocity[0]);
        var tracker = Assert.Single(Events.Of(session), e => e.Name == "OnNewMoonProbe");
        var row = Assert.Single(await rig.Probes.SurveysAsync(character.CharacterId, system, CancellationToken.None));
        Assert.Equal(ball.ProbeId, Events.Number(Field(tracker.Args[0], "probeID")));
        Assert.Equal(row.ExpiresAtMs - rig.Now, Events.Number(Field(tracker.Args[0], "delay")));
        Assert.Equal(0, await rig.Probes.ActiveCountAsync(character.CharacterId, system));
        Assert.Empty(await probes.RecoverAsync(session, [ball.ProbeId], CancellationToken.None));

        var restarted = new SpaceProbes(rig.Ships, rig.Statics, rig.Probes, rig.Space, rig.Sim, () => rig.Now);
        rig.Now = row.ExpiresAtMs - 1;
        await restarted.ReconnectAsync(session, CancellationToken.None);
        Assert.Empty(Events.Of(session));
        await restarted.ReconnectAsync(session, CancellationToken.None, replaySurveys: true);
        Assert.Equal(["OnNewMoonProbe"], Events.Of(session).Select(e => e.Name));
        rig.Now++;
        await rig.Scheduler.RunDueAsync();
        await restarted.SweepAsync();
        var notices = Events.Of(session);
        Assert.Equal(["OnMoonScanComplete", "OnRemoveMoonProbe"], notices.Select(e => e.Name));
        Assert.Equal(moon, Events.Number(notices[0].Args[0]));
        Assert.Equal([0.75, 0.25], Assert.IsType<PyDict>(notices[0].Args[1]).Entries.Select(e => Assert.IsType<PyReal>(e.Value).Value));
        Assert.Equal(ball.ProbeId, Events.Number(notices[1].Args[0]));
        Assert.Null(await rig.Probes.GetAsync(ball.ProbeId));
    }

    [PgFact]
    public async Task Clicking_the_launcher_fills_the_free_probe_slots_only_after_the_simulation_accepts()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        await rig.Space.Probes!.RestoreAsync(system, CancellationToken.None);
        for (var index = 0; index < 3; index++)
            await rig.Probes.SaveAsync(new ScanProbeRecord(
                ProbeBase + 1_000 + index, character.CharacterId, system, CoreProbe, CharacterShips.ScanProbeGroup, launcher, character.ShipId,
                [0, 0, 0], [0, 0, 0], 0, 7, 1, Rig.ClockMs + 3_600_000));
        Events.Of(session);
        rig.Sim.ActivateAnswer = new(false, 0, "NOT_ENOUGH_CAPACITOR");
        var denied = await rig.Space.ActivateAsync(session, launcher, "useMissiles", 0, 1_000, CancellationToken.None);
        Assert.Equal("NOT_ENOUGH_CAPACITOR", denied?.Reason);
        Assert.Equal(8, await LoadedAsync(rig, character, launcher));
        Assert.Empty(Placed(rig));
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnNewProbe");

        rig.Sim.ActivateAnswer = new(true, Py.FileTimeFromUnixMs(rig.Now), null);
        var started = await rig.Space.ActivateAsync(session, launcher, "useMissiles", 0, 1_000, CancellationToken.None);
        Assert.Equal(ModuleResult.Done, started);
        Assert.Equal(1, rig.Sim.Heard.OfType<SimActivate>().Last().Effect.Repeat);
        Assert.Equal(3, await LoadedAsync(rig, character, launcher));
        Assert.Equal(5, Placed(rig).Count);
        Assert.Equal(5, Events.Of(session).Count(e => e.Name == "OnNewProbe"));
        Assert.Equal(8, (await rig.Probes.CharacterInSystemAsync(character.CharacterId, system)).Count);
    }

    [PgFact]
    public async Task A_launcher_puts_its_probes_in_space_on_a_ring_around_the_ship_and_the_pilot_is_told_each_one()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);

        await rig.Space.LaunchAsync(session, launcher, 3, CancellationToken.None);

        var placed = Placed(rig);
        Assert.Equal(new[] { ProbeBase + 1, ProbeBase + 2, ProbeBase + 3 }, placed.Select(p => p.ProbeId).ToArray());
        foreach (var probe in placed)
        {
            Assert.Equal(0, probe.Position[1], 6);
            Assert.Equal(10_000, Math.Sqrt((probe.Position[0] * probe.Position[0]) + (probe.Position[2] * probe.Position[2])), 6);
            Assert.Equal(CoreProbe, probe.TypeId);
        }
        var told = Events.Of(session).Where(e => e.Name == "OnNewProbe").ToList();
        Assert.Equal(placed.Select(p => p.ProbeId).ToArray(), told.Select(e => Events.Number(Field(e.Args[0], "probeID"))).ToArray());
        Assert.Equal(5, await LoadedAsync(rig, character, launcher));
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_probe_record_insert_rolls_back_the_charge_and_every_earlier_probe_insert(bool fromButton)
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await using (var command = rig.Source.CreateCommand($"""
            CREATE FUNCTION "{rig.SpaceSchema}".fail_second_probe_insert() RETURNS trigger
            LANGUAGE plpgsql AS $trigger$
            BEGIN
                IF NEW.probe_id = {ProbeBase + 2} THEN RAISE EXCEPTION 'injected probe insert failure'; END IF;
                RETURN NEW;
            END
            $trigger$;
            CREATE TRIGGER fail_second_probe_insert BEFORE INSERT ON "{rig.SpaceSchema}".scan_probes
            FOR EACH ROW EXECUTE FUNCTION "{rig.SpaceSchema}".fail_second_probe_insert();
            """))
            await command.ExecuteNonQueryAsync();

        if (fromButton)
        {
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                rig.Space.ActivateAsync(session, launcher, "useMissiles", 0, 1_000, CancellationToken.None));
            Assert.Contains(rig.Sim.Heard, message => message is SimSetModuleOffline stop && stop.ModuleId == launcher);
            Assert.False(rig.Space.IsModuleActive((ulong)session.SessionId, launcher));
        }
        else
        {
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => rig.Space.LaunchAsync(session, launcher, 3, CancellationToken.None));
        }

        Assert.Equal(8, await LoadedAsync(rig, character, launcher));
        Assert.Empty(await rig.Probes.CharacterInSystemAsync(character.CharacterId, 30100032));
        Assert.Empty(Placed(rig));
        Assert.DoesNotContain(Events.Of(session), notification => notification.Name == "OnNewProbe");
    }

    [PgFact]
    public async Task Concurrent_launches_from_separate_space_services_cannot_both_cross_the_active_probe_limit()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        await rig.Space.Probes!.RestoreAsync(system, CancellationToken.None);
        for (var index = 0; index < 4; index++)
        {
            await rig.Probes.SaveAsync(new ScanProbeRecord(
                ProbeBase + 1_000 + index, character.CharacterId, system, CoreProbe, CharacterShips.ScanProbeGroup, launcher, character.ShipId,
                [0, 0, 0], [0, 0, 0], 0, 7, 1, Rig.ClockMs + 3_600_000));
        }
        Events.Of(session);

        var restarted = new Eve.Services.Space.SpaceProbes(rig.Ships, rig.Statics, rig.Probes, rig.Space, rig.Sim, () => rig.Now);
        async Task<bool> TryLaunchAsync(Eve.Services.Space.SpaceProbes probes)
        {
            try
            {
                await probes.LaunchAsync(session, launcher, 4, CancellationToken.None);
                return true;
            }
            catch (MachoWrappedException error)
            {
                Assert.Contains("You cannot control more than eight active probes.", Texts(error.Error.Payload));
                return false;
            }
        }

        var outcomes = await Task.WhenAll(TryLaunchAsync(rig.Space.Probes), TryLaunchAsync(restarted));

        Assert.Single(outcomes, launched => launched);
        Assert.Equal(4, await LoadedAsync(rig, character, launcher));
        Assert.Equal(8, (await rig.Probes.CharacterInSystemAsync(character.CharacterId, system)).Count);
        Assert.Equal(4, Placed(rig).Count);
        Assert.Equal(4, Events.Of(session).Count(notification => notification.Name == "OnNewProbe"));
    }

    [PgFact]
    public async Task Recovery_rolls_back_when_probe_removal_fails_and_a_restarted_service_can_retry_once()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 3, CancellationToken.None);
        var probeIds = Placed(rig).Select(probe => probe.ProbeId).Take(1).ToArray();
        Assert.Equal(5, await LoadedAsync(rig, character, launcher));
        await using (var command = rig.Source.CreateCommand($"""
            CREATE FUNCTION "{rig.SpaceSchema}".fail_probe_removal() RETURNS trigger
            LANGUAGE plpgsql AS $trigger$
            BEGIN
                IF OLD.probe_id = {probeIds[0]} THEN RAISE EXCEPTION 'injected probe removal failure'; END IF;
                RETURN OLD;
            END
            $trigger$;
            CREATE TRIGGER fail_probe_removal BEFORE DELETE ON "{rig.SpaceSchema}".scan_probes
            FOR EACH ROW EXECUTE FUNCTION "{rig.SpaceSchema}".fail_probe_removal();
            """))
            await command.ExecuteNonQueryAsync();
        Events.Of(session);

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => rig.Space.Probes!.RecoverAsync(session, probeIds, CancellationToken.None));

        Assert.Equal(5, await LoadedAsync(rig, character, launcher));
        Assert.NotNull(await rig.Probes.GetAsync(probeIds[0]));
        Assert.DoesNotContain(Events.Of(session), notification => notification.Name == "OnRemoveProbe");
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimRemoveProbe>(), removed => removed.ProbeId == probeIds[0]);

        await using (var command = rig.Source.CreateCommand($"""
            DROP TRIGGER fail_probe_removal ON "{rig.SpaceSchema}".scan_probes;
            DROP FUNCTION "{rig.SpaceSchema}".fail_probe_removal();
            """))
            await command.ExecuteNonQueryAsync();

        var restarted = new Eve.Services.Space.SpaceProbes(rig.Ships, rig.Statics, rig.Probes, rig.Space, rig.Sim, () => rig.Now);
        var restartedScans = new Eve.Services.Space.SpaceProbeScans(
            rig.Space, rig.Sim, rig.Statics, rig.Probes, rig.Scheduler, restarted, () => rig.Now);
        Assert.Equal(probeIds.Select(id => (PyValue)new PyLong(id)), (await RecoverThroughScanMgrAsync(restartedScans, session, probeIds)).Items);
        Assert.Empty((await RecoverThroughScanMgrAsync(restartedScans, session, probeIds)).Items);
        Assert.Equal(6, await LoadedAsync(rig, character, launcher));
        Assert.Null(await rig.Probes.GetAsync(probeIds[0]));
        Assert.Single(Events.Of(session), notification => notification.Name == "OnRemoveProbe");
        Assert.Single(rig.Sim.Heard.OfType<SimRemoveProbe>(), removed => removed.ProbeId == probeIds[0]);
    }

    [PgFact]
    public async Task Concurrent_recovery_through_separate_space_services_returns_each_probe_charge_once()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None);
        var probeIds = Placed(rig).Select(probe => probe.ProbeId).ToArray();
        Events.Of(session);
        rig.Sim.Heard.Clear();

        var restarted = new Eve.Services.Space.SpaceProbes(rig.Ships, rig.Statics, rig.Probes, rig.Space, rig.Sim, () => rig.Now);
        var outcomes = await Task.WhenAll(
            rig.Space.Probes!.RecoverAsync(session, probeIds, CancellationToken.None),
            restarted.RecoverAsync(session, probeIds, CancellationToken.None));

        Assert.Equal(probeIds, outcomes.SelectMany(ids => ids).ToArray());
        Assert.Single(outcomes, ids => ids.Count == 0);
        Assert.Equal(8, await LoadedAsync(rig, character, launcher));
        foreach (var id in probeIds)
            Assert.Null(await rig.Probes.GetAsync(id));
        Assert.Equal(probeIds.Length, Events.Of(session).Count(notification => notification.Name == "OnRemoveProbe"));
        Assert.Equal(probeIds.Length, rig.Sim.Heard.OfType<SimRemoveProbe>().Count());
    }

    [PgFact]
    public async Task The_destroyed_probe_leaves_space_without_a_recovery_notification_or_charge()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None);
        var probe = Placed(rig)[0].ProbeId;
        Events.Of(session);
        rig.Sim.Heard.Clear();

        await rig.Space.RecallAsync(session, probe, CancellationToken.None);

        Assert.Contains(rig.Sim.Heard, m => m is SimRemoveProbe removed && removed.ProbeId == probe);
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnRemoveProbe");
        Assert.Null(await rig.Probes.GetAsync(probe));
        Assert.Equal(6, await LoadedAsync(rig, character, launcher));
    }

    [PgFact]
    public async Task A_probe_whose_time_is_up_leaves_space_at_the_sweep_and_one_still_in_time_stays()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var probe = Placed(rig)[0].ProbeId;
        Events.Of(session);
        rig.Sim.Heard.Clear();

        // the core probe lives four thousand seconds: still there just before, gone at the sweep after
        rig.Now += 3_999_000;
        await rig.Space.Probes!.SweepAsync();
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimRemoveProbe);
        Assert.NotNull(await rig.Probes.GetAsync(probe));

        rig.Now += 2_000;
        await rig.Space.Probes!.SweepAsync();
        Assert.Contains(rig.Sim.Heard, m => m is SimRemoveProbe removed && removed.ProbeId == probe);
        Assert.Null(await rig.Probes.GetAsync(probe));
        Assert.Equal(probe, Events.Number(Events.Of(session).Single(e => e.Name == "OnRemoveProbe").Args[0]));
    }

    [PgFact]
    public async Task Expired_probes_do_not_block_a_launch_before_the_periodic_sweep()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        await rig.Space.Probes!.RestoreAsync(system, CancellationToken.None);
        var expiredId = ProbeBase + 999;
        await rig.Probes.SaveAsync(new ScanProbeRecord(
            expiredId, character.CharacterId, system, CoreProbe, CharacterShips.ScanProbeGroup, launcher, character.ShipId,
            [0, 0, 0], [0, 0, 0], 0, 7, 1, rig.Now));
        Events.Of(session);

        await rig.Space.LaunchAsync(session, launcher, 8, CancellationToken.None);

        Assert.Null(await rig.Probes.GetAsync(expiredId));
        Assert.Equal(8, Placed(rig).Count(p => p.ProbeId != expiredId));
        var removed = Assert.Single(Events.Of(session), e => e.Name == "OnRemoveProbe");
        Assert.Equal(expiredId, Events.Number(removed.Args[0]));
    }

    [PgFact]
    public async Task The_pilot_controls_at_most_eight_probes_and_a_launcher_with_too_few_probes_refuses()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        var system = (int)session.GetInt("solarsystemid2")!.Value;

        // the restore the entry started is done before the record is seeded (the seeding is not part of what the entry restores)
        await rig.Space.Probes!.RestoreAsync(system, CancellationToken.None);
        // one probe of the pilot is already active in this system (a record the cap counts; the sim holds no ball for it)
        await rig.Probes.SaveAsync(new ScanProbeRecord(
            ProbeBase + 999, character.CharacterId, system, CoreProbe, CharacterShips.ScanProbeGroup, launcher, character.ShipId,
            [0, 0, 0], [0, 0, 0], 0, 7, 1, Rig.ClockMs + 3_600_000));

        // eight would make nine: refused as the cap, though the launcher has eight
        var over = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.LaunchAsync(session, launcher, 8, CancellationToken.None));
        Assert.Contains("You cannot control more than eight active probes.", Texts(over.Error.Payload));
        Assert.Equal(8, await LoadedAsync(rig, character, launcher));

        // seven make eight: accepted, and one is left in the launcher
        await rig.Space.LaunchAsync(session, launcher, 7, CancellationToken.None);
        // the record saved above may also be put back in space by the arrival's restore, which runs in the background: only the launched probes are counted
        Assert.Equal(7, Placed(rig).Count(placed => placed.ProbeId != ProbeBase + 999));
        Assert.Equal(1, await LoadedAsync(rig, character, launcher));

        // two are asked for and one is left: refused as not enough
        var shortStack = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None));
        Assert.Contains("You do not have enough loaded scanner probes.", Texts(shortStack.Error.Payload));

        // a recall of one of the pilot's probes makes room under the cap again: the last one goes out
        await rig.Space.RecallAsync(session, ProbeBase + 999, CancellationToken.None);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        Assert.Equal(8, Placed(rig).Count);
    }

    [PgFact]
    public async Task A_launcher_with_no_probes_loaded_refuses_the_launch()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 0);

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None));
        Assert.Equal("NoCharges", refused.Error.UserErrorMessage);
        Assert.Empty(Placed(rig));
    }

    [PgFact]
    public async Task A_probe_still_in_its_life_is_put_back_in_space_with_its_id_and_place_when_its_system_is_entered_again()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None);
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        var launched = Placed(rig).ToDictionary(p => p.ProbeId, p => p.Position);
        var expiry = (await rig.Probes.GetAsync(launched.Keys.First()))!.ExpiresAtMs;

        // a restart: the balls are gone from the simulation, the records are still in the store
        rig.Sim.Heard.Clear();
        rig.Now += 1_000;
        await rig.Space.Probes!.RestoreAsync(system, CancellationToken.None);

        var again = Placed(rig);
        Assert.Equal(launched.Keys.OrderBy(id => id), again.Select(p => p.ProbeId).OrderBy(id => id));
        foreach (var probe in again)
        {
            Assert.Equal(launched[probe.ProbeId], probe.Position);
            Assert.Equal(CoreProbe, probe.TypeId);
            Assert.Equal(system, probe.SolarSystemId);
        }
        Assert.Equal(expiry, (await rig.Probes.GetAsync(launched.Keys.First()))!.ExpiresAtMs);
    }

    [PgFact]
    public async Task A_probe_whose_time_is_up_is_not_put_back_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var system = (int)session.GetInt("solarsystemid2")!.Value;

        rig.Sim.Heard.Clear();
        rig.Now += 4_001_000;
        await rig.Space.Probes!.RestoreAsync(system, CancellationToken.None);

        Assert.Empty(Placed(rig));
    }

    /// <summary>
    /// A launch in a system waits for the restore that the system's entry started, while that restore has read the records but not yet placed them (the per-system gate
    /// of SpaceProbes). The test holds the restore there; a launch that does not wait places its balls first, so the test sees them placed before the restore is let on.
    /// </summary>
    [PgFact]
    public async Task A_launch_waits_while_the_restore_of_its_system_has_read_the_records_but_not_yet_placed_them()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        await rig.Space.Probes!.RestoreAsync(system, CancellationToken.None);
        // a record of a probe that has no ball (as after a restart)
        await rig.Probes.SaveAsync(new ScanProbeRecord(
            ProbeBase + 500, character.CharacterId, system, CoreProbe, CharacterShips.ScanProbeGroup, launcher, character.ShipId,
            [0, 0, 0], [0, 0, 0], 0, 7, 1, Rig.ClockMs + 3_600_000));
        Events.Of(session);
        rig.Sim.Heard.Clear();

        // the restore of the next entry stops after it has read the record, until the test lets it go on
        var read = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        rig.Space.Probes!.AfterRead = async () =>
        {
            read.TrySetResult();
            await release.Task;
        };
        var other = await rig.NewCharacterAsync("Second Tester");
        var otherSession = await rig.SessionAsync(other, 2);
        var otherOid = await rig.BindShipAsync(otherSession);
        var undock = rig.ShipCallAsync(otherSession, "Undock", otherOid, new PyLong(otherSession.GetInt("shipid")!.Value), PyBool.False);
        await read.Task;

        var launch = rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None);
        try
        {
            await Task.WhenAny(launch, Task.Delay(2_000));
            Assert.False(launch.IsCompleted, "the launch waits for the restore of its system");
            Assert.Empty(Placed(rig));
        }
        finally
        {
            release.SetResult();
        }
        await undock;
        await launch;
        // (an entry may restore a record more than once, each send is kept once by the simulation: the order of the first placements is what counts)
        Assert.Equal(new[] { ProbeBase + 500, ProbeBase + 1, ProbeBase + 2 }, Placed(rig).Select(p => p.ProbeId).Distinct().ToArray());
    }

    private static PyValue ScanRequest(params (long Probe, double[] Destination, int RangeStep)[] probes) => new PyDict([.. probes.Select(p =>
        new KeyValuePair<PyValue, PyValue>(new PyLong(p.Probe), Py.KeyVal(
            ("destination", new PyList([new PyReal(p.Destination[0]), new PyReal(p.Destination[1]), new PyReal(p.Destination[2])])),
            ("rangeStep", new PyInt(p.RangeStep)))))]);

    private static double Real(PyValue value) => value switch
    {
        PyReal r => r.Value,
        PyInt i => i.Value,
        PyLong l => l.Value,
        _ => throw new InvalidOperationException(value.ToString()),
    };

    private static IReadOnlyList<PyValue> Items(PyValue value) => value switch
    {
        PyList list => list.Items,
        PyTuple tuple => tuple.Items,
        _ => throw new InvalidOperationException(value.ToString()),
    };

    private static double[] Vector(PyValue value) => Items(value).Select(Real).ToArray();

    /// <summary>The stop of a scan: the results the pilot was told (each a client key-value) and the absent targets.</summary>
    private static (IReadOnlyList<PyValue> Results, IReadOnlyList<string> Absent) ResultsTold(IReadOnlyList<Events.Event> events)
    {
        var stop = Assert.Single(events, e => e.Name == "OnSystemScanStopped");
        return (Items(stop.Args[1]), Items(stop.Args[2]).Select(id => System.Text.Encoding.UTF8.GetString(Assert.IsType<PyBytes>(id).Value.Span)).ToArray());
    }

    /// <summary>A ship the scene reports to a probe scan: the Probe frigate (type 586) at the position given, not cloaked.</summary>
    private static SimScanTarget ProbeFrigate(long id, double[] position) => new(id, 1, 586, position);

    private const long ShipInSystem = 980050000077, FarShip = 980050000078;

    [PgFact]
    public async Task A_scan_of_four_spread_probes_finds_a_ship_at_100_percent_and_the_pilot_is_told_once_the_probes_have_moved_and_the_scan_is_over()
    {
        await using var rig = await Rig.CreateAsync();
        // the expanded launcher with combat probes: only they find a ship
        var (session, character, launchers) = await LaunchersOfAsync(rig, 18_639, 30_028, 8);
        var launcher = launchers[0];
        await rig.Space.LaunchAsync(session, launcher, 4, CancellationToken.None);
        var launched = Placed(rig).ToArray();
        var probes = launched.Select(p => p.ProbeId).ToArray();
        rig.Sim.ScanTargetsAnswer = [ProbeFrigate(ShipInSystem, [0, 0, 0])];
        // the four probes are sent apart, a tenth of an astronomical unit each way: they spread across the scan range
        double[][] spread = [[1e10, 0, 1e10], [-1e10, 0, 1e10], [-1e10, 0, -1e10], [1e10, 0, -1e10]];
        Events.Of(session);
        rig.Sim.Heard.Clear();

        var request = new PyDict([.. probes.Select((id, i) => new KeyValuePair<PyValue, PyValue>(
            new PyLong(id), new PyObject(new PyStr("utillib.KeyVal"), Py.Dict(
                ("destination", new PyTuple([.. spread[i].Select(x => (PyValue)new PyReal(x))])),
                ("rangeStep", new PyInt(1)),
                ("state", new PyInt(1))))))]);
        var decoded = MarshalCodec.Decode(MarshalCodec.Encode(request));
        await rig.ProbeScans.RequestScansAsync(session, decoded, CancellationToken.None);
        Assert.DoesNotContain(Events.Of(session), e => e.Name is "OnProbeStateChanged" or "OnProbeWarpStart");
        session.RunAfterResponse();

        var moving = Events.Of(session);
        Assert.Equal(probes, moving.Where(e => e.Name == "OnProbeStateChanged" && Events.Number(e.Args[1]) == 3)
            .Select(e => Events.Number(e.Args[0])));
        Assert.Equal(4, moving.Count(e => e.Name == "OnProbeWarpStart"));
        Assert.DoesNotContain(moving, e => e.Name == "OnSystemScanStarted");
        for (var i = 0; i < probes.Length; i++)
        {
            var probeId = probes[i];
            var warp = Assert.Single(moving, e => e.Name == "OnProbeWarpStart" && Events.Number(e.Args[0]) == probeId);
            Assert.Equal(spread[i], Vector(warp.Args[2]));
            var saved = (await rig.Probes.GetAsync(probeId))!;
            Assert.Equal(3, saved.State);
            Assert.Equal(launched[i].Position.ToArray(), saved.Position);
            Assert.Equal(spread[i], saved.Destination);
        }
        Assert.Empty(Placed(rig));

        rig.Now += 1_249;
        await rig.Scheduler.RunDueAsync();
        Assert.Empty(Placed(rig));
        Assert.DoesNotContain(Events.Of(session), e => e.Name is "OnProbeWarpEnd" or "OnSystemScanStarted");

        rig.Now++;
        await rig.Scheduler.RunDueAsync();
        var started = Events.Of(session);
        var begun = Assert.Single(started, e => e.Name == "OnSystemScanStarted");
        Assert.Equal(
            Enumerable.Repeat("OnProbeWarpEnd", probes.Length).Append("OnSystemScanStarted"),
            started.Where(e => e.Name is "OnProbeWarpEnd" or "OnSystemScanStarted").Select(e => e.Name));
        Assert.DoesNotContain(started, e => e.Name == "OnSystemScanStopped");
        var scanningProbes = Assert.IsType<PyDict>(begun.Args[2]);
        for (var i = 0; i < probes.Length; i++)
        {
            Assert.Single(started, e => e.Name == "OnProbeWarpEnd" && Events.Number(e.Args[0]) == probes[i]);
            var probe = Assert.Single(scanningProbes.Entries, e => Events.Number(e.Key) == probes[i]);
            Assert.Equal(spread[i], Vector(Field(probe.Value, "pos")));
            var saved = (await rig.Probes.GetAsync(probes[i]))!;
            Assert.Equal(4, saved.State);
            Assert.Equal(spread[i], saved.Position);
            Assert.Equal(spread[i], Assert.Single(Placed(rig), p => p.ProbeId == probes[i]).Position.ToArray());
        }
        // the launcher's ten seconds, times each scanning skill's duration bonus (SDE attribute 66: -5 a level on Astrometrics and on Acquisition)
        var levels = await rig.Skills.ForCharacterAsync(character.CharacterId);
        var expected = levels.Where(skill => skill.TypeId is 3412 or 25811).Aggregate(10_000.0, (duration, skill) => duration * (1 - 0.05 * skill.Level));
        Assert.Equal(expected, Events.Number(begun.Args[1]));

        rig.Now += 7_500;
        await rig.Scheduler.RunDueAsync();
        var finished = Events.Of(session);
        var stopped = Assert.Single(finished, e => e.Name == "OnSystemScanStopped");
        Assert.Equal(probes, Items(stopped.Args[0]).Select(Events.Number));
        var (results, absent) = ResultsTold(finished);
        Assert.Empty(absent);
        var row = Assert.Single(results, r => Events.Number(Field(r, "itemID")) == ShipInSystem);
        Assert.Equal(1.0, Real(Field(row, "certainty")), 6);
        Assert.Equal(586, Events.Number(Field(row, "typeID")));
        Assert.Equal(new double[] { 0, 0, 0 }, Vector(Field(row, "pos")));
        Assert.Equal(new double[] { 0, 0, 0 }, Vector(Field(row, "data")));
        Assert.All(probes, id => Assert.Equal(1, rig.Probes.GetAsync(id).Result!.State));
    }

    [PgFact]
    public async Task Scan_updates_only_selected_live_probes_owned_by_the_pilot()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 4);
        await rig.Space.LaunchAsync(session, launcher, 4, CancellationToken.None);
        var placed = Placed(rig).ToArray();
        var expired = (await rig.Probes.GetAsync(placed[2].ProbeId))! with { ExpiresAtMs = rig.Now };
        var unselected = (await rig.Probes.GetAsync(placed[3].ProbeId))!;
        var foreign = expired with { ProbeId = ProbeBase + 100, CharacterId = expired.CharacterId + 1, ExpiresAtMs = rig.Now + 60_000 };
        await rig.Probes.SaveAsync(expired);
        await rig.Probes.SaveAsync(foreign);

        var own = await rig.Probes.LiveOwnedInSystemAsync(expired.CharacterId, expired.SolarSystemId, rig.Now);
        Assert.Equal(placed.Where(probe => probe.ProbeId != expired.ProbeId).Select(probe => probe.ProbeId).Order(),
            own.Select(probe => probe.ProbeId));

        var request = placed.Take(3).Select(probe => (probe.ProbeId, probe.Position.ToArray(), 1))
            .Append((foreign.ProbeId, foreign.Position, 1)).ToArray();
        await rig.ProbeScans.RequestScansAsync(session, ScanRequest(request), CancellationToken.None);

        foreach (var probe in placed.Take(2))
            Assert.Equal(4, (await rig.Probes.GetAsync(probe.ProbeId))!.State);
        Assert.Equal(expired.State, (await rig.Probes.GetAsync(expired.ProbeId))!.State);
        Assert.Equal(unselected.State, (await rig.Probes.GetAsync(unselected.ProbeId))!.State);
        Assert.Equal(foreign.State, (await rig.Probes.GetAsync(foreign.ProbeId))!.State);
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_scan_job_insert_leaves_the_probe_idle_and_allows_a_retry(bool moves)
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 1);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var probe = Assert.Single(Placed(rig));
        var before = (await rig.Probes.GetAsync(probe.ProbeId))!;
        var jobKind = moves ? Eve.Services.Space.SpaceProbeScans.StartJob : Eve.Services.Space.SpaceProbeScans.StopJob;
        var destination = moves ? new double[] { 1e10, 0, 0 } : before.Position;
        var request = ScanRequest((probe.ProbeId, destination, 1));
        Events.Of(session);

        await using (var fail = rig.Source.CreateCommand($"""
            CREATE FUNCTION "{rig.SchedulerSchema}".fail_scan_job_insert() RETURNS trigger
            LANGUAGE plpgsql AS $trigger$
            BEGIN
                IF NEW.kind = '{jobKind}' THEN RAISE EXCEPTION 'injected scan job insert failure'; END IF;
                RETURN NEW;
            END
            $trigger$;
            CREATE TRIGGER fail_scan_job_insert BEFORE INSERT ON "{rig.SchedulerSchema}".jobs
            FOR EACH ROW EXECUTE FUNCTION "{rig.SchedulerSchema}".fail_scan_job_insert();
            """))
            await fail.ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => rig.ProbeScans.RequestScansAsync(session, request, CancellationToken.None).AsTask());

        var after = (await rig.Probes.GetAsync(probe.ProbeId))!;
        Assert.Equal(before.State, after.State);
        Assert.Equal(before.Position, after.Position);
        Assert.Equal(before.Destination, after.Destination);
        Assert.Equal(before.RangeStep, after.RangeStep);
        Assert.Null(await rig.Scheduler.FindAsync(jobKind, character.CharacterId.ToString()));
        session.RunAfterResponse();
        Assert.DoesNotContain(Events.Of(session), e => e.Name is "OnProbeWarpStart" or "OnSystemScanStarted");

        await using (var retry = rig.Source.CreateCommand($"""
            DROP TRIGGER fail_scan_job_insert ON "{rig.SchedulerSchema}".jobs
            """))
            await retry.ExecuteNonQueryAsync();

        await rig.ProbeScans.RequestScansAsync(session, request, CancellationToken.None);
        Assert.NotNull(await rig.Scheduler.FindAsync(jobKind, character.CharacterId.ToString()));
        session.RunAfterResponse();
        Assert.Single(Events.Of(session), e => e.Name == (moves ? "OnProbeWarpStart" : "OnSystemScanStarted"));
    }

    [PgFact]
    public async Task Stationary_probe_scan_announces_start_after_the_rpc_response()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 1);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var probe = Assert.Single(Placed(rig));
        Events.Of(session);

        await rig.ProbeScans.RequestScansAsync(session, ScanRequest((probe.ProbeId, probe.Position.ToArray(), 1)), CancellationToken.None);

        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnSystemScanStarted");
        session.RunAfterResponse();
        var started = Assert.Single(Events.Of(session), e => e.Name == "OnSystemScanStarted");
        var probes = Assert.IsType<PyDict>(started.Args[2]);
        Assert.Equal(probe.ProbeId, Events.Number(Assert.Single(probes.Entries).Key));
    }

    [PgFact]
    public async Task Core_probes_find_no_ship_so_both_ships_are_absent_from_the_results()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None);
        var probes = Placed(rig).Select(p => p.ProbeId).ToArray();

        rig.Sim.ScanTargetsAnswer = [ProbeFrigate(ShipInSystem, [3_000.0, 0, -4_000.0]), ProbeFrigate(FarShip, [1e13, 0, 0])];
        Events.Of(session);

        await rig.ProbeScans.RequestScansAsync(session, ScanRequest(probes.Select(id => (id, Placed(rig).Single(p => p.ProbeId == id).Position.ToArray(), 1)).ToArray()), CancellationToken.None);
        rig.Now += 7_500;
        await rig.Scheduler.RunDueAsync();
        var (results, absent) = ResultsTold(Events.Of(session));
        Assert.Empty(results);
        Assert.Equal(new[] { ScanResultRow.ItemKey(ShipInSystem), ScanResultRow.ItemKey(FarShip) }, absent.OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    [PgFact]
    public async Task Another_pilot_can_find_a_public_abyssal_trace_on_both_scanners()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launchers) = await LaunchersOfAsync(rig, 18_639, 30_028, 2);
        const long trace = 98_901;
        rig.Sim.DirectionalAnswer = [Thing(trace, 7, 48964, 3000, 0, -4000)];
        Assert.Equal([trace], await ConeAsync(rig, session, Math.PI * 2, 1e9, 1, 0, 0));

        await rig.Space.LaunchAsync(session, launchers[0], 2, CancellationToken.None);
        var probes = Placed(rig).Select(p => (p.ProbeId, p.Position.ToArray(), 1)).ToArray();
        rig.Sim.ScanTargetsAnswer = [new SimScanTarget(trace, 4, 48964, [3000, 0, -4000])];
        Events.Of(session);
        await rig.ProbeScans.RequestScansAsync(session, ScanRequest(probes), CancellationToken.None);
        rig.Now += 7_500;
        await rig.Scheduler.RunDueAsync();
        var (results, _) = ResultsTold(Events.Of(session));
        var row = Assert.Single(results, result => Events.Number(Field(result, "itemID")) == trace);
        Assert.Equal(14, Events.Number(Field(row, "scanGroupID")));
    }

    [PgFact]
    public async Task Two_combat_probes_give_a_circle_and_clear_the_ship_out_of_reach()
    {
        await using var rig = await Rig.CreateAsync();
        // the expanded launcher (18639) with combat probes (30028, SDE attribute 1413: probeCanScanShips)
        var (session, _, launchers) = await LaunchersOfAsync(rig, 18_639, 30_028, 2);
        await rig.Space.LaunchAsync(session, launchers[0], 2, CancellationToken.None);
        var probes = Placed(rig).Select(p => p.ProbeId).ToArray();
        var near = new[] { 3_000.0, 0, -4_000.0 };
        rig.Sim.ScanTargetsAnswer = [ProbeFrigate(ShipInSystem, near), ProbeFrigate(FarShip, [1e13, 0, 0])];
        Events.Of(session);

        await rig.ProbeScans.RequestScansAsync(session, ScanRequest(probes.Select(id => (id, Placed(rig).Single(p => p.ProbeId == id).Position.ToArray(), 1)).ToArray()), CancellationToken.None);
        rig.Now += 7_500;
        await rig.Scheduler.RunDueAsync();
        var (results, absent) = ResultsTold(Events.Of(session));
        Assert.Equal(ScanResultRow.ItemKey(FarShip), Assert.Single(absent));
        var row = Assert.Single(results, r => Events.Number(Field(r, "itemID")) == ShipInSystem);
        // two probes give a circle, below half: a result below the name's tier names only the group
        var certainty = Real(Field(row, "certainty"));
        Assert.InRange(certainty, 0.25, 0.4991);
        Assert.Equal(PyNone.Instance, Field(row, "typeID"));
        Assert.Equal(25, Events.Number(Field(row, "groupID")));
        var circle = Field(row, "data");
        Assert.Equal(Vector(Field(circle, "point")), Vector(Field(row, "pos")));
        Assert.True(Real(Field(circle, "radius")) > 0);
        Assert.Equal(1, ProbeScanMath.Distance(Vector(Field(circle, "normal")), [0, 0, 0]), 8);
    }

    [PgFact]
    public async Task Probe_activity_menu_changes_only_the_selected_live_owned_probes()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 4, CancellationToken.None);
        var placed = Placed(rig);
        var selected = (await rig.Probes.GetAsync(placed[0].ProbeId))!;
        var unselected = (await rig.Probes.GetAsync(placed[1].ProbeId))!;
        var expired = (await rig.Probes.GetAsync(placed[2].ProbeId))! with { ExpiresAtMs = rig.Now };
        var scanning = (await rig.Probes.GetAsync(placed[3].ProbeId))! with { State = 4 };
        var foreign = scanning with { ProbeId = ProbeBase + 100, CharacterId = selected.CharacterId + 1, State = 1 };
        foreach (var record in new[] { expired, scanning, foreign })
            await rig.Probes.SaveAsync(record);

        var ids = new PyList([new PyLong(selected.ProbeId), new PyLong(expired.ProbeId),
            new PyLong(scanning.ProbeId), new PyLong(foreign.ProbeId)]);
        ValueTask<PyValue> SetActivity(PyBool active) => rig.ProbeScans.HandleAsync("SetActivityState", new Eve.Services.ServiceCall
        {
            Method = "SetActivityState",
            Args = [ids, active],
            Session = session,
            Cancellation = CancellationToken.None,
        });

        Assert.Equal(PyNone.Instance, await SetActivity(PyBool.False));
        Assert.Equal(PyNone.Instance, await SetActivity(PyBool.False));
        Assert.Equal(0, (await rig.Probes.GetAsync(selected.ProbeId))!.State);
        Assert.Equal(1, (await rig.Probes.GetAsync(unselected.ProbeId))!.State);
        Assert.Equal(1, (await rig.Probes.GetAsync(expired.ProbeId))!.State);
        Assert.Equal(4, (await rig.Probes.GetAsync(scanning.ProbeId))!.State);
        Assert.Equal(1, (await rig.Probes.GetAsync(foreign.ProbeId))!.State);

        Assert.Equal(PyNone.Instance, await SetActivity(PyBool.True));
        Assert.Equal(1, (await rig.Probes.GetAsync(selected.ProbeId))!.State);
        Assert.Equal(4, (await rig.Probes.GetAsync(scanning.ProbeId))!.State);
    }

    [PgFact]
    public async Task Analyze_with_a_stale_probe_selection_completes_and_allows_a_probe_scan_afterward()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        rig.Sim.ScanTargetsAnswer = [ProbeFrigate(ShipInSystem, [3_000.0, 0, -4_000.0])];

        Assert.Equal(PyNone.Instance, await rig.ProbeScans.HandleAsync("RequestScans", new Eve.Services.ServiceCall
        {
            Method = "RequestScans",
            Args = [ScanRequest((9_000_000_001L, new[] { 0.0, 0.0, 0.0 }, 1))],
            Session = session,
            Cancellation = CancellationToken.None,
        }));
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnSystemScanStarted");
        session.RunAfterResponse();
        var started = Assert.Single(Events.Of(session), e => e.Name == "OnSystemScanStarted");
        Assert.Empty(Assert.IsType<PyDict>(started.Args[2]).Entries);
        var duration = Events.Number(started.Args[1]);
        var profile = (await rig.Space.Probes!.ReadScanProfilesAsync(session, character.ShipId, [CoreProbe], CancellationToken.None))[CoreProbe];
        Assert.Equal(profile.DurationMs, duration);
        Assert.True(duration > 0);

        rig.Now += duration - 1;
        await rig.Scheduler.RunDueAsync();
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnSystemScanStopped");
        rig.Now++;
        await rig.Scheduler.RunDueAsync();
        var stopped = Assert.Single(Events.Of(session), e => e.Name == "OnSystemScanStopped");
        Assert.All(stopped.Args, arg => Assert.Empty(Assert.IsType<PyList>(arg).Items));

        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var probe = Assert.Single(Placed(rig));
        await rig.ProbeScans.RequestScansAsync(session, ScanRequest((probe.ProbeId, probe.Position.ToArray(), 1)), CancellationToken.None);
        session.RunAfterResponse();
        var probeScan = Assert.Single(Events.Of(session), e => e.Name == "OnSystemScanStarted");
        Assert.Single(Assert.IsType<PyDict>(probeScan.Args[2]).Entries);
    }

    [PgFact]
    public async Task A_second_scan_asked_while_one_runs_is_not_started_and_a_probe_that_is_not_idle_is_left_out()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None);
        var probes = Placed(rig).Select(p => p.ProbeId).ToArray();
        rig.Sim.ScanTargetsAnswer = [ProbeFrigate(ShipInSystem, [0, 0, 0])];
        var request = ScanRequest(probes.Select(id => (id, Placed(rig).Single(p => p.ProbeId == id).Position.ToArray(), 1)).ToArray());
        Events.Of(session);

        await rig.ProbeScans.RequestScansAsync(session, request, CancellationToken.None);
        session.RunAfterResponse();
        await rig.ProbeScans.RequestScansAsync(session, request, CancellationToken.None);
        session.RunAfterResponse();
        Assert.Single(Events.Of(session), e => e.Name == "OnSystemScanStarted");

        rig.Now += 7_500;
        await rig.Scheduler.RunDueAsync();
        Assert.Single(Events.Of(session), e => e.Name == "OnSystemScanStopped");
        // the probes are idle again: a probe asked to stay where it is starts a scan at once
        await rig.ProbeScans.RequestScansAsync(session, ScanRequest((probes[0], Placed(rig).Single(p => p.ProbeId == probes[0]).Position.ToArray(), 1)), CancellationToken.None);
        session.RunAfterResponse();
        Assert.Single(Events.Of(session), e => e.Name == "OnSystemScanStarted");
    }

    [PgFact]
    public async Task Starting_scans_uses_live_probes_and_can_claim_only_one_scan_at_a_time()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 3, CancellationToken.None);
        var records = new List<ScanProbeRecord>();
        foreach (var probe in Placed(rig))
            records.Add((await rig.Probes.GetAsync(probe.ProbeId))! with { State = 4 });

        Assert.Single((await RecoverThroughScanMgrAsync(rig.ProbeScans, session, [records[0].ProbeId])).Items);

        var claimed = await Task.WhenAll(
            rig.Probes.StartScanAsync([records[0], records[1]], rig.Now, idleState: 1, warpingState: 3, scanningState: 4),
            rig.Probes.StartScanAsync([records[2]], rig.Now, idleState: 1, warpingState: 3, scanningState: 4));

        Assert.Single(claimed, ids => ids.Count == 0);
        var active = Assert.Single(claimed.SelectMany(ids => ids));
        Assert.NotEqual(records[0].ProbeId, active);
        Assert.Null(await rig.Probes.GetAsync(records[0].ProbeId));
        Assert.Equal(6, await LoadedAsync(rig, character, launcher));
        var scanning = Assert.Single(
            await rig.Probes.CharacterInSystemAsync(character.CharacterId, records[0].SolarSystemId), record => record.State == 4);
        Assert.Equal(active, scanning.ProbeId);
    }

    [PgFact]
    public async Task A_probe_recovered_during_warp_does_not_arrive_or_join_the_scan()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None);
        var probes = Placed(rig).ToArray();
        var recalledId = probes[0].ProbeId;
        var arrivingId = probes[1].ProbeId;
        Events.Of(session);
        rig.Sim.Heard.Clear();

        await rig.ProbeScans.RequestScansAsync(session,
            ScanRequest((recalledId, [1e10, 0, 0], 1), (arrivingId, [-1e10, 0, 0], 1)), CancellationToken.None);
        session.RunAfterResponse();
        Assert.Single((await RecoverThroughScanMgrAsync(rig.ProbeScans, session, [recalledId])).Items);

        rig.Now += Eve.Services.Space.SpaceProbeScans.MoveDurationMs;
        await rig.Scheduler.RunDueAsync();

        var notifications = Events.Of(session);
        var arrival = Assert.Single(notifications, e => e.Name == "OnProbeWarpEnd");
        Assert.Equal(arrivingId, Events.Number(arrival.Args[0]));
        var started = Assert.Single(notifications, e => e.Name == "OnSystemScanStarted");
        Assert.Equal(arrivingId, Events.Number(Assert.Single(Assert.IsType<PyDict>(started.Args[2]).Entries).Key));
        Assert.Equal(arrivingId, Assert.Single(Placed(rig)).ProbeId);
        Assert.Null(await rig.Probes.GetAsync(recalledId));
    }

    [PgFact]
    public async Task Finishing_a_scan_does_not_use_a_probe_recovered_while_targets_are_read()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None);
        var probes = Placed(rig);
        var recalledId = probes[0].ProbeId;
        var scanningId = probes[1].ProbeId;
        var targetsRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.ProbeScans.PrivateMissionSites = async (_, _, token) =>
        {
            targetsRequested.TrySetResult();
            await finishReading.Task.WaitAsync(token);
            return [];
        };

        var request = ScanRequest(probes.Select(probe => (probe.ProbeId, probe.Position.ToArray(), 1)).ToArray());
        await rig.ProbeScans.RequestScansAsync(session, request, CancellationToken.None);
        session.RunAfterResponse();
        var started = Assert.Single(Events.Of(session), notification => notification.Name == "OnSystemScanStarted");
        rig.Now += Events.Number(started.Args[1]);
        var completion = rig.Scheduler.RunDueAsync();
        try
        {
            await targetsRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var recovered = await RecoverThroughScanMgrAsync(rig.ProbeScans, session, [recalledId]);
            Assert.Equal(recalledId, Events.Number(Assert.Single(recovered.Items)));
        }
        finally
        {
            finishReading.SetResult();
            await completion;
        }

        var stopped = Assert.Single(Events.Of(session), notification => notification.Name == "OnSystemScanStopped");
        Assert.Equal(scanningId, Events.Number(Assert.Single(Assert.IsType<PyList>(stopped.Args[0]).Items)));
        Assert.Null(await rig.Probes.GetAsync(recalledId));
        Assert.Equal(1, (await rig.Probes.GetAsync(scanningId))!.State);
        Assert.Equal(7, await LoadedAsync(rig, character, launcher));
        Assert.Empty((await RecoverThroughScanMgrAsync(rig.ProbeScans, session, [recalledId])).Items);
        Assert.Equal(7, await LoadedAsync(rig, character, launcher));
    }

    [PgFact]
    public async Task A_probe_scan_ignores_non_finite_client_destinations_instead_of_persisting_them()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var placed = Assert.Single(Placed(rig));
        var before = await rig.Probes.GetAsync(placed.ProbeId);
        Assert.NotNull(before);
        var request = ScanRequest((placed.ProbeId, [double.NaN, before.Position[1], before.Position[2]], 1));

        await rig.ProbeScans.RequestScansAsync(session, request, CancellationToken.None);
        rig.Now += 7_500;
        await rig.Scheduler.RunDueAsync();

        var after = await rig.Probes.GetAsync(placed.ProbeId);
        Assert.NotNull(after);
        Assert.Equal(before.Position, after.Position);
        Assert.All(after.Position, coordinate => Assert.True(double.IsFinite(coordinate)));
        Assert.Contains(Events.Of(session), notification => notification.Name == "OnSystemScanStopped");
    }

    [PgFact]
    public async Task A_probe_outside_the_client_boundary_moves_and_scans_at_the_same_clamped_position()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, 1);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var probe = Assert.Single(Placed(rig));
        Events.Of(session);
        var au = ProbeScanMath.AuMeters;

        await rig.ProbeScans.RequestScansAsync(session, ScanRequest((probe.ProbeId, [260 * au, 0, 0], 1)), CancellationToken.None);
        session.RunAfterResponse();
        var warp = Assert.Single(Events.Of(session), e => e.Name == "OnProbeWarpStart");
        var position = Vector(warp.Args[2]);
        Assert.Equal(250, position[0] / au, 8);
        Assert.Equal(position, (await rig.Probes.GetAsync(probe.ProbeId))!.Destination);
        Assert.Equal(probe.Position.ToArray(), Assert.Single(Placed(rig)).Position.ToArray());

        rig.Now += Eve.Services.Space.SpaceProbeScans.MoveDurationMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(position, (await rig.Probes.GetAsync(probe.ProbeId))!.Position);
        Assert.Equal(position, Placed(rig).Last().Position.ToArray());
        var started = Assert.Single(Events.Of(session), e => e.Name == "OnSystemScanStarted");
        Assert.Equal(position, Vector(Field(Assert.Single(Assert.IsType<PyDict>(started.Args[2]).Entries).Value, "pos")));
    }

    [PgFact]
    public async Task Launched_probes_use_expert_skills_and_implant_deviation_after_the_launcher_is_empty()
    {
        const int expertType = 63826, implantType = 27190;
        await using var rig = await Rig.CreateAsync(expertSystems: true);
        var (session, character, launchers) = await LaunchersOfAsync(rig, 17938, CoreProbe, 1);
        var experts = new Eve.Skills.PgExpertSystemStore(rig.Source, rig.SkillsSchema);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                [new(3412, 1, 0), new(25739, 4, 0), new(25810, 0, 0), new(25811, 0, 0)]);
            await experts.UpsertAsync(connection, transaction,
                new(character.CharacterId, expertType, rig.Now, rig.Now + Eve.Skills.ExpertSystemRules.Day, null, "item", rig.Now));
            await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(implantType, character.CharacterId, character.CharacterId, PilotAugmentations.ImplantFlag, 1, true));
            await transaction.CommitAsync();
        }

        await rig.Space.LaunchAsync(session, launchers[0], 1, CancellationToken.None);
        var launched = Assert.Single(Events.Of(session), e => e.Name == "OnNewProbe");
        var probe = Assert.Single(Placed(rig));
        var profile = (await rig.Space.Probes!.ReadScanProfilesAsync(session, character.ShipId, [CoreProbe], CancellationToken.None))[CoreProbe];
        Assert.Equal(40 * 1.2 * 1.2, profile.Strength, 8);
        Assert.Equal(0.125 * 0.8 * 0.85 * 0.9, profile.DeviationAu, 8);
        Assert.Equal(6800, profile.DurationMs);
        Assert.Equal(-10, profile.Bonuses.Deviation.Implants, 8);
        Assert.Equal(-32, profile.Bonuses.Deviation.Skills, 8);

        await rig.Space.Probes!.ReconnectAsync(session, CancellationToken.None);
        var replayed = Assert.Single(Events.Of(session), e => e.Name == "OnNewProbe");
        Assert.Equal(MarshalCodec.Encode(Field(launched.Args[0], "scanBonuses")), MarshalCodec.Encode(Field(replayed.Args[0], "scanBonuses")));
        await rig.ProbeScans.RequestScansAsync(session, ScanRequest((probe.ProbeId, probe.Position.ToArray(), 1)), CancellationToken.None);
        session.RunAfterResponse();
        var started = Assert.Single(Events.Of(session), e => e.Name == "OnSystemScanStarted");
        Assert.Equal(6800, Events.Number(started.Args[1]));

        rig.Now += Eve.Skills.ExpertSystemRules.Day;
        var expired = (await rig.Space.Probes!.ReadScanProfilesAsync(session, character.ShipId, [CoreProbe], CancellationToken.None))[CoreProbe];
        Assert.Equal(40 * 1.05 * 1.2, expired.Strength, 8);
        Assert.Equal(0.125 * 0.95 * 0.9, expired.DeviationAu, 8);
        Assert.Equal(9500, expired.DurationMs);
    }

    [PgFact]
    public async Task Recovered_probes_go_back_into_the_launcher_they_came_from_and_the_pilot_is_told_each_one_that_left()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 3, CancellationToken.None);
        var two = Placed(rig).Select(p => p.ProbeId).Take(2).ToArray();
        Assert.Equal(5, await LoadedAsync(rig, character, launcher));
        Events.Of(session);

        var left = await RecoverThroughScanMgrAsync(rig.ProbeScans, session, two);

        Assert.Equal(two.Select(id => (PyValue)new PyLong(id)), left.Items);
        Assert.Equal(7, await LoadedAsync(rig, character, launcher));
        var told = Events.Of(session).Where(e => e.Name == "OnRemoveProbe").Select(e => Events.Number(e.Args[0])).ToArray();
        Assert.Equal(two.Select(id => (long)id).ToArray(), told);
        Assert.All(two, id => Assert.Null(rig.Probes.GetAsync(id).Result));
        Assert.Equal(two.Length, rig.Sim.Heard.OfType<SimRemoveProbe>().Count());
    }

    [PgFact]
    public async Task The_launcher_reports_expended_and_recovered_probes_and_can_fire_again_after_a_jump()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        var snapshot = (await rig.Ships.LoadAsync(character.CharacterId))!;
        var flag = snapshot.Fitted.Single(module => module.Id == launcher).Flag;

        void AssertCharge(Events.Event notification, long before, long after)
        {
            var change = Events.Items(Assert.Single(Assert.IsType<PyList>(notification.Args[0]).Items));
            Assert.Equal([character.ShipId, flag, CoreProbe], Events.Items(change[2]).Select(Events.Number));
            Assert.Equal(805, Events.Number(change[3]));
            Assert.Equal(after, Events.Number(change[5]));
            Assert.Equal(before, Events.Number(change[6]));
        }

        await rig.Space.LaunchAsync(session, launcher, 8, CancellationToken.None);
        var launched = Placed(rig).Select(probe => probe.ProbeId).ToArray();
        Assert.Equal(8, launched.Length);
        Assert.Equal(0, await LoadedAsync(rig, character, launcher));
        var spent = Events.Of(session).Where(notification => notification.Name is "OnModuleAttributeChanges" or "OnNewProbe").ToArray();
        Assert.Equal("OnModuleAttributeChanges", spent[0].Name);
        AssertCharge(spent[0], 8, 0);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.LaunchAsync(session, launcher, 8, CancellationToken.None));
        Assert.Equal("NoCharges", error.Error.UserErrorMessage);
        var payload = Assert.IsType<PyObjectEx>(error.Error.Payload);
        var errorArgs = Events.Items(Events.Items(payload.Header)[1]);
        var launcherName = Assert.Single(Assert.IsType<PyDict>(errorArgs[1]).Entries, entry => JsSemantics.StringValue(entry.Key) == "launcher");
        Assert.Equal([4L, ProbeLauncher], Events.Items(launcherName.Value).Select(Events.Number));

        var recovered = await RecoverThroughScanMgrAsync(rig.ProbeScans, session, launched);
        Assert.Equal(launched, recovered.Items.Select(Events.Number));
        Assert.Equal(8, await LoadedAsync(rig, character, launcher));
        var restored = Events.Of(session).Where(notification =>
            notification.Name is "OnGodmaPrimeItem" or "OnModuleAttributeChanges" or "OnRemoveProbe").ToArray();
        Assert.Equal("OnGodmaPrimeItem", restored[0].Name);
        Assert.Equal([character.ShipId, flag, CoreProbe], Events.Items(Field(restored[0].Args[1], "itemID")).Select(Events.Number));
        Assert.Equal("OnModuleAttributeChanges", restored[1].Name);
        AssertCharge(restored[1], 0, 8);
        Assert.Equal("OnRemoveProbe", restored[2].Name);

        var origin = (int)session.GetInt("solarsystemid2")!.Value;
        const int destination = 30_000_001;
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, origin, 50_000_001, destination, 50_000_002));
        await rig.Space.QuiesceAsync();
        Assert.Equal(destination, rig.Space.SolarSystemOf(session));
        Assert.Equal(8, await LoadedAsync(rig, character, launcher));

        await rig.Space.LaunchAsync(session, launcher, 8, CancellationToken.None);
        Assert.Equal(8, await rig.Probes.ActiveCountAsync(character.CharacterId, destination));
        Assert.Equal(0, await LoadedAsync(rig, character, launcher));
    }

    [PgFact]
    public async Task Probes_that_do_not_fit_in_the_launcher_go_to_the_cargo_hold_as_a_stack()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 3, CancellationToken.None);
        Assert.Equal(5, await LoadedAsync(rig, character, launcher));
        var moduleId = launcher;
        var ship = character.ShipId;

        // four come back and the launcher has room for three: the fourth goes to the hold (a stack of one, the stack of its type joins)
        var changes = await rig.Ships.RestoreProbesAsync(character.CharacterId, ship, moduleId, CoreProbe, 4);
        Assert.Equal(8, await LoadedAsync(rig, character, launcher));
        var hold = (await rig.Items.InContainerAsync(ship, CancellationToken.None)).Where(i => i.Flag == Eve.Inventory.ItemFlags.Cargo).ToList();
        var stack = Assert.Single(hold);
        Assert.Equal((CoreProbe, 1L), (stack.TypeId, stack.Quantity));
        Assert.Equal(2, changes.Count);
        Assert.Equal(1, changes[1].After.Quantity);

        // a second one for the hold joins the stack there
        await rig.Ships.RestoreProbesAsync(character.CharacterId, ship, null, CoreProbe, 2);
        var grown = Assert.Single(await rig.Items.InContainerAsync(ship, CancellationToken.None), i => i.Flag == Eve.Inventory.ItemFlags.Cargo);
        Assert.Equal(3, grown.Quantity);
    }

    [PgFact]
    public async Task Reconnecting_tells_the_pilot_each_probe_as_new_and_then_all_idle()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None);
        var probes = Placed(rig).Select(p => p.ProbeId).ToArray();
        Events.Of(session);

        await rig.Space.Probes!.ReconnectAsync(session, CancellationToken.None);

        var told = Events.Of(session);
        Assert.Equal(probes, told.Where(e => e.Name == "OnNewProbe").Select(e => Events.Number(Field(e.Args[0], "probeID"))).ToArray());
        var idle = Assert.Single(told, e => e.Name == "OnProbesIdle");
        Assert.Equal(probes.Length, Items(idle.Args[0]).Count);
        // the order of the notifications: each probe as new, then the idle list
        Assert.Equal("OnProbesIdle", told[^1].Name);
    }

    private static void AssertProbeReplay(ClientSession session, long probeId)
    {
        var order = Sequence.Of(session, clear: false).ToArray();
        var told = Events.Of(session);
        var added = Assert.Single(told, e => e.Name == "OnNewProbe");
        Assert.Equal(probeId, Events.Number(Field(added.Args[0], "probeID")));
        var idle = Assert.Single(told, e => e.Name == "OnProbesIdle");
        Assert.Equal([probeId], Items(idle.Args[0]).Select(probe => Events.Number(Field(probe, "probeID"))));
        Assert.True(Array.IndexOf(order, "$sessionchange") >= 0);
        Assert.True(Array.LastIndexOf(order, "$sessionchange") < Array.IndexOf(order, "OnNewProbe"));
        Assert.True(Array.IndexOf(order, "OnNewProbe") < Array.IndexOf(order, "OnProbesIdle"));
    }

    [PgFact]
    public async Task An_in_space_login_replays_only_unexpired_active_probes_and_the_pilot_can_recover_them()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var probeId = Assert.Single(Placed(rig), probe => probe.ShipId == character.ShipId).ProbeId;
        var probe = (await rig.Probes.GetAsync(probeId))!;
        await rig.Probes.SaveAsync(probe with { ProbeId = ProbeBase + 100, State = 0 });
        await rig.Probes.SaveAsync(probe with { ProbeId = ProbeBase + 101, ExpiresAtMs = rig.Now });
        await rig.Space.OnCharacterLeavingAsync(session, character.CharacterId, CancellationToken.None);
        session.Close();

        var relogin = await rig.SessionAsync(character, 2);
        var attributes = await rig.Space.GetSessionAttributesAsync(relogin, character.CharacterId, CancellationToken.None);
        relogin.Change([.. attributes]);
        await rig.Space.OnCharacterEnteredAsync(relogin, character.CharacterId, CancellationToken.None);

        AssertProbeReplay(relogin, probeId);
        Assert.Equal(probeId, Assert.Single(await rig.Space.Probes!.RecoverAsync(relogin, [probeId], CancellationToken.None)));
        Assert.Equal(8, await LoadedAsync(rig, character, launcher));
    }

    [PgTheory]
    [InlineData("gate")]
    [InlineData("wormhole")]
    [InlineData("gm")]
    public async Task A_system_change_replays_only_probes_in_the_arrival_system(string travel)
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var probeId = Assert.Single(Placed(rig), probe => probe.ShipId == character.ShipId).ProbeId;
        var probe = (await rig.Probes.GetAsync(probeId))!;
        var origin = probe.SolarSystemId;
        var destination = travel == "wormhole" ? 31_000_001 : 30_000_001;
        var destinationProbe = ProbeBase + 100;
        await rig.Probes.SaveAsync(probe with { ProbeId = destinationProbe, SolarSystemId = destination });
        Events.Of(session);

        async Task MoveAsync(int from, int to)
        {
            if (travel == "gm")
            {
                Assert.Null(await rig.Space.RelocateAsync(session, to, null, null, CancellationToken.None));
            }
            else
            {
                // Both gate and wormhole transit complete on the simulation's SimJumped receipt.
                var entrance = travel == "gate" ? 50_000_001L : 990_300_000_002L;
                rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, entrance, to, entrance + 1));
                await rig.Space.QuiesceAsync();
            }
            Assert.Equal(to, rig.Space.SolarSystemOf(session));
        }

        await MoveAsync(origin, destination);
        AssertProbeReplay(session, destinationProbe);
        Assert.Equal(1, await rig.Probes.ActiveCountAsync(character.CharacterId, destination));
        var probes = rig.Space.Probes!;
        Assert.Empty(await probes.RecoverAsync(session, [probeId], CancellationToken.None));
        await rig.Space.RecallAsync(session, probeId, CancellationToken.None);
        Assert.NotNull(await rig.Probes.GetAsync(probeId));

        await MoveAsync(destination, origin);
        AssertProbeReplay(session, probeId);
        Assert.Equal(probeId, Assert.Single(await probes.RecoverAsync(session, [probeId, destinationProbe], CancellationToken.None)));
        Assert.NotNull(await rig.Probes.GetAsync(destinationProbe));
    }

    [PgTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Docking_or_ship_loss_leaves_probes_available_after_undocking_in_a_ship(bool destroyed, bool switchShip)
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var probeId = Assert.Single(Placed(rig), probe => probe.ShipId == character.ShipId).ProbeId;
        var probes = rig.Space.Probes!;
        Events.Of(session);

        if (destroyed)
        {
            rig.Sim.Say(new SimDestroyed((ulong)session.SessionId, character.ShipId, 0, [0, 0, 0], [1, 0, 0], 1, 0));
            await rig.Space.QuiesceAsync();
            Assert.Equal(CharacterShips.CapsuleTypeId, rig.Space.ShipTypeIdOf(session));
            await probes.ReconnectAsync(session, CancellationToken.None);
            Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnNewProbe");
            Assert.Empty(await probes.RecoverAsync(session, [probeId], CancellationToken.None));
        }

        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station));
        await rig.Space.QuiesceAsync();
        Assert.Equal(Rig.Station, session.GetInt("stationid"));
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnNewProbe");
        Assert.NotNull(await rig.Probes.GetAsync(probeId));

        if (switchShip)
        {
            var ships = (await rig.Ships.GrantAsync(character.CharacterId, Rig.Cockroach, 1, singleton: true))!;
            var newHull = Assert.Single(ships, change => change.After.TypeId == Rig.Cockroach).After;
            await SpaceServiceTests.TrainBoardingSkillsAsync(rig, character.CharacterId, newHull.TypeId);
            await rig.Space.BoardAsync(session, newHull.Id, session.GetInt("shipid")!.Value, CancellationToken.None);
            Assert.Equal(newHull.Id, session.GetInt("shipid"));
            Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnNewProbe");
        }

        await rig.Space.UndockAsync(session, null, CancellationToken.None);
        AssertProbeReplay(session, probeId);
        if (switchShip && !destroyed)
        {
            rig.Now = (await rig.Probes.GetAsync(probeId))!.ExpiresAtMs;
            await probes.SweepAsync();
            var expired = Assert.Single(Events.Of(session), e => e.Name == "OnRemoveProbe");
            Assert.Equal(probeId, Events.Number(expired.Args[0]));
        }
        else
        {
            Assert.Equal(probeId, Assert.Single(await probes.RecoverAsync(session, [probeId], CancellationToken.None)));
        }
        Assert.Null(await rig.Probes.GetAsync(probeId));
    }

    [PgFact]
    public async Task Boarding_in_space_replays_probes_after_the_ship_change()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await SpaceServiceTests.TrainBoardingSkillsAsync(rig, character.CharacterId, Rig.Cockroach);
        await rig.Space.LaunchAsync(session, launcher, 1, CancellationToken.None);
        var probeId = Assert.Single(Placed(rig), probe => probe.ShipId == character.ShipId).ProbeId;
        Events.Of(session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        await rig.Space.EjectAsync(session, CancellationToken.None);
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnNewProbe");
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));

        await rig.Space.BoardAsync(session, character.ShipId, session.GetInt("shipid")!.Value, CancellationToken.None);
        AssertProbeReplay(session, probeId);
    }

    [PgFact]
    public async Task After_a_restart_the_probes_are_still_recorded_and_can_be_reconnected_and_recovered()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, launcher) = await LauncherInSpaceAsync(rig, probes: 8);
        await rig.Space.LaunchAsync(session, launcher, 2, CancellationToken.None);
        var probes = Placed(rig).Select(p => p.ProbeId).ToArray();
        Assert.Equal(6, await LoadedAsync(rig, character, launcher));

        // a restart: the host's services are built again over the same records; the simulation has nothing of the balls
        var restarted = new Eve.Services.Space.SpaceProbes(rig.Ships, rig.Statics, rig.Probes, rig.Space, rig.Sim, () => rig.Now);
        rig.Sim.Heard.Clear();
        await restarted.RestoreAsync((int)session.GetInt("solarsystemid2")!.Value);
        Assert.Equal(probes, Placed(rig).Select(p => p.ProbeId).ToArray());

        Events.Of(session);
        await restarted.ReconnectAsync(session, CancellationToken.None);
        Assert.Equal(probes.Length, Events.Of(session).Count(e => e.Name == "OnNewProbe"));

        await restarted.RecoverAsync(session, probes, CancellationToken.None);
        Assert.Equal(8, await LoadedAsync(rig, character, launcher));
        Assert.Null(await rig.Probes.GetAsync(probes[0]));
    }

    /// <summary>Four combat probes spread apart and scanned to the end: ShipInSystem is found at 100 percent, at the origin.</summary>
    private static async Task<(ClientSession Session, Eve.Characters.Created Character)> SpreadScanAsync(Rig rig)
    {
        var (session, character, launchers) = await LaunchersOfAsync(rig, 18_639, 30_028, 8);
        await rig.Space.LaunchAsync(session, launchers[0], 4, CancellationToken.None);
        var probes = Placed(rig).Select(p => p.ProbeId).ToArray();
        rig.Sim.ScanTargetsAnswer = [ProbeFrigate(ShipInSystem, [0, 0, 0])];
        double[][] spread = [[1e10, 0, 1e10], [-1e10, 0, 1e10], [-1e10, 0, -1e10], [1e10, 0, -1e10]];
        await rig.ProbeScans.RequestScansAsync(session, ScanRequest(probes.Select((id, i) => (id, spread[i], 1)).ToArray()), CancellationToken.None);
        rig.Now += 1_250;
        await rig.Scheduler.RunDueAsync();
        rig.Now += 7_500;
        await rig.Scheduler.RunDueAsync();
        return (session, character);
    }

    [PgFact]
    public async Task A_warp_to_a_scan_result_goes_to_the_exact_place_the_last_completed_scan_found_at_100_percent()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = await SpreadScanAsync(rig);
        var oid = await rig.BindBeyonceAsync(session);
        var before = rig.Sim.Heard.Count;

        var answer = await rig.BeyonceCallWithAsync(session, "CmdWarpToStuff", oid, [new PyStr("scan"), new PyStr(ScanResultRow.ItemKey(ShipInSystem))], ("minRange", new PyInt(5_000)));
        Assert.Equal(PyNone.Instance, answer);

        var warp = Assert.Single(rig.Sim.Heard.Skip(before).OfType<SimCommand>());
        Assert.Equal(SimCommands.WarpToPoint, warp.Code);
        Assert.Equal(new double[] { 0, 0, 0, 5_000 }, warp.Args.ToArray());
        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);
    }

    [PgFact]
    public async Task Only_the_owner_can_scan_and_warp_to_their_live_mission_sites()
    {
        await using var rig = await Rig.CreateAsync();
        var (owner, ownerCharacter, ownerLaunchers) = await LaunchersInSpaceAsync(rig, 8);
        var (other, otherCharacter, otherLaunchers) = await LaunchersForAsync(
            rig, await rig.NewCharacterAsync("Scan Other", 2), 2, ProbeLauncher, CoreProbe, 8);
        Assert.NotEqual(ownerCharacter.CharacterId, otherCharacter.CharacterId);
        Assert.NotEqual(ownerCharacter.ShipId, otherCharacter.ShipId);
        Assert.NotEqual(owner.SessionId, other.SessionId);
        var ownerBound = await rig.BindBeyonceAsync(owner);
        var otherBound = await rig.BindBeyonceAsync(other);
        var system = (int)owner.GetInt("solarsystemid")!.Value;
        Assert.Equal(system, (int)other.GetInt("solarsystemid")!.Value);
        const long siteId = 5_300_000_000_910;
        const string code = "TRN-101", anomalyCode = "TRN-102";
        double[] origin = [1e9, 2e9, 3e9];
        double[] anomalyOrigin = [4e9, 5e9, 6e9];
        var signature = new ScanTargetSite(siteId, 19_728, 502, 3, origin, ProbeScanMath.SignatureStrength(1),
            IsSignature: true, StrengthAttributeId: 1136, Code: code);
        var anomaly = new ScanTargetSite(siteId + 1, 28_356, 885, 8, anomalyOrigin, 0, IsSignature: false, Code: anomalyCode);
        var active = true;
        rig.ProbeScans.PrivateMissionSites = (requestedSystem, character, _) =>
            Task.FromResult<IReadOnlyList<ScanTargetSite>>(active && requestedSystem == system &&
                character == ownerCharacter.CharacterId ? [signature, anomaly] : []);

        async Task Scan(ClientSession session, long ship, long launcher)
        {
            await rig.Space.LaunchAsync(session, launcher, 4, CancellationToken.None);
            var probes = Placed(rig).Where(probe => probe.ShipId == ship).ToArray();
            double[][] spread = [[1e10, 0, 1e10], [-1e10, 0, 1e10], [-1e10, 0, -1e10], [1e10, 0, -1e10]];
            var request = ScanRequest(probes.Select((probe, index) => (probe.ProbeId, spread[index], 1)).ToArray());
            await rig.ProbeScans.RequestScansAsync(session, request, CancellationToken.None);
            rig.Now += 1_250;
            await rig.Scheduler.RunDueAsync();
            rig.Now += 8_000;
            await rig.Scheduler.RunDueAsync();
        }

        await Scan(other, otherCharacter.ShipId, otherLaunchers[0]);
        Assert.Empty(ResultsTold(Events.Of(other)).Results);
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.BeyonceCallWithAsync(other,
            "CmdWarpToStuff", otherBound, [new PyStr("scan"), new PyStr(code)]));
        Assert.Equal("CustomNotify", refused.Error.UserErrorMessage);
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.BeyonceCallWithAsync(other,
            "CmdWarpToStuff", otherBound, [new PyStr("scan"), new PyStr(anomalyCode)]));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.WarpToPoint);

        await Scan(owner, ownerCharacter.ShipId, ownerLaunchers[0]);
        var (results, _) = ResultsTold(Events.Of(owner));
        var result = Assert.Single(results);
        Assert.Equal(new PyBytes(System.Text.Encoding.UTF8.GetBytes(code)), Field(result, "id"));
        Assert.Equal(PyNone.Instance, Field(result, "itemID"));
        Assert.Equal(new PyReal(ProbeScanMath.ResultPerfect), Field(result, "certainty"));
        Assert.Equal(origin, Vector(Field(result, "pos")));
        Assert.Equal(origin, Vector(Field(result, "data")));
        Assert.Equal(PyNone.Instance, await rig.BeyonceCallWithAsync(owner, "CmdWarpToStuff", ownerBound, [new PyStr("scan"), new PyStr(code)]));
        var warp = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.WarpToPoint);
        Assert.Equal([.. origin, 0d], warp.Args);
        rig.Sim.Say(new SimWarpExited((ulong)owner.SessionId));

        Assert.Equal(PyNone.Instance, await rig.BeyonceCallWithAsync(owner, "CmdWarpToStuff", ownerBound,
            [new PyStr("scan"), new PyStr(anomalyCode)]));
        var anomalyWarp = rig.Sim.Heard.OfType<SimCommand>().Last(command => command.Code == SimCommands.WarpToPoint);
        Assert.Equal([.. anomalyOrigin, 0d], anomalyWarp.Args);
        rig.Sim.Say(new SimWarpExited((ulong)owner.SessionId));

        active = false;
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.BeyonceCallWithAsync(owner,
            "CmdWarpToStuff", ownerBound, [new PyStr("scan"), new PyStr(code)]));
        Assert.Equal(2, rig.Sim.Heard.OfType<SimCommand>().Count(command => command.Code == SimCommands.WarpToPoint));
    }

    [PgFact]
    public async Task A_warp_to_a_newly_scanned_site_publishes_its_live_containers_before_the_warp()
    {
        await using var rig = await Rig.CreateAsync();
        await using var sites = await SiteContainerRig.CreateAsync();
        var (session, _, _) = await LaunchersInSpaceAsync(rig, 8);
        var oid = await rig.BindBeyonceAsync(session);
        var system = checked((int)session.GetInt("solarsystemid")!.Value);
        rig.Containers.SiteContainers = sites.Store;
        rig.Beyonce.RestoreScanSiteContainersAsync = (systemId, siteId, token) =>
            rig.Containers.RestoreSiteContainersAsync(systemId, siteId, token);

        const long site = 5_300_000_000_910L, container = 1_990_000_102;
        const string code = "WLE-915";
        double[] destination = [1e9, 2e9, 3e9];
        double[] containerPosition = [destination[0] + 1_000, destination[1], destination[2]];
        SiteContainerRecord Row(long itemId, long siteId, long expiry) =>
            new(itemId, siteId, system, "containment_facility", false, 17, 306, containerPosition, 50, 4, 0, "secure", expiry);

        // These rows were committed after undock, so the entry path could not have restored them.
        await sites.InsertAsync(Row(container, site, rig.Now + 60_000), Row(container + 1, site + 1, rig.Now + 60_000),
            Row(container + 2, site, rig.Now - 1));
        rig.Space.WarpAuthority.Record(session, system, [new ScanResultRow(site, 3, 502, 19_728, 0, site, 1,
            destination, 0, true, Code: code)]);
        var before = rig.Sim.Heard.Count;

        Assert.Equal(PyNone.Instance, await rig.BeyonceCallWithAsync(session, "CmdWarpToStuff", oid,
            [new PyStr("scan"), new PyStr(code)]));

        var sent = rig.Sim.Heard.Skip(before).ToArray();
        var placed = Assert.IsType<SimDeployed>(Assert.Single(sent, message => message is SimDeployed));
        Assert.Equal(container, placed.DeployableId);
        Assert.Equal(containerPosition, placed.Position.ToArray());
        Assert.Equal(50d, placed.Radius);
        var warp = Assert.Single(sent.OfType<SimCommand>(), message => message.Code == SimCommands.WarpToPoint);
        Assert.Equal(new double[] { destination[0], destination[1], destination[2], 0 }, warp.Args.ToArray());
        Assert.True(Array.IndexOf(sent, placed) < Array.IndexOf(sent, warp));
    }

    [PgFact]
    public async Task After_warping_to_the_latest_signature_a_pilot_can_warp_to_a_previously_resolved_signature()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, _) = await LauncherInSpaceAsync(rig, probes: 0);
        var oid = await rig.BindBeyonceAsync(session);
        var system = checked((int)session.GetInt("solarsystemid")!.Value);
        var earlier = new ScanResultRow(101, 3, 502, 19_728, 0, 101, 1, [1e9, 2e9, 3e9], 0, true, Code: "ABC-123");
        var latest = earlier with { Id = 102, ItemId = 102, Position = [4e9, 5e9, 6e9], Code = "DEF-456" };
        rig.Space.WarpAuthority.Record(session, system, [earlier]);
        rig.Space.WarpAuthority.Record(session, system, [latest]);

        Assert.Equal(PyNone.Instance, await rig.BeyonceCallWithAsync(session, "CmdWarpToStuff", oid,
            [new PyStr("scan"), new PyStr(latest.Code!)]));
        Assert.True(rig.Space.IsWarping(session));
        rig.Sim.Say(new SimWarpExited((ulong)session.SessionId));
        Assert.False(rig.Space.IsWarping(session));

        var before = rig.Sim.Heard.Count;
        Assert.Equal(PyNone.Instance, await rig.BeyonceCallWithAsync(session, "CmdWarpToStuff", oid,
            [new PyStr("scan"), new PyStr(earlier.Code!)]));
        var warp = Assert.Single(rig.Sim.Heard.Skip(before).OfType<SimCommand>(), command => command.Code == SimCommands.WarpToPoint);
        Assert.Equal([.. earlier.Position, 0d], warp.Args.ToArray());
    }

    [PgFact]
    public async Task A_fast_scan_warp_exit_does_not_leave_the_host_warping_when_the_rpc_resumes()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, _) = await LauncherInSpaceAsync(rig, probes: 0);
        var oid = await rig.BindBeyonceAsync(session);
        var system = checked((int)session.GetInt("solarsystemid")!.Value);
        var site = new ScanResultRow(101, 3, 502, 19_728, 0, 101, 1, [1e9, 2e9, 3e9], 0, true, Code: "ABC-123");
        rig.Space.WarpAuthority.Record(session, system, [site]);
        rig.Sim.WarpAcceptedBeforeReply = id => rig.Sim.Say(new SimWarpExited(id));

        var before = rig.Sim.Heard.Count;
        Assert.Equal(PyNone.Instance, await rig.BeyonceCallWithAsync(session, "CmdWarpToStuff", oid, [new PyStr("scan"), new PyStr(site.Code!)]));
        Assert.Single(rig.Sim.Heard.Skip(before).OfType<SimCommand>(), command => command.Code == SimCommands.WarpToPoint);
        Assert.False(rig.Space.IsWarping(session));
    }

    [PgFact]
    public async Task A_warp_to_a_scan_result_is_refused_for_a_target_no_completed_scan_found_at_100_percent()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _) = await SpreadScanAsync(rig);
        var oid = await rig.BindBeyonceAsync(session);
        // a target the scan did not find, and the same target after a scan that found nothing: both are refused
        await Assert.ThrowsAnyAsync<Exception>(() => rig.BeyonceCallWithAsync(session, "CmdWarpToStuff", oid, [new PyStr("scan"), new PyLong(FarShip)]));

        var probes = Placed(rig).Select(p => p.ProbeId).Take(4).ToArray();
        var far = ScanRequest(probes.Select(id => (id, new[] { 1e13, 0, 1e13 }, 1)).ToArray());
        await rig.ProbeScans.RequestScansAsync(session, far, CancellationToken.None);
        rig.Now += 1_250;
        await rig.Scheduler.RunDueAsync();
        rig.Now += 7_500;
        await rig.Scheduler.RunDueAsync();
        Assert.Contains(Events.Of(session), e => e.Name == "OnSystemScanStopped");

        await Assert.ThrowsAnyAsync<Exception>(() => rig.BeyonceCallWithAsync(session, "CmdWarpToStuff", oid, [new PyStr("scan"), new PyLong(ShipInSystem)]));
    }

    private static SimDirectionalTarget Thing(long id, byte kind, int type, double x, double y, double z, double radius = 40, bool cloaked = false, bool warping = false) =>
        new(id, kind, type, [x, y, z], radius, cloaked, warping);

    /// <summary>What a cone of the scan finds: the ids of its rows, in the order the client is told them.</summary>
    private static async Task<IReadOnlyList<long>> ConeAsync(Rig rig, ClientSession session, double angle, double range, double x, double y, double z)
    {
        var answer = await rig.Space.DirectionalScans!.ConeScanAsync(session, new PyReal(angle), new PyReal(range), new PyReal(x), new PyReal(y), new PyReal(z), CancellationToken.None);
        return Items(answer).Select(row => Events.Number(Field(row, "id"))).ToArray();
    }

    /// <summary>The scene the directional tests scan: on the axis and off it, in range and out, and the kinds the scan does and does not show.</summary>
    private static SimDirectionalTarget[] Scene() =>
    [
        Thing(1001, 1, 586, 1e9, 0, 0),
        Thing(1002, 1, 586, -1e9, 0, 0),
        Thing(1003, 1, 586, 5e9, 5e9, 0),
        Thing(1004, 1, 586, 2e9, 0, 0, cloaked: true),
        Thing(1005, 1, 586, 3e9, 0, 0, warping: true),
        Thing(1006, 1, 11959, 4e9, 0, 0),
        Thing(1007, 2, 586, 2e9, 0, 0),
        Thing(1008, 1, 586, 1e13, 0, 0),
        Thing(1009, 3, 2454, 0, 4e8, 0, 5),
        Thing(1010, 5, 30013, 5e8, 0, 0, 1),
        Thing(1011, 7, 11, 0, 0, 2e10, 3e6),
        Thing(1012, 7, 12242, 1e10, 0, 0, 5e3),
        Thing(1013, 6, 53025, 7e8, 0, 0, 20),
    ];

    [PgFact]
    public async Task A_system_whose_client_flags_forbid_scanning_shows_no_directional_scan_result()
    {
        // the same cone as the narrow-cone test, in the rig's system with the client's disallowScanning flag set: D-Scan is disabled there
        await using var rig = await Rig.CreateAsync(clientFlags: new Dictionary<int, Eve.Universe.ClientSystemFlags> { [30100032] = new(false, true) });
        var (session, _, _) = await LauncherInSpaceAsync(rig, probes: 0);
        rig.Sim.DirectionalAnswer = Scene();

        var found = await ConeAsync(rig, session, Math.PI / 6, 14.3 * 149_597_870_700.0, 1, 0, 0);

        Assert.Empty(found);
    }

    [PgFact]
    public async Task A_narrow_cone_shows_what_it_points_at_in_range_and_nothing_else_and_nearest_first()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, _) = await LauncherInSpaceAsync(rig, probes: 0);
        rig.Sim.DirectionalAnswer = Scene();

        // thirty degrees either side of the ship's heading (+x): the probe, the wreck, the frigate and the station are on it
        var found = await ConeAsync(rig, session, Math.PI / 6, 14.3 * 149_597_870_700.0, 1, 0, 0);

        Assert.Equal(new long[] { 1010, 1013, 1001, 1012 }, found);
    }

    [PgFact]
    public async Task A_sphere_shows_every_visible_thing_in_range_and_not_the_cloaked_warping_npc_combat_recon_or_out_of_range_ones()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, _) = await LauncherInSpaceAsync(rig, probes: 0);
        rig.Sim.DirectionalAnswer = Scene();

        var found = await ConeAsync(rig, session, Math.PI * 2, 14.3 * 149_597_870_700.0, 1, 0, 0);

        Assert.Equal(new long[] { 1001, 1002, 1003, 1009, 1010, 1011, 1012, 1013 }.OrderBy(id => id), found.OrderBy(id => id));
    }

    [PgFact]
    public async Task A_ship_with_active_jump_cloak_is_hidden_from_directional_and_probe_scans_until_it_expires()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, launchers) = await LaunchersOfAsync(rig, 18_639, 30_028, 8);
        const long jumpCloakedShip = 980050000079;
        const long visibleShip = 980050000080;
        var targetSession = new ClientSession { SessionId = 900_000_000_079 };
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        var cloakEnds = Py.FileTimeFromUnixMs(rig.Now) + Eve.Services.Space.SpaceSessions.JumpCloakTicks;
        rig.Space.EnterJumpCloakedPilotForTest(targetSession, 900_000_000_079, jumpCloakedShip, 586, system, cloakEnds);

        rig.Sim.DirectionalAnswer =
        [
            Thing(jumpCloakedShip, 1, 586, 1e9, 0, 0),
            Thing(visibleShip, 1, 586, 1.1e9, 0, 0),
        ];
        var directional = await ConeAsync(rig, session, Math.PI * 2, 14.3 * 149_597_870_700.0, 1, 0, 0);
        Assert.Equal(new long[] { visibleShip }, directional);

        await rig.Space.LaunchAsync(session, launchers[0], 4, CancellationToken.None);
        var probes = Placed(rig).Select(probe => probe.ProbeId).ToArray();
        rig.Sim.ScanTargetsAnswer =
        [
            ProbeFrigate(jumpCloakedShip, [0, 0, 0]),
            ProbeFrigate(visibleShip, [0, 0, 0]),
        ];
        double[][] spread = [[1e10, 0, 1e10], [-1e10, 0, 1e10], [-1e10, 0, -1e10], [1e10, 0, -1e10]];
        Events.Of(session);
        await rig.ProbeScans.RequestScansAsync(session, ScanRequest(probes.Select((id, index) => (id, spread[index], 1)).ToArray()), CancellationToken.None);
        rig.Now += 1_250;
        await rig.Scheduler.RunDueAsync();
        rig.Now += 7_500;
        await rig.Scheduler.RunDueAsync();
        var (results, absent) = ResultsTold(Events.Of(session));
        Assert.Equal(new long[] { visibleShip }, results.Select(row => Events.Number(Field(row, "itemID"))).ToArray());
        Assert.Empty(absent);

        rig.Now += 60_001;
        directional = await ConeAsync(rig, session, Math.PI * 2, 14.3 * 149_597_870_700.0, 1, 0, 0);
        Assert.Equal(new long[] { jumpCloakedShip, visibleShip }.OrderBy(id => id), directional.OrderBy(id => id));
    }

    [PgFact]
    public async Task The_range_of_the_scan_bounds_what_a_cone_finds_and_a_scan_with_no_direction_finds_nothing()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, _) = await LauncherInSpaceAsync(rig, probes: 0);
        rig.Sim.DirectionalAnswer = Scene();

        // half a billion metres: the probe at 5e8 and the drone at 4e8 are in it; the frigate at 1e9 and the wreck at 7e8 are not
        var near = await ConeAsync(rig, session, Math.PI * 2, 5e8, 1, 0, 0);
        Assert.Equal(new long[] { 1009, 1010 }, near.OrderBy(id => id).ToArray());

        Assert.Empty(await ConeAsync(rig, session, Math.PI * 2, 5e8, 0, 0, 0));
    }

    [PgFact]
    public async Task Directional_scan_uses_the_boosters_live_range_until_it_expires()
    {
        const int boosterType = 98134;
        await using var rig = await Rig.CreateAsync();
        var (session, character, _) = await LauncherInSpaceAsync(rig, 0);
        rig.Sim.DirectionalAnswer = [Thing(ShipInSystem, 1, 586, 15 * ProbeScanMath.AuMeters, 0, 0)];
        var requested = 15.5 * ProbeScanMath.AuMeters;
        Assert.Empty(await ConeAsync(rig, session, Math.PI * 2, requested, 1, 0, 0));

        long boosterId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            boosterId = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(boosterType, character.CharacterId, character.CharacterId, PilotAugmentations.BoosterFlag, 1, true));
            Assert.True(await rig.Skills.TryPersistActiveBoosterAsync(connection, transaction, character.CharacterId, boosterId,
                boosterType, DateTime.UtcNow.AddHours(1).ToFileTimeUtc(), []));
            await transaction.CommitAsync();
        }
        Assert.Equal(ShipInSystem, Assert.Single(await ConeAsync(rig, session, Math.PI * 2, requested, 1, 0, 0)));

        await using (var command = rig.Source.CreateCommand($"UPDATE {rig.SkillsSchema}.active_skill_boosters SET expiry_filetime = 1 WHERE item_id = $1"))
        {
            command.Parameters.AddWithValue(boosterId);
            await command.ExecuteNonQueryAsync();
        }
        Assert.Empty(await ConeAsync(rig, session, Math.PI * 2, requested, 1, 0, 0));
    }

    [PgFact]
    public async Task The_rows_name_the_object_by_its_item_type_and_group_only()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, _, _) = await LauncherInSpaceAsync(rig, probes: 0);
        rig.Sim.DirectionalAnswer = [Thing(1010, 5, 30013, 5e8, 0, 0, 1)];

        var answer = await rig.Space.DirectionalScans!.ConeScanAsync(session, new PyReal(Math.PI * 2), new PyReal(5e9), new PyReal(1), new PyReal(0), new PyReal(0), CancellationToken.None);

        var row = Assert.Single(Items(answer));
        Assert.Equal(new long[] { 1010 }, new[] { Events.Number(Field(row, "id")) });
        Assert.Equal(30013, Events.Number(Field(row, "typeID")));
        Assert.Equal(479, Events.Number(Field(row, "groupID")));
    }
}
