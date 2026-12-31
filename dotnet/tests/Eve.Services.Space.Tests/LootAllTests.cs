using Eve.Characters;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// "Loot All" (<c>invbroker</c> <c>MultiAdd</c>, recorded in <c>loot.json</c>): everything asked for goes from a can or a wreck into the hold at once, all or nothing for room, and the client is told
/// once for the batch what it is told for each item of a single move.
/// </summary>
public class LootAllTests
{
    private const int Tritanium = 34, Pyerite = 35;

    private sealed record Flying(Rig Rig, ClientSession Session, Created Character, long First, long Second, long Can);

    /// <summary>A pilot in space whose tritanium (100) and pyerite (60) are jettisoned into one can.</summary>
    private static async Task<Flying> WithACanAsync(Rig rig, long tritanium = 100, long pyerite = 60)
    {
        var character = await rig.NewCharacterAsync();
        var first = (await rig.Ships.GrantAsync(character.CharacterId, Tritanium, tritanium, singleton: false))!.Single().After;
        var second = (await rig.Ships.GrantAsync(character.CharacterId, Pyerite, pyerite, singleton: false))!.Single().After;
        foreach (var stack in new[] { first, second })
        {
            Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, stack.Id, Rig.Station, character.ShipId, Eve.Ships.CharacterShips.CargoFlag, null));
        }
        var session = await rig.SessionAsync(character, 1);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        var space = await rig.BindShipInSpaceAsync(session);
        await rig.ShipCallAsync(session, "Jettison", space, new PyList([InventoryWire.Id(first.Id), InventoryWire.Id(second.Id)]));
        var can = rig.Sim.Heard.OfType<SimPlaceContainer>().Last().ContainerId;
        Events.Of(session);
        return new Flying(rig, session, character, first.Id, second.Id, can);
    }

    private static (string Name, Dictionary<string, PyValue> Values) UserError(MachoWrappedException error)
    {
        var args = ((PyTuple)((PyObjectEx)error.Error.Payload).Header is PyTuple header ? (PyTuple)header.Items[1] : throw new InvalidOperationException()).Items;
        return (JsSemantics.StringValue(args[0])!, ((PyDict)args[1]).Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value));
    }

    private static Task<bool?> LootAsync(Flying f, params long[] ids) =>
        f.Rig.Containers.MoveAllAsync(f.Session, ids, f.Can, f.Character.ShipId, CancellationToken.None);

    private const long WreckOwner = 777_000_001;

    private static async Task<Item> ForeignWreckAsync(Flying f, long corporationId, long fleetId, params long[] contents)
    {
        var rig = f.Rig;
        var system = rig.Space.SolarSystemOf(f.Session)!.Value;
        const int typeId = 26506;
        await rig.Statics.EnsureTypesAsync([typeId]);
        var can = (await rig.SpaceItems.GetAsync(f.Can))!;
        long wreckId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            wreckId = await rig.Items.CreateAsync(connection, transaction, new(typeId, WreckOwner, system, ItemFlags.InSpace, Singleton: true));
            foreach (var id in contents)
                await rig.Items.MoveToOwnerAsync(connection, transaction, id, WreckOwner, wreckId, ItemFlags.Cargo);
            await transaction.CommitAsync();
        }
        await rig.SpaceItems.SaveAsync(can with
        {
            ItemId = wreckId, GroupId = 186, CharacterId = WreckOwner, CorporationId = corporationId, LootFleetId = fleetId,
        });
        return (await rig.Items.GetAsync(wreckId))!;
    }

    [PgTheory]
    [InlineData(0.0)]
    [InlineData(-0.5)]
    public async Task Nullsec_allows_viewing_taking_and_abandoning_foreign_wreck_loot(double security)
    {
        await using var rig = await Rig.CreateAsync(homeSystemSecurity: security);
        var f = await WithACanAsync(rig);
        var first = await ForeignWreckAsync(f, 98_000_002, 0, f.First);
        var second = await ForeignWreckAsync(f, 98_000_003, 0, f.Second);

        Assert.Equal(security, rig.Space.SecurityOfSystem(rig.Space.SolarSystemOf(f.Session)!.Value));
        Assert.True(await rig.Containers.MayViewFromAsync(f.Session, first, default));
        Assert.Equal(f.First, await rig.Containers.MoveAsync(f.Session, f.First, first.Id, f.Character.ShipId, null, default));
        Assert.True(await rig.Containers.MoveAllAsync(f.Session, [f.Second], second.Id, f.Character.ShipId, default));
        await rig.Containers.AbandonLootAsync(f.Session, [first.Id, second.Id], default);
        Assert.Equal(0L, (await rig.SpaceItems.GetAsync(first.Id))!.CharacterId);
        Assert.Equal(0L, (await rig.SpaceItems.GetAsync(second.Id))!.CharacterId);
    }

    [PgFact]
    public async Task Shared_npc_corporation_grants_no_wreck_rights_but_shared_fleet_grants_take_and_tractor_rights()
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);
        var characterId = f.Character.CharacterId;
        var schema = $"cwl_{Guid.NewGuid():N}"[..16];
        rig.KeepSchemas(schema);
        await Eve.Crimewatch.PgCrimewatchStore.MigrateAsync(rig.Source, schema);
        var crimewatch = new Eve.Crimewatch.PgCrimewatchStore(rig.Source, schema);
        rig.Containers.CrimewatchStore = crimewatch;
        await crimewatch.SetSafetyAsync(characterId, Eve.Crimewatch.SafetyLevel.Full, rig.Now);
        var corporation = (await rig.Characters.GetAsync(characterId))!.CorporationId;
        Assert.InRange(corporation, 1_000_000L, 1_999_999L);
        const long fleetId = 42;
        var npcCorp = await ForeignWreckAsync(f, corporation, 0, f.First);
        var fleet = await ForeignWreckAsync(f, 98_000_002, fleetId, f.Second);
        rig.Space.FleetIdOfAsync = (member, _) => Task.FromResult<long?>(member == characterId ? fleetId : null);

        Assert.False(await rig.Containers.MayTakeFromAsync(f.Session, npcCorp, default));
        Assert.False(await rig.Space.MayPullAsync!(characterId, npcCorp.Id, default));
        var (refusal, refusalValues) = UserError(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Containers.MoveAsync(f.Session, f.First, npcCorp.Id, f.Character.ShipId, null, default)));
        Assert.Equal("LootTheftDeniedSafetyPreventsSuspect", refusal);
        Assert.Equal(new long[] { 4, npcCorp.TypeId },
            Assert.IsType<PyTuple>(refusalValues["containerName"]).Items.Select(Events.Number));
        Assert.True(await rig.Containers.MayTakeFromAsync(f.Session, fleet, default));
        Assert.True(await rig.Space.MayPullAsync!(characterId, fleet.Id, default));
        Assert.True(await rig.Containers.MoveAllAsync(f.Session, [f.Second], fleet.Id, f.Character.ShipId, default));
        Assert.False((await crimewatch.StateOfAsync(characterId)).IsSuspect(rig.Now));

        await crimewatch.SetSafetyAsync(characterId, Eve.Crimewatch.SafetyLevel.Partial, rig.Now);
        Assert.Equal(f.First, await rig.Containers.MoveAsync(f.Session, f.First, npcCorp.Id, f.Character.ShipId, null, default));
        Assert.True((await crimewatch.StateOfAsync(characterId)).IsSuspect(rig.Now));
    }

    [PgTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Launching_a_hull_from_foreign_loot_commits_assembly_and_the_suspect_flag(bool jetcan, bool singleton)
    {
        await using var rig = await Rig.CreateAsync(homeSystemSecurity: 0.5);
        var f = await WithACanAsync(rig);
        var characterId = f.Character.CharacterId;
        var schema = $"cwl_{Guid.NewGuid():N}"[..16];
        rig.KeepSchemas(schema);
        await Eve.Crimewatch.PgCrimewatchStore.MigrateAsync(rig.Source, schema);
        var crimewatch = new Eve.Crimewatch.PgCrimewatchStore(rig.Source, schema);
        rig.Containers.CrimewatchStore = crimewatch;
        var active = (await rig.Items.GetAsync(f.Character.ShipId))!;
        var hull = (await rig.Ships.GrantAsync(characterId, active.TypeId, 1, singleton: singleton))!.Single().After;
        var source = jetcan ? await ForeignJetcanWithHullAsync(f, hull.Id) : await ForeignWreckAsync(f, 98_000_002, 0, hull.Id);
        rig.Sim.PositionAnswers[source.Id] = [1000, 2000, 3000];
        Assert.True(await rig.Containers.MayViewFromAsync(f.Session, source, default));

        await crimewatch.SetSafetyAsync(characterId, Eve.Crimewatch.SafetyLevel.Full, rig.Now);
        var blocked = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(f.Session, source.Id, hull.Id, default));
        var error = UserError(blocked);
        Assert.Equal("LootTheftDeniedSafetyPreventsSuspect", error.Name);
        var container = Assert.Single(error.Values);
        Assert.Equal("containerName", container.Key);
        var formatted = Assert.IsType<PyTuple>(container.Value);
        Assert.Equal(new PyInt(4), formatted.Items[0]);
        Assert.Equal(new PyInt(source.TypeId), formatted.Items[1]);
        var stored = (await rig.Items.GetAsync(hull.Id))!;
        Assert.Equal(source.Id, stored.LocationId);
        Assert.Equal(singleton, stored.Singleton);
        Assert.False((await crimewatch.StateOfAsync(characterId)).IsSuspect(rig.Now));

        await crimewatch.SetSafetyAsync(characterId, Eve.Crimewatch.SafetyLevel.Partial, rig.Now);
        await rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(f.Session, source.Id, hull.Id, default);

        var launched = (await rig.Items.GetAsync(hull.Id))!;
        Assert.Equal(source.LocationId, launched.LocationId);
        Assert.Equal(WreckOwner, launched.OwnerId);
        Assert.True(launched.Singleton);
        Assert.Equal(1, launched.Quantity);
        Assert.Contains(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == hull.Id);
        Assert.Equal(source.Id, (await rig.SpaceItems.GetAsync(hull.Id))!.SourceContainerId);
        Assert.True((await crimewatch.StateOfAsync(characterId)).IsSuspect(rig.Now));
    }

    [PgFact]
    public async Task Launching_from_a_packaged_wreck_stack_keeps_the_request_id_and_leaves_the_remainder()
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);
        var active = (await rig.Items.GetAsync(f.Character.ShipId))!;
        var stack = (await rig.Ships.GrantAsync(f.Character.CharacterId, active.TypeId, 3, singleton: false))!.Single().After;
        var wreck = await ForeignWreckAsync(f, 98_000_002, 0, stack.Id);
        var rights = (await rig.SpaceItems.GetAsync(wreck.Id))!;
        await rig.SpaceItems.SaveAsync(rights with { CharacterId = 0, CorporationId = 0 });
        rig.Sim.PositionAnswers[wreck.Id] = [1000, 2000, 3000];

        await rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(f.Session, wreck.Id, stack.Id, default);
        await rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(f.Session, wreck.Id, stack.Id, default);

        var launched = (await rig.Items.GetAsync(stack.Id))!;
        Assert.Equal(wreck.LocationId, launched.LocationId);
        Assert.True(launched.Singleton);
        Assert.Equal(1L, launched.Quantity);
        Assert.Equal(wreck.Id, (await rig.SpaceItems.GetAsync(stack.Id))!.SourceContainerId);
        var remainder = Assert.Single(await rig.Items.InContainerAsync(wreck.Id));
        Assert.NotEqual(stack.Id, remainder.Id);
        Assert.False(remainder.Singleton);
        Assert.Equal((active.TypeId, WreckOwner, 2L), (remainder.TypeId, remainder.OwnerId, remainder.Quantity));
        Assert.Single(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == stack.Id);
    }

    private static async Task<Item> ForeignJetcanWithHullAsync(Flying flying, long hullId)
    {
        var rig = flying.Rig;
        var can = (await rig.Items.GetAsync(flying.Can))!;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveToOwnerAsync(connection, transaction, can.Id, WreckOwner, can.LocationId, can.Flag);
            await rig.Items.MoveToOwnerAsync(connection, transaction, hullId, WreckOwner, can.Id, ItemFlags.Cargo);
            await transaction.CommitAsync();
        }
        var rights = (await rig.SpaceItems.GetAsync(can.Id))!;
        await rig.SpaceItems.SaveAsync(rights with { CharacterId = WreckOwner, CorporationId = 98_000_002 });
        return can with { OwnerId = WreckOwner };
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Taking_an_assembled_container_from_a_wreck_transfers_the_items_inside(bool batch)
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);
        var wreck = await ForeignWreckAsync(f, 98_000_002, 0);
        await rig.SpaceItems.SaveAsync((await rig.SpaceItems.GetAsync(wreck.Id))! with { CharacterId = 0, CorporationId = 0 });
        const int smallStandardContainer = 3297;
        long container;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            container = await rig.Items.CreateAsync(connection, transaction,
                new(smallStandardContainer, WreckOwner, wreck.Id, ItemFlags.Hangar, Singleton: true));
            await rig.Items.MoveToOwnerAsync(connection, transaction, f.First, WreckOwner, container, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }

        if (batch)
            Assert.True(await rig.Containers.MoveAllAsync(f.Session, [container], wreck.Id, f.Character.ShipId, default));
        else
            Assert.Equal(container, await rig.Containers.MoveAsync(f.Session, container, wreck.Id, f.Character.ShipId, null, default));

        var item = (await rig.Items.GetAsync(f.First))!;
        Assert.Equal((f.Character.CharacterId, container, ItemFlags.Hangar, 100L), (item.OwnerId, item.LocationId, item.Flag, item.Quantity));
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fleet_loot_history_reports_committed_wreck_quantities_to_fleet_members(bool batch)
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);
        var member = await rig.NewCharacterAsync($"Test {Guid.NewGuid().ToString("N")[..8]}");
        var memberSession = await rig.SessionAsync(member, 2);
        var outsider = await rig.NewCharacterAsync($"Test {Guid.NewGuid().ToString("N")[..8]}");
        var outsiderSession = await rig.SessionAsync(outsider, 3);
        var fleetId = await rig.FleetStore.CreateAsync(f.Character.CharacterId);
        Assert.True(await rig.FleetStore.InviteAsync(fleetId, f.Character.CharacterId, member.CharacterId,
            FleetStore.NoUnit, FleetStore.NoUnit, FleetStore.Member));
        Assert.NotNull(await rig.FleetStore.JoinAsync(fleetId, member.CharacterId));
        rig.Space.FleetIdOfAsync = rig.FleetStore.FleetIdForCharacterAsync;
        rig.Containers.FleetMembersOfAsync = rig.FleetStore.MembersOfCharacterAsync;
        rig.Containers.FleetSessionOf = rig.CharacterSessions.Of;
        var wreck = await ForeignWreckAsync(f, 98_000_002, fleetId, f.First, f.Second);

        if (batch)
            Assert.True(await rig.Containers.MoveAllAsync(f.Session, [f.First, f.Second], wreck.Id, f.Character.ShipId,
                destinationFlag: null, quantity: 7, cancellationToken: default));
        else
            Assert.NotNull(await rig.Containers.MoveAsync(f.Session, f.First, wreck.Id, f.Character.ShipId, 7, default));

        foreach (var recipient in new[] { f.Session, memberSession })
        {
            var notice = Assert.Single(Events.Of(recipient), e => e.Name == "OnFleetLootEvent");
            Assert.Equal("fleetid", notice.IdType);
            var payload = Assert.IsType<PyDict>(Assert.Single(notice.Args));
            var expectedTypes = batch ? new[] { Tritanium, Pyerite } : new[] { Tritanium };
            Assert.Equal(expectedTypes, payload.Entries.Select(entry =>
            {
                var key = Assert.IsType<PyTuple>(entry.Key);
                Assert.Equal(f.Character.CharacterId, Events.Number(key.Items[0]));
                Assert.Equal(7L, Events.Number(entry.Value));
                return (int)Events.Number(key.Items[1]);
            }));
        }
        Assert.DoesNotContain(Events.Of(outsiderSession), e => e.Name == "OnFleetLootEvent");
        Assert.Equal(93L, (await rig.Items.GetAsync(f.First))!.Quantity);
    }

    [PgFact]
    public async Task MultiAdd_moves_multiple_stacks_from_the_ammunition_hold_to_cargo_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var first = (await rig.Ships.GrantAsync(character.CharacterId, 230, 10, singleton: false))!.Single().After;
        var second = (await rig.Ships.GrantAsync(character.CharacterId, 231, 20, singleton: false))!.Single().After;
        const int ammunitionHold = 143;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            foreach (var stack in new[] { first, second })
                await rig.Items.MoveAsync(connection, transaction, stack.Id, character.ShipId, ammunitionHold);
            await transaction.CommitAsync();
        }
        var session = await rig.SessionAsync(character);
        var ship = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", ship, InventoryWire.Id(character.ShipId), PyBool.False);
        await rig.BindBeyonceAsync(session);
        var inventory = Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [InventoryWire.Id(character.ShipId)]));
        Events.Of(session);

        Assert.Equal(PyBool.True, await rig.InventoryCallAsync(session, "MultiAdd", inventory,
            [new PyList([InventoryWire.Id(first.Id), InventoryWire.Id(second.Id)]), InventoryWire.Id(character.ShipId)],
            Py.Dict(("flag", new PyInt(ItemFlags.Cargo)))));

        foreach (var stack in new[] { first, second })
        {
            var item = (await rig.Items.GetAsync(stack.Id))!;
            Assert.Equal((character.ShipId, ItemFlags.Cargo, stack.Quantity), (item.LocationId, item.Flag, item.Quantity));
        }
        Assert.Equal(2, Events.Of(session).Count(e => e.Name == "OnItemChange"));
    }

    [PgFact]
    public async Task Loot_all_of_one_stack_uses_Add_on_the_same_ship_inventory_after_undocking()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Registry.Register(rig.Inventory);
        var character = await rig.NewCharacterAsync();
        var stack = (await rig.Ships.GrantAsync(character.CharacterId, Tritanium, 100, singleton: false))!.Single().After;
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(
            character.CharacterId, stack.Id, Rig.Station, character.ShipId, ItemFlags.Cargo, null));

        var session = await rig.SessionAsync(character);
        var ship = await rig.BindShipAsync(session);
        var dockedInventory = Assert.IsType<PyTuple>(await rig.WireCallAsync(session, "invbroker", "MachoBindObject",
            [Py.Tuple(new PyInt(Rig.Station), new PyInt(15)),
                Py.Tuple(new PyStr("GetInventoryFromId"), Py.Tuple(InventoryWire.Id(character.ShipId), new PyInt(0)), PyNone.Instance)]));
        var cargoOid = Rig.OidOf(dockedInventory.Items[1]);
        await rig.ShipCallAsync(session, "Undock", ship, InventoryWire.Id(character.ShipId), PyBool.False);
        Assert.Null(rig.Registry.Lookup(Rig.OidOf(dockedInventory.Items[0]), session));
        await rig.BindBeyonceAsync(session);
        var shipInSpace = await rig.BindShipInSpaceAsync(session);
        await rig.ShipCallAsync(session, "Jettison", shipInSpace, new PyList([InventoryWire.Id(stack.Id)]));
        var can = rig.Sim.Heard.OfType<SimPlaceContainer>().Last().ContainerId;

        var spaceInventory = Assert.IsType<PyTuple>(await rig.WireCallAsync(session, "invbroker", "MachoBindObject",
            [Py.Tuple(InventoryWire.Id(session.GetInt("solarsystemid")!.Value), new PyInt(5)),
                Py.Tuple(new PyStr("GetInventoryFromId"), Py.Tuple(InventoryWire.Id(can), new PyInt(0)), PyNone.Instance)]));
        var canOid = Rig.OidOf(spaceInventory.Items[1]);
        var rows = Assert.IsType<PyList>(await rig.WireCallAsync(session, "invbroker", "List", [], canOid));
        var lootedId = Assert.IsType<PyPackedRow>(Assert.Single(rows.Items)).Values[0];
        Assert.Equal(stack.Id, Events.Number(lootedId));
        Events.Of(session);

        var added = await rig.WireCallAsync(session, "invbroker", "Add", [lootedId, InventoryWire.Id(can)], cargoOid,
            Py.Dict(("qty", new PyInt(100)), ("flag", new PyInt(ItemFlags.Cargo)), ("machoVersion", new PyInt(1))));

        Assert.Equal(stack.Id, Events.Number(added));
        Assert.Equal(character.ShipId, (await rig.Items.GetAsync(stack.Id))!.LocationId);
        Assert.Null(await rig.Items.GetAsync(can));
        var changed = Assert.Single(Events.Of(session), e => e.Name == "OnItemsChanged" &&
            Events.Number(((PyPackedRow)((PyList)e.Args[0]).Items[0]).Values[0]) == stack.Id);
        var source = Assert.Single(Assert.IsType<PyDict>(changed.Args[1]).Entries, entry => Events.Number(entry.Key) == 3);
        Assert.Equal(can, Events.Number(source.Value));

        // The client's existing inventory lazily loads this row while applying the stack move.
        var self = Assert.IsType<PyPackedRow>(await rig.WireCallAsync(session, "invbroker", "GetSelfInvItem", [], canOid));
        Assert.Equal(can, Events.Number(self.Values[0]));
        Assert.Equal(Eve.Ships.CharacterShips.CargoContainerTypeId, Events.Number(self.Values[1]));
        Assert.Empty(Assert.IsType<PyList>(await rig.WireCallAsync(session, "invbroker", "List", [], canOid)).Items);
        var missing = await rig.WireReplyAsync(session, "invbroker", "GetInventoryFromId",
            [InventoryWire.Id(can), new PyInt(0)], Rig.OidOf(spaceInventory.Items[0]));
        Assert.Equal(MachoMessage.ErrorResponse, missing.Type);
        var payload = Assert.IsType<PyTuple>(missing.Payload);
        var wrapped = Assert.IsType<PySubStream>(Assert.Single(Assert.IsType<PyTuple>(payload.Items[2]).Items));
        var error = new MachoError((int)Assert.IsType<PyInt>(payload.Items[1]).Value, wrapped.Decoded!);
        Assert.Equal("FakeItemNotFound", error.UserErrorMessage);
    }

    [PgFact]
    public async Task Every_stack_goes_whole_into_the_hold_and_the_client_is_told_in_the_recorded_order_with_a_single_word_for_the_whole_batch()
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);
        var heard = rig.Sim.Heard.Count;

        Assert.True(await LootAsync(f, f.First, f.Second));

        // the stacks keep their ids and are the pilot's, in the hold
        var ship = f.Character.ShipId;
        foreach (var (id, type, quantity) in new[] { (f.First, Tritanium, 100L), (f.Second, Pyerite, 60L) })
        {
            var item = (await rig.Items.GetAsync(id))!;
            Assert.Equal((type, f.Character.CharacterId, ship, Eve.Ships.CharacterShips.CargoFlag, quantity), (item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.Quantity));
        }
        // the can is empty and goes: the item is gone and the scene is told, after it was told twice what is in it (once for each stack, as the reference does)
        Assert.Null(await rig.Items.GetAsync(f.Can));
        Assert.Equal(
            [new SimChangeWreck((ulong)f.Session.SessionId, f.Can, true), new SimChangeWreck((ulong)f.Session.SessionId, f.Can, true), new SimRemoveWreck(f.Can, 3)],
            rig.Sim.Heard.Skip(heard).OfType<SimMessage>().Where(m => m is SimChangeWreck or SimRemoveWreck));

        var events = Events.Of(f.Session);
        Assert.Equal(
            ["OnItemsChanged", "OnItemsChanged", "OnClientEvent_MoveFromCargoToHangar", "OnWreckLootAll", "OnItemsChanged"],
            events.Select(e => e.Name));
        // each stack as it was before: the place it left and the flag, to the character, with no place for the loot window
        foreach (var (e, id) in events.Take(2).Zip(new[] { f.First, f.Second }))
        {
            Assert.Equal("charid", e.IdType);
            Assert.Equal([(3L, f.Can), (4L, 0L)], ((PyDict)e.Args[1]).Entries.Select(x => (Events.Number(x.Key), Events.Number(x.Value))));
            Assert.IsType<PyNone>(e.Args[2]);
        }
        Assert.Equal([f.Can, ship, 5], events[2].Args.Select(Events.Number));
        // what the loot window closes over: the can and each item as it was in it
        var all = events[3];
        Assert.Equal("clientID", all.IdType);
        var window = (PyTuple)all.Args[0];
        Assert.Equal(("ItemFloatingCargo", f.Can), (JsSemantics.StringValue(window.Items[0]), Events.Number(window.Items[1])));
        var rows = ((PyTuple)all.Args[1]).Items.Cast<PyTuple>().ToList();
        Assert.Equal(
            [(f.First, Tritanium, f.Character.CharacterId, f.Can, 0L, 100L), (f.Second, Pyerite, f.Character.CharacterId, f.Can, 0L, 60L)],
            rows.Select(r => (Events.Number(r.Items[0]), (int)Events.Number(r.Items[1]), Events.Number(r.Items[2]), Events.Number(r.Items[3]), Events.Number(r.Items[4]), Events.Number(r.Items[5]))));
        // the can that goes: the item to the junkyard, its row without custom info
        Assert.Equal("charid", events[4].IdType);
        Assert.IsType<PyNone>(((PyPackedRow)((PyList)events[4].Args[0]).Items[0]).Values[^1]);
    }

    [PgFact]
    public async Task What_does_not_fit_together_is_refused_whole_with_the_room_that_is_left_and_the_room_it_takes_and_nothing_moves()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Statics.EnsureTypesAsync([Rig.Cockroach]);
        var capacity = rig.Statics.Type(Rig.Cockroach)!.Attributes[38];
        // The batch takes 124 m3; leave only 105 m3 free in the Cockroach hold.
        var f = await WithACanAsync(rig, tritanium: 11_000, pyerite: 1_400);
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var fillerQuantity = checked((long)Math.Round((capacity - 105) / 0.01));
        var filler = await rig.Items.CreateAsync(connection, transaction, new NewItem(Tritanium, f.Character.CharacterId, f.Character.ShipId, Eve.Ships.CharacterShips.CargoFlag, fillerQuantity));
        await transaction.CommitAsync();
        Events.Of(f.Session);
        var heard = rig.Sim.Heard.Count;

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => LootAsync(f, f.First, f.Second));

        var (name, values) = UserError(refused);
        Assert.Equal("NotEnoughCargoSpace", name);
        Assert.Equal((105L, 124L), (Events.Number(values["available"]), Events.Number(values["volume"])));
        Assert.Equal(f.Can, (await rig.Items.GetAsync(f.First))!.LocationId);
        Assert.Equal(f.Can, (await rig.Items.GetAsync(f.Second))!.LocationId);
        Assert.NotNull(await rig.Items.GetAsync(f.Can));
        Assert.Empty(Events.Of(f.Session));
        Assert.Empty(rig.Sim.Heard.Skip(heard).OfType<SimChangeWreck>());
        Assert.Equal(filler, (await rig.Items.GetAsync(filler))!.Id);
    }

    [PgFact]
    public async Task An_id_that_is_not_in_the_can_is_left_out_and_when_none_is_in_it_nothing_happens()
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);

        // one of the two and an id that is nothing: the one goes, the can keeps the other, and the window is not closed (nothing in "OnWreckLootAll")
        Assert.True(await LootAsync(f, f.First, 424242, f.First));

        Assert.Equal(f.Character.ShipId, (await rig.Items.GetAsync(f.First))!.LocationId);
        Assert.Equal(f.Can, (await rig.Items.GetAsync(f.Second))!.LocationId);
        Assert.Equal(["OnItemsChanged", "OnClientEvent_MoveFromCargoToHangar"], Events.Of(f.Session).Select(e => e.Name));
        Assert.NotNull(await rig.Items.GetAsync(f.Can));

        Assert.False(await LootAsync(f, 424242, f.First));
        Assert.Empty(Events.Of(f.Session));
    }

    [PgFact]
    public async Task A_container_that_cannot_be_opened_is_nothing_and_one_that_is_far_is_too_far()
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);

        // not a container of the scene
        Assert.Null(await rig.Containers.MoveAllAsync(f.Session, [f.First], f.Character.ShipId, f.Character.ShipId, CancellationToken.None));
        Assert.Null(await rig.Containers.MoveAllAsync(f.Session, [f.First], 12345, f.Character.ShipId, CancellationToken.None));
        // somewhere else than the pilot's own ship
        Assert.Null(await rig.Containers.MoveAllAsync(f.Session, [f.First], f.Can, f.Can, CancellationToken.None));
        // far from it
        rig.Sim.MeasureAnswer = 2501;
        Assert.Equal("NotCloseEnoughToLoot", UserError(await Assert.ThrowsAsync<MachoWrappedException>(() => LootAsync(f, f.First))).Name);
        rig.Sim.MeasureAnswer = 2500;
        Assert.Equal(f.Can, (await rig.Items.GetAsync(f.First))!.LocationId);
        Assert.Empty(Events.Of(f.Session));
    }

    [PgFact]
    public async Task What_is_in_a_can_that_is_not_the_pilots_or_its_corporations_is_not_taken_while_the_safety_is_on()
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);
        // the can is somebody else's (nobody the pilot shares a corporation with)
        var can = (await rig.Items.GetAsync(f.Can))!;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveToOwnerAsync(connection, transaction, can.Id, 777_000_001, can.LocationId, can.Flag);
            await transaction.CommitAsync();
        }
        var rights = (await rig.SpaceItems.GetAsync(can.Id))!;
        await rig.SpaceItems.SaveAsync(rights with { CharacterId = 777_000_001, CorporationId = 777_000_002 });

        Assert.Equal("SafetyActivated", UserError(await Assert.ThrowsAsync<MachoWrappedException>(() => LootAsync(f, f.First, f.Second))).Name);

        Assert.Equal(f.Can, (await rig.Items.GetAsync(f.First))!.LocationId);
        Assert.Empty(Events.Of(f.Session));
    }

    [PgFact]
    public async Task Ordinary_wreck_contents_are_visible_and_only_successful_unsafe_loot_sets_the_suspect_flag()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Registry.Register(rig.Inventory);
        var f = await WithACanAsync(rig);
        var character = f.Character.CharacterId;
        var system = rig.Space.SolarSystemOf(f.Session)!.Value;
        Assert.True(rig.Space.SecurityOfSystem(system) is > 0);
        var schema = $"cwl_{Guid.NewGuid():N}"[..16];
        rig.KeepSchemas(schema);
        await Eve.Crimewatch.PgCrimewatchStore.MigrateAsync(rig.Source, schema);
        var store = new Eve.Crimewatch.PgCrimewatchStore(rig.Source, schema);
        rig.Containers.CrimewatchStore = store;
        var synced = new List<long>();
        rig.Containers.SyncCrimewatchAsync = async (id, token) =>
        {
            Assert.True((await store.StateOfAsync(id, token)).IsSuspect(rig.Now));
            synced.Add(id);
        };

        const int wreckType = 26506;
        const long owner = 777_000_001;
        long wreck;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            wreck = await rig.Items.CreateAsync(connection, transaction, new(wreckType, owner, system, ItemFlags.InSpace, Singleton: true));
            foreach (var id in new[] { f.First, f.Second })
                await rig.Items.MoveToOwnerAsync(connection, transaction, id, owner, wreck, ItemFlags.Cargo);
            await transaction.CommitAsync();
        }

        var bound = Assert.IsType<PyTuple>(await rig.WireCallAsync(f.Session, "invbroker", "MachoBindObject",
            [Py.Tuple(InventoryWire.Id(system), new PyInt(5)),
                Py.Tuple(new PyStr("GetInventoryFromId"), Py.Tuple(InventoryWire.Id(wreck), new PyInt(0)), PyNone.Instance)]));
        var rows = Assert.IsType<PyList>(await rig.WireCallAsync(f.Session, "invbroker", "List", [], Rig.OidOf(bound.Items[1])));
        Assert.Equal(2, rows.Items.Count);

        Task<long?> Move(long item) => rig.Containers.MoveAsync(f.Session, item, wreck, f.Character.ShipId, null, CancellationToken.None);
        Task<bool?> MoveAll(params long[] items) => rig.Containers.MoveAllAsync(f.Session, items, wreck, f.Character.ShipId, CancellationToken.None);
        var singleRefused = await Assert.ThrowsAsync<MachoWrappedException>(() => Move(f.First));
        var batchRefused = await Assert.ThrowsAsync<MachoWrappedException>(() => MoveAll(f.First, f.Second));
        foreach (var refused in new[] { singleRefused, batchRefused })
        {
            var (name, values) = UserError(refused);
            Assert.Equal("LootTheftDeniedSafetyPreventsSuspect", name);
            var containerName = Assert.IsType<PyTuple>(values["containerName"]);
            Assert.Equal(new long[] { 4, wreckType }, containerName.Items.Select(Events.Number));
        }
        Assert.False((await store.StateOfAsync(character)).IsSuspect(rig.Now));
        Assert.Empty(synced);
        Assert.Equal(wreck, (await rig.Items.GetAsync(f.First))!.LocationId);
        Assert.Equal(wreck, (await rig.Items.GetAsync(f.Second))!.LocationId);

        await store.SetSafetyAsync(character, Eve.Crimewatch.SafetyLevel.Partial, rig.Now);
        Assert.Null(await Move(wreck));
        Assert.Equal(Eve.Crimewatch.Flag.None, (await store.StateOfAsync(character)).FlagAt(rig.Now));
        Assert.Equal(f.First, await Move(f.First));
        await store.SetSafetyAsync(character, Eve.Crimewatch.SafetyLevel.None, rig.Now);
        Assert.True(await MoveAll(f.Second));
        Assert.Equal(f.Character.ShipId, (await rig.Items.GetAsync(f.Second))!.LocationId);
        Assert.Equal(new[] { character, character }, synced);
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Taking_loot_from_a_legal_target_does_not_require_lowering_safety(bool limitedEngagement)
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);
        var character = f.Character.CharacterId;
        var schema = $"cwl_{Guid.NewGuid():N}"[..16];
        rig.KeepSchemas(schema);
        await Eve.Crimewatch.PgCrimewatchStore.MigrateAsync(rig.Source, schema);
        var store = new Eve.Crimewatch.PgCrimewatchStore(rig.Source, schema);
        rig.Containers.CrimewatchStore = store;
        var wreck = await ForeignWreckAsync(f, 777_000_002, 0, f.First, f.Second);
        rig.Space.WeaponTargetContextOf = (looter, owner, _) =>
        {
            Assert.Equal(character, looter);
            Assert.Equal(WreckOwner, owner);
            return Task.FromResult(new WeaponTargetContext(
                AttackerIsPlayer: true, TargetIsPlayerProperty: true,
                TargetIsSuspect: !limitedEngagement, ActiveLimitedEngagement: limitedEngagement));
        };

        Assert.Equal(Eve.Crimewatch.SafetyLevel.Full, await store.SafetyOfAsync(character));
        Assert.Equal(f.First, await rig.Containers.MoveAsync(
            f.Session, f.First, wreck.Id, f.Character.ShipId, null, CancellationToken.None));
        Assert.True(await rig.Containers.MoveAllAsync(
            f.Session, [f.Second], wreck.Id, f.Character.ShipId, CancellationToken.None));
        Assert.Equal(f.Character.ShipId, (await rig.Items.GetAsync(f.First))!.LocationId);
        Assert.Equal(f.Character.ShipId, (await rig.Items.GetAsync(f.Second))!.LocationId);
        Assert.Equal(Eve.Crimewatch.Flag.None, (await store.StateOfAsync(character)).FlagAt(rig.Now));
    }

    [PgFact]
    public async Task Abandon_all_releases_near_and_far_loot_without_extending_the_range_for_taking_it()
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);
        var near = (await rig.Items.GetAsync(f.Can))!;
        var rights = (await rig.SpaceItems.GetAsync(near.Id))!;
        long far;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            far = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(near.TypeId, near.OwnerId, near.LocationId, near.Flag, 1, true));
            await transaction.CommitAsync();
        }
        await rig.SpaceItems.SaveAsync(rights with { ItemId = far });
        rig.Sim.MeasureForItem = id => id == far ? 10_000 : 1000;

        await rig.Containers.AbandonLootAsync(f.Session, [near.Id, far], CancellationToken.None);

        foreach (var id in new[] { near.Id, far })
        {
            var abandoned = (await rig.SpaceItems.GetAsync(id))!;
            Assert.Equal((0L, 0L), (abandoned.CharacterId, abandoned.CorporationId));
        }
        Assert.Equal("NotCloseEnoughToOpen", UserError(await Assert.ThrowsAsync<MachoWrappedException>(
            () => rig.Containers.OpenAsync(f.Session, far, CancellationToken.None))).Name);
        Assert.Equal(near.Id, (await rig.Items.GetAsync(f.First))!.LocationId);
    }

    [PgFact]
    public async Task Abandon_loot_requires_existing_rights_is_idempotent_and_keeps_the_contents()
    {
        await using var rig = await Rig.CreateAsync();
        var f = await WithACanAsync(rig);
        var container = (await rig.Items.GetAsync(f.Can))!;
        var entity = new Eve.Services.Space.EntityService(rig.Drones, () => Rig.ClockMs, rig.Containers);
        var bound = (PyTuple)await entity.MachoBindObject(new Eve.Services.ServiceCall
        {
            Method = "MachoBindObject",
            Args = [Py.Tuple(new PyInt(f.Session.GetInt("solarsystemid")!.Value), new PyInt(5)), PyNone.Instance],
            Session = f.Session,
        });
        var call = new Eve.Services.ServiceCall
        {
            Method = "CmdAbandonLoot",
            Args = [new PyList([new PyLong(f.Can), new PyLong(f.Can)])],
            Session = f.Session,
            BoundObjectId = Rig.OidOf(bound.Items[0]),
        };
        var originalRights = (await rig.SpaceItems.GetAsync(container.Id))!;

        async Task SetContainerOwnerAsync(long ownerId)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Items.MoveToOwnerAsync(connection, transaction, container.Id, ownerId, container.LocationId, container.Flag);
            await transaction.CommitAsync();
            var rights = (await rig.SpaceItems.GetAsync(container.Id))!;
            if (rights is not { CharacterId: 0, CorporationId: 0, AllianceId: 0, WarFactionId: 0 })
            {
                await rig.SpaceItems.SaveAsync(rights with
                {
                    CharacterId = ownerId,
                    CorporationId = ownerId == f.Character.CharacterId ? originalRights.CorporationId : 777_000_002,
                });
            }
        }

        await SetContainerOwnerAsync(777_000_001);
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(async () => await entity.CmdAbandonLoot(call));
        Assert.Equal("AbandonWreckNotOwner", UserError(refused).Name);
        Assert.Equal(f.Can, (await rig.Items.GetAsync(f.First))!.LocationId);

        await SetContainerOwnerAsync(f.Character.CharacterId);
        Assert.Equal(PyNone.Instance, await entity.CmdAbandonLoot(call));
        Assert.Equal(PyNone.Instance, await entity.CmdAbandonLoot(call));
        Assert.Equal(f.Can, (await rig.Items.GetAsync(f.First))!.LocationId);
        Assert.Equal(f.Can, (await rig.Items.GetAsync(f.Second))!.LocationId);

        await SetContainerOwnerAsync(777_000_001);
        Assert.Equal(PyNone.Instance, await entity.CmdAbandonLoot(call));
        Assert.Equal(true, await LootAsync(f, f.First, f.Second));
        Assert.Equal(f.Character.ShipId, (await rig.Items.GetAsync(f.First))!.LocationId);
        Assert.Equal(f.Character.ShipId, (await rig.Items.GetAsync(f.Second))!.LocationId);
    }
}
