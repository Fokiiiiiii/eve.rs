using Eve.Services.Slash;

namespace Eve.Services.Dogma.Tests;

/// <summary>
/// The teleport commands (<c>/solar</c>, <c>/tele</c>) without a database: a fake host relocation names the systems and the pilots and records the moves, so the
/// words, the usage checks and the choice of destination are the commands' own.
/// </summary>
public sealed class TeleportCommandTests
{
    private static readonly GmDestination Beside = new(30000142, "Jita", [1_000.0, 2_000.0, 3_000.0], [-1.0, 0.0, 0.0]);

    private sealed class FakeRelocation : IGmRelocation
    {
        public Dictionary<string, GmSolarSystem> Systems { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, GmPilot> Pilots { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Where a connected pilot is (null: in no system).</summary>
        public GmDestination? Near { get; set; }

        /// <summary>Where a connected pilot is exactly, by session ID (missing: in no system).</summary>
        public Dictionary<long, GmDestination> Places { get; } = [];

        /// <summary>What a move is answered with: null (done) or the words of a refusal.</summary>
        public string? Refusal { get; set; }

        public bool PublishSpaceSession { get; init; }

        public List<(long Session, GmDestination Destination)> Moves { get; } = [];

        public Task<GmSolarSystem?> FindSolarSystemAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(Systems.GetValueOrDefault(token));

        public Task<GmPilot?> FindPilotAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(Pilots.GetValueOrDefault(token));

        public Task<GmDestination?> DestinationNearAsync(ClientSession pilot, CancellationToken cancellationToken) => Task.FromResult(Near);

        public Task<GmDestination?> PlaceOfAsync(ClientSession pilot, CancellationToken cancellationToken) =>
            Task.FromResult(Places.GetValueOrDefault(pilot.SessionId));

        /// <summary>Where an item of the caller's system is, by item ID (missing: the simulation does not know it there).</summary>
        public Dictionary<long, GmDestination> Items { get; } = [];

        public Dictionary<long, GmDestination> Stations { get; } = [];

        public Dictionary<long, GmDestination> Structures { get; } = [];

        public Task<GmDestination?> StationAsync(long stationId, CancellationToken cancellationToken) =>
            Task.FromResult(Stations.GetValueOrDefault(stationId));

        public Task<GmDestination?> StructureAsync(long structureId, CancellationToken cancellationToken) =>
            Task.FromResult(Structures.GetValueOrDefault(structureId));

        public Task<GmDestination?> ItemPlaceAsync(ClientSession caller, long itemId, CancellationToken cancellationToken) =>
            Task.FromResult(Items.GetValueOrDefault(itemId));

        public Task<string?> MoveAsync(ClientSession session, GmDestination destination, CancellationToken cancellationToken)
        {
            Moves.Add((session.SessionId, destination));
            if (Refusal is null && PublishSpaceSession)
                session.Change(("stationid", Eve.Marshal.PyNone.Instance),
                    ("structureid", Eve.Marshal.PyNone.Instance),
                    ("solarsystemid", new Eve.Marshal.PyInt(destination.SolarSystemId)));
            return Task.FromResult(Refusal);
        }
    }

    private static FakeRelocation WithJita()
    {
        var relocation = new FakeRelocation();
        relocation.Systems["Jita"] = new GmSolarSystem(30000142, "Jita");
        return relocation;
    }

    [Theory]
    [InlineData("/moveme 30004759")]
    [InlineData("/moveme 1dq1-a")]
    public async Task Move_me_dispatch_accepts_the_ID_and_name_of_a_listed_system(string command)
    {
        var relocation = new FakeRelocation { PublishSpaceSession = true };
        var system = new GmSolarSystem(30004759, "1DQ1-A");
        relocation.Systems["30004759"] = system;
        relocation.Systems[system.Name] = system;
        var registry = new ServiceRegistry();
        registry.Register(new SlashService(new ShipHealthCommands(null!, null!, () => 0),
            teleport: new TeleportCommands(relocation, moveMeLocations: () => [system.Name])));
        var session = Rig.Session(1001);
        session.Set("accountRole", new Eve.Marshal.PyLong(GameMasterRoles.Qa));

        var answer = await registry.Lookup("slash")!.CallAsync(new ServiceCall
        {
            Method = "SlashCmd",
            Args = [new Eve.Marshal.PyStr(command)],
            Session = session,
        });

        Assert.Equal(new Eve.Marshal.PyStr("Moved to 1DQ1-A."), answer);
        Assert.Equal((session.SessionId, new GmDestination(system.Id, system.Name)), Assert.Single(relocation.Moves));
    }

    [Fact]
    public async Task Move_me_refuses_when_the_destination_space_session_was_not_published()
    {
        var relocation = WithJita();
        var session = Rig.Session(1001);
        session.Set("solarsystemid", new Eve.Marshal.PyInt(30002544));

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            new TeleportCommands(relocation, moveMeLocations: () => ["Jita"]).MoveMeAsync(session, "Jita", default));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal(30002544, session.GetInt("solarsystemid"));
        Assert.Single(relocation.Moves);
    }

