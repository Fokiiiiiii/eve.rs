using Eve.Host;
using Eve.Inventory;
using Eve.Inventory.Mutation;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Slash;
using Eve.Ships;
using Eve.Skills;
using Eve.Sde;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The abyssal mutation end to end through the host's registration (ADR 0016, W9): the <c>dynamicItemService</c> route is registered in the registry
/// the way the Host registers it, a module (47297 on 50MN Microwarpdrive I, giving 47408) and a drone (60460 on Hobgoblin I, giving 60478) are made
/// by <c>CreateDynamicItem</c>, the module is fitted, the drone is launched from the bay, and what dogma and the client are given is asserted.
/// Skipped without EVE_PG_URL; skipped is not passed.
/// </summary>
public class MutationHarnessTests
{
    private const long ClockMs = Rig.ClockMs;
    private const int ModuleMutaplasmid = 47297, MicrowarpdriveI = 12052, AbyssalMicrowarpdrive = 47408, RequiredSkill = 3454;
    private const int DroneMutaplasmid = 60460, Hobgoblin = 2454, LightMutatedDrone = 60478, DronesSkill = 3436;

    /// <summary>The rolls of both mutations: the module's worked example (ADR 0016) and the drone's roll at the ends of its bands.</summary>
    private static readonly Dictionary<int, double> Rolls = new()
    {
        [6] = 0.5, [20] = 0.25, [30] = 0.75, [50] = 0.0, [554] = 1.0,
        [9] = 0, [37] = 0.5, [64] = 1, [263] = 0.5, [265] = 1,
    };

    private static readonly string[] Announced = ["OnItemChange", "OnItemChange", "OnItemChange"];

