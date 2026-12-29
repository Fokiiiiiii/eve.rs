using Eve.Characters;
using Eve.Data;
using Eve.Dogma;
using Eve.Events;
using Eve.Fitting;
using Eve.Host.Persistence.Structures;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Inventory;
using Eve.Ships;
using Eve.Skills;
using Eve.Structures;
using Eve.Universe;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class StructureUnanchorDropTests
{
    private const long StructureId = 9_010_011;
    private const int Astrahus = 35832;
    private const int SolarSystemId = 30000142;
    private const long CorporationId = 98_000_011;
    private const long AllianceId = 99_000_011;
    private const int Tritanium = 34;
    private const int NitrogenFuelBlock = 4051;
    private const int SmallShieldBooster = 1103;

    [PgFact]
    public Task Add_installs_one_core_and_unanchor_drops_the_installed_item() => InstallCoreAndDropAsync(destroy: false);

    [PgFact]
    public Task MultiAdd_installs_one_core_and_destruction_drops_the_installed_item() => InstallCoreAndDropAsync(destroy: true);

    private static async Task InstallCoreAndDropAsync(bool destroy)
    {
        const long characterId = 140_000_011;
        const long now = 1_800_000_000_000;
        const long remoteStructureId = StructureId + 10;
        const int deedFlag = 180;
        await using var fixture = await Fixture.CreateAsync(coreInstall: true);
        var items = fixture.Items;
        var dogma = fixture.Statics;
        var structures = fixture.Structures;
        var coreType = (int)dogma.Type(Astrahus)!.Attributes[3101];
        const int fortizar = 35_833;
        await dogma.EnsureTypesAsync([fortizar]);
        var otherCoreType = (int)dogma.Type(fortizar)!.Attributes[3101];
        long stack;
        long second;
        long wrong;
        long nonDeed;
        long foreign;
        long remote;
        long sourceId = StructureId;
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await structures.CreateAsync(connection, transaction,
                new NewStructure(StructureId, Astrahus, SolarSystemId, 1.25, 2.5, -3.75, 0.5,
                    CorporationId, AllianceId, "Astrahus", "")));
            var structure = (await structures.GetAsync(connection, transaction, StructureId, true))!;
            await structures.SaveAsync(connection, transaction, structure.Snapshot with
            {
                State = StructureState.OnliningVulnerable, Upkeep = UpkeepState.LowPower, LowPowerSinceMs = now,
            });
            if (destroy)
                sourceId = await items.CreateAsync(connection, transaction,
                    new NewItem(603, characterId, StructureId, ItemFlags.Hangar, Singleton: true)); // Merlin
            var sourceFlag = destroy ? ItemFlags.Cargo : ItemFlags.Hangar;
            stack = await items.CreateAsync(connection, transaction, new NewItem(coreType, characterId, sourceId, sourceFlag, 3));
            second = await items.CreateAsync(connection, transaction, new NewItem(coreType, characterId, sourceId, sourceFlag));
            wrong = await items.CreateAsync(connection, transaction, new NewItem(otherCoreType, characterId, StructureId, ItemFlags.Hangar));
            nonDeed = await items.CreateAsync(connection, transaction, new NewItem(Tritanium, characterId, StructureId, ItemFlags.Hangar));
            foreign = await items.CreateAsync(connection, transaction, new NewItem(coreType, characterId + 1, StructureId, ItemFlags.Hangar));
            remote = await items.CreateAsync(connection, transaction, new NewItem(coreType, characterId, remoteStructureId, ItemFlags.Hangar));
            await transaction.CommitAsync();
        }

        var clock = now;
        var scheduler = new DurableScheduler(fixture.Source, () => clock, new SchedulerOptions(), fixture.SchedulerSchema);
        var events = new EventBus(fixture.Source, scheduler, new EventBusOptions(), fixture.EventSchema);
        var timers = new StructureTimers(structures, scheduler, events, new CoreInstallRules());
        timers.Register();
        var ships = new CharacterShips(fixture.Source, dogma, new PgCharacterStore(fixture.Source), items,
            new PgSkillStore(fixture.Source), new PgModuleStateStore(fixture.Source));
        IService broker = new InvBrokerService(items, new ItemTypeCatalog(fixture.Sde), new StationCatalog([]), ships, dogma, () => now)
        {
            StructureCores = new StructureCoreInventoryAuthority(fixture.Source, structures, items, ships, dogma, timers, scheduler, events),
        };
        var sink = new CorePacketSink();
        var session = new ClientSession(sink) { SessionId = 1, ClientId = 2, CharacterId = characterId };
        session.Set("structureid", new PyLong(StructureId));
        session.Set("corpid", new PyLong(CorporationId));
        var binding = Assert.IsType<PySubStruct>(await broker.CallAsync(new ServiceCall
        {
            Method = "GetInventoryFromId", Session = session, Args = [new PyLong(StructureId), new PyInt(0)],
        }));
        var oid = JsSemantics.StringValue(Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(binding.Value).Decoded).Items[0]);
        ValueTask<PyValue> Call(string method, IReadOnlyList<PyValue> args, int flag) => broker.CallAsync(new ServiceCall
        {
            Method = method, Session = session, BoundObjectId = oid, Args = args,
            Kwargs = new PyDict([new(new PyStr("flag"), new PyInt(flag)), new(new PyStr("qty"), new PyInt(3))]),
        });
        ValueTask<PyValue> Add(long item, long from = StructureId, int flag = deedFlag) => Call("Add", [new PyLong(item), new PyLong(from)], flag);

        await Assert.ThrowsAsync<MachoWrappedException>(() => Add(wrong).AsTask());
        await Assert.ThrowsAsync<MachoWrappedException>(() => Add(nonDeed).AsTask());
        await Assert.ThrowsAsync<MachoWrappedException>(() => Add(foreign).AsTask());
        await Assert.ThrowsAsync<MachoWrappedException>(() => Add(remote, remoteStructureId).AsTask());
        session.Set("corpid", new PyLong(CorporationId + 1));
        await Assert.ThrowsAsync<MachoWrappedException>(() => Add(stack, sourceId).AsTask());
        session.Set("corpid", new PyLong(CorporationId));
        session.Set("structureid", new PyLong(StructureId + 1));
        await Assert.ThrowsAsync<MachoWrappedException>(() => Add(stack, sourceId).AsTask());
        session.Set("structureid", new PyLong(StructureId));
        Assert.False((await structures.GetAsync(StructureId))!.Snapshot.CoreInstalled);
        Assert.Equal(3, (await items.GetAsync(stack))!.Quantity);
        Assert.Empty(sink.Sent);

        var result = destroy
            ? await Call("MultiAdd", [new PyList([new PyLong(stack), new PyLong(second)]), new PyLong(sourceId)], deedFlag)
            : await Add(stack, sourceId);
        var core = Assert.Single(await items.InContainerAsync(StructureId), item => item.Flag == deedFlag);
        Assert.Equal(destroy ? PyBool.True : InventoryWire.Id(core.Id), result);
        Assert.Equal((coreType, CorporationId, true, 1L), (core.TypeId, core.OwnerId, core.Singleton, core.Quantity));
        Assert.Equal(2, (await items.GetAsync(stack))!.Quantity);
        Assert.Equal(sourceId, (await items.GetAsync(second))!.LocationId);
        var installed = (await structures.GetAsync(StructureId))!.Snapshot;
        Assert.True(installed.CoreInstalled);
        Assert.Equal(now + StructureTimes.RepairMs, installed.StateEndsMs);
        Assert.NotEqual(PyNone.Instance, await Call("GetItem", [], deedFlag));
        var listed = Assert.Single(Assert.IsType<PyList>(await Call("List", [], deedFlag)).Items,
            row => row is PyPackedRow packed && packed.Values[0] == new PyLong(core.Id));
        Assert.Equal(new PyInt(deedFlag), Assert.IsType<PyPackedRow>(listed).Values[4]);
        Assert.Single(sink.Sent, packet => CoreNotification(packet) == ("OnItemsChanged", "shipid"));
        Assert.Single(sink.Sent, packet => CoreNotification(packet) == ("OnItemsChanged", "charid"));
        await Assert.ThrowsAsync<MachoWrappedException>(() => Add(second, sourceId).AsTask());
        await Assert.ThrowsAsync<MachoWrappedException>(() => Add(core.Id, flag: ItemFlags.Hangar).AsTask());
        await Assert.ThrowsAsync<MachoWrappedException>(() => Call("MultiAdd",
            [new PyList([new PyLong(core.Id)]), new PyLong(StructureId)], ItemFlags.Hangar).AsTask());

        clock = now + StructureTimes.RepairMs;
        Assert.Equal(1, await scheduler.RunDueAsync());
        var repaired = (await structures.GetAsync(StructureId))!.Snapshot;
        Assert.Equal(StructureState.ShieldVulnerable, repaired.State);
        Assert.Equal(UpkeepState.LowPower, repaired.Upkeep);

        if (destroy)
        {
            // The ownership test's spare core would otherwise be legitimate destruction loot.
            await using var connection = await fixture.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await items.MoveAsync(connection, transaction, foreign, remoteStructureId, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }

        var drop = destroy ? (await fixture.CompleteDestructionAsync())! : await fixture.CompleteAsync();
        var dropped = Assert.Single(await items.InContainerAsync(drop.FittingsContainerItemId), item => item.TypeId == coreType);
        Assert.Equal((core.Id, ItemFlags.Hangar, 1L), (dropped.Id, dropped.Flag, dropped.Quantity));
    }

    private static (string?, string?) CoreNotification(PyValue packet)
    {
        var fields = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args).Items;
        var address = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(fields[2]).Args).Items;
        return (JsSemantics.StringValue(address[1]), JsSemantics.StringValue(address[3]));
    }

    private sealed class CorePacketSink : IPacketSink
    {
        public List<PyValue> Sent { get; } = [];
        public void Send(PyValue packet) => Sent.Add(packet);
    }

    private sealed class CoreInstallRules : IStructureRulesSource
    {
        public StructureRules RulesOf(int typeId, int solarSystemId) => StructureRules.Of(StructureSize.Medium, SecurityBand.HighSec);
    }

    [PgFact]
    public async Task Destruction_loot_moves_fittings_fuel_and_core_into_one_container_and_destroys_the_rigs()
    {
        await using var fixture = await Fixture.CreateAsync();
        var assets = await fixture.SeedAsync();

        var drop = await fixture.CompleteDestructionAsync();

        Assert.NotNull(drop);
        Assert.Equal(0, drop!.HullItemId);
        var container = Assert.IsType<Item>(await fixture.Items.GetAsync(drop.FittingsContainerItemId));
        var space = Assert.IsType<SpaceItem>(await fixture.SpaceItems.GetAsync(drop.FittingsContainerItemId));
        Assert.Equal((StructureDestructionLoot.ContainerTypeId, CorporationId), (container.TypeId, container.OwnerId));
        Assert.Equal(StructureDestructionLoot.ContainerMarker(StructureId), container.CustomInfo);
        Assert.Equal((306, StructureId, long.MaxValue), (space.GroupId, space.LauncherId, space.ExpiresAtMs));
        Assert.Equal(new[] { 1.25, 2.5, -3.75 }, space.Position);

        Assert.Equal(drop.FittingsContainerItemId, (await fixture.Items.GetAsync(assets.FittedModule))!.LocationId);
        Assert.Equal(drop.FittingsContainerItemId, (await fixture.Items.GetAsync(assets.Fuel))!.LocationId);
        Assert.Null(await fixture.Items.GetAsync(assets.Rig));
        var coreTypeId = (int)fixture.Statics.Type(Astrahus)!.Attributes[3101];
        Assert.Contains((await fixture.Items.InContainerAsync(drop.FittingsContainerItemId)), item => item.TypeId == coreTypeId);
        Assert.DoesNotContain(await fixture.Items.InContainerAsync(StructureId), item => item.Flag is >= 11 and <= 172 or 92);
    }

    [PgFact]
    public async Task A_locked_blueprint_does_not_stop_the_destruction_and_drops_unlocked()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SeedAsync();
        var blueprint = await CreateLockedBlueprintAsync(fixture, 90000001);

        var drop = await fixture.CompleteDestructionAsync();

        var dropped = (await fixture.Items.GetAsync(blueprint))!;
        Assert.Equal((drop!.FittingsContainerItemId, false), (dropped.LocationId, dropped.BlueprintLocked));
    }

    [PgFact]
    public async Task The_asset_safety_wrap_of_a_destruction_takes_a_locked_blueprint_with_its_lock()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SeedAsync();
        var blueprint = await CreateLockedBlueprintAsync(fixture, 140_000_001);
        var (model, schemas) = await RealWrapAsync(fixture);
        try
        {
            await fixture.CompleteDestructionAsync(StructureDestructionLootAuthority.WrapWith(() => model));

            var wrapped = (await fixture.Items.GetAsync(blueprint))!;
            Assert.True(wrapped.BlueprintLocked);
            Assert.NotEqual(StructureId, wrapped.LocationId);
            Assert.Equal(140_000_001, (await fixture.Items.GetAsync(wrapped.LocationId))!.OwnerId);
        }
        finally
        {
            await using var connection = await fixture.Source.OpenConnectionAsync();
            foreach (var schema in schemas)
            {
                await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Unanchoring_hands_over_the_goods_of_visitors()
    {
        const long visitor = 140_000_002;
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SeedAsync();
        long goods;
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            goods = await fixture.Items.CreateAsync(connection, transaction,
                new NewItem(Tritanium, visitor, StructureId, ItemFlags.Hangar, Quantity: 500));
            await transaction.CommitAsync();
        }
        var asked = new List<(long Owner, bool Corporation)>();
        var authority = new StructureUnanchorDropAuthority(fixture.Items, fixture.SpaceItems, fixture.Statics,
            new StructureDestructionLootAuthority(fixture.Items, fixture.SpaceItems, fixture.Statics, (_, _, _, _, owner, corporation, _) =>
            {
                asked.Add((owner, corporation));
                return Task.FromResult(Eve.Services.Core.AssetSafetyActionState.AssetSafetyUnavailable);
            }));

        StructureUnanchorDrop drop;
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            drop = await authority.CompleteAsync(connection, transaction, (await fixture.Structures.GetAsync(connection, transaction, StructureId, true))!);
            await transaction.CommitAsync();
        }

        Assert.Equal([(visitor, false)], asked);
        Assert.True(drop.GoodsContainerItemId > 0);
        var left = (await fixture.Items.GetAsync(goods))!;
        Assert.Equal((visitor, drop.GoodsContainerItemId, 500L), (left.OwnerId, left.LocationId, left.Quantity));
        Assert.Empty(await fixture.Items.InContainerAsync(StructureId));
        Assert.NotNull(await fixture.SpaceItems.GetAsync(drop.GoodsContainerItemId));
    }

    private static async Task<long> CreateLockedBlueprintAsync(Fixture fixture, long owner)
    {
        const int blueprintType = 681;
        await using var connection = await fixture.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var blueprint = await fixture.Items.CreateAsync(connection, transaction,
            new NewItem(blueprintType, owner, StructureId, ItemFlags.Hangar, Quantity: 1, Singleton: true));
        await fixture.Items.SetJobBlueprintLockedAsync(connection, transaction, owner, blueprint, blueprintType, StructureId, ItemFlags.Hangar, false, true);
        await transaction.CommitAsync();
        return blueprint;
    }

    [PgFact]
    public async Task Destruction_wraps_each_owner_first_and_loots_only_what_the_wrap_leaves()
    {
        await using var fixture = await Fixture.CreateAsync();
        var assets = await fixture.SeedAsync();
        var asked = new List<(long Owner, bool Corporation)>();
        // a wrap that takes the corporation's items at the structure into one marker item
        async Task<Eve.Services.Core.AssetSafetyActionState> Wrap(NpgsqlConnection c, NpgsqlTransaction t, long structureId, long system, long owner, bool corporation, CancellationToken ct)
        {
            asked.Add((owner, corporation));
            var marker = await fixture.Items.CreateAsync(c, t, new NewItem(StructureUnanchorDrop.FittingsContainerTypeId, owner, 0, 0, Quantity: 1, Singleton: true, CustomName: "wrap"), ct);
            foreach (var item in await fixture.Items.InContainerAsync(c, t, structureId, ct))
            {
                if (item.OwnerId == owner)
                    await fixture.Items.MoveAsync(c, t, item.Id, marker, item.Flag, ct);
            }
            return Eve.Services.Core.AssetSafetyActionState.CorporationWrapCreated;
        }

        var drop = await fixture.CompleteDestructionAsync(Wrap);

        Assert.Equal([(CorporationId, true)], asked);
        Assert.NotNull(drop);
        var wrapped = (await fixture.Items.GetAsync(assets.FittedModule))!.LocationId;
        Assert.NotEqual(StructureId, wrapped);
        Assert.NotEqual(drop!.FittingsContainerItemId, wrapped);
        Assert.Equal(wrapped, (await fixture.Items.GetAsync(assets.Fuel))!.LocationId);
        Assert.Null(await fixture.Items.GetAsync(assets.Rig));
        // the wrap took the fitted items and fuel; the loot container holds only the Quantum Core that the installed core makes
        var coreTypeId = (int)fixture.Statics.Type(Astrahus)!.Attributes[3101];
        var inLoot = await fixture.Items.InContainerAsync(drop.FittingsContainerItemId);
        Assert.Equal([coreTypeId], inLoot.Select(item => item.TypeId).ToArray());
    }

    [PgFact]
    public async Task Low_power_destruction_wraps_hangar_goods_and_drops_fittings_and_fuel()
    {
        await using var fixture = await Fixture.CreateAsync();
        var assets = await fixture.SeedAsync();
        var coreTypeId = (int)fixture.Statics.Type(Astrahus)!.Attributes[3101];
        long coreId;
        long hangarId;
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var record = (await fixture.Structures.GetAsync(connection, transaction, StructureId, true))!;
            await fixture.Structures.SaveAsync(connection, transaction, record.Snapshot with { Upkeep = UpkeepState.LowPower });
            coreId = await fixture.Items.CreateAsync(connection, transaction,
                new NewItem(coreTypeId, CorporationId, StructureId, ItemFlags.StructureDeed, Singleton: true));
            hangarId = await fixture.Items.CreateAsync(connection, transaction,
                new NewItem(Tritanium, CorporationId, StructureId, ItemFlags.Hangar, Quantity: 10));
            await transaction.CommitAsync();
        }
        var (model, schemas) = await RealWrapAsync(fixture);
        try
        {
            // the wiring's wrap, with the state the real model answers recorded
            var states = new List<Eve.Services.Core.AssetSafetyActionState>();
            var wiring = StructureDestructionLootAuthority.WrapWith(() => model);
            async Task<Eve.Services.Core.AssetSafetyActionState> Recording(NpgsqlConnection c, NpgsqlTransaction t, long s, long sys, long o, bool corp, CancellationToken ct)
            {
                var state = await wiring(c, t, s, sys, o, corp, ct);
                states.Add(state);
                return state;
            }
            var drop = await fixture.CompleteDestructionAsync(Recording);

            Assert.Equal([Eve.Services.Core.AssetSafetyActionState.CorporationWrapCreated], states);
            Assert.NotNull(drop);
            var fitted = Assert.IsType<Item>(await fixture.Items.GetAsync(assets.FittedModule));
            var fuel = Assert.IsType<Item>(await fixture.Items.GetAsync(assets.Fuel));
            var hangar = Assert.IsType<Item>(await fixture.Items.GetAsync(hangarId));
            Assert.Equal(drop!.FittingsContainerItemId, fitted.LocationId);
            Assert.Equal(drop.FittingsContainerItemId, fuel.LocationId);
            Assert.NotEqual(StructureId, hangar.LocationId);
            Assert.NotEqual(drop.FittingsContainerItemId, hangar.LocationId);
            Assert.Equal(CorporationId, (await fixture.Items.GetAsync(hangar.LocationId))!.OwnerId);
            Assert.Null(await fixture.Items.GetAsync(assets.Rig));
            var core = Assert.Single(await fixture.Items.InContainerAsync(drop.FittingsContainerItemId), item => item.TypeId == coreTypeId);
            Assert.Equal(coreId, core.Id);
        }
        finally
        {
            await using var connection = await fixture.Source.OpenConnectionAsync();
            foreach (var schema in schemas)
            {
                await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Abandoned_structure_destruction_drops_hangar_goods_without_wrapping_them()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SeedAsync();
        long hangarId;
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var record = (await fixture.Structures.GetAsync(connection, transaction, StructureId, true))!;
            await fixture.Structures.SaveAsync(connection, transaction, record.Snapshot with { Upkeep = UpkeepState.Abandoned });
            hangarId = await fixture.Items.CreateAsync(connection, transaction,
                new NewItem(Tritanium, CorporationId, StructureId, ItemFlags.Hangar, Quantity: 10));
            await transaction.CommitAsync();
        }

        var drop = await fixture.CompleteDestructionAsync((_, _, _, _, _, _, _) =>
            throw new InvalidOperationException("Abandoned structures do not wrap assets."));

        Assert.NotNull(drop);
        Assert.Equal(drop.FittingsContainerItemId, (await fixture.Items.GetAsync(hangarId))!.LocationId);
        Assert.Equal(UpkeepState.Abandoned, (await fixture.Structures.GetAsync(StructureId))!.Snapshot.Upkeep);
    }

    [PgFact]
    public async Task Manual_corporation_safety_keeps_the_online_service_and_fuel_cycle()
    {
        const long director = 140_000_011;
        const long started = 1_800_000_000_000;
        await using var fixture = await Fixture.CreateAsync();
        var assets = await fixture.SeedAsync();
        var (model, schemas) = await RealWrapAsync(fixture);
        try
        {
            long serviceModule;
            long hangarItem;
            await using (var connection = await fixture.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using (var corporation = new NpgsqlCommand(
                    $"INSERT INTO {schemas[1]}.corporations (id, ceo_id) VALUES ($1, $2)", connection, transaction))
                {
                    corporation.Parameters.AddWithValue(CorporationId);
                    corporation.Parameters.AddWithValue(director);
                    await corporation.ExecuteNonQueryAsync();
                }
                await using (var member = new NpgsqlCommand(
                    $"INSERT INTO {schemas[1]}.members (corporation_id, character_id) VALUES ($1, $2)", connection, transaction))
                {
                    member.Parameters.AddWithValue(CorporationId);
                    member.Parameters.AddWithValue(director);
                    await member.ExecuteNonQueryAsync();
                }
                serviceModule = await fixture.Items.CreateAsync(connection, transaction,
                    new NewItem(35_892, CorporationId, StructureId, 164, Singleton: true));
                hangarItem = await fixture.Items.CreateAsync(connection, transaction,
                    new NewItem(Tritanium, CorporationId, StructureId, ItemFlags.Hangar, Quantity: 10));
                await fixture.Structures.SetServiceModuleFuelCycleAsync(connection, transaction, StructureId,
                    serviceModule, 35_892, [StructureServiceIds.Market], started, started + 3_600_000, 0);
                await fixture.Structures.SetServiceAsync(connection, transaction, StructureId,
                    StructureServiceIds.Market, ServiceState.Online, started, manageFuelCycle: false);
                await transaction.CommitAsync();
            }

            var session = new ClientSession(new CorePacketSink()) { SessionId = 1, ClientId = 2, CharacterId = director };
            session.Set("corpid", new PyLong(CorporationId));
            var call = new ServiceCall { Method = "MoveCorpAssetsToSafety", Session = session, Args = [] };
            var result = await model.MoveCorpAssetsToSafetyAsync(call, SolarSystemId, StructureId, CancellationToken.None);

            Assert.Equal(Eve.Services.Core.AssetSafetyActionState.CorporationWrapCreated, result);
            Assert.NotEqual(StructureId, (await fixture.Items.GetAsync(hangarItem))!.LocationId);
            Assert.Equal((StructureId, 164), ((await fixture.Items.GetAsync(serviceModule))!.LocationId,
                (await fixture.Items.GetAsync(serviceModule))!.Flag));
            Assert.Equal(StructureId, (await fixture.Items.GetAsync(assets.Fuel))!.LocationId);
            await using var check = await fixture.Source.OpenConnectionAsync();
            var restartedStore = new StructureStore(fixture.Source, fixture.StructureSchema);
            var cycle = Assert.Single(await restartedStore.ServiceFuelCyclesAsync(check, null, StructureId));
            Assert.Equal((StructureServiceIds.Market, ServiceState.Online), (cycle.ServiceId, cycle.State));
            var moduleCycle = await restartedStore.ServiceModuleFuelCycleAsync(check, null, StructureId, serviceModule);
            Assert.NotNull(moduleCycle);
            Assert.Equal(started + 3_600_000, moduleCycle.NextFuelCycleMs);
        }
        finally
        {
            await using var connection = await fixture.Source.OpenConnectionAsync();
            foreach (var schema in schemas)
            {
                await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection);
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Destruction_loot_is_atomic_with_the_destruction_transaction()
    {
        await using var fixture = await Fixture.CreateAsync();
        var assets = await fixture.SeedAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var connection = await fixture.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var record = await fixture.Structures.GetAsync(connection, transaction, StructureId, true);
            var drop = await new StructureDestructionLootAuthority(fixture.Items, fixture.SpaceItems, fixture.Statics, Fixture.RefusedWrap)
                .CompleteAsync(connection, transaction, record!);
            Assert.NotNull(drop);
            throw new InvalidOperationException("simulate a later failure before the destruction commits");
        });

        Assert.Equal(StructureId, (await fixture.Items.GetAsync(assets.FittedModule))!.LocationId);
        var rig = Assert.IsType<Item>(await fixture.Items.GetAsync(assets.Rig));
        Assert.Equal((StructureId, 92), (rig.LocationId, rig.Flag));
    }

    [PgFact]
    public async Task Asset_handoff_is_atomic_and_uses_the_SDE_core_and_container_identity()
    {
        await using var fixture = await Fixture.CreateAsync();
        var assets = await fixture.SeedAsync();
        var record = await fixture.Structures.GetAsync(StructureId);
        Assert.NotNull(record);

        StructureUnanchorDrop rolledBack = new(0, 0);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var connection = await fixture.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            rolledBack = await fixture.Authority.CompleteAsync(connection, transaction, record!);
            Assert.True(rolledBack.HullItemId > 0);
            Assert.True(rolledBack.FittingsContainerItemId > 0);
            throw new InvalidOperationException("simulate a later state/outbox failure before commit");
        });

        Assert.Null(await fixture.Items.GetAsync(rolledBack.HullItemId));
        Assert.Null(await fixture.SpaceItems.GetAsync(rolledBack.HullItemId));
        Assert.Equal(StructureId, (await fixture.Items.GetAsync(assets.FittedModule))!.LocationId);
        Assert.Equal(StructureId, (await fixture.Items.GetAsync(assets.Fuel))!.LocationId);
        Assert.Equal(StructureId, (await fixture.Items.GetAsync(assets.Rig))!.LocationId);

        var drop = await fixture.CompleteAsync();
        var hull = Assert.IsType<Item>(await fixture.Items.GetAsync(drop.HullItemId));
        var hullSpace = Assert.IsType<SpaceItem>(await fixture.SpaceItems.GetAsync(drop.HullItemId));
        var fittings = Assert.IsType<Item>(await fixture.Items.GetAsync(drop.FittingsContainerItemId));
        var fittingsSpace = Assert.IsType<SpaceItem>(await fixture.SpaceItems.GetAsync(drop.FittingsContainerItemId));
        var hullType = fixture.Statics.Type(Astrahus)!;
        var coreTypeId = (int)hullType.Attributes[3101];
        var containerType = fixture.Statics.Type(StructureUnanchorDrop.FittingsContainerTypeId)!;

        Assert.Equal((Astrahus, CorporationId, SolarSystemId, 0), (hull.TypeId, hull.OwnerId, hull.LocationId, hull.Flag));
        Assert.Equal(StructureUnanchorDrop.HullMarker(StructureId), hull.CustomInfo);
        Assert.Equal((hullType.GroupId, StructureId, long.MaxValue), (hullSpace.GroupId, hullSpace.LauncherId, hullSpace.ExpiresAtMs));
        Assert.Equal(new[] { 1.25, 2.5, -3.75 }, hullSpace.Position);

        Assert.Equal((StructureUnanchorDrop.FittingsContainerTypeId, CorporationId, SolarSystemId, 0),
            (fittings.TypeId, fittings.OwnerId, fittings.LocationId, fittings.Flag));
        Assert.Equal(StructureUnanchorDrop.FittingsMarker(StructureId), fittings.CustomInfo);
        Assert.Equal((306, containerType.GroupId, StructureId, long.MaxValue),
            (fittingsSpace.GroupId, containerType.GroupId, fittingsSpace.LauncherId, fittingsSpace.ExpiresAtMs));
        Assert.Equal(306, fittingsSpace.GroupId);
        Assert.Equal(new[] { 1.25, 2.5, -3.75 }, fittingsSpace.Position);

        var fitted = Assert.IsType<Item>(await fixture.Items.GetAsync(assets.FittedModule));
        var fuel = Assert.IsType<Item>(await fixture.Items.GetAsync(assets.Fuel));
        Assert.Equal((fittings.Id, ItemFlags.Hangar, CorporationId, SmallShieldBooster),
            (fitted.LocationId, fitted.Flag, fitted.OwnerId, fitted.TypeId));
        Assert.Equal((fittings.Id, ItemFlags.Hangar, CorporationId, NitrogenFuelBlock),
            (fuel.LocationId, fuel.Flag, fuel.OwnerId, fuel.TypeId));
        Assert.Null(await fixture.Items.GetAsync(assets.Rig));

        var children = await fixture.Items.InContainerAsync(fittings.Id);
        var core = Assert.Single(children, item => item.TypeId == coreTypeId);
        Assert.Equal((fittings.Id, ItemFlags.Hangar, CorporationId, true),
            (core.LocationId, core.Flag, core.OwnerId, core.Singleton));
        Assert.Equal(1, core.Quantity);
    }

    /// <summary>
    /// The real asset safety read model over the fixture's item stores, built as the composition builds it (its own wallet, corporation and asset safety schemas;
    /// the structure directory reads the test's structure from the legacy table). The schemas are returned for the test to drop.
    /// </summary>
    private static async Task<(PersistenceStructureAssetSafetyReadModel Model, string[] Schemas)> RealWrapAsync(Fixture fixture)
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var wallet = $"ud_w_{suffix}";
        var corporation = $"ud_c_{suffix}";
        var assetSafety = $"ud_a_{suffix}";
        await Eve.Wallet.PgWalletStore.MigrateAsync(fixture.Source, wallet);
        await PersistenceStructureAssetSafetyReadModel.MigrateAsync(fixture.Source, assetSafety);
        await using (var connection = await fixture.Source.OpenConnectionAsync())
        {
            foreach (var sql in new[]
            {
                $"CREATE SCHEMA {corporation}",
                $"CREATE TABLE {corporation}.corporations (id bigint PRIMARY KEY, ceo_id bigint NOT NULL, ceo_roles_suspended boolean NOT NULL DEFAULT false, is_npc boolean NOT NULL DEFAULT false, deleted boolean NOT NULL DEFAULT false)",
                $"CREATE TABLE {corporation}.members (corporation_id bigint NOT NULL, character_id bigint NOT NULL, roles bigint NOT NULL DEFAULT 0, PRIMARY KEY(corporation_id, character_id))",
            })
            {
                await using var command = new NpgsqlCommand(sql, connection);
                await command.ExecuteNonQueryAsync();
            }
        }
        // the legacy structure record the directory reads: the test's Astrahus, of the corporation, in Jita
        var legacy = new System.Text.Json.Nodes.JsonObject
        {
            ["structureID"] = StructureId, ["itemID"] = StructureId, ["typeID"] = Astrahus, ["solarSystemID"] = SolarSystemId,
            ["ownerCorpID"] = CorporationId, ["ownerID"] = CorporationId, ["allianceID"] = AllianceId, ["destroyedAt"] = false, ["name"] = "Unanchored Astrahus",
        };
        var structures = new System.Text.Json.Nodes.JsonObject { [StructureId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = legacy };
        System.Threading.Tasks.Task<System.Text.Json.Nodes.JsonObject> ReadTableAsync(string table, CancellationToken cancellationToken) =>
            System.Threading.Tasks.Task.FromResult(table.Equals("structures", StringComparison.Ordinal) ? structures : new System.Text.Json.Nodes.JsonObject());
        System.Threading.Tasks.Task<Eve.Relations.Affiliation> AffiliationOfAsync(long characterId, CancellationToken cancellationToken) =>
            System.Threading.Tasks.Task.FromResult(new Eve.Relations.Affiliation(null, null, null));
        var directory = new PersistenceStructureDirectoryReadModel(ReadTableAsync, AffiliationOfAsync);
        var model = new PersistenceStructureAssetSafetyReadModel(
            fixture.Source, fixture.Items, fixture.SpaceItems, new Eve.Wallet.WalletTransactions(fixture.Source, wallet), fixture.Sde,
            ReadTableAsync, AffiliationOfAsync, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), fixture.ItemSchema, corporation, assetSafety, directory,
            (_, _) => throw new InvalidOperationException("Unanchoring must not charge a recovery fee."));
        return (model, [wallet, corporation, assetSafety]);
    }

    private sealed record Seeded(long FittedModule, long Fuel, long Rig);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string[] _schemas;

        private Fixture(NpgsqlDataSource source, string[] schemas, PgItemStore items, PgSpaceItemStore spaceItems,
            StructureStore structures, DogmaStatic statics, StructureUnanchorDropAuthority authority, SdeReader sde)
        {
            Source = source;
            _schemas = schemas;
            Items = items;
            SpaceItems = spaceItems;
            Structures = structures;
            Statics = statics;
            Authority = authority;
            Sde = sde;
        }

        public SdeReader Sde { get; }
        public string ItemSchema => _schemas[0];
        public string StructureSchema => _schemas[2];
        public string SchedulerSchema => _schemas[3];
        public string EventSchema => _schemas[4];

        public NpgsqlDataSource Source { get; }
        public PgItemStore Items { get; }
        public PgSpaceItemStore SpaceItems { get; }
        public StructureStore Structures { get; }
        public DogmaStatic Statics { get; }
        public StructureUnanchorDropAuthority Authority { get; }

        public static async Task<Fixture> CreateAsync(bool coreInstall = false)
        {
            var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
            var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
            var sde = new SdeReader(source);
            Assert.NotNull(await sde.BuildAsync());
            var statics = await DogmaStatic.LoadAsync(sde);
            var suffix = Guid.NewGuid().ToString("N")[..12];
            string[] schemas = [$"ud_i_{suffix}", $"ud_p_{suffix}", $"ud_s_{suffix}"];
            if (coreInstall)
            {
                schemas = [.. schemas, $"ud_q_{suffix}", $"ud_e_{suffix}"];
                await DurableScheduler.MigrateAsync(source, schemas[3]);
                await EventBus.MigrateAsync(source, schemas[4]);
            }
            await PgItemStore.MigrateAsync(source, schemas[0]);
            await PgSpaceItemStore.MigrateAsync(source, schemas[1]);
            await StructureStore.MigrateAsync(source, schemas[2]);
            var items = new PgItemStore(source, schemas[0]);
            var spaceItems = new PgSpaceItemStore(source, schemas[1]);
            var structures = new StructureStore(source, schemas[2]);
            await statics.EnsureTypesAsync([Astrahus, StructureUnanchorDrop.FittingsContainerTypeId, SmallShieldBooster, NitrogenFuelBlock]);
            return new Fixture(source, schemas, items, spaceItems, structures, statics,
                new StructureUnanchorDropAuthority(items, spaceItems, statics), sde);
        }

        public async Task<Seeded> SeedAsync()
        {
            await using var connection = await Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.True(await Structures.CreateAsync(connection, transaction,
                new NewStructure(StructureId, Astrahus, SolarSystemId, 1.25, 2.5, -3.75, 0.5,
                    CorporationId, AllianceId, "Unanchored Astrahus", "")));
            var record = await Structures.GetAsync(connection, transaction, StructureId, true);
            Assert.NotNull(record);
            await Structures.SaveAsync(connection, transaction, record!.Snapshot with { CoreInstalled = true });

            var fitted = await Items.CreateAsync(connection, transaction,
                new NewItem(SmallShieldBooster, CorporationId, StructureId, 11, Quantity: 1, Singleton: true));
            var fuel = await Items.CreateAsync(connection, transaction,
                new NewItem(NitrogenFuelBlock, CorporationId, StructureId, 172, Quantity: 25, Singleton: false));
            var rig = await Items.CreateAsync(connection, transaction,
                new NewItem(Tritanium, CorporationId, StructureId, 92, Quantity: 1, Singleton: true));
            await transaction.CommitAsync();
            return new Seeded(fitted, fuel, rig);
        }

        public async Task<StructureUnanchorDrop> CompleteAsync()
        {
            await using var connection = await Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var record = await Structures.GetAsync(connection, transaction, StructureId, true);
            var drop = await Authority.CompleteAsync(connection, transaction, record!);
            await transaction.CommitAsync();
            return drop;
        }

        /// <summary>An asset safety wrap that refuses every owner: the destruction loots their items.</summary>
        public static readonly Func<NpgsqlConnection, NpgsqlTransaction, long, long, long, bool, CancellationToken, Task<Eve.Services.Core.AssetSafetyActionState>> RefusedWrap =
            (_, _, _, _, _, _, _) => Task.FromResult(Eve.Services.Core.AssetSafetyActionState.AssetSafetyUnavailable);

        public async Task<StructureUnanchorDrop?> CompleteDestructionAsync(
            Func<NpgsqlConnection, NpgsqlTransaction, long, long, long, bool, CancellationToken, Task<Eve.Services.Core.AssetSafetyActionState>>? wrap = null)
        {
            await using var connection = await Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var record = await Structures.GetAsync(connection, transaction, StructureId, true);
            var drop = await new StructureDestructionLootAuthority(Items, SpaceItems, Statics, wrap ?? RefusedWrap)
                .CompleteAsync(connection, transaction, record!);
            await transaction.CommitAsync();
            return drop;
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = await Source.OpenConnectionAsync();
            foreach (var schema in _schemas)
            {
                await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
                await command.ExecuteNonQueryAsync();
            }
            await Source.DisposeAsync();
        }
    }
}