    [Fact]
    public async Task Solar_without_a_name_gives_the_usage()
    {
        var relocation = WithJita();

        Assert.Equal(TeleportCommands.SolarUsage, await new TeleportCommands(relocation).SolarAsync(Rig.Session(1001), "  ", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Solar_needs_a_selected_character()
    {
        var relocation = WithJita();

        Assert.Equal("Select a character before using /solar.", await new TeleportCommands(relocation).SolarAsync(Rig.Session(null), "Jita", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Solar_names_a_system_it_cannot_find_and_moves_nobody()
    {
        var relocation = WithJita();

        Assert.Equal("Solar system not found: Nowhere.", await new TeleportCommands(relocation).SolarAsync(Rig.Session(1001), "Nowhere", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Solar_moves_the_pilot_to_the_anchor_of_the_system_and_names_it()
    {
        var relocation = WithJita();

        var answer = await new TeleportCommands(relocation).SolarAsync(Rig.Session(1001, id: 5), "Jita", default);

        Assert.Equal("Teleported to Jita (30000142).", answer);
        var (session, destination) = Assert.Single(relocation.Moves);
        Assert.Equal(5, session);
        Assert.Equal((30000142, "Jita", null, null), (destination.SolarSystemId, destination.SolarSystemName, destination.Position, destination.Direction));
    }

    [Fact]
    public async Task Solar_moves_to_the_first_stargate_anchor_when_static_data_provides_one()
    {
        var relocation = new FakeRelocation();
        relocation.Systems["Gateworld"] = new GmSolarSystem(30000142, "Gateworld", [6_000, 8_000, 0], [0.6, 0.8, 0], "Gate A");

        var answer = await new TeleportCommands(relocation).SolarAsync(Rig.Session(1001), "Gateworld", default);

        Assert.Equal("Teleported to Gateworld (30000142) near stargate Gate A.", answer);
        var destination = Assert.Single(relocation.Moves).Destination;
        Assert.Equal(new double[] { 6_000, 8_000, 0 }, destination.Position!.ToArray());
        Assert.Equal(new double[] { 0.6, 0.8, 0 }, destination.Direction!.ToArray());
    }

    [Fact]
    public async Task Solar_gives_the_refusal_of_the_move_as_it_is()
    {
        var relocation = WithJita();
        relocation.Refusal = "Space is not available right now. Try again in a moment.";

        Assert.Equal(relocation.Refusal, await new TeleportCommands(relocation).SolarAsync(Rig.Session(1001), "Jita", default));
    }

    [Fact]
    public async Task Tele_without_a_target_gives_the_usage()
    {
        var relocation = new FakeRelocation();

        Assert.Equal(TeleportCommands.TeleUsage, await new TeleportCommands(relocation).TeleAsync(Rig.Session(1001), "", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Tele_names_a_character_it_cannot_find()
    {
        var relocation = new FakeRelocation();

        Assert.Equal("Character not found: Nobody.", await new TeleportCommands(relocation).TeleAsync(Rig.Session(1001), "Nobody", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Tele_to_a_character_that_is_not_connected_moves_nobody()
    {
        var relocation = new FakeRelocation();
        relocation.Pilots["Alt"] = new GmPilot(7, null);

        Assert.Equal("Character 7 is not currently connected.", await new TeleportCommands(relocation).TeleAsync(Rig.Session(1001), "Alt", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Tele_to_a_connected_character_in_no_system_moves_nobody()
    {
        var relocation = new FakeRelocation();
        relocation.Pilots["Alt"] = new GmPilot(7, Rig.Session(7, id: 2));

        Assert.Equal("Could not resolve a live location for character 7.", await new TeleportCommands(relocation).TeleAsync(Rig.Session(1001), "Alt", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Tele_moves_the_pilot_to_the_place_beside_the_target_and_names_it()
    {
        var relocation = WithJita();
        relocation.Pilots["Alt"] = new GmPilot(7, Rig.Session(7, id: 2));
        relocation.Near = Beside;

        var answer = await new TeleportCommands(relocation).TeleAsync(Rig.Session(1001, id: 5), "Alt", default);

        Assert.Equal("Teleported to character 7 in Jita (30000142).", answer);
        var (session, destination) = Assert.Single(relocation.Moves);
        Assert.Equal(5, session);
        Assert.Same(Beside, destination);
    }

    [Fact]
    public async Task Tele_me_moves_the_pilot_to_its_own_place_as_the_destination_near_itself()
    {
        var relocation = new FakeRelocation { Near = Beside };

        var answer = await new TeleportCommands(relocation).TeleAsync(Rig.Session(1001, id: 5), "me", default);

        Assert.Equal("Teleported to character 1001 in Jita (30000142).", answer);
        Assert.Equal(5, Assert.Single(relocation.Moves).Session);
    }

    private static GmDestination InSpace(double x, double y, double z) => new(30000142, "Jita", [x, y, z]);

    [Fact]
    public async Task Tr_station_selects_a_docked_destination_and_offset_selects_a_space_point()
    {
        var relocation = WithJita();
        relocation.Stations[42] = new GmDestination(30000142, "Jita", [10, 20, 30], StationId: 42);
        var commands = new TeleportCommands(relocation);
        var session = Rig.Session(1001, id: 5);

        await commands.TrAsync(session, "me 42", default);
        Assert.Equal(42, Assert.Single(relocation.Moves).Destination.StationId);

        await commands.TrAsync(session, "me 42 offset=1,2,3", default);
        var destination = relocation.Moves[1].Destination;
        Assert.Null(destination.StationId);
        Assert.Equal(new double[] { 11, 22, 33 }, destination.Position);
    }

    [Fact]
    public async Task Tr_structure_id_resolves_to_a_structure_destination()
    {
        var relocation = WithJita();
        relocation.Structures[42] = new GmDestination(30000142, "Jita", StructureId: 42);

        await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me 42", default);

        Assert.Equal(42, Assert.Single(relocation.Moves).Destination.StructureId);
    }

    [Fact]
    public async Task Tr_item_uses_its_position_and_unknown_item_is_refused()
    {
        var relocation = WithJita();
        relocation.Items[99] = InSpace(10, 20, 30);
        await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me 99 offset=1,2,3", default);
        Assert.Equal(new double[] { 11, 22, 33 }, Assert.Single(relocation.Moves).Destination.Position!.ToArray());
        Assert.Equal("Transport destination not found: 98.", await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me 98", default));
        Assert.Single(relocation.Moves);
    }

    [Fact]
    public async Task Tr_to_an_item_alone_has_a_direction_which_the_simulation_needs()
    {
        var relocation = WithJita();
        relocation.Items[99] = new GmDestination(30000142, "Jita", [10, 20, 30]);
        await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me 99", default);
        var destination = Assert.Single(relocation.Moves).Destination;
        Assert.Equal([10d, 20d, 30d], destination.Position!);
        Assert.Contains(destination.Direction!, axis => axis != 0);
    }

    [Fact]
    public async Task Tr_without_a_destination_gives_the_usage()
    {
        var relocation = WithJita();

        Assert.Equal(TeleportCommands.TrUsage, await new TeleportCommands(relocation).TrAsync(Rig.Session(1001), "me", default));
        Assert.Equal(TeleportCommands.TrUsage, await new TeleportCommands(relocation).TrAsync(Rig.Session(1001), "me noblock", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Tr_needs_a_selected_character_and_a_known_target()
    {
        var relocation = WithJita();

        Assert.Equal("Select a character before using /tr.", await new TeleportCommands(relocation).TrAsync(Rig.Session(null), "me Jita", default));
        Assert.Equal("Transport target not found: Nobody.", await new TeleportCommands(relocation).TrAsync(Rig.Session(1001), "Nobody Jita", default));
        relocation.Pilots["Alt"] = new GmPilot(7, null);
        Assert.Equal("Character 7 is not currently connected.", await new TeleportCommands(relocation).TrAsync(Rig.Session(1001), "Alt Jita", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Tr_to_a_system_moves_the_caller_to_its_anchor_and_names_it()
    {
        var relocation = WithJita();

        var answer = await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me Jita noblock", default);

        Assert.Equal("Transported me to Jita (30000142).", answer);
        var (session, destination) = Assert.Single(relocation.Moves);
        Assert.Equal(5, session);
        Assert.Equal(30000142, destination.SolarSystemId);
        Assert.Null(destination.Position);
    }

    [Fact]
    public async Task Tr_moves_another_character_not_the_caller()
    {
        var relocation = WithJita();
        relocation.Pilots["Alt"] = new GmPilot(7, Rig.Session(7, id: 2));

        var answer = await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "Alt Jita", default);

        Assert.Equal("Transported character 7 to Jita (30000142).", answer);
        Assert.Equal(2, Assert.Single(relocation.Moves).Session);
    }

    [Fact]
    public async Task Tr_pos_places_the_pilot_in_its_own_system_at_the_point()
    {
        var relocation = WithJita();
        relocation.Places[5] = InSpace(0, 0, 0);

        var answer = await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me pos=1000,2000.5,-3000", default);

        Assert.Equal("Transported me to (1000, 2000.5, -3000).", answer);
        var (session, destination) = Assert.Single(relocation.Moves);
        Assert.Equal(5, session);
        Assert.Equal(30000142, destination.SolarSystemId);
        Assert.Equal(new double[] { 1000, 2000.5, -3000 }, destination.Position!.ToArray());
        Assert.Equal(new double[] { 1, 0, 0 }, destination.Direction);
    }

    [Fact]
    public async Task Tr_raw_coordinates_are_the_same_point()
    {
        var relocation = WithJita();
        relocation.Places[5] = InSpace(0, 0, 0);

        await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me 1 2 3", default);

        Assert.Equal(new double[] { 1, 2, 3 }, Assert.Single(relocation.Moves).Destination.Position!.ToArray());
    }

    [Fact]
    public async Task Tr_a_point_with_no_system_context_moves_nobody()
    {
        var relocation = WithJita();

        Assert.Equal("Could not resolve a solar-system context for /tr pos=...",
            await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me pos=1,2,3", default));
        Assert.Equal("Could not resolve a solar-system context for raw /tr coordinates.",
            await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me 1 2 3", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Tr_offset_is_from_the_pilots_own_place()
    {
        var relocation = WithJita();
        relocation.Places[5] = InSpace(100, 200, 300);

        var answer = await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me offset=32000,-1,0", default);

        Assert.Equal("Transported me to (32100, 199, 300).", answer);
        Assert.Equal(new double[] { 32100, 199, 300 }, Assert.Single(relocation.Moves).Destination.Position!.ToArray());
    }

    [Fact]
    public async Task Tr_offset_from_a_docked_pilot_has_no_anchor_and_moves_nobody()
    {
        var relocation = WithJita();
        relocation.Places[5] = new GmDestination(30000142, "Jita");

        Assert.Equal("Could not apply /tr offset=... because the target has no in-space anchor.",
            await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me offset=1,2,3", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Tr_offset_from_a_named_location_uses_its_point_and_refuses_a_system()
    {
        var relocation = WithJita();
        relocation.Pilots["Alt"] = new GmPilot(7, Rig.Session(7, id: 2));
        relocation.Places[2] = InSpace(10, 20, 30);

        await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me Alt offset=1,1,1", default);
        Assert.Equal(new double[] { 11, 21, 31 }, Assert.Single(relocation.Moves).Destination.Position!.ToArray());

        Assert.Equal("Could not apply /tr offset=... to that destination.",
            await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me Jita offset=1,1,1", default));
        Assert.Single(relocation.Moves);
    }

    [Fact]
    public async Task Tr_names_a_destination_it_cannot_find()
    {
        var relocation = WithJita();

        Assert.Equal("Transport destination not found: Nowhere.",
            await new TeleportCommands(relocation).TrAsync(Rig.Session(1001, id: 5), "me Nowhere", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Warpto_needs_an_item_number_and_a_selected_character()
    {
        var relocation = WithJita();
        relocation.Places[5] = InSpace(0, 0, 0);
        relocation.Items[99] = InSpace(10, 20, 30);

        Assert.Equal(TeleportCommands.WarpToUsage, await new TeleportCommands(relocation).WarpToAsync(Rig.Session(1001, id: 5), "Jita", default));
        Assert.Equal("Select a character before using /warpto.", await new TeleportCommands(relocation).WarpToAsync(Rig.Session(null), "99", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Warpto_from_a_docked_pilot_or_to_an_item_the_system_does_not_know_moves_nobody()
    {
        var relocation = WithJita();
        relocation.Items[99] = InSpace(10, 20, 30);

        Assert.Equal("Undock before using /warpto.", await new TeleportCommands(relocation).WarpToAsync(Rig.Session(1001, id: 5), "99", default));
        relocation.Places[5] = InSpace(0, 0, 0);
        Assert.Equal("Item not found in your solar system: 77.", await new TeleportCommands(relocation).WarpToAsync(Rig.Session(1001, id: 5), "77", default));
        Assert.Empty(relocation.Moves);
    }

    [Fact]
    public async Task Warpto_puts_the_pilot_off_the_item_facing_it_and_names_it()
    {
        var relocation = WithJita();
        relocation.Places[5] = InSpace(0, 0, 0);
        relocation.Items[99] = InSpace(10, 20, 30);

        var answer = await new TeleportCommands(relocation).WarpToAsync(Rig.Session(1001, id: 5), "99", default);

        Assert.Equal("Warped to item 99 in Jita (30000142).", answer);
        var (session, destination) = Assert.Single(relocation.Moves);
        Assert.Equal(5, session);
        Assert.Equal(new double[] { 2510, 20, 30 }, destination.Position!.ToArray());
        Assert.Equal(new double[] { -1, 0, 0 }, destination.Direction!.ToArray());
    }

    [Fact]
    public async Task Warpto_wormhole_resolves_the_active_local_mouth_and_moves_to_its_live_position()
    {
        var relocation = WithJita();
        relocation.Places[5] = InSpace(0, 0, 0);
        relocation.Items[99] = InSpace(10, 20, 30);
        long? mouth = null;
        var commands = new TeleportCommands(relocation, (_, _) => Task.FromResult(mouth));
        var session = Rig.Session(1001, id: 5);

        Assert.Equal("No active wormhole in your solar system.", await commands.WarpToAsync(session, "wormhole", default));
        Assert.Empty(relocation.Moves);
        mouth = 99;
        Assert.Equal("Warped to item 99 in Jita (30000142).", await commands.WarpToAsync(session, "wormhole", default));
        var move = Assert.Single(relocation.Moves);
        Assert.Equal(new double[] { 2510, 20, 30 }, move.Destination.Position!.ToArray());
    }
}