    private static async Task<long> GiveAsync(Rig rig, long owner, int type, long location, int flag, bool singleton)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await rig.Items.CreateAsync(connection, transaction, new NewItem(type, owner, location, flag, 1, singleton));
        await transaction.CommitAsync();
        return id;
    }

    /// <summary>The route as the Host builds it (Program.cs): the mutation authority over the rig's stores and bus, and the service over both.</summary>
    private static async Task<DynamicItemRpcService> RouteAsync(Rig rig)
    {
        var sde = new SdeReader(rig.Source);
        var catalog = await MutatorCatalog.LoadAsync(sde);
        var mutations = new ItemMutationService(rig.Source, rig.Items, rig.Items.Mutations, catalog, rig.Statics, new BusItemMutationEvents(rig.Events), () => ClockMs,
            attribute => Rolls.GetValueOrDefault(attribute, 0.5));
        return new DynamicItemRpcService(rig.Items, mutations, rig.Statics, new ItemTypeCatalog(sde), rig.Ships);
    }

    private static async Task<long> MutateAsync(Rig rig, ServiceRegistry registry, ClientSession session, long mutator, long source)
    {
        var service = registry.Lookup("dynamicItemService") ?? throw new InvalidOperationException("the dynamic item route is not registered");
        var answer = await service.CallAsync(new ServiceCall
        {
            Method = "CreateDynamicItem", Args = [new PyLong(mutator), new PyLong(source)], Session = session, CallId = new PyInt(1),
        });
        return Events.Number(answer);
    }

    private static async Task<PyValue> InfoAsync(ServiceRegistry registry, ClientSession session, long item)
    {
        var service = registry.Lookup("dynamicItemService") ?? throw new InvalidOperationException("the dynamic item route is not registered");
        return await service.CallAsync(new ServiceCall
        {
            Method = "GetDynamicItemInfo", Args = [new PyLong(item)], Session = session, CallId = new PyInt(1),
        });
    }

    private static double NumberOf(PyValue value) => value switch
    {
        PyReal real => real.Value,
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        _ => throw new InvalidOperationException(value.ToString()),
    };

    private static double AttributeOf(PyValue info, int attribute) =>
        NumberOf(MutatedDroneHostTests.AttributesOf([info]).Entries.Single(e => e.Key is PyInt key && key.Value == attribute).Value);

    /// <summary>
    /// /mutatemax on a fitted microwarpdrive (online, damaged, in a weapon group) and a stack of three drones, docked and in space: each becomes a new item with
    /// every attribute at the good end of its interval, the module keeps what it had, the client is told, and a second run changes nothing.
    /// </summary>
    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mutatemax_gives_fitted_modules_and_bay_drones_their_best_rolls_and_keeps_the_fit(bool inSpace)
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(c, 1);
        var fitted = (await rig.Items.InLocationAsync(c.ShipId, c.CharacterId)).ToArray();
        var afterburner = fitted.Single(item => item.Flag == ItemFlags.MedSlot0);
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, afterburner.Id, c.ShipId, Rig.Station, ItemFlags.Hangar, null));
        var gun = fitted.First(item => item.Flag == ItemFlags.HiSlot0);
        var module = await GiveAsync(rig, c.CharacterId, MicrowarpdriveI, c.ShipId, ItemFlags.MedSlot0, singleton: true);
        long drones;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            drones = await rig.Items.CreateAsync(connection, transaction, new NewItem(Hobgoblin, c.CharacterId, c.ShipId, CharacterShips.DroneBayFlag, 3));
            await rig.Modules.SetAsync(connection, transaction, module, Eve.Dogma.ItemState.Online);
            await transaction.CommitAsync();
        }
        var damage = new Eve.Fitting.ModuleCondition(0.25, 0, 0, false);
        await rig.Modules.SetModuleConditionsAsync(new Dictionary<long, Eve.Fitting.ModuleCondition> { [module] = damage });
        await rig.Ships.UpdateWeaponBanksAsync(c.ShipId, _ => new Dictionary<long, IReadOnlyList<long>> { [module] = [gun.Id] });
        if (inSpace)
            await rig.Space.UndockAsync(session, null, CancellationToken.None);

        var sde = new SdeReader(rig.Source);
        var catalog = await MutatorCatalog.LoadAsync(sde);
        var mutations = new ItemMutationService(rig.Source, rig.Items, rig.Items.Mutations, catalog, rig.Statics, new BusItemMutationEvents(rig.Events), () => ClockMs);
        var commands = new Eve.Services.Slash.ItemCommands(new Eve.Services.Slash.ItemTypeNames(sde), rig.Ships, rig.Statics, () => ClockMs,
            rig.Space, inventory: rig.Items, mutations: mutations);
        Events.Of(session);
        rig.Sim.Heard.Clear();

        Assert.StartsWith("Changed 4, ", await commands.MutateMaxAsync(session, "", CancellationToken.None));

        Assert.Null(await rig.Items.GetAsync(module));
        Assert.Null(await rig.Items.GetAsync(drones));
        var after = await rig.Items.InLocationAsync(c.ShipId, c.CharacterId);
        var made = after.Single(item => item.Flag == ItemFlags.MedSlot0);
        var light = after.Where(item => item.Flag == CharacterShips.DroneBayFlag).ToArray();
        Assert.Equal((AbyssalMicrowarpdrive, 1L, true), (made.TypeId, made.Quantity, made.Singleton));
        Assert.Equal(3, light.Length);
        Assert.All(light, drone => Assert.Equal((LightMutatedDrone, 1L, true), (drone.TypeId, drone.Quantity, drone.Singleton)));

        // capacitor need, power, CPU and signature want the low end of the interval, speed the high end
        var record = (await rig.Items.Mutations.GetAsync(made.Id))!;
        var plan = Assert.IsType<Accepted<MutationPlan>>(catalog.Plan(record.MutatorTypeId, MicrowarpdriveI)).Value;
        Assert.All(plan.Ranges, range => Assert.Equal(range.AttributeId == 20 ? range.High : range.Low, record.Multipliers[range.AttributeId]));
        var world = (await rig.Ships.LoadAsync(c.CharacterId))!.World;
        Assert.Equal(record.MutatedValues[30], world.Get(made.Id, 30), 6);

        // what the module had goes with it
        Assert.Equal(Eve.Dogma.ItemState.Online, world.Item(made.Id)!.State);
        Assert.Equal(damage, (await rig.Modules.ModuleConditionsAsync([made.Id]))[made.Id]);
        var bank = Assert.Single(await rig.Ships.WeaponBanksAsync(c.ShipId));
        Assert.Equal((made.Id, gun.Id), (bank.Key, Assert.Single(bank.Value)));

        var names = Events.Of(session, clear: false).Select(e => e.Name).ToList();
        Assert.Equal(6, names.Count(name => name == "OnItemChange"));
        Assert.Contains("OnWeaponBanksChanged", names);
        Assert.True(names.LastIndexOf("OnMultiEvent") > names.LastIndexOf("OnItemChange"), "the client knows the module before it is told that it is online");
        Assert.Equal(inSpace, rig.Sim.Heard.OfType<SimShipChanged>().Any());
        Assert.Equal(inSpace, rig.Sim.Heard.OfType<SimSetModuleOffline>().Any(stopped => stopped.ModuleId == module));

        Assert.StartsWith("Changed 0, ", await commands.MutateMaxAsync(session, "", CancellationToken.None));
        Assert.Equal("No such module or drone on your ship.", await commands.MutateMaxAsync(session, module.ToString(), CancellationToken.None));
        Assert.Equal("Usage: /mutatemax [itemID]", await commands.MutateMaxAsync(session, "all", CancellationToken.None));
    }

    [PgFact]
    public async Task The_host_route_refuses_a_pair_in_a_remote_station_without_consuming_or_notifying()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character, 1);
        Events.Of(session);
        rig.Registry.Register(await RouteAsync(rig));

        var remoteStation = Rig.Station + 1_000_000;
        var mutator = await GiveAsync(rig, character.CharacterId, ModuleMutaplasmid, remoteStation, ItemFlags.Hangar, singleton: true);
        var source = await GiveAsync(rig, character.CharacterId, MicrowarpdriveI, remoteStation, ItemFlags.Hangar, singleton: true);

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => MutateAsync(rig, rig.Registry, session, mutator, source));

        Assert.Equal("CustomNotify", refused.Error.UserErrorMessage);
        Assert.NotNull(await rig.Items.GetAsync(mutator));
        Assert.NotNull(await rig.Items.GetAsync(source));
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task The_host_route_mutates_between_a_local_container_and_the_station_hangar_into_the_mutator_location()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character, 1);
        Events.Of(session);
        rig.Registry.Register(await RouteAsync(rig));

        var container = await GiveAsync(rig, character.CharacterId, 3465, Rig.Station, ItemFlags.Hangar, singleton: true);
        var mutator = await GiveAsync(rig, character.CharacterId, ModuleMutaplasmid, container, ItemFlags.Hangar, singleton: true);
        var source = await GiveAsync(rig, character.CharacterId, MicrowarpdriveI, Rig.Station, ItemFlags.Hangar, singleton: true);

        var resultId = await MutateAsync(rig, rig.Registry, session, mutator, source);

        var result = Assert.IsType<Eve.Inventory.Item>(await rig.Items.GetAsync(resultId));
        Assert.Equal(AbyssalMicrowarpdrive, result.TypeId);
        Assert.Equal((container, ItemFlags.Hangar), (result.LocationId, result.Flag));
        Assert.Equal(3, Events.Of(session).Count(e => e.Name == "OnItemChange"));
        Assert.Null(await rig.Items.GetAsync(mutator));
        Assert.Null(await rig.Items.GetAsync(source));
    }

    [PgFact]
    public async Task Mutatemax_docked_replaces_fitted_modules_and_drone_stack_over_registered_slash_wire()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(c, 1);
        session.Set("accountRole", new PyLong(GameMasterRoles.Gmh));
        Events.Of(session);

        var sde = new SdeReader(rig.Source);
        var catalog = await MutatorCatalog.LoadAsync(sde);
        var mutations = new ItemMutationService(rig.Source, rig.Items, rig.Items.Mutations, catalog, rig.Statics,
            new BusItemMutationEvents(rig.Events), () => ClockMs, attribute => Rolls.GetValueOrDefault(attribute, 0.5));
        var items = new ItemCommands(new ItemTypeNames(sde), rig.Ships, rig.Statics, () => ClockMs,
            rig.Space, inventory: rig.Items, mutations: mutations);
        rig.Registry.Register(await RouteAsync(rig));
        rig.Registry.Register(new SlashWireService(new SlashService(new ShipHealthCommands(null!, null!, () => ClockMs), items: items)));

        var starter = (await rig.Items.InLocationAsync(c.ShipId, c.CharacterId)).Single(i => i.Flag == ItemFlags.MedSlot0);
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, starter.Id, c.ShipId, Rig.Station, ItemFlags.Hangar, null));
        var module0 = await GiveAsync(rig, c.CharacterId, MicrowarpdriveI, c.ShipId, ItemFlags.MedSlot0, singleton: true);
        var slot1 = ItemFlags.MedSlot0 + 1;
        var module1 = await GiveAsync(rig, c.CharacterId, MicrowarpdriveI, c.ShipId, slot1, singleton: true);
        var charge = await GiveAsync(rig, c.CharacterId, 215, c.ShipId, ItemFlags.MedSlot0, singleton: false);
        long droneStack;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            droneStack = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(Hobgoblin, c.CharacterId, c.ShipId, ItemFlags.DroneBay, 2, false));
            await rig.Modules.SetAsync(connection, transaction, module0, Eve.Dogma.ItemState.Online);
            await rig.Modules.SetAsync(connection, transaction, module1, Eve.Dogma.ItemState.Online);
            await transaction.CommitAsync();
        }
        await rig.Ships.UpdateWeaponBanksAsync(c.ShipId, _ => new Dictionary<long, IReadOnlyList<long>> { [module0] = [module1] });

        var answer = await rig.RegisteredCallAsync(session, "slash", "SlashCmd", new PyStr("/mutatemax"));
        Assert.Equal("Changed 4, skipped 2 (no mutaplasmid applies, or already at its best).", Assert.IsType<PyStr>(answer).Value);
        var notices = Events.Of(session);
        Assert.Equal(
            ["OnItemChange", "OnItemChange", "OnItemChange", "OnItemChange", "OnItemChange", "OnItemChange", "OnItemChange", "OnWeaponBanksChanged"],
            notices.Where(e => e.Name != "OnMultiEvent").Select(e => e.Name));
        var itemRows = notices.Where(e => e.Name == "OnItemChange")
            .Select(e => (Event: e, Row: Assert.IsType<PyPackedRow>(e.Args[0]))).ToArray();
        Assert.Equal(module0, Events.Number(itemRows[0].Row.Values[0]));
        Assert.Equal(MicrowarpdriveI, Events.Number(itemRows[0].Row.Values[1]));
        Assert.Equal(-1, Events.Number(itemRows[0].Row.Values[5]));
        Assert.Equal(CharacterShips.JunkLocation, Events.Number(itemRows[0].Row.Values[3]));
        Assert.Equal(AbyssalMicrowarpdrive,
            Events.Number(itemRows[1].Row.Values[1]));
        Assert.Equal(c.ShipId, Events.Number(itemRows[1].Row.Values[3]));
        Assert.Equal(ItemFlags.MedSlot0, Events.Number(itemRows[1].Row.Values[4]));
        Assert.Equal(-1, Events.Number(itemRows[1].Row.Values[5]));
        Assert.Equal(module1, Events.Number(itemRows[2].Row.Values[0]));
        Assert.Equal(droneStack, Events.Number(itemRows[4].Row.Values[0]));
        Assert.Equal(Hobgoblin, Events.Number(itemRows[4].Row.Values[1]));
        Assert.Equal(0, Events.Number(itemRows[4].Row.Values[5]));
        var previousStack = Assert.IsType<PyDict>(itemRows[4].Event.Args[1]);
        Assert.Equal(2, Events.Number(previousStack.Entries.Single(entry => entry.Key == new PyInt(9)).Value));
        Assert.Equal(LightMutatedDrone, Events.Number(itemRows[5].Row.Values[1]));
        Assert.Equal(-1, Events.Number(itemRows[5].Row.Values[5]));
        Assert.Equal(-1, Events.Number(itemRows[6].Row.Values[5]));
        Assert.Null(await rig.Items.GetAsync(module0));
        Assert.Null(await rig.Items.GetAsync(module1));
        Assert.Null(await rig.Items.GetAsync(droneStack));

        var shipItems = await rig.Items.InLocationAsync(c.ShipId, c.CharacterId);
        var fitted = shipItems.Where(i => (i.Flag == ItemFlags.MedSlot0 || i.Flag == slot1)
            && rig.Statics.Type(i.TypeId)?.CategoryId == rig.Statics.CategoryId("Module")).ToArray();
        var drones = shipItems.Where(i => i.Flag == ItemFlags.DroneBay).ToArray();
        Assert.Equal(2, fitted.Length);
        Assert.All(fitted, item => Assert.Equal(AbyssalMicrowarpdrive, item.TypeId));
        Assert.Equal(2, drones.Length);
        Assert.All(drones, drone => Assert.Equal(LightMutatedDrone, drone.TypeId));
        Assert.Equal(2, drones.Sum(d => d.Quantity));
        Assert.Equal(charge, Assert.Single(shipItems, item => item.Id == charge).Id);
        var banks = await rig.Ships.WeaponBanksAsync(c.ShipId);
        Assert.Equal(fitted.Single(i => i.Flag == slot1).Id, Assert.Single(banks[fitted.Single(i => i.Flag == ItemFlags.MedSlot0).Id]));

        var snapshot = (await rig.Ships.LoadAsync(c.CharacterId))!;
        Assert.All(fitted, item => Assert.Equal(Eve.Dogma.ItemState.Online, snapshot.World.Item(item.Id)!.State));
        var login = await rig.SessionAsync(c, 2);
        var info = await InfoAsync(rig.Registry, login, fitted[0].Id);
        Assert.Equal(catalog.Best(MicrowarpdriveI, rig.Statics.Type(MicrowarpdriveI)!.Attributes)!.Plan.MutatorTypeId,
            Events.Number(MutatedDroneHostTests.DictWith(info, "mutatorTypeID")!.Entries.Single(e => JsSemantics.StringValue(e.Key) == "mutatorTypeID").Value));

        var restoredAnswer = await rig.RegisteredCallAsync(session, "slash", "SlashCmd", new PyStr("/unmutate"));
        Assert.StartsWith("Changed 4, skipped ", Assert.IsType<PyStr>(restoredAnswer).Value);
        var restoredItems = await rig.Items.InLocationAsync(c.ShipId, c.CharacterId);
        var restoredModules = restoredItems.Where(i => (i.Flag == ItemFlags.MedSlot0 || i.Flag == slot1)
            && rig.Statics.Type(i.TypeId)?.CategoryId == rig.Statics.CategoryId("Module")).ToArray();
        var restoredDrones = restoredItems.Where(i => i.Flag == ItemFlags.DroneBay).ToArray();
        Assert.Equal(2, restoredModules.Length);
        Assert.All(restoredModules, item => Assert.Equal(MicrowarpdriveI, item.TypeId));
        Assert.Equal(2, restoredDrones.Length);
        Assert.All(restoredDrones, item => Assert.Equal(Hobgoblin, item.TypeId));
        Assert.Equal(2, restoredDrones.Sum(item => item.Quantity));
        Assert.Single(restoredItems, item => item.Id == charge);
        foreach (var old in fitted.Concat(drones)) Assert.Null(await rig.Items.GetAsync(old.Id));
        foreach (var current in restoredModules.Concat(restoredDrones)) Assert.Null(await rig.Items.Mutations.GetAsync(current.Id));
        var restoredBanks = await rig.Ships.WeaponBanksAsync(c.ShipId);
        Assert.Equal(restoredModules.Single(i => i.Flag == slot1).Id,
            Assert.Single(restoredBanks[restoredModules.Single(i => i.Flag == ItemFlags.MedSlot0).Id]));
        var restoredSnapshot = (await rig.Ships.LoadAsync(c.CharacterId))!;
        Assert.All(restoredModules, item => Assert.Equal(Eve.Dogma.ItemState.Online, restoredSnapshot.World.Item(item.Id)!.State));
    }


    [PgFact]
    public async Task Refill_docked_registered_command_restores_only_reserves_and_capacitor() =>
        await RefillRegisteredAsync(false);

    [PgFact]
    public async Task Refill_in_space_registered_command_restores_reserves_and_sim_capacitor() =>
        await RefillRegisteredAsync(true);

    private static async Task RefillRegisteredAsync(bool inSpace)
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync(shipTypeId: 601);
        var session = await rig.SessionAsync(c);
        session.Set("accountRole", new PyLong(GameMasterRoles.Gmh));
        var before = new Eve.Fitting.ShipCondition(0.25, 0.2, 0.6, 0.3, false);
        await rig.Modules.SetShipConditionAsync(c.ShipId, before);
        const int chargeType = 215;
        await rig.Statics.EnsureTypesAsync([chargeType]);
        Assert.NotNull(await rig.Ships.CreateInShipCargoAsync(c.CharacterId, c.ShipId, chargeType, 1, checkCapacity: true));
        rig.Registry.Register(new SlashWireService(new SlashService(new ShipHealthCommands(rig.Ships, rig.Statics, () => ClockMs, rig.Space))));
        if (inSpace)
        {
            var oid = await rig.BindShipAsync(session);
            await rig.ShipCallAsync(session, "Undock", oid, new PyLong(c.ShipId), PyBool.False);
            await rig.BindBeyonceAsync(session);
            await rig.BindShipInSpaceAsync(session);
            rig.Sim.ConditionAnswer = new SimCondition(before.Damage, before.ArmorDamage, before.ShieldCharge, before.Charge);
        }
        Events.Of(session);
        rig.Sim.Heard.Clear();
        var answer = await rig.RegisteredCallAsync(session, "slash", "SlashCmd", new PyStr("/refill"));
        Assert.StartsWith("Refilled active ship reserves:", JsSemantics.StringValue(answer));
        Assert.Equal(before with { Charge = 1 }, await rig.Modules.ShipConditionAsync(c.ShipId));
        var items = await rig.Items.InLocationAsync(c.ShipId, c.CharacterId);
        Assert.True(items.Where(i => i.TypeId == chargeType && i.Flag is 5 or 143).Sum(i => i.Quantity) > 1);
        Assert.Contains(Events.Of(session), e => e.Name == "OnItemChange");
        if (inSpace)
        {
            var updates = rig.Sim.Heard.OfType<SimShipChanged>().Where(e => e.ChargeGJ is > 0).ToArray();
            Assert.NotEmpty(updates);
        }
    }


    [PgFact]
    public async Task Cleanup_docked_preview_is_explicit_and_preserves_nonempty_selected_and_foreign_items()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var other = await rig.NewCharacterAsync("Other Cleanup Pilot", account: 2);
        var session = await rig.SessionAsync(character);
        session.Set("accountRole", new PyLong(GameMasterRoles.Gmh));
        var empty = await GiveAsync(rig, character.CharacterId, CharacterShips.CapsuleTypeId, Rig.Station, ItemFlags.Hangar, true);
        var full = await GiveAsync(rig, character.CharacterId, CharacterShips.CapsuleTypeId, Rig.Station, ItemFlags.Hangar, true);
        var contents = await GiveAsync(rig, other.CharacterId, 34, full, CharacterShips.CargoFlag, false);
        var foreign = await GiveAsync(rig, other.CharacterId, CharacterShips.CapsuleTypeId, Rig.Station, ItemFlags.Hangar, true);
        var service = new SlashService(new ShipHealthCommands(rig.Ships, rig.Statics, () => rig.Now),
            items: new ItemCommands(new ItemTypeNames(new SdeReader(rig.Source)), rig.Ships, rig.Statics, () => rig.Now,
                containers: rig.Containers));
        rig.Registry.Register(new SlashWireService(service));
        async Task<string> Cmd(string command) => JsSemantics.StringValue(await rig.RegisteredCallAsync(session, "slash", "SlashCmd", new PyStr(command)))!;
        var preview = await Cmd("/cleanup");
        Assert.StartsWith("Cleanup preview (1 empty objects", preview);
        session.Set("accountRole", new PyLong(0));
        Assert.Equal(SlashService.NotGameMaster, await Cmd("/cleanup"));
        session.Set("accountRole", new PyLong(GameMasterRoles.Gmh));
        Assert.Contains(empty.ToString(), preview);
        Assert.DoesNotContain(full.ToString(), preview);
        Assert.DoesNotContain(foreign.ToString(), preview);
        Assert.NotNull(await rig.Items.GetAsync(empty));
        Assert.StartsWith("Usage:", await Cmd("/cleanup confirm"));
        var confirm = preview.Split("Run /cleanup confirm ")[1].Split(' ')[0];
        rig.Now += 121_000;
        Assert.StartsWith("Cleanup preview expired", await Cmd($"/cleanup confirm {confirm}"));
        Assert.NotNull(await rig.Items.GetAsync(empty));
        preview = await Cmd("/cleanup");
        confirm = preview.Split("Run /cleanup confirm ")[1].Split(' ')[0];
        var newlyCreated = await GiveAsync(rig, character.CharacterId, CharacterShips.CapsuleTypeId, Rig.Station, ItemFlags.Hangar, true);
        Assert.StartsWith("Cleanup changed", await Cmd($"/cleanup confirm {confirm}"));
        Assert.NotNull(await rig.Items.GetAsync(empty));
        Assert.NotNull(await rig.Items.GetAsync(newlyCreated));
        preview = await Cmd("/cleanup");
        confirm = preview.Split("Run /cleanup confirm ")[1].Split(' ')[0];
        var concurrent = await Task.WhenAll(Cmd($"/cleanup confirm {confirm}"), Cmd($"/cleanup confirm {confirm}"));
        Assert.Single(concurrent, answer => answer == "Removed 2 confirmed empty objects.");
        Assert.Single(concurrent, answer => answer.StartsWith("Cleanup preview expired"));
        Assert.Null(await rig.Items.GetAsync(empty));
        Assert.Null(await rig.Items.GetAsync(newlyCreated));
        Assert.NotNull(await rig.Items.GetAsync(full));
        Assert.NotNull(await rig.Items.GetAsync(contents));
        Assert.NotNull(await rig.Items.GetAsync(foreign));
        Assert.NotNull(await rig.Items.GetAsync(character.ShipId));
        Assert.StartsWith("Cleanup preview expired", await Cmd($"/cleanup confirm {confirm}"));
    }

    [PgFact]
    public async Task Cleanup_space_preserves_nonempty_wrecks_and_removes_only_confirmed_own_empty_objects()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var other = await rig.NewCharacterAsync("Other Cleanup Pilot", account: 2);
        var session = await rig.SessionAsync(character);
        session.Set("accountRole", new PyLong(GameMasterRoles.Gmh));
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(character.ShipId), PyBool.False);
        await rig.BindBeyonceAsync(session);
        await rig.BindShipInSpaceAsync(session);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var types = await new SdeReader(rig.Source).ReadTypeSummariesAsync();
        var wreckType = types.First(type => type.Name == "Amarr Frigate Wreck").TypeId;
        async Task<long> Wreck(long owner, bool empty)
        {
            var made = await rig.Ships.LeaveWreckAsync(wreckType, owner, system,
                empty ? [] : [new WreckContent(34, 1, false)]);
            await rig.SpaceItems.SaveAsync(new SpaceItem(made.Wreck.Id, system, [1000,2000,3000], [1,0,0], 14,
                186, character.ShipId, owner, 0, 0, 0, long.MaxValue));
            return made.Wreck.Id;
        }
        var emptyWreck = await Wreck(character.CharacterId, true);
        var fullWreck = await Wreck(character.CharacterId, false);
        var foreignWreck = await Wreck(other.CharacterId, true);
        var capsule = await GiveAsync(rig, character.CharacterId, CharacterShips.CapsuleTypeId, system, CharacterShips.InSpaceFlag, true);
        await rig.SpaceItems.SaveAsync(new SpaceItem(capsule, system, [1000,2000,3000], [1,0,0], 14,
            CharacterShips.CapsuleGroupId, 0, character.CharacterId, 0, 0, 0, long.MaxValue, Kind: SpaceItemKind.EjectedShip));
        var service = new SlashService(new ShipHealthCommands(rig.Ships, rig.Statics, () => rig.Now, rig.Space),
            items: new ItemCommands(new ItemTypeNames(new SdeReader(rig.Source)), rig.Ships, rig.Statics, () => rig.Now,
                containers: rig.Containers));
        rig.Registry.Register(new SlashWireService(service));
        async Task<string> Cmd(string command) => JsSemantics.StringValue(await rig.RegisteredCallAsync(session, "slash", "SlashCmd", new PyStr(command)))!;
        var preview = await Cmd("/cleanup");
        Assert.StartsWith("Cleanup preview (2 empty objects", preview);
        Assert.Contains(emptyWreck.ToString(), preview);
        Assert.Contains(capsule.ToString(), preview);
        Assert.DoesNotContain(fullWreck.ToString(), preview);
        Assert.DoesNotContain(foreignWreck.ToString(), preview);
        var confirm = preview.Split("Run /cleanup confirm ")[1].Split(' ')[0];
        var lateContent = await GiveAsync(rig, character.CharacterId, 34, emptyWreck, CharacterShips.ContainerFlag, false);
        Assert.StartsWith("Cleanup changed", await Cmd($"/cleanup confirm {confirm}"));
        Assert.NotNull(await rig.Items.GetAsync(emptyWreck));
        Assert.NotNull(await rig.Items.GetAsync(capsule));
        Assert.NotNull(await rig.Items.GetAsync(lateContent));
        var otherEmpty = await Wreck(character.CharacterId, true);
        preview = await Cmd("/cleanup");
        Assert.StartsWith("Cleanup preview (2 empty objects", preview);
        confirm = preview.Split("Run /cleanup confirm ")[1].Split(' ')[0];
        rig.Sim.Heard.Clear();
        Assert.Equal("Removed 2 confirmed empty objects.", await Cmd($"/cleanup confirm {confirm}"));
        Assert.Null(await rig.Items.GetAsync(otherEmpty));
        Assert.Null(await rig.SpaceItems.GetAsync(otherEmpty));
        Assert.Single(rig.Sim.Heard.OfType<SimRemoveWreck>());
        Assert.Null(await rig.Items.GetAsync(capsule));
        Assert.Null(await rig.SpaceItems.GetAsync(capsule));
        Assert.Single(rig.Sim.Heard.OfType<SimRemoveUnpilotedShip>());
        Assert.NotNull(await rig.Items.GetAsync(fullWreck));
        Assert.NotNull(await rig.Items.GetAsync(foreignWreck));
        Assert.NotNull(await rig.Items.GetAsync(emptyWreck));
        Assert.NotNull(await rig.Items.GetAsync(character.ShipId));
    }


    [PgFact]
    public async Task Cleanup_rolls_back_the_entire_batch_and_never_previews_the_selected_capsule()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync(shipTypeId: CharacterShips.CapsuleTypeId);
        var session = await rig.SessionAsync(character);
        session.Set("accountRole", new PyLong(GameMasterRoles.Gmh));
        var first = await GiveAsync(rig, character.CharacterId, CharacterShips.CapsuleTypeId, Rig.Station, ItemFlags.Hangar, true);
        var second = await GiveAsync(rig, character.CharacterId, CharacterShips.CapsuleTypeId, Rig.Station, ItemFlags.Hangar, true);
        var preview = await rig.Containers.PreviewCleanupAsync(session, CancellationToken.None);
        Assert.NotNull(preview);
        Assert.Equal(new[] { first, second }, preview.Select(target => target.ItemId));
        await using (var create = rig.Source.CreateCommand($"CREATE TABLE {rig.InventorySchema}.cleanup_fixture_guard (id bigint REFERENCES {rig.InventorySchema}.items(id))"))
            await create.ExecuteNonQueryAsync();
        await using (var insert = rig.Source.CreateCommand($"INSERT INTO {rig.InventorySchema}.cleanup_fixture_guard VALUES ($1)"))
        {
            insert.Parameters.AddWithValue(second);
            await insert.ExecuteNonQueryAsync();
        }
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            rig.Containers.ConfirmCleanupAsync(session, preview, CancellationToken.None));
        Assert.Equal(Npgsql.PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        Assert.NotNull(await rig.Items.GetAsync(first));
        Assert.NotNull(await rig.Items.GetAsync(second));
        Assert.NotNull(await rig.Items.GetAsync(character.ShipId));
        Assert.Equal(character.ShipId, (await rig.Ships.CharacterAsync(character.CharacterId))!.ShipId);
    }

    [PgFact]
    public async Task Cleanup_runtime_retries_until_wreck_and_already_removed_hull_are_confirmed_absent()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        session.Set("accountRole", new PyLong(GameMasterRoles.Gmh));
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(character.ShipId), PyBool.False);
        await rig.BindBeyonceAsync(session);
        await rig.BindShipInSpaceAsync(session);
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var wreckType = (await new SdeReader(rig.Source).ReadTypeSummariesAsync()).First(t => t.Name == "Amarr Frigate Wreck").TypeId;
        var wreck = (await rig.Ships.LeaveWreckAsync(wreckType, character.CharacterId, system, [])).Wreck.Id;
        await rig.SpaceItems.SaveAsync(new SpaceItem(wreck, system, [1000,2000,3000], [1,0,0], 14,
            186, character.ShipId, character.CharacterId, 0, 0, 0, long.MaxValue));
        var capsule = await GiveAsync(rig, character.CharacterId, CharacterShips.CapsuleTypeId, system, CharacterShips.InSpaceFlag, true);
        await rig.SpaceItems.SaveAsync(new SpaceItem(capsule, system, [1000,2000,3000], [1,0,0], 14,
            CharacterShips.CapsuleGroupId, 0, character.CharacterId, 0, 0, 0, long.MaxValue, Kind: SpaceItemKind.EjectedShip));

        var preview = await rig.Containers.PreviewCleanupAsync(session, CancellationToken.None);
        Assert.NotNull(preview);
        Assert.Equal(2, preview.Count);
        rig.Sim.IsConnected = false;
        Assert.Null(await rig.Containers.ConfirmCleanupAsync(session, preview, CancellationToken.None));
        Assert.NotNull(await rig.Items.GetAsync(wreck));
        Assert.NotNull(await rig.Items.GetAsync(capsule));
        rig.Sim.IsConnected = true;
        rig.Sim.WreckPresence = request => request.ItemId == wreck;
        rig.Sim.RemoveUnpilotedShipAnswer = request => new SimRemoveUnpilotedShipReply(request.RequestId, request.Scene, request.ShipId, false, null);
        var outcome = await rig.Containers.ConfirmCleanupAsync(session, preview, CancellationToken.None);
        Assert.NotNull(outcome);
        Assert.Equal(2, outcome.Removed.Count);
        Assert.Equal(new[] { wreck, capsule }.Order().ToArray(), outcome.PendingRuntime.Order().ToArray());
        Assert.Null(await rig.Items.GetAsync(wreck));
        Assert.Null(await rig.Items.GetAsync(capsule));
        Assert.Null(await rig.SpaceItems.GetAsync(wreck));
        Assert.Null(await rig.SpaceItems.GetAsync(capsule));

        rig.Sim.Heard.Clear();
        rig.Sim.IsConnected = false;
        await rig.Containers.SweepAsync();
        Assert.Empty(rig.Sim.Heard.OfType<SimRemoveWreck>());
        Assert.Empty(rig.Sim.Heard.OfType<SimRemoveUnpilotedShip>());
        rig.Sim.IsConnected = true;
        rig.Sim.WreckPresence = _ => false;
        rig.Sim.PositionReplyOverride = target => target == capsule ? new CommandReply(false, 0, "TARGET_NOT_FOUND") : null;
        await rig.Containers.SweepAsync();
        Assert.Single(rig.Sim.Heard.OfType<SimRemoveWreck>());
        Assert.Single(rig.Sim.Heard.OfType<SimRemoveUnpilotedShip>());
        rig.Sim.Heard.Clear();
        await rig.Containers.SweepAsync();
        Assert.Empty(rig.Sim.Heard.OfType<SimRemoveWreck>());
        Assert.Empty(rig.Sim.Heard.OfType<SimRemoveUnpilotedShip>());
    }

    private sealed class SlashWireService(SlashService inner) : IService
    {
        public string Name => "slash";
        public ValueTask<PyValue> CallAsync(ServiceCall call) => call.Method switch
        {
            "SlashCmd" => inner.SlashCmd(call),
            "ReportSlashCommandUsage" => inner.ReportSlashCommandUsage(call),
            _ => throw new InvalidOperationException($"Unknown slash method: {call.Method}"),
        };
        public bool HasMethod(string method) => method is "SlashCmd" or "ReportSlashCommandUsage";
    }

