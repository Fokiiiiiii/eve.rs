using System.Threading;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// knows (<see cref="SpaceSessions.StructureExistsAsync"/>) and the character's access to it (<see cref="SpaceSessions.StructureDockingAllowedAsync"/>); the
/// simulation is the fake one. A docking out of range is answered with the distance, in range the simulation is asked to accept it, and the ship and the
/// session are in the structure when the simulation reports it docked.
/// </summary>
public sealed class StructureDockingTests
{
    private const long Structure = 1_040_000_000_001;

    private static async Task<(Rig Rig, Eve.Characters.Created Character, ClientSession Session)> InSpaceAsync(int? shipTypeId = null)
    {
        var rig = await Rig.CreateAsync();
        var character = shipTypeId is { } typeId
            ? await rig.NewCharacterAsync(shipTypeId: typeId)
            : await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        rig.Space.Transitions.EndSessionChange((ulong)session.SessionId);
        Events.Of(session);
        rig.Space.StructureExistsAsync = (id, _) => Task.FromResult(id == Structure);
        rig.Space.StructureDockingAllowedAsync = (_, _, _) => Task.FromResult(true);
        return (rig, character, session);
    }

    private static IEnumerable<SimCommand> Docks(Rig rig) =>
        rig.Sim.Heard.OfType<SimCommand>().Where(command => command.Code == SimCommands.Dock);

    private static IEnumerable<SimCommand> DockingDecisions(Rig rig) =>
        rig.Sim.Heard.OfType<SimCommand>().Where(command => command.Code == SimCommands.DockingDecision);

    /// <summary>The argument of a user error's payload, by its name.</summary>
    private static PyValue ErrorArgument(MachoWrappedException error, string name)
    {
        var values = (PyDict)((PyTuple)((PyTuple)((PyObjectEx)error.Error.Payload).Header).Items[1]).Items[1];
        return values.Entries.Single(entry => JsSemantics.StringValue(entry.Key) == name).Value;
    }

    [PgFact]
    public async Task A_dock_out_of_range_is_answered_with_the_distance_and_in_range_the_simulation_is_asked_to_accept_it()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        var ship = session.GetInt("shipid")!.Value;

