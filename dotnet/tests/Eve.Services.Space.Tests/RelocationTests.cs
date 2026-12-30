using Eve.Inventory;
using Eve.Fitting;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Dogma;
using Eve.Ships;
using Eve.Space;
using Eve.Universe;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The game master's relocation (<c>/solar</c> and <c>/tele</c> reach it through <see cref="SpaceSessions.RelocateAsync"/>) on the real stores: a pilot that is docked
/// or in space goes into space in another solar system, at the system's anchor or at the place given. The simulation lets the ship go from its old scene and takes
/// it in the new one, the ship and the character are written in the new system, and the session is told the change. A refused entry puts the ship back in its
/// station. Database-backed (<see cref="PgFactAttribute"/>).
/// </summary>
public class RelocationTests
{
    /// <summary>A solar system of the static data other than the one the given system is.</summary>
    private static SolarSystemInfo Elsewhere(Rig rig, int system) => rig.Systems.Systems.First(candidate => candidate.Id != system);

    [PgFact]
    public async Task Ship_clone_entry_updates_warp_speed_before_announcing_the_space_session()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var target = Elsewhere(rig, (int)session.GetInt("solarsystemid2")!.Value);
        long implantId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            implantId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(27114, character.CharacterId, character.CharacterId, PilotAugmentations.ImplantFlag, 1, true));
            await transaction.CommitAsync();
        }

        var refreshedBeforeSessionChange = false;
        session.Sink = new Sink(packet =>
        {
            if (MachoPacket.Decode(packet)?.Type == MachoMessage.SessionChangeNotification)
                refreshedBeforeSessionChange = rig.Sim.Heard.OfType<SimShipChanged>().Any();
        });
        var error = await rig.Space.RelocateForCloneJumpAsync(session, target.Id, [1_000, 2_000, 3_000], [1, 0, 0],
            async token =>
            {
                await using var connection = await rig.Source.OpenConnectionAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                await rig.Items.DeleteAsync(connection, transaction, implantId, token);
                await transaction.CommitAsync(token);
                return null;
            }, CancellationToken.None);

        Assert.Null(error);
        Assert.True(refreshedBeforeSessionChange);
        var enter = Assert.Single(rig.Sim.Heard.OfType<SimEnterPublicParticipant>());
        var refresh = Assert.Single(rig.Sim.Heard.OfType<SimShipChanged>());
        Assert.Equal(enter.Enter.Ship.WarpSpeedAu, refresh.Ship.WarpSpeedAu * 1.15, precision: 6);
    }

    [PgTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Gm_move_announces_a_bindable_destination_and_keeps_in_flight_dogma_calls_routable(
        bool flying, bool durableEntry)
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        if (flying)
            await rig.Space.UndockAsync(session, null, CancellationToken.None);
        var target = Elsewhere(rig, (int)session.GetInt("solarsystemid2")!.Value);
        var oldPlace = session.DockedLocationId ?? session.GetInt("solarsystemid")!.Value;
        var oldGroup = flying ? 5 : 15;
        rig.Registry.Register(new DogmaIMService(rig.Statics, rig.Ships, () => rig.Now,
            (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(false), space: rig.Space));

        async Task<string> BindAsync(string service, PyValue location) => Rig.OidOf(Assert.IsType<PyTuple>(
            await rig.WireCallAsync(session, service, "MachoBindObject", [location, PyNone.Instance])).Items[0]);

        var location = Py.Tuple(new PyLong(oldPlace), new PyInt(oldGroup));
        var dogma = await BindAsync("dogmaIM", location);
        var oldOid = flying ? await BindAsync("beyonce", new PyLong(oldPlace)) : await BindAsync("ship", location);
        var wasReadyAtSessionChange = false;
        session.Sink = new Sink(packet =>
        {
            if (MachoPacket.Decode(packet)?.Type == MachoMessage.SessionChangeNotification)
                wasReadyAtSessionChange = rig.Space.SolarSystemOf(session) == target.Id;
        });
        rig.Sim.Heard.Clear();

        Assert.Null(await rig.Space.RelocateAsync(session, target.Id, null, null, CancellationToken.None,
            durableEntry ? Guid.NewGuid().ToString("D") : null));

        Assert.True(wasReadyAtSessionChange);
        var sequence = Sequence.Of(session, clear: false).ToList();
        Assert.True(sequence.IndexOf("OnMachoObjectDisconnect") < sequence.IndexOf("$sessionchange"));
        var disconnect = Assert.Single(Events.Of(session), evt => evt.Name == "OnMachoObjectDisconnect");
        Assert.Equal(oldOid, JsSemantics.StringValue(disconnect.Args[0]));
        Assert.Null(rig.Registry.Lookup(oldOid, session));
        Assert.IsType<PyDict>(await rig.WireCallAsync(session, "dogmaIM", "GetLayerDamageValuesByItems", [new PyList([])], dogma));
        Assert.NotEqual(dogma, await BindAsync("dogmaIM", Py.Tuple(new PyInt(target.Id), new PyInt(5))));
        Assert.NotEqual(oldOid, await BindAsync("beyonce", new PyInt(target.Id)));
        Assert.Single(rig.Sim.Heard.OfType<SimBind>(), bind => bind.SessionId == (ulong)session.SessionId);
    }

    [PgFact]
    public async Task Station_transfer_during_undock_finishes_after_the_first_ballpark_reply()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var relocation = new Eve.Host.HostGmRelocation(rig.Space, rig.Systems, rig.Stations, null!, rig.CharacterSessions);
        rig.Registry.Register(new Eve.Services.Slash.SlashService(null!,
            teleport: new Eve.Services.Slash.TeleportCommands(relocation), hasLegacyAccess: _ => true));
        await rig.Space.UndockAsync(session, null, CancellationToken.None);
        var system = session.GetInt("solarsystemid")!.Value;
        Events.Of(session);
        var state = Py.Tuple(new PyInt(1), Py.Tuple(new PyStr("SetState"),
            Py.Tuple(Py.KeyVal(("ego", InventoryWire.Id(character.ShipId))))));
        var update = MarshalCodec.Encode(Py.Tuple(new PyList([state]), PyBool.False));
        rig.Sim.Say(new SimNotify((ulong)session.SessionId, "DoDestinyUpdate", "clientID", update));
        Assert.Equal(["DoDestinyUpdate"], Sequence.Of(session));

        var answer = await rig.WireCallAsync(session, "slash", "SlashCmd", [new PyStr($"/tr me {Rig.Station}")]);
        Assert.Equal("Station transfer queued until the undock ballpark is ready.", JsSemantics.StringValue(answer));
        Assert.Empty(Sequence.Of(session));
        Assert.True(rig.Space.IsInSpace(session));
        rig.Sim.BindHandler = async (id, token) =>
        {
            rig.Sim.Say(new SimNotify(id, "DoDestinyUpdate", "clientID", update));
            Assert.Equal("Station transfer queued until the undock ballpark is ready.",
                await rig.Space.RelocateToStationAsync(session, (int)system, Rig.Station, character.ShipId, token));
            Assert.Empty(rig.Sim.Heard.OfType<SimLeave>());
            return new CommandReply(true, 1, null);
        };
        var bound = Assert.IsType<PyTuple>(await rig.WireCallAsync(session, "beyonce", "MachoBindObject",
            [Py.Tuple(new PyInt(system), new PyInt(5)), PyNone.Instance]));
        await rig.Space.QuiesceAsync();
        var packets = ((Sink)session.Sink!).Sent.Select(MachoPacket.Decode).OfType<MachoPacket>().ToArray();
        Assert.Equal(MachoMessage.CallRsp, packets[1].Type);
        Assert.Equal(["DoDestinyUpdate", "OnInvulnCancelled", "OnMachoObjectDisconnect", "OnItemsChanged",
            "$sessionchange", "OnDockingFinished"], Sequence.Of(session, clear: false));
        Assert.Equal(Rig.OidOf(bound.Items[0]), JsSemantics.StringValue(Events.Of(session)[2].Args[0]));
        Assert.Equal(Rig.Station, session.GetInt("stationid"));
        Assert.Null(session.GetInt("solarsystemid"));
        Assert.Null(session.GetInt("structureid"));
        Assert.Equal(character.ShipId, session.GetInt("shipid"));
    }

    [PgFact]
    public async Task Expired_undock_station_transfer_does_not_run_on_a_late_bind()
    {
        var timeout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
            duration == TimeSpan.FromSeconds(30) ? timeout.Task.WaitAsync(token) : Task.Delay(duration, token));
        await using var rig = await Rig.CreateAsync(localTimers: timers);
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        await rig.Space.UndockAsync(session, null, CancellationToken.None);
        var system = session.GetInt("solarsystemid")!.Value;
        Events.Of(session);
        Assert.Equal("Station transfer queued until the undock ballpark is ready.",
            await rig.Space.RelocateToStationAsync(session, (int)system, Rig.Station, character.ShipId, CancellationToken.None));

        timeout.SetResult();
        await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(evt => evt.Name == "OnRemoteMessage"));
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Empty(rig.Sim.Heard.OfType<SimLeave>());
        await rig.WireCallAsync(session, "beyonce", "MachoBindObject",
            [Py.Tuple(new PyInt(system), new PyInt(5)), PyNone.Instance]);
        await rig.Space.QuiesceAsync();
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Null(session.GetInt("stationid"));
        Assert.Empty(rig.Sim.Heard.OfType<SimLeave>());
    }

    [PgFact]
    public async Task Gm_station_move_from_space_announces_only_the_final_docked_session()
    {
        foreach (var remote in new[] { false, true })
        {
            await using var rig = await Rig.CreateAsync();
            var character = await rig.NewCharacterAsync();
            var session = await rig.SessionAsync(character);
            await rig.Space.UndockAsync(session, null, CancellationToken.None);
            var origin = (int)session.GetInt("solarsystemid2")!.Value;
            await rig.WireCallAsync(session, "beyonce", "MachoBindObject",
                [Py.Tuple(new PyInt(origin), new PyInt(5)), PyNone.Instance]);
            var station = remote ? rig.Stations.All.First(s => s.SolarSystemId != origin) : rig.Stations.Get(Rig.Station)!;
            rig.Sim.ConditionAnswer = new SimCondition(0.1, 0.4, 0.75, 0.5);
            rig.Sim.Heard.Clear();
            ((Sink)session.Sink!).Sent.Clear();

            Assert.Null(await rig.Space.RelocateToStationAsync(session, station.SolarSystemId, station.Id, character.ShipId, CancellationToken.None));

            Assert.Single(Sequence.Of(session, clear: false), "$sessionchange");
            var changes = Sequence.LastChange(session);
            Assert.Contains(changes, change => change.Name == "stationid" && Events.Number(change.New) == station.Id);
            Assert.Contains(changes, change => change.Name == "solarsystemid" && change.New is PyNone);
            Assert.Contains(changes, change => change.Name == "locationid" && Events.Number(change.New) == station.Id);
            if (remote)
                Assert.Contains(changes, change => change.Name == "solarsystemid2" && Events.Number(change.New) == station.SolarSystemId);
            Assert.Equal((long)station.SolarSystemId, session.GetInt("solarsystemid2"));
            Assert.Null(session.GetInt("solarsystemid"));
            Assert.False(rig.Space.IsInSpace(session));
            Assert.Empty(rig.Sim.Heard.OfType<SimEnter>());
            Assert.Empty(rig.Sim.Heard.OfType<SimMovePublicParticipant>());
            Assert.Contains(rig.Sim.Heard.OfType<SimLeave>(), leave => leave.SessionId == (ulong)session.SessionId);
            var ship = await rig.Items.GetAsync(character.ShipId);
            Assert.Equal((station.Id, ItemFlags.Hangar), (ship!.LocationId, ship.Flag));
            var snapshot = await rig.Ships.LoadAsync(character.CharacterId);
            Assert.Equal((station.SolarSystemId, station.ConstellationId, station.RegionId, station.Id),
                (snapshot!.Character.SolarSystemId, snapshot.Character.ConstellationId, snapshot.Character.RegionId, snapshot.Character.StationId));
            Assert.Equal(new ShipCondition(0.1, 0.5, 0.75, 0.4, false), await rig.Modules.ShipConditionAsync(character.ShipId));
        }
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gm_move_into_a_structure_docks_the_ship_there_from_space_or_from_a_station(bool docked)
    {
        const long structure = 1_040_000_000_001;
        foreach (var remote in new[] { false, true })
        {
            await using var rig = await Rig.CreateAsync();
            var character = await rig.NewCharacterAsync();
            var session = await rig.SessionAsync(character);
            var origin = (int)session.GetInt("solarsystemid2")!.Value;
            var system = remote ? Elsewhere(rig, origin) : rig.Systems.Get(origin)!;
            rig.Space.StructureExistsAsync = (id, _) => Task.FromResult(id == structure);
            rig.Space.StructureSystemAsync = (id, _) => Task.FromResult<int?>(id == structure ? system.Id : null);
            var relocation = new Eve.Host.HostGmRelocation(rig.Space, rig.Systems, rig.Stations, null!, rig.CharacterSessions);
            rig.Registry.Register(new Eve.Services.Slash.SlashService(null!,
                teleport: new Eve.Services.Slash.TeleportCommands(relocation), hasLegacyAccess: _ => true));
            Task<PyValue> BindAsync(int place) => rig.WireCallAsync(session, "beyonce", "MachoBindObject",
                [Py.Tuple(new PyInt(place), new PyInt(5)), PyNone.Instance]);
            if (!docked)
            {
                await rig.Space.UndockAsync(session, null, CancellationToken.None);
                await BindAsync(origin);
            }
            rig.Sim.ConditionAnswer = new SimCondition(0.1, 0.4, 0.75, 0.5);

            var answer = JsSemantics.StringValue(await rig.WireCallAsync(session, "slash", "SlashCmd", [new PyStr($"/tr me {structure}")]));
            if (docked)
            {
                // out of the station first: the client loads space, and the ship docks when its ballpark is there
                Assert.Equal("Station transfer queued until the undock ballpark is ready.", answer);
                Assert.Equal(system.Id, session.GetInt("solarsystemid"));
                Assert.Null(session.DockedLocationId);
                await BindAsync(system.Id);
                await rig.Space.QuiesceAsync();
            }
            else
                Assert.Equal($"Transported me to {system.Name} ({system.Id}).", answer);

            Assert.Equal(structure, session.GetInt("structureid"));
            Assert.Null(session.GetInt("stationid"));
            Assert.Equal(((long)system.Id, (long)system.Id, (long)system.Id),
                (session.GetInt("solarsystemid"), session.GetInt("solarsystemid2"), session.GetInt("locationid")));
            Assert.False(rig.Space.IsInSpace(session));
            Assert.Contains(rig.Sim.Heard.OfType<SimLeave>(), leave => leave.SessionId == (ulong)session.SessionId);
            var ship = await rig.Items.GetAsync(character.ShipId);
            Assert.Equal((structure, ItemFlags.Hangar), (ship!.LocationId, ship.Flag));
            var snapshot = await rig.Ships.LoadAsync(character.CharacterId);
            Assert.Equal((system.Id, system.ConstellationId, system.RegionId, structure),
                (snapshot!.Character.SolarSystemId, snapshot.Character.ConstellationId, snapshot.Character.RegionId, snapshot.Character.StationId));

            var sent = Events.Of(session, clear: false).Count;
            Assert.Null(await rig.Space.RelocateToStationAsync(session, system.Id, structure, character.ShipId, CancellationToken.None));
            Assert.Equal(sent, Events.Of(session).Count);
        }
    }

    [PgFact]
    public async Task A_public_entry_prepares_its_destination_before_the_simulation_enters_it()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var origin = (int)session.GetInt("solarsystemid2")!.Value;
        var target = Elsewhere(rig, origin);
        var order = new List<string>();
        rig.Space.PrepareSolarSystemForEntryAsync = (systemId, _) =>
        {
            Assert.Equal(target.Id, systemId);
            order.Add("prepared");
            return Task.CompletedTask;
        };
        rig.Sim.OnEnter = enter => order.Add($"entered:{enter.Scene.LocationId}");

        Assert.Null(await rig.Space.RelocateAsync(session, target.Id, null, null, CancellationToken.None));

        Assert.Equal(new[] { "prepared", $"entered:{target.Id}" }, order);
    }

    [PgFact]
    public async Task A_docked_pilot_relocated_into_another_system_is_in_space_there_at_the_anchor()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var origin = (int)session.GetInt("solarsystemid2")!.Value;
        var target = Elsewhere(rig, origin);

        Assert.Null(await rig.Space.RelocateAsync(session, target.Id, null, null, CancellationToken.None));

        var enter = Assert.Single(rig.Sim.Heard.OfType<SimEnter>());
        Assert.Equal(((ulong)session.SessionId, SimSceneKey.SolarSystem(target.Id), EnterHow.Anchor), (enter.SessionId, enter.Scene, enter.How));
        Assert.Null(enter.Position);
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Equal(target.Id, rig.Space.SolarSystemOf(session));
        Assert.Equal((long)target.Id, session.GetInt("solarsystemid"));
        Assert.Null(session.GetInt("stationid"));

        var ship = await rig.Items.GetAsync(character.ShipId);
        Assert.Equal((target.Id, CharacterShips.InSpaceFlag), (ship!.LocationId, ship.Flag));
        var snapshot = await rig.Ships.LoadAsync(session.CharacterId!.Value);
        Assert.Equal((target.Id, target.ConstellationId, target.RegionId), (snapshot!.Character.SolarSystemId, snapshot.Character.ConstellationId, snapshot.Character.RegionId));
    }

    [PgFact]
    public async Task Undock_and_relocation_use_the_pilots_effective_war_faction()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        const int faction = 500001;
        rig.Space.ReadCorporationWarFactionAsync = (_, _) => ValueTask.FromResult<long?>(faction);

        await rig.Space.UndockAsync(session, null, CancellationToken.None);
        var origin = rig.Space.SolarSystemOf(session)!.Value;
        var target = Elsewhere(rig, origin);
        var docked = await rig.SessionAsync(await rig.NewCharacterAsync(nameof(RelocationTests)), id: 2);
        Assert.Null(await rig.Space.RelocateAsync(docked, target.Id, [1_000d, 2_000d, 3_000d], [1d, 0d, 0d], CancellationToken.None));

        var enters = rig.Sim.Heard.OfType<SimEnter>().ToArray();
        Assert.Equal([(ulong)session.SessionId, (ulong)docked.SessionId], enters.Select(enter => enter.SessionId));
        Assert.All(enters, enter => Assert.Equal(faction, enter.Ship.WarFactionId));
    }

    [PgFact]
    public async Task A_pilot_in_space_leaves_its_scene_and_enters_the_other_system_at_the_place_given()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        await rig.Space.UndockAsync(session, null, CancellationToken.None);
        Assert.True(rig.Space.IsInSpace(session));
        var origin = rig.Space.SolarSystemOf(session)!.Value;
        var target = Elsewhere(rig, origin);
        double[] place = [1_000.0, 2_000.0, 3_000.0];
        double[] facing = [-1.0, 0.0, 0.0];

        Assert.Null(await rig.Space.RelocateAsync(session, target.Id, place, facing, CancellationToken.None));

        var messages = rig.Sim.Heard.ToArray();
        var enter = Assert.Single(messages.OfType<SimEnter>());
        var move = Assert.Single(messages.OfType<SimMovePublicParticipant>());
        Assert.True(Array.IndexOf(messages, enter) < Array.IndexOf(messages, move));
        Assert.DoesNotContain(messages.OfType<SimLeave>(), leave => leave.SessionId == (ulong)session.SessionId);
        Assert.True(move.RequestId > 0);
        Assert.True(Guid.TryParseExact(move.OperationId, "D", out _));
        Assert.Equal(((ulong)session.SessionId, character.ShipId), (move.SessionId, move.ShipId));
        Assert.Equal((SimSceneKey.SolarSystem(origin), SimSceneKey.SolarSystem(target.Id)), (move.Source, move.Destination));
        Assert.False(move.UseAnchor);
        Assert.Equal(place, move.Position);
        Assert.Equal(facing, move.Direction);
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Equal(target.Id, rig.Space.SolarSystemOf(session));
        Assert.Equal((long)target.Id, session.GetInt("solarsystemid"));
        Assert.Equal((long)target.Id, session.GetInt("solarsystemid2"));
        var ship = await rig.Items.GetAsync(character.ShipId);
        Assert.Equal((target.Id, CharacterShips.InSpaceFlag), (ship!.LocationId, ship.Flag));
    }

    [PgFact]
    public async Task A_refused_move_during_warp_leaves_the_pilot_in_space_and_can_be_retried()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        await rig.Space.UndockAsync(session, null, CancellationToken.None);
        var system = rig.Space.SolarSystemOf(session)!.Value;
        Events.Of(session);
        double[] point = [1_000, 2_000, 3_000];
        double[] direction = [1, 0, 0];
        rig.Sim.PublicMoveError = "PUBLIC_MOVE_IN_TRANSITION";

        Assert.Equal("Wait for the current ship movement to finish before relocating.",
            await rig.Space.RelocateAsync(session, system, point, direction, CancellationToken.None));

        Assert.True(rig.Space.IsInSpace(session));
        Assert.Equal(system, rig.Space.SolarSystemOf(session));
        Assert.Null(session.GetInt("stationid"));
        Assert.Equal((long)system, session.GetInt("locationid"));
        var ship = await rig.Items.GetAsync(character.ShipId);
        Assert.Equal(((long)system, CharacterShips.InSpaceFlag), (ship!.LocationId, ship.Flag));
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnItemChange");

        rig.Sim.PublicMoveError = null;
        Assert.Null(await rig.Space.RelocateAsync(session, system, point, direction, CancellationToken.None));
        Assert.True(rig.Space.IsInSpace(session));
    }

    [PgFact]
    public async Task A_move_to_another_system_refused_during_warp_puts_the_ship_back_and_can_be_retried()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        await rig.Space.UndockAsync(session, null, CancellationToken.None);
        var system = rig.Space.SolarSystemOf(session)!.Value;
        var target = Elsewhere(rig, system);
        rig.Sim.PublicMoveError = "ABYSSAL_PARTICIPANT_IN_TRANSITION";

        Assert.Equal("Wait for the current ship movement to finish before relocating.",
            await rig.Space.RelocateAsync(session, target.Id, null, null, CancellationToken.None));

        Assert.True(rig.Space.IsInSpace(session));
        Assert.Equal(system, rig.Space.SolarSystemOf(session));
        Assert.Equal((long)system, (await rig.Items.GetAsync(character.ShipId))!.LocationId);

        rig.Sim.PublicMoveError = null;
        Assert.Null(await rig.Space.RelocateAsync(session, target.Id, null, null, CancellationToken.None));
        Assert.Equal(target.Id, rig.Space.SolarSystemOf(session));
        Assert.Equal((long)target.Id, (await rig.Items.GetAsync(character.ShipId))!.LocationId);
    }

    [PgFact]
    public async Task A_refused_entry_puts_the_ship_back_in_the_station_of_its_character()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var origin = (int)session.GetInt("solarsystemid2")!.Value;
        var target = Elsewhere(rig, origin);
        rig.Sim.EnterAnswer = "SCENE_FULL";

        var refusal = await rig.Space.RelocateAsync(session, target.Id, null, null, CancellationToken.None);

        Assert.Equal("Space is not available right now. Try again in a moment.", refusal);
        Assert.False(rig.Space.IsInSpace(session));
        var ship = await rig.Items.GetAsync(character.ShipId);
        Assert.Equal((Rig.Station, ItemFlags.Hangar), (ship!.LocationId, ship.Flag));
        var snapshot = await rig.Ships.LoadAsync(session.CharacterId!.Value);
        Assert.Equal(origin, snapshot!.Character.SolarSystemId);
    }

    [PgFact]
    public async Task A_docked_pilot_is_found_at_the_anchor_of_its_system()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var origin = (int)session.GetInt("solarsystemid2")!.Value;

        var destination = await rig.Space.PilotDestinationAsync(session, CancellationToken.None);

        Assert.Equal(origin, destination!.Value.SolarSystemId);
        Assert.Null(destination.Value.Position);
        Assert.Null(destination.Value.Direction);
    }

    [PgFact]
    public async Task An_unknown_solar_system_is_refused_without_a_move()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);

        Assert.Equal("Solar system not found: 1.", await rig.Space.RelocateAsync(session, 1, null, null, CancellationToken.None));
        Assert.Empty(rig.Sim.Heard.OfType<SimEnter>());
        Assert.False(rig.Space.IsInSpace(session));
    }
}