[PgFact]
    public async Task Mutatemax_in_space_refreshes_the_sim_and_keeps_online_slot_bank_and_charge_state()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(c, 1);
        session.Set("accountRole", new PyLong(GameMasterRoles.Gmh));
        Events.Of(session);

        var sde = new SdeReader(rig.Source);
        var catalog = await MutatorCatalog.LoadAsync(sde);
        var mutations = new ItemMutationService(rig.Source, rig.Items, rig.Items.Mutations, catalog, rig.Statics,
            new BusItemMutationEvents(rig.Events), () => ClockMs, attribute => Rolls.GetValueOrDefault(attribute, 0.5));
        var items = new ItemCommands(new ItemTypeNames(sde), rig.Ships, rig.Statics, () => ClockMs,
            rig.Space, inventory: rig.Items, mutations: mutations);
        rig.Registry.Register(await RouteAsync(rig));
        rig.Registry.Register(new SlashWireService(new SlashService(new ShipHealthCommands(null!, null!, () => ClockMs), items: items)));

        var starter = (await rig.Items.InLocationAsync(c.ShipId, c.CharacterId)).Single(i => i.Flag == ItemFlags.MedSlot0);
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, starter.Id, c.ShipId, Rig.Station, ItemFlags.Hangar, null));
        var slot1 = ItemFlags.MedSlot0 + 1;
        var module0 = await GiveAsync(rig, c.CharacterId, MicrowarpdriveI, c.ShipId, ItemFlags.MedSlot0, singleton: true);
        var module1 = await GiveAsync(rig, c.CharacterId, MicrowarpdriveI, c.ShipId, slot1, singleton: true);
        var charge = await GiveAsync(rig, c.CharacterId, 215, c.ShipId, ItemFlags.MedSlot0, singleton: false);
        long droneStack;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            droneStack = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(Hobgoblin, c.CharacterId, c.ShipId, ItemFlags.DroneBay, 2, false));
            await rig.Modules.SetAsync(connection, transaction, module0, Eve.Dogma.ItemState.Online);
            await rig.Modules.SetAsync(connection, transaction, module1, Eve.Dogma.ItemState.Online);
            await transaction.CommitAsync();
        }
        await rig.Ships.UpdateWeaponBanksAsync(c.ShipId, _ => new Dictionary<long, IReadOnlyList<long>> { [module0] = [module1] });

        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        await rig.BindShipInSpaceAsync(session);
        await rig.BindEntityAsync(session);
        Events.Of(session);

        var answer = await rig.RegisteredCallAsync(session, "slash", "SlashCmd", new PyStr("/mutatemax"));
        Assert.Equal("Changed 4, skipped 2 (no mutaplasmid applies, or already at its best).", Assert.IsType<PyStr>(answer).Value);
        var notices = Events.Of(session);
        Assert.Equal(
            ["OnItemChange", "OnItemChange", "OnItemChange", "OnItemChange", "OnItemChange", "OnItemChange", "OnItemChange", "OnWeaponBanksChanged"],
            notices.Where(e => e.Name != "OnMultiEvent").Select(e => e.Name));
        var itemRows = notices.Where(e => e.Name == "OnItemChange")
            .Select(e => (Event: e, Row: Assert.IsType<PyPackedRow>(e.Args[0]))).ToArray();
        Assert.Equal(module0, Events.Number(itemRows[0].Row.Values[0]));
        Assert.Equal(MicrowarpdriveI, Events.Number(itemRows[0].Row.Values[1]));
        Assert.Equal(-1, Events.Number(itemRows[0].Row.Values[5]));
        Assert.Equal(CharacterShips.JunkLocation, Events.Number(itemRows[0].Row.Values[3]));
        Assert.Equal(AbyssalMicrowarpdrive,
            Events.Number(itemRows[1].Row.Values[1]));
        Assert.Equal(c.ShipId, Events.Number(itemRows[1].Row.Values[3]));
        Assert.Equal(ItemFlags.MedSlot0, Events.Number(itemRows[1].Row.Values[4]));
        Assert.Equal(-1, Events.Number(itemRows[1].Row.Values[5]));
        Assert.Equal(module1, Events.Number(itemRows[2].Row.Values[0]));
        Assert.Equal(droneStack, Events.Number(itemRows[4].Row.Values[0]));
        Assert.Equal(Hobgoblin, Events.Number(itemRows[4].Row.Values[1]));
        Assert.Equal(0, Events.Number(itemRows[4].Row.Values[5]));
        var previousStack = Assert.IsType<PyDict>(itemRows[4].Event.Args[1]);
        Assert.Equal(2, Events.Number(previousStack.Entries.Single(entry => entry.Key == new PyInt(9)).Value));
        Assert.Equal(LightMutatedDrone, Events.Number(itemRows[5].Row.Values[1]));
        Assert.Equal(-1, Events.Number(itemRows[5].Row.Values[5]));
        Assert.Equal(-1, Events.Number(itemRows[6].Row.Values[5]));
        Assert.Null(await rig.Items.GetAsync(module0));
        Assert.Null(await rig.Items.GetAsync(module1));
        Assert.Null(await rig.Items.GetAsync(droneStack));

        var shipItems = await rig.Items.InLocationAsync(c.ShipId, c.CharacterId);
        var fitted = shipItems.Where(i => (i.Flag == ItemFlags.MedSlot0 || i.Flag == slot1)
            && rig.Statics.Type(i.TypeId)?.CategoryId == rig.Statics.CategoryId("Module")).ToArray();
        var drones = shipItems.Where(i => i.Flag == ItemFlags.DroneBay).ToArray();
        Assert.Equal(2, fitted.Length);
        Assert.All(fitted, item => Assert.Equal(AbyssalMicrowarpdrive, item.TypeId));
        Assert.All(drones, drone => Assert.Equal(LightMutatedDrone, drone.TypeId));
        Assert.Equal(2, drones.Length);
        Assert.Equal(2, drones.Sum(d => d.Quantity));
        Assert.Single(shipItems, item => item.Id == charge);
        var banks = await rig.Ships.WeaponBanksAsync(c.ShipId);
        var master = fitted.Single(i => i.Flag == ItemFlags.MedSlot0).Id;
        var slave = fitted.Single(i => i.Flag == slot1).Id;
        Assert.Equal(slave, Assert.Single(banks[master]));
        var refreshed = rig.Sim.Heard.OfType<SimShipChanged>().Last();
        Assert.Contains(refreshed.Ship.Modules, module => module.ItemId == master && module.TypeId == AbyssalMicrowarpdrive);
        Assert.Contains(refreshed.Ship.Modules, module => module.ItemId == slave && module.TypeId == AbyssalMicrowarpdrive);

        var snapshot = (await rig.Ships.LoadAsync(c.CharacterId))!;
        Assert.All(fitted, item => Assert.Equal(Eve.Dogma.ItemState.Online, snapshot.World.Item(item.Id)!.State));
        var login = await rig.SessionAsync(c, 2);
        var info = await InfoAsync(rig.Registry, login, master);
        Assert.Equal(catalog.Best(MicrowarpdriveI, rig.Statics.Type(MicrowarpdriveI)!.Attributes)!.Plan.MutatorTypeId,
            Events.Number(MutatedDroneHostTests.DictWith(info, "mutatorTypeID")!.Entries.Single(e => JsSemantics.StringValue(e.Key) == "mutatorTypeID").Value));

        var restoredAnswer = await rig.RegisteredCallAsync(session, "slash", "SlashCmd", new PyStr("/unmutate"));
        Assert.StartsWith("Changed 4, skipped ", Assert.IsType<PyStr>(restoredAnswer).Value);
        var restoredItems = await rig.Items.InLocationAsync(c.ShipId, c.CharacterId);
        var restoredModules = restoredItems.Where(i => (i.Flag == ItemFlags.MedSlot0 || i.Flag == slot1)
            && rig.Statics.Type(i.TypeId)?.CategoryId == rig.Statics.CategoryId("Module")).ToArray();
        var restoredDrones = restoredItems.Where(i => i.Flag == ItemFlags.DroneBay).ToArray();
        Assert.Equal(2, restoredModules.Length);
        Assert.All(restoredModules, item => Assert.Equal(MicrowarpdriveI, item.TypeId));
        Assert.Equal(2, restoredDrones.Length);
        Assert.All(restoredDrones, item => Assert.Equal(Hobgoblin, item.TypeId));
        Assert.Equal(2, restoredDrones.Sum(item => item.Quantity));
        Assert.Single(restoredItems, item => item.Id == charge);
        foreach (var old in fitted.Concat(drones)) Assert.Null(await rig.Items.GetAsync(old.Id));
        foreach (var current in restoredModules.Concat(restoredDrones)) Assert.Null(await rig.Items.Mutations.GetAsync(current.Id));
        var restoredBanks = await rig.Ships.WeaponBanksAsync(c.ShipId);
        Assert.Equal(restoredModules.Single(i => i.Flag == slot1).Id,
            Assert.Single(restoredBanks[restoredModules.Single(i => i.Flag == ItemFlags.MedSlot0).Id]));
        var restoredSnapshot = (await rig.Ships.LoadAsync(c.CharacterId))!;
        Assert.All(restoredModules, item => Assert.Equal(Eve.Dogma.ItemState.Online, restoredSnapshot.World.Item(item.Id)!.State));
        var restoredRefresh = rig.Sim.Heard.OfType<SimShipChanged>().Last();
        Assert.All(restoredModules, item => Assert.Contains(restoredRefresh.Ship.Modules,
            module => module.ItemId == item.Id && module.TypeId == item.TypeId));
    }

    [PgFact]
    public async Task A_mutated_module_and_drone_made_through_the_host_route_are_fitted_launched_and_their_numbers_reach_dogma_and_the_client()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, c.CharacterId, [new CharacterSkill(RequiredSkill, 4, 250), new CharacterSkill(DronesSkill, 1, 250)]);
            await transaction.CommitAsync();
        }
        rig.Registry.Register(await RouteAsync(rig));
        var session = await rig.SessionAsync(c, 1);
        Events.Of(session);

        // the module: the starter afterburner goes to the hangar so that the made module takes the mid slot
        var afterburner = (await rig.Items.InLocationAsync(c.ShipId, c.CharacterId)).Single(i => i.Flag == ItemFlags.MedSlot0);
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, afterburner.Id, c.ShipId, Rig.Station, ItemFlags.Hangar, null));
        var moduleMutator = await GiveAsync(rig, c.CharacterId, ModuleMutaplasmid, Rig.Station, ItemFlags.Hangar, singleton: true);
        var moduleSource = await GiveAsync(rig, c.CharacterId, MicrowarpdriveI, Rig.Station, ItemFlags.Hangar, singleton: true);
        var module = await MutateAsync(rig, rig.Registry, session, moduleMutator, moduleSource);
        Assert.Equal(["OnItemChange", "OnItemChange", "OnItemChange"], Events.Of(session).Select(e => e.Name));
        Assert.Equal(AbyssalMicrowarpdrive, (await rig.Items.GetAsync(module))!.TypeId);
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, module, Rig.Station, c.ShipId, ItemFlags.MedSlot0, null));

        // the drone: a Hobgoblin I made into a Light Mutated Drone, moved into the bay
        var droneMutator = await GiveAsync(rig, c.CharacterId, DroneMutaplasmid, Rig.Station, ItemFlags.Hangar, singleton: true);
        var droneSource = await GiveAsync(rig, c.CharacterId, Hobgoblin, Rig.Station, ItemFlags.Hangar, singleton: true);
        var drone = await MutateAsync(rig, rig.Registry, session, droneMutator, droneSource);
        Assert.Equal(["OnItemChange", "OnItemChange", "OnItemChange"], Events.Of(session).Select(e => e.Name));
        Assert.Equal(LightMutatedDrone, (await rig.Items.GetAsync(drone))!.TypeId);
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(c.CharacterId, drone, Rig.Station, c.ShipId, CharacterShips.DroneBayFlag, null));

        // undock: the ship is in space with the fitted module and the drone in its bay
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        var ship = await rig.BindShipInSpaceAsync(session);
        await rig.BindEntityAsync(session);
        Events.Of(session);

        // dogma: the module carries the mutated power and CPU of its roll, the result's skill, and the input's unmutated values
        var world = (await rig.Ships.LoadAsync(c.CharacterId))!.World;
        Assert.Equal(198.75, world.Get(module, 30), 9);
        Assert.Equal(40.0, world.Get(module, 50), 9);
        Assert.Equal(3454.0, world.Get(module, 182), 9);
        Assert.Equal(40.0, world.Get(module, 9), 9);

        // the drone launched from the bay: the simulation is given its mutated speed, structure, armor, shield and damage
        var answer = await rig.ShipCallAsync(session, "LaunchDrones", ship, new PyList([Py.Tuple(InventoryWire.Id(drone), new PyInt(1))]), PyNone.Instance, PyBool.False);
        Assert.Equal([drone], Assert.IsType<PyDict>(answer).Entries.Select(e => Events.Number(e.Key)));
        var launch = Assert.Single(rig.Sim.Heard.OfType<SimLaunchDrone>());
        Assert.Equal(LightMutatedDrone, launch.Ship.TypeId);
        Assert.Equal(3220, launch.Ship.MaxVelocity, 6);
        Assert.Equal(140, launch.Ship.Vitals!.StructureHp, 6);
        Assert.Equal(103.5, launch.Ship.Vitals.ArmorHp, 6);
        Assert.Equal(46.25, launch.Ship.Vitals.ShieldCapacity, 6);
        Assert.Equal(35.2, launch.Weapon!.RawDamage[1], 6);

        // the client: the drone is primed with its mutated attributes, and the item moves out of the bay as an OnItemChange
        var told = Events.Of(session, clear: false);
        var prime = Assert.Single(told, e => e.Name == "OnGodmaPrimeItem");
        Assert.Equal(3220, MutatedDroneHostTests.PrimedAttribute(prime, 37), 6);
        for (var attempt = 0; attempt < 100 && !told.Any(e => e.Name == "OnItemChange"); attempt++)
        {
            await Task.Delay(100);
            told = Events.Of(session, clear: false);
        }
        Assert.Contains(told, e => e.Name == "OnItemChange");

        // GetDynamicItemInfo answers the same numbers for both items, with their provenance
        var droneInfo = await InfoAsync(rig.Registry, session, drone);
        Assert.Equal(DroneMutaplasmid, Events.Number(MutatedDroneHostTests.DictWith(droneInfo, "mutatorTypeID")!.Entries.Single(e => JsSemantics.StringValue(e.Key) == "mutatorTypeID").Value));
        Assert.Equal(3220, AttributeOf(droneInfo, 37), 6);
        var moduleInfo = await InfoAsync(rig.Registry, session, module);
        Assert.Equal(198.75, AttributeOf(moduleInfo, 30), 6);
    }
}
