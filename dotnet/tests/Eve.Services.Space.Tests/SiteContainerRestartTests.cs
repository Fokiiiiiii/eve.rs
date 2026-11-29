using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class SiteContainerRestartTests
{
    private const long Site = 60_000_001;

    [PgTheory]
    [InlineData(306, false)]
    [InlineData(1207, true)]
    public async Task Hacked_site_cargo_can_be_listed_and_taken_through_the_client_inventory_calls(int group, bool relic)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Registry.Register(rig.Inventory);
        var hacker = await rig.NewCharacterAsync();
        var pilot = await rig.NewCharacterAsync("Loot Pilot", account: 2);
        var session = await rig.SessionAsync(pilot);
        var ship = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", ship, InventoryWire.Id(pilot.ShipId), PyBool.False);
        await rig.BindBeyonceAsync(session);
        var system = checked((int)session.GetInt("solarsystemid")!.Value);
        var flag = Py.Dict(("flag", new PyInt(ItemFlags.Cargo)));

        var schema = "site_wire_" + Guid.NewGuid().ToString("N")[..10];
        rig.KeepSchemas(schema);
        await SiteContainerStore.MigrateAsync(rig.Source, schema);
        var store = new SiteContainerStore(rig.Source, schema);
        rig.Containers.SiteContainers = store;
        rig.Items.Events = rig.Events;
        var hacks = new SiteContainerHacks(rig.Source, store, rig.Items, rig.Events, () => rig.Now, rig.Containers.RemoveSiteContainer);
        var cleared = new List<long>();
        rig.Events.Subscribe("test.site-wire.emptied", [PgItemStore.ItemMovedTopic], hacks.OnItemLeftAsync);
        rig.Events.Subscribe("test.site-wire.cleared", [SiteContainerTopics.Cleared], (context, _) =>
        {
            cleared.Add(context.Event.Json().GetProperty("container").GetInt64());
            return Task.CompletedTask;
        });
        await rig.Events.PumpAsync();

        var type = (await new Eve.Sde.SdeReader(rig.Source).ReadByFieldAsync("types", "groupID", [(long)group]))
            .OrderBy(row => row.Key).First();
        var typeId = checked((int)type.Key);
        long container;
        long otherContainer;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var row = new NewItem(typeId, 0, system, Eve.Ships.CharacterShips.InSpaceFlag, 1, true);
            container = await rig.Items.CreateAsync(connection, transaction, row);
            otherContainer = await rig.Items.CreateAsync(connection, transaction, row);
            await store.InsertAsync(connection, transaction, new[] { container, otherContainer }.Select(id =>
                new SiteContainerRecord(id, Site, system, "cache", relic, typeId, group,
                    [1_000d, 2_000d, 3_000d], 50, 1, 0, "secure", rig.Now + 86_400_000)));
            await transaction.CommitAsync();
        }
        await rig.Containers.RestoreSiteContainersAsync(system);

        var bound = Assert.IsType<PyTuple>(await rig.WireCallAsync(session, "invbroker", "MachoBindObject",
            [Py.Tuple(InventoryWire.Id(system), new PyInt(5)), PyNone.Instance]));
        var broker = Rig.OidOf(bound.Items[0]);
        var cargo = Rig.OidOf(await rig.WireCallAsync(session, "invbroker", "GetInventoryFromId",
            [InventoryWire.Id(pilot.ShipId), new PyInt(0)], broker));
        PyValue[] TransferArgs(long id) => [InventoryWire.Id(id), InventoryWire.Id(container)];
        async Task AssertRefusalAsync(string method, PyValue[] args, string oid, string expected, PyValue? kwargs = null)
        {
            var reply = await rig.WireReplyAsync(session, "invbroker", method, args, oid, kwargs);
            Assert.Equal(MachoMessage.ErrorResponse, reply.Type);
            var payload = Assert.IsType<PyTuple>(reply.Payload);
            var wrapped = Assert.IsType<PySubStream>(Assert.Single(Assert.IsType<PyTuple>(payload.Items[2]).Items));
            var error = new MachoError((int)Assert.IsType<PyInt>(payload.Items[1]).Value, wrapped.Decoded!);
            Assert.Equal(expected, error.UserErrorMessage);
            if (expected == "CustomNotify")
            {
                var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Payload).Header);
                var userArgs = Assert.IsType<PyTuple>(header.Items[1]);
                var notify = Assert.Single(Assert.IsType<PyDict>(userArgs.Items[1]).Entries, entry => entry.Key == new PyStr("notify"));
                Assert.Equal(new PyStr("Hack this container successfully before accessing its contents."), notify.Value);
            }
        }
        Task AssertOpenRefusalAsync(long id, string expected) =>
            AssertRefusalAsync("GetInventoryFromId", [InventoryWire.Id(id), new PyInt(0)], broker, expected);

        await AssertOpenRefusalAsync(container, "CustomNotify");
        var attempt = Guid.NewGuid();
        var target = Assert.IsType<HackableTarget>(await hacks.FindAsync(container, CancellationToken.None));
        Assert.True(await hacks.TryReserveAsync(target, attempt, hacker.CharacterId, session.SessionId, CancellationToken.None));
        Assert.NotEmpty(await hacks.EndedAsync(target, attempt, true, hacker.CharacterId, CancellationToken.None));
        await AssertOpenRefusalAsync(otherContainer, "CustomNotify");

        rig.Sim.MeasureAnswer = SpaceContainers.OpenRange + 1;
        await AssertOpenRefusalAsync(container, "NotCloseEnoughToOpen");
        rig.Sim.MeasureAnswer = SpaceContainers.OpenRange;
        var inventory = Rig.OidOf(await rig.WireCallAsync(session, "invbroker", "GetInventoryFromId",
            [InventoryWire.Id(container), new PyInt(0)], broker));
        var loot = await rig.Items.InContainerAsync(container);
        var listed = Assert.IsType<PyList>(await rig.WireCallAsync(session, "invbroker", "List", [], inventory));
        Assert.Equal(loot.Select(item => item.Id), listed.Items.Select(row => Events.Number(Assert.IsType<PyPackedRow>(row).Values[0])));
        Assert.NotEmpty(loot);

        var first = loot[0];
        rig.Sim.MeasureAnswer = SpaceContainers.OpenRange + 1;
        await AssertRefusalAsync("List", [], inventory, "NotCloseEnoughToOpen");
        await AssertRefusalAsync("Add", TransferArgs(first.Id), cargo, "NotCloseEnoughToLoot", flag);
        Assert.Equal(container, (await rig.Items.GetAsync(first.Id))!.LocationId);
        rig.Sim.MeasureAnswer = 100;
        Events.Of(session);
        var partialCount = relic ? loot.Count - 1 : Math.Min(1, loot.Count - 1);
        foreach (var piece in loot.Take(partialCount))
        {
            Assert.Equal(piece.Id, Events.Number(await rig.WireCallAsync(session, "invbroker", "Add", TransferArgs(piece.Id), cargo, flag)));
            Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnWreckLootAll");
            await DrainAsync(rig.Events);
            Assert.Equal("looted", (await store.GetAsync(container))!.State);
        }
        var finalBatch = loot.Skip(partialCount).ToArray();
        if (relic)
        {
            var last = Assert.Single(finalBatch);
            Assert.Equal(last.Id, Events.Number(await rig.WireCallAsync(session, "invbroker", "Add", TransferArgs(last.Id), cargo, flag)));
        }
        else
        {
            Assert.Equal(PyBool.True, await rig.WireCallAsync(session, "invbroker", "MultiAdd",
                [new PyList([.. finalBatch.Select(item => InventoryWire.Id(item.Id))]), InventoryWire.Id(container)], cargo, flag));
        }
        var events = Events.Of(session);
        var moved = Assert.Single(events, e => e.Name == "OnClientEvent_MoveFromCargoToHangar");
        var closed = Assert.Single(events, e => e.Name == "OnWreckLootAll");
        Assert.Equal([container, pilot.ShipId, (long)ItemFlags.Cargo], moved.Args.Select(Events.Number));
        var invId = Assert.IsType<PyTuple>(closed.Args[0]);
        // a Python 2 str comes back from the wire as bytes
        Assert.Equal("ItemFloatingCargo", System.Text.Encoding.ASCII.GetString(Assert.IsType<PyBytes>(invId.Items[0]).Value.Span));
        Assert.Equal(container, Events.Number(invId.Items[1]));
        var changes = events.TakeWhile(e => e != moved).Where(e => e.Name == "OnItemsChanged").ToArray();
        Assert.Equal(finalBatch.Select(item => item.Id),
            changes.Select(e => Events.Number(Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyList>(e.Args[0]).Items)).Values[0])));
        Assert.All(changes, e =>
        {
            var oldOwner = Assert.Single(Assert.IsType<PyDict>(e.Args[1]).Entries, entry => Events.Number(entry.Key) == 2);
            Assert.Equal(hacker.CharacterId, Events.Number(oldOwner.Value));
        });
        Assert.Contains(events.SkipWhile(e => e != moved).Skip(1), e => e == closed);
        foreach (var item in loot)
        {
            var stored = (await rig.Items.GetAsync(item.Id))!;
            Assert.Equal((pilot.ShipId, pilot.CharacterId, ItemFlags.Cargo), (stored.LocationId, stored.OwnerId, stored.Flag));
        }

        await DrainAsync(rig.Events);
        Assert.Equal([container], cleared);
        Assert.Single(rig.Sim.Heard.OfType<SimRemoveDeployed>(), removal => removal.DeployableId == container);
        Assert.Equal("cleared", (await store.GetAsync(container))!.State);
        Assert.Null(await rig.Items.GetAsync(container));
        Assert.Equal("secure", (await store.GetAsync(otherContainer))!.State);
        await AssertOpenRefusalAsync(container, "FakeItemNotFound");
        var self = Assert.IsType<PyPackedRow>(await rig.WireCallAsync(session, "invbroker", "GetSelfInvItem", [], inventory));
        Assert.Equal(container, Events.Number(self.Values[0]));
    }

    [PgFact]
    public async Task A_committed_inventory_move_clears_the_last_loot_and_survives_a_bus_restart()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Site Loot Pilot");
        Assert.Equal(Rig.Cockroach, (await rig.Items.GetAsync(pilot.ShipId))!.TypeId);
        var session = await rig.SessionAsync(pilot);
        var shipBinding = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", shipBinding,
            new Eve.Marshal.PyLong(session.GetInt("shipid")!.Value), Eve.Marshal.PyBool.False);
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);

        var schema = "site_rt_" + Guid.NewGuid().ToString("N")[..10];
        rig.KeepSchemas(schema);
        await SiteContainerStore.MigrateAsync(rig.Source, schema);
        var store = new SiteContainerStore(rig.Source, schema);
        var typeRows = await new Eve.Sde.SdeReader(rig.Source).ReadByFieldAsync("types", "groupID", new long[] { 306, 314, 1207 });
        var relicType = typeRows
            .Where(row => row.Doc.GetProperty("groupID").GetInt32() == 1207)
            .OrderBy(row => row.Key)
            .First();
        var containerTypeId = checked((int)relicType.Key);
        var groupId = relicType.Doc.GetProperty("groupID").GetInt32();
        long containerId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            containerId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(containerTypeId, 0, systemId, Eve.Ships.CharacterShips.InSpaceFlag, 1, true));
            await store.InsertAsync(connection, transaction,
            [
                new SiteContainerRecord(containerId, Site, systemId, "research_laboratory", true,
                    containerTypeId, groupId, [1_000d, 2_000d, 3_000d], 50, 4, 0, "secure", rig.Now + 86_400_000),
            ]);
            await transaction.CommitAsync();
        }

        rig.Items.Events = rig.Events;
        rig.Containers.SiteContainers = store;
        var removed = new List<long>();
        var cleared = new List<long>();

        Eve.Services.Space.SiteContainerHacks NewHacks(Eve.Events.EventBus events) =>
            new(rig.Source, new SiteContainerStore(rig.Source, schema), rig.Items, events, () => rig.Now, id =>
            {
                removed.Add(id);
                rig.Containers.RemoveSiteContainer(id);
            });

        void Subscribe(Eve.Events.EventBus events, Eve.Services.Space.SiteContainerHacks hacks)
        {
            events.Subscribe("site.container.emptied", [PgItemStore.ItemMovedTopic], hacks.OnItemLeftAsync);
            events.Subscribe("test.site-container-cleared", [SiteContainerTopics.Cleared], (context, _) =>
            {
                cleared.Add(context.Event.Json().GetProperty("container").GetInt64());
                return Task.CompletedTask;
            });
        }

        var hacks = NewHacks(rig.Events);
        Subscribe(rig.Events, hacks);
        await rig.Events.PumpAsync();

        var target = (await hacks.FindAsync(containerId, CancellationToken.None))!;
        var reservationId = Guid.NewGuid();
        Assert.True(await hacks.TryReserveAsync(target, reservationId, pilot.CharacterId, session.SessionId, CancellationToken.None));
        await hacks.EndedAsync(target, reservationId, won: true, pilot.CharacterId, CancellationToken.None);
        Assert.Equal("looted", (await store.GetAsync(containerId))!.State);
        Assert.Equal(0L, (await rig.Items.GetAsync(containerId))!.OwnerId);

        // Rebuilding the scene from persisted site state restores this still-looted ball.
        rig.Containers.RemoveSiteContainer(containerId);
        await rig.Containers.RestoreSiteContainersAsync(systemId);
        Assert.Contains(rig.Sim.Heard.OfType<Eve.Space.SimDeployed>(), deployed => deployed.DeployableId == containerId);

        var loot = (await rig.Items.InLocationAsync(containerId, pilot.CharacterId)).ToList();
        Assert.NotEmpty(loot);
        if (loot.Count == 1)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Items.CreateAsync(connection, transaction, new NewItem(34, pilot.CharacterId, containerId, ItemFlags.Hangar, 1, true));
            await transaction.CommitAsync();
            loot = (await rig.Items.InLocationAsync(containerId, pilot.CharacterId)).ToList();
        }

        // A rolled-back move leaves neither a changed item nor a durable move fact.
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, loot[0].Id, Rig.Station, ItemFlags.Hangar);
            await transaction.RollbackAsync();
        }
        await DrainAsync(rig.Events);
        Assert.Equal("looted", (await store.GetAsync(containerId))!.State);
        Assert.Empty(cleared);
        Assert.Empty(removed);

        var shipInventory = await rig.BindInventoryShipInSpaceAsync(session);
        foreach (var piece in loot.Take(loot.Count - 1))
        {
            var result = await rig.InventoryCallAsync(session, "MultiAdd", shipInventory,
                [new Eve.Marshal.PyList([new Eve.Marshal.PyLong(piece.Id)]), new Eve.Marshal.PyLong(containerId)]);
            Assert.Equal(Eve.Marshal.PyBool.True, result);
        }

        // Concurrent requests for the final stack serialize at CharacterShips; one commits and one observes no source item.
        var last = loot[^1];
        var concurrent = await Task.WhenAll(
            rig.Ships.MoveAllInSpaceAsync(pilot.CharacterId, [last.Id], containerId, Eve.Ships.CharacterShips.CargoFlag),
            rig.Ships.MoveAllInSpaceAsync(pilot.CharacterId, [last.Id], containerId, Eve.Ships.CharacterShips.CargoFlag));
        Assert.Single(concurrent, outcome => outcome is Eve.Ships.ShipChanged);
        Assert.Single(concurrent, outcome => outcome is Eve.Ships.NothingHappened);
        Assert.Equal("looted", (await store.GetAsync(containerId))!.State);

        var restartedBus = new Eve.Events.EventBus(
            rig.Source,
            new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema),
            new Eve.Events.EventBusOptions { MaxAttempts = 3 },
            rig.EventsSchema);
        var restartedStore = new SiteContainerStore(rig.Source, schema);
        var restartedHacks = NewHacks(restartedBus);
        rig.Containers.SiteContainers = restartedStore;
        rig.Containers.RemoveSiteContainer(containerId);
        await rig.Containers.RestoreSiteContainersAsync(systemId);
        Assert.Contains(rig.Sim.Heard.OfType<Eve.Space.SimDeployed>(), deployed => deployed.DeployableId == containerId);
        Subscribe(restartedBus, restartedHacks);
        await DrainAsync(restartedBus);

        Assert.Equal("cleared", (await restartedStore.GetAsync(containerId))!.State);
        Assert.Equal([containerId], cleared);
        Assert.Equal([containerId], removed);
        Assert.DoesNotContain(await restartedStore.InSystemAsync(systemId), record => record.ContainerId == containerId);
    }

    private static async Task DrainAsync(Eve.Events.EventBus events)
    {
        while ((await events.PumpAsync()).Delivered > 0)
        {
        }
    }
}