        rig.Sim.DockAnswer = new CommandReply(false, 0, null, 15_974.5);
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.DockStructureAsync(session, Structure, ship, CancellationToken.None));
        Assert.Equal("DockingApproach", error.Error.UserErrorMessage);
        Assert.Equal(15_975L, ((PyInt)ErrorArgument(error, "distance")).Value);
        var approach = Assert.Single(Docks(rig));
        Assert.Equal(((ulong)session.SessionId, (double)Structure), (approach.SessionId, approach.Args.Single()));
        Assert.True(rig.Space.IsInSpace(session), "the ship is on its way to the structure, not gone");

        rig.Sim.DockAnswer = new CommandReply(true, 134351527136350000, null);
        await rig.Space.DockStructureAsync(session, Structure, ship, CancellationToken.None);
        var accepted = Docks(rig).Last();
        Assert.Equal((double)Structure, accepted.Args.Single());
        Assert.Equal(2, Docks(rig).Count());
        Assert.True(rig.Space.IsInSpace(session), "accepted, the ship stays in space until the simulation reports it docked");
    }

    [PgFact]
    public async Task CmdDock_cannot_bypass_structure_docking_access()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        var ship = session.GetInt("shipid")!.Value;
        var oid = await rig.BindBeyonceAsync(session);
        rig.Space.StructureDockingAllowedAsync = (_, _, _) => Task.FromResult(false);

        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdDock", oid, new PyInt(Structure), new PyLong(ship)));
        Assert.Equal("DockingRequestDenied", denied.Error.UserErrorMessage);
        Assert.Equal("Structure docking access denied.", JsSemantics.StringValue(ErrorArgument(denied, "reason")));
        Assert.Empty(Docks(rig));
        Assert.True(rig.Space.IsInSpace(session), "a denied docking leaves the ship in space");

        rig.Space.StructureDockingAllowedAsync = (_, _, _) => Task.FromResult(true);
        rig.Sim.DockAnswer = new CommandReply(true, 134351527136350000, null);
        Assert.Equal(PyNone.Instance, await rig.BeyonceCallAsync(session, "CmdDock", oid, new PyInt(Structure), new PyLong(ship)));
        Assert.Single(Docks(rig));
        Assert.True(rig.Space.IsInSpace(session), "accepted, the ship remains in space until the simulation reports docking");
    }

    [PgFact]
    public async Task Structure_access_revoked_after_acceptance_is_rechecked_before_docking()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        await rig.Space.DockStructureAsync(session, Structure, session.GetInt("shipid")!.Value, CancellationToken.None);
        Events.Of(session);
        ((Sink)session.Sink!).Sent.Clear();

        rig.Space.StructureDockingAllowedAsync = (_, _, _) => Task.FromResult(false);
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.DockingReady, Structure));
        await rig.Space.QuiesceAsync();

        Assert.Equal([ (double)Structure, 0d ], Assert.Single(DockingDecisions(rig)).Args);
        Assert.True(rig.Space.IsInSpace(session), "losing access during the docking delay leaves the ship in space");
        Assert.Contains(Events.Of(session), e => e.Name == "OnDockingFinished");
    }

    [PgFact]
    public async Task A_weapons_timer_started_during_the_docking_delay_prevents_completion()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        await rig.Space.DockStructureAsync(session, Structure, session.GetInt("shipid")!.Value, CancellationToken.None);
        Events.Of(session);
        ((Sink)session.Sink!).Sent.Clear();

        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(Eve.Crimewatch.CombatState.Idle with
        {
            WeaponsUntilMs = rig.Now + Eve.Crimewatch.CombatState.WeaponsDurationMs
        });
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.DockingReady, Structure));
        await rig.Space.QuiesceAsync();

        Assert.Equal([ (double)Structure, 0d ], Assert.Single(DockingDecisions(rig)).Args);
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Contains(Events.Of(session), e => e.Name == "OnDockingFinished");
    }

    [PgFact]
    public async Task A_refused_remote_ship_clone_jump_restores_the_upwell_location_before_relogin()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var owned = rig;
        await rig.Space.DockStructureAsync(session, Structure, character.ShipId, CancellationToken.None);
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.DockingReady, Structure));
        await rig.Space.QuiesceAsync();
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Structure));
        await rig.Space.QuiesceAsync();
        await rig.Space.LeaveShipAsync(session, character.ShipId, CancellationToken.None);

        var origin = Assert.IsType<Eve.Characters.Character>(await rig.Characters.GetAsync(character.CharacterId));
        Assert.Equal(Structure, origin.StationId);
        var capsuleId = Assert.IsType<long>(origin.ShipId);
        Assert.Equal(Eve.Ships.CharacterShips.CapsuleTypeId, (await rig.Items.GetAsync(capsuleId))!.TypeId);
        var destination = origin.SolarSystemId == 30000142 ? 30000144 : 30000142;
        var refusal = await rig.Space.RelocateForCloneJumpAsync(session, destination, [1, 2, 3], [1, 0, 0],
            async token =>
            {
                Assert.Equal(destination, (await rig.Characters.GetAsync(character.CharacterId, token))!.SolarSystemId);
                return "INSUFFICIENT_FUNDS";
            }, CancellationToken.None);

        Assert.Equal("INSUFFICIENT_FUNDS", refusal);
        var ship = (await rig.Items.GetAsync(capsuleId))!;
        Assert.Equal((Structure, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
        var attributes = (await rig.Space.GetSessionAttributesAsync(session, character.CharacterId, CancellationToken.None))
            .ToDictionary(attribute => attribute.Name, attribute => attribute.Value);
        Assert.Equal(new PyLong(Structure), attributes["structureid"]);
        Assert.Equal(new PyInt(origin.SolarSystemId), attributes["solarsystemid2"]);
        Assert.Equal(new PyInt(origin.ConstellationId), attributes["constellationid"]);
        Assert.Equal(new PyInt(origin.RegionId), attributes["regionid"]);
    }

    [PgFact]
    public async Task A_docking_the_simulation_reports_puts_the_ship_in_the_structure_hangar_and_the_session_in_the_structure()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var system = session.GetInt("solarsystemid2")!.Value;
        var ballparkOid = await rig.BindBeyonceAsync(session);
        // Use a fleet reference held by the session so this test exercises real bound RPC dispatch after docking.
        var fleet = new FleetObjectService(new FleetStore(null!), () => rig.Now);
        var fleetOid = $"N={session.NodeId}:{BoundObjectIds.Next()}";
        rig.Registry.RegisterBoundObjectForSession(fleetOid, fleet, session);
        await rig.Space.DockStructureAsync(session, Structure, character.ShipId, CancellationToken.None);
        Events.Of(session, clear: false);
        ((Sink)session.Sink!).Sent.Clear();

        var locationChanged = new TaskCompletionSource<(long OldStation, long OldStructure, long? NewStation, long? NewStructure)>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Space.DockedLocationChanged = (changedSession, oldStation, oldStructure) =>
            locationChanged.TrySetResult((oldStation, oldStructure, changedSession.GetInt("stationid"), changedSession.GetInt("structureid")));
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.DockingReady, Structure));
        await rig.Space.QuiesceAsync();
        Assert.Equal([ (double)Structure, 1d ], Assert.Single(DockingDecisions(rig)).Args);
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Structure));
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => locationChanged.Task.IsCompleted);
        Assert.Equal((0L, 0L, (long?)null, (long?)Structure), await locationChanged.Task);

        Assert.Equal(["OnInvulnCancelled", "OnMachoObjectDisconnect", "OnItemsChanged", "$sessionchange", "OnDockingFinished"], Sequence.Of(session, clear: false));
        Assert.Equal((long?)Structure, session.GetInt("structureid"));
        Assert.Null(session.GetInt("stationid"));
        Assert.Equal((long?)system, session.GetInt("solarsystemid"));
        Assert.Equal((long?)system, session.GetInt("locationid"));
        Assert.False(rig.Space.IsInSpace(session));

        var events = Events.Of(session);
        var disconnect = Assert.Single(events, e => e.Name == "OnMachoObjectDisconnect");
        Assert.Equal(ballparkOid, JsSemantics.StringValue(disconnect.Args[0]));
        Assert.Null(rig.Registry.Lookup(ballparkOid, session));
        Assert.Same(fleet, rig.Registry.Lookup(fleetOid, session));
        Assert.Same(PyNone.Instance, await rig.WireCallAsync(session, "fleetObjectHandler", "UpdateMemberInfo",
            [new PyInt(587)], fleetOid));
        var items = events.Single(e => e.Name == "OnItemsChanged");
        var place = (PyTuple)items.Args[2];
        Assert.Equal(("Structure", Structure, "StructureShipHangar"), (JsSemantics.StringValue(place.Items[0]), Events.Number(place.Items[1]), JsSemantics.StringValue(place.Items[2])));
        var docked = events.Single(e => e.Name == "OnDockingFinished");
        Assert.Equal(Structure, Events.Number(docked.Args[0]));

        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Structure, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
        Assert.Equal(Structure, (await rig.Characters.GetAsync(character.CharacterId))!.StationId);
    }


    [PgFact]
    public async Task Gm_tr_to_the_structure_the_pilot_is_already_docked_in_is_a_no_op()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        await rig.Space.DockStructureAsync(session, Structure, character.ShipId, CancellationToken.None);
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.DockingReady, Structure));
        await rig.Space.QuiesceAsync();
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Structure));
        await rig.Space.QuiesceAsync();
        Assert.Equal((long?)Structure, session.GetInt("structureid"));
        rig.Sim.Heard.Clear();
        var changes = Sequence.Of(session, clear: false);

        Assert.Null(await rig.Space.RelocateToStructureAsync(session, system, Structure,
            [100d, 200d, 300d], 100_000d, character.ShipId, CancellationToken.None));

        Assert.Empty(rig.Sim.Heard);
        Assert.Equal(changes, Sequence.Of(session, clear: false));
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Structure, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
    }


    [PgFact]
    public async Task Gm_tr_preserves_Thanatos_and_Hel_at_both_keepstar_types_from_all_origin_states()
    {
        foreach (var shipTypeId in new[] { 23_911, 22_852 })
        foreach (var structureTypeId in new[] { 35_834, 40_340 })
        foreach (var origin in new[] { "same-system space", "other-system space", "station", "other structure" })
        {
            Rig rig;
            Eve.Characters.Created character;
            ClientSession session;
            if (origin == "station")
            {
                rig = await Rig.CreateAsync();
                character = await rig.NewCharacterAsync(shipTypeId: shipTypeId);
                session = await rig.SessionAsync(character);
            }
            else
            {
                var active = await InSpaceAsync(shipTypeId);
                rig = active.Rig;
                character = active.Character;
                session = active.Session;
            }
            await using var disposeRig = rig;
            if (origin != "station")
            {
                var shipState = Py.Tuple(new PyInt(1), Py.Tuple(new PyStr("SetState"),
                    Py.Tuple(Py.KeyVal(("ego", InventoryWire.Id(character.ShipId))))));
                var update = MarshalCodec.Encode(Py.Tuple(new PyList([shipState]), PyBool.False));
                rig.Sim.Say(new SimNotify((ulong)session.SessionId, "DoDestinyUpdate", "clientID", update));
                rig.Sim.BindHandler = async (id, token) =>
                {
                    rig.Sim.Say(new SimNotify(id, "DoDestinyUpdate", "clientID", update));
                    return new CommandReply(true, 1, null);
                };
                await rig.WireCallAsync(session, "beyonce", "MachoBindObject",
                    [Py.Tuple(new PyInt(session.GetInt("solarsystemid")!.Value), new PyInt(5)), PyNone.Instance]);
                await rig.Space.QuiesceAsync();
            }

            var sourceSystem = (int)session.GetInt("solarsystemid2")!.Value;
            var targetSystem = origin == "other-system space"
                ? rig.Stations.All.First(station => station.SolarSystemId != sourceSystem).SolarSystemId
                : sourceSystem;
            var targetStructure = 1_990_000_000L + structureTypeId;
            var sourceStructure = targetStructure + 100_000;
            rig.Space.StructureExistsAsync = (id, _) => Task.FromResult(id == targetStructure || id == sourceStructure);
            rig.Space.StructureDockingAllowedAsync = (_, id, _) => Task.FromResult(id == targetStructure || id == sourceStructure);
            rig.Space.StructureSolarSystemAsync = (id, _) => Task.FromResult<int?>(
                id == targetStructure ? targetSystem : id == sourceStructure ? sourceSystem : null);
            rig.Space.StructurePositionAsync = (id, _) => Task.FromResult<IReadOnlyList<double>?>(
                id == targetStructure ? [100d, 200d, 300d] : id == sourceStructure ? [400d, 500d, 600d] : null);
            rig.Space.StructureRadiusAsync = (id, _) => Task.FromResult<double?>(
                id == targetStructure || id == sourceStructure ? 100_000d : null);

            if (origin == "other structure")
            {
                await rig.Space.DockStructureAsync(session, sourceStructure, character.ShipId, CancellationToken.None);
                rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.DockingReady, sourceStructure));
                await rig.Space.QuiesceAsync();
                rig.Sim.Say(new SimDocked((ulong)session.SessionId, sourceStructure));
                await rig.Space.QuiesceAsync();
                Assert.Equal((long?)sourceStructure, session.GetInt("structureid"));
            }

            var relocation = new Eve.Host.HostGmRelocation(rig.Space, rig.Systems, rig.Stations, null!, rig.CharacterSessions);
            rig.Registry.Register(new Eve.Services.Slash.SlashService(null!,
                teleport: new Eve.Services.Slash.TeleportCommands(relocation), hasLegacyAccess: _ => true));
            var answer = await rig.WireCallAsync(session, "slash", "SlashCmd", [new PyStr($"/tr me {targetStructure}")]);
            Assert.StartsWith("Transported me to", JsSemantics.StringValue(answer));
            await rig.Space.QuiesceAsync();
            rig.Sim.Say(new SimDocked((ulong)session.SessionId, targetStructure));
            await rig.Space.QuiesceAsync();

            var ship = (await rig.Items.GetAsync(character.ShipId))!;
            var storedCharacter = (await rig.Characters.GetAsync(character.CharacterId))!;
            var place = rig.Systems.Get(targetSystem)!;
            Assert.Equal((shipTypeId, targetStructure, ItemFlags.Hangar), (ship.TypeId, ship.LocationId, ship.Flag));
            Assert.Equal((long?)targetStructure, storedCharacter.StationId);
            Assert.Equal((targetSystem, place.ConstellationId, place.RegionId),
                (storedCharacter.SolarSystemId, storedCharacter.ConstellationId, storedCharacter.RegionId));
            Assert.Equal((long?)targetStructure, session.GetInt("structureid"));
            Assert.Null(session.GetInt("stationid"));
            Assert.Equal((long?)targetSystem, session.GetInt("solarsystemid"));
            Assert.Equal((long?)targetSystem, session.GetInt("solarsystemid2"));
            Assert.Equal((long?)targetSystem, session.GetInt("locationid"));
            Assert.Equal(character.ShipId, session.GetInt("shipid"));
            Assert.False(rig.Space.IsInSpace(session));
            Assert.Contains(Events.Of(session, clear: false), evt => evt.Name == "OnDockingFinished");
        }
    }


    [PgFact]
    public async Task An_unfittable_supercapital_is_left_at_a_safe_point_outside_the_structure()
    {
        var (rig, character, session) = await InSpaceAsync(22_852);
        await using var _ = rig;
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        var shipState = Py.Tuple(new PyInt(1), Py.Tuple(new PyStr("SetState"),
            Py.Tuple(Py.KeyVal(("ego", InventoryWire.Id(character.ShipId))))));
        var update = MarshalCodec.Encode(Py.Tuple(new PyList([shipState]), PyBool.False));
        rig.Sim.Say(new SimNotify((ulong)session.SessionId, "DoDestinyUpdate", "clientID", update));
        rig.Sim.BindHandler = async (id, token) =>
        {
            rig.Sim.Say(new SimNotify(id, "DoDestinyUpdate", "clientID", update));
            return new CommandReply(true, 1, null);
        };
        await rig.WireCallAsync(session, "beyonce", "MachoBindObject",
            [Py.Tuple(new PyInt(system), new PyInt(5)), PyNone.Instance]);
        await rig.Space.QuiesceAsync();
        var structurePosition = new double[] { 100d, 200d, 300d };
        const double structureRadius = 100_000d;
        rig.Sim.DockAnswer = new CommandReply(false, 0, "SHIP_TOO_LARGE");

        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.RelocateToStructureAsync(
            session, system, Structure, structurePosition, structureRadius, character.ShipId, CancellationToken.None));

        Assert.True(rig.Space.IsInSpace(session));
        Assert.Null(session.GetInt("structureid"));
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((long)system, ship.LocationId);
        Assert.Equal(Eve.Ships.CharacterShips.InSpaceFlag, ship.Flag);
        var move = rig.Sim.Heard.OfType<SimMovePublicParticipant>().Last();
        var centerDistance = Math.Sqrt(Enumerable.Range(0, 3).Sum(axis => Math.Pow(move.Position[axis] - structurePosition[axis], 2)));
        var shipRadius = rig.Statics.Type(22_852)!.Attributes[162];
        Assert.True(centerDistance > structureRadius + shipRadius, "a refused hull remains outside the structure model");
    }


    [PgFact]
    public async Task Gm_structure_move_uses_the_docked_structure_ship_and_session_transition()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var system = (int)session.GetInt("solarsystemid2")!.Value;
        await rig.WireCallAsync(session, "beyonce", "MachoBindObject",
            [Py.Tuple(new PyInt(system), new PyInt(5)), PyNone.Instance]);
        rig.Sim.ConditionAnswer = new SimCondition(0.1, 0.4, 0.75, 0.5);
        rig.Sim.Heard.Clear();
        ((Sink)session.Sink!).Sent.Clear();

        Assert.Null(await rig.Space.RelocateToStructureAsync(session, system, Structure, [100d, 200d, 300d], 100_000d, character.ShipId, CancellationToken.None));
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Structure));
        await rig.Space.QuiesceAsync();

        Assert.Equal((long?)Structure, session.GetInt("structureid"));
        Assert.Null(session.GetInt("stationid"));
        Assert.Equal((long?)system, session.GetInt("solarsystemid2"));
        Assert.False(rig.Space.IsInSpace(session));
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Structure, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
        Assert.Equal(Structure, (await rig.Characters.GetAsync(character.CharacterId))!.StationId);
    }

    [PgFact]
    public async Task Gm_structure_move_from_a_docked_session_enters_and_finishes_in_the_structure_hangar()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var sourceSystem = (int)session.GetInt("solarsystemid2")!.Value;
        var system = rig.Stations.All.First(station => station.SolarSystemId != sourceSystem).SolarSystemId;
        rig.Space.StructureExistsAsync = (id, _) => Task.FromResult(id == Structure);
        rig.Space.StructureDockingAllowedAsync = (_, _, _) => Task.FromResult(true);
        rig.Sim.ConditionAnswer = new SimCondition(0.1, 0.4, 0.75, 0.5);

        Assert.Null(await rig.Space.RelocateToStructureAsync(session, system, Structure,
            [100d, 200d, 300d], 100_000d, character.ShipId, CancellationToken.None));
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Structure));
        await rig.Space.QuiesceAsync();

        Assert.Equal((long?)Structure, session.GetInt("structureid"));
        Assert.Null(session.GetInt("stationid"));
        Assert.False(rig.Space.IsInSpace(session));
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Structure, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
        Assert.Equal(Structure, (await rig.Characters.GetAsync(character.CharacterId))!.StationId);
    }

    [PgFact]
    public async Task A_structure_docking_is_refused_for_an_unknown_structure_for_a_character_without_access_and_for_a_hull_too_large()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        var ship = session.GetInt("shipid")!.Value;

        var unknown = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.DockStructureAsync(session, Structure + 1, ship, CancellationToken.None));
        Assert.Equal("TargetingAttemptCancelled", unknown.Error.UserErrorMessage);

        // without the docking access the simulation is not asked at all
        rig.Space.StructureDockingAllowedAsync = (_, _, _) => Task.FromResult(false);
        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.DockStructureAsync(session, Structure, ship, CancellationToken.None));
        Assert.Equal("DockingRequestDenied", denied.Error.UserErrorMessage);
        Assert.Equal("Structure docking access denied.", JsSemantics.StringValue(ErrorArgument(denied, "reason")));
        Assert.Empty(Docks(rig));

        // a hull the structure's docks do not take is refused by the simulation, and the reference's label is named
        rig.Space.StructureDockingAllowedAsync = (_, _, _) => Task.FromResult(true);
        rig.Sim.DockAnswer = new CommandReply(false, 0, "SHIP_TOO_LARGE");
        var large = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.DockStructureAsync(session, Structure, ship, CancellationToken.None));
        Assert.Equal("DockingRequestDenied", large.Error.UserErrorMessage);
        var reason = Assert.IsType<PyTuple>(ErrorArgument(large, "reason"));
        Assert.Equal((101L, "UI/Station/StationManagment/ShipTooLarge"), (((PyInt)reason.Items[0]).Value, JsSemantics.StringValue(reason.Items[1])));
        Assert.Single(Docks(rig));
        Assert.True(rig.Space.IsInSpace(session), "a refused docking leaves the ship where it is");
    }
}
