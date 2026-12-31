using Eve.Inventory;
using Eve.Inventory.Mutation;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Dogma;
using Eve.Ships;
using Eve.Skills;
using Eve.Space;
using Eve.Sde;
using Npgsql;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The drones of a pilot as the host has them: launched from the drone bay (the item leaves it, the simulation is asked for the ball, the client is told), refused when the pilot has none
/// to fly, sent at targets, taken back into the bay when the simulation scoops them, and deleted when they are destroyed.
/// </summary>
public class DroneHostTests
{
    private const int Hobgoblin = 2454, DronesSkill = 3436, DroneDamageAmplifier = 47447;

    /// <summary>The rolls a mutated drone is given in tests (a roll that is not named is the middle of its band).</summary>
    internal static readonly Dictionary<int, double> MutationRolls = new() { [9] = 0, [37] = 0.5, [64] = 1, [263] = 0.5, [265] = 1 };

    internal sealed record Flying(Rig Rig, Eve.Services.ClientSession Session, long Drone, long Character, string Ship, string Entity, int System, long Module = 0);

    /// <summary>A pilot in space with a Hobgoblin I in the drone bay of its ship, and the Drones skill at level 1 unless <paramref name="skill"/> is 0.</summary>
    internal static async Task<Flying> FlyingWithADroneAsync(
        Rig rig, int skill = 1, bool withDroneDamageAmplifier = false, bool withDroneLinkAugmentor = false, int? droneTypeId = null, int? minerTypeId = null,
        int? solarSystemId = null, string characterName = "Space Tester", int? mutatorTypeId = null, long sessionId = 1, int? shipTypeId = null, int droneQuantity = 1, bool trainDroneSkills = true)
    {
        var character = await rig.NewCharacterAsync(characterName, shipTypeId: shipTypeId ?? Rig.Cockroach);
        if (solarSystemId is { } system)
        {
            // the pilot lives in that system from the start: its location is the system's constellation and region (the static data's)
            var place = rig.Systems.Get(system) ?? throw new InvalidOperationException($"the static data has no solar system {system}");
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Characters.SetLocationAsync(connection, transaction, character.CharacterId, system, place.ConstellationId, place.RegionId);
            await transaction.CommitAsync();
        }
        if (skill > 0)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId, [new CharacterSkill(DronesSkill, skill, 250)]);
            await transaction.CommitAsync();
        }
        if (withDroneDamageAmplifier || withDroneLinkAugmentor)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            if (withDroneDamageAmplifier)
            {
                var amplifierId = await rig.Items.CreateAsync(connection, transaction,
                    new NewItem(DroneDamageAmplifier, character.CharacterId, character.ShipId, Eve.Inventory.ItemFlags.LowSlot0, 1, true));
                await rig.Modules.SetAsync(connection, transaction, amplifierId, Eve.Dogma.ItemState.Online);
            }
            if (withDroneLinkAugmentor)
            {
                const int droneLinkAugmentor = 23527;
                var augmentorId = await rig.Items.CreateAsync(connection, transaction,
                    new NewItem(droneLinkAugmentor, character.CharacterId, character.ShipId, Eve.Inventory.ItemFlags.HiSlot0, 1, true));
                await rig.Modules.SetAsync(connection, transaction, augmentorId, Eve.Dogma.ItemState.Online);
            }
            await transaction.CommitAsync();
        }
        long moduleId = 0;
        if (minerTypeId is { } miner)
        {
            // a mining laser fitted and online before the ship undocks, so that the ship's numbers (its module's range) are in its world
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            moduleId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(miner, character.CharacterId, character.ShipId, Eve.Inventory.ItemFlags.HiSlot0, 1, true));
            await rig.Modules.SetAsync(connection, transaction, moduleId, Eve.Dogma.ItemState.Online);
            await transaction.CommitAsync();
        }
        var drone = mutatorTypeId is { } mutator
            ? await MutatedDroneAsync(rig, character.CharacterId, mutator)
            : (await rig.Ships.GrantAsync(character.CharacterId, droneTypeId ?? Hobgoblin, droneQuantity, singleton: false))!.Single().After;
        if (trainDroneSkills)
        {
            await rig.Statics.EnsureTypesAsync([drone.TypeId], CancellationToken.None);
            var type = rig.Statics.Type(drone.TypeId)!;
            var trained = (await rig.Skills.ForCharacterAsync(character.CharacterId)).ToDictionary(entry => entry.TypeId, entry => entry.Level);
            var requirements = Eve.Fitting.FittingRules.RequiredSkills(type)
                .Where(requirement => requirement.Skill != DronesSkill && trained.GetValueOrDefault(requirement.Skill) < requirement.Level)
                .Select(requirement => new CharacterSkill(requirement.Skill, requirement.Level, 0)).ToArray();
            if (requirements.Length > 0)
            {
                await using var connection = await rig.Source.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await rig.Skills.GrantAsync(connection, transaction, character.CharacterId, requirements);
                await transaction.CommitAsync();
            }
        }
        Assert.IsType<ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, drone.Id, Rig.Station, character.ShipId, CharacterShips.DroneBayFlag, null));
        var session = await rig.SessionAsync(character, sessionId);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        var ship = await rig.BindShipInSpaceAsync(session);
        var entity = await rig.BindEntityAsync(session);
        Events.Of(session);
        return new Flying(rig, session, drone.Id, character.CharacterId, ship, entity, (int)session.GetInt("solarsystemid")!.Value, moduleId);
    }

    /// <summary>A Hobgoblin I made into the drone of <paramref name="mutaplasmid"/> in the station hangar (ADR 0016): both inputs are created and mutated.</summary>
    internal static async Task<Item> MutatedDroneAsync(Rig rig, long characterId, int mutaplasmid, int input = Hobgoblin)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var mutatorId = await rig.Items.CreateAsync(connection, transaction, new NewItem(mutaplasmid, characterId, Rig.Station, Eve.Inventory.ItemFlags.Hangar, 1, true));
        var sourceId = await rig.Items.CreateAsync(connection, transaction, new NewItem(input, characterId, Rig.Station, Eve.Inventory.ItemFlags.Hangar, 1, true));
        await transaction.CommitAsync();
        var catalog = await MutatorCatalog.LoadAsync(new SdeReader(rig.Source));
        var mutations = new ItemMutationService(rig.Source, rig.Items, rig.Items.Mutations, catalog, rig.Statics, new SilentMutationEvents(), () => Rig.ClockMs,
            attribute => MutationRolls.GetValueOrDefault(attribute, 0.5));
        var outcome = await mutations.MutateAsync(new ItemMutationRequest(characterId, Rig.Station, mutatorId, sourceId));
        var made = Assert.IsType<ItemMutationAccepted>(outcome).Receipt;
        return (await rig.Items.GetAsync(made.ItemId))!;
    }

    /// <summary>The mutation's announcements are not under test here: the publish is taken as made.</summary>
    private sealed class SilentMutationEvents : IItemMutationEvents
    {
        public Task PublishMutatedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ItemMutationService.ItemMutated payload, string key, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public void Wake()
        {
        }
    }

    internal static Task<PyValue> LaunchAsync(Flying flying) =>
        flying.Rig.ShipCallAsync(flying.Session, "LaunchDrones", flying.Ship, new PyList([Py.Tuple(InventoryWire.Id(flying.Drone), new PyInt(1))]), PyNone.Instance, PyBool.False);

    private static string[] Refusals(PyValue answer) =>
        [.. ((PyDict)answer).Entries.SelectMany(e => e.Value is PyList list ? list.Items : [e.Value])
            .Select(v => v is PyTuple { Items: [_, PyDict notify] } ? JsSemantics.StringValue(notify.Entries[0].Value)! : "")];

    private static bool IsItemChangeTo(Events.Event notification, long itemId, long locationId, int flag) =>
        notification.Name == "OnItemChange" && notification.Args.Length > 0 && notification.Args[0] is PyPackedRow row
        && Events.Number(row.Values[0]) == itemId && Events.Number(row.Values[3]) == locationId && Events.Number(row.Values[4]) == flag;

    [PgFact]
    public async Task A_controlled_drone_answers_damage_for_the_clients_wire_set_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        var dogma = new DogmaIMService(rig.Statics, rig.Ships, () => rig.Now,
            (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(null),
            space: rig.Space,
            controlledDroneDamageConditions: rig.Drones.DamageConditionsOf);
        var bind = Assert.IsType<PyTuple>(await dogma.MachoBindObject(new ServiceCall
        {
            Method = "MachoBindObject",
            Args = [new PyTuple([new PyInt(flying.System), new PyInt(5)]), PyNone.Instance],
            Session = flying.Session,
        }));
        var oid = Assert.IsType<string>(BoundObjects.ExtractName(bind.Items[0]));
        var request = MarshalCodec.Decode(MarshalCodec.Encode(PyValue.PythonSet([new PyLong(flying.Drone)])));

        var result = Assert.IsType<PyDict>(await dogma.GetLayerDamageValuesByItems(new ServiceCall
        {
            Method = "GetLayerDamageValuesByItems",
            BoundObjectId = oid,
            Args = [request],
            Session = flying.Session,
        }));

        var value = Assert.IsType<PyObject>(Assert.Single(result.Entries).Value);
        var fields = Assert.IsType<PyDict>(value.Args).Entries.ToDictionary(entry => JsSemantics.StringValue(entry.Key)!, entry => entry.Value);
        Assert.Equal(new PyReal(1), Assert.IsType<PyTuple>(fields["shieldInfo"]).Items[0]);
        Assert.Equal(new PyReal(0), fields["armorDamage"]);
        Assert.Equal(new PyReal(0), fields["hullDamage"]);
    }

    [PgFact]
    public async Task A_drone_leaves_the_bay_the_simulation_is_asked_for_it_and_the_client_is_told()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);

        var answer = await LaunchAsync(flying);

        // {item: [the drone that went out]}
        var entry = Assert.Single(Assert.IsType<PyDict>(answer).Entries);
        Assert.Equal(flying.Drone, Events.Number(entry.Key));
        Assert.Equal([flying.Drone], Assert.IsType<PyList>(entry.Value).Items.Select(Events.Number));
        // the item is out of the bay, in the solar system, a drone of its own
        var item = (await rig.Items.GetAsync(flying.Drone))!;
        Assert.Equal((flying.System, CharacterShips.InSpaceFlag, true), (item.LocationId, item.Flag, item.Singleton));
        // the scene is asked for a ball that flies as the type says: 700 m round the ship, a laser that reaches 2,800 m
        var launch = Assert.Single(rig.Sim.Heard.OfType<SimLaunchDrone>());
        Assert.NotNull(launch.Weapon);
        Assert.Equal(((ulong)flying.Session.SessionId, Hobgoblin, 1099, 700.0, 2800.0), (launch.SessionId, launch.Ship.TypeId, launch.GraphicId, launch.OrbitDistance, launch.AttackRange));
        Assert.Equal(10, launch.Weapon.EffectId);

        // The dogma prime is immediate; the item update follows the simulation's launch actions.
        var told = Events.Of(flying.Session, clear: false).Select(e => e.Name).ToArray();
        Assert.Equal(["OnGodmaPrimeItem"], told);
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false).Any(e => e.Name == "OnItemChange"));
        Assert.Equal(["OnGodmaPrimeItem", "OnItemChange"], Events.Of(flying.Session).Select(e => e.Name));
    }

    [PgFact]
    public async Task A_ship_in_warp_launches_no_drone_and_the_client_gets_its_own_ShipInWarp_notice()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        rig.Sim.LaunchAnswer = new SimSpawnReply(0, null, "IN_WARP");

        var answer = await LaunchAsync(flying);

        var entry = Assert.Single(Assert.IsType<PyDict>(answer).Entries);
        var refusal = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(entry.Value).Items));
        Assert.Equal(new PyStr("ShipInWarp"), refusal.Items[0]);
        Assert.Empty(Assert.IsType<PyDict>(refusal.Items[1]).Entries);
        // the drone is where it was: in the bay of the ship
        var item = (await rig.Items.GetAsync(flying.Drone))!;
        Assert.Equal((flying.Session.GetInt("shipid")!.Value, CharacterShips.DroneBayFlag), (item.LocationId, item.Flag));
    }

    [PgFact]
    public async Task Launching_from_a_stack_announces_the_remaining_stack_and_the_new_drone_once_each()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig, droneQuantity: 2);
        await LaunchAsync(flying);
        var droneId = Assert.Single(rig.Sim.Heard.OfType<SimLaunchDrone>()).Ship.ShipId;
        Assert.NotEqual(flying.Drone, droneId);

        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false)
            .Count(e => e.Name == "OnItemChange") >= 2);
        var changes = Events.Of(flying.Session).Where(e => e.Name == "OnItemChange").ToArray();
        Assert.Collection(changes,
            stack => Assert.Equal((flying.Drone, CharacterShips.DroneBayFlag, 1L),
                ItemChangeOf(stack)),
            drone => Assert.Equal((droneId, CharacterShips.InSpaceFlag, -1L),
                ItemChangeOf(drone)));

        static (long Id, int Flag, long Quantity) ItemChangeOf(Events.Event change)
        {
            var row = Assert.IsType<PyPackedRow>(change.Args[0]);
            return (Events.Number(row.Values[0]), (int)Events.Number(row.Values[4]), Events.Number(row.Values[5]));
        }
    }

    [PgFact]
    public async Task Launch_reads_saved_aggression_and_a_change_reaches_drones_already_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        var attribute = rig.Statics.AttributeId("droneIsAgressive")!.Value;
        using var drones = new SpaceDrones(rig.Sim, rig.Ships, rig.Statics, rig.Space, () => rig.Now, readSettings: rig.Characters.DroneSettingsAsync);
        await rig.Characters.UpdateDroneSettingsAsync(flying.Character, new Dictionary<int, bool> { [attribute] = false });
        await drones.LaunchAsync(flying.Session, [new DroneRequest(flying.Drone, 1)], CancellationToken.None);
        var messages = rig.Sim.Heard.Where(m => m is SimDroneCommand { Command: SimDroneCommands.SetAggression } or SimLaunchDrone).ToArray();
        Assert.Equal(0, Assert.IsType<SimDroneCommand>(messages[0]).TargetId);
        Assert.IsType<SimLaunchDrone>(messages[1]);
        await rig.Characters.UpdateDroneSettingsAsync(flying.Character, new Dictionary<int, bool> { [attribute] = true });
        await drones.SyncAggressionAsync(flying.Session, flying.Character, CancellationToken.None);
        Assert.Equal(1, rig.Sim.Heard.OfType<SimDroneCommand>().Last().TargetId);
    }

    [PgFact]
    public async Task A_pilot_reconnects_to_a_nearby_abandoned_drone()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false)
            .Any(notification => IsItemChangeTo(notification, flying.Drone, flying.System, CharacterShips.InSpaceFlag)));
        Events.Of(flying.Session);

        await rig.Drones.CommandAsync(flying.Session, SimDroneCommands.Abandon, 0, [flying.Drone], CancellationToken.None);
        rig.Sim.Say(new Eve.Space.SimDroneReleased((ulong)flying.Session.SessionId, flying.Drone, [0, 0, 0]));
        var item = (await rig.Items.GetAsync(flying.Drone))!;
        Assert.Equal((flying.System, CharacterShips.InSpaceFlag), (item.LocationId, item.Flag));
        Events.Of(flying.Session);

        await rig.EntityCallAsync(flying.Session, "CmdReconnectToDrones", flying.Entity, new PyList([]));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimDroneCommand>(), command => command.Command == SimDroneCommands.Reconnect);
        var selected = new PyList([InventoryWire.Id(flying.Drone)]);
        rig.Sim.DroneAnswer = (_, _, _, ids) =>
            new CommandReply(true, 0, null) { Drones = [new SimDroneResult(Assert.Single(ids), "OUT_OF_RANGE")] };
        var refused = Assert.IsType<PyDict>(await rig.EntityCallAsync(flying.Session, "CmdReconnectToDrones", flying.Entity, selected));
        var error = Assert.Single(refused.Entries);
        Assert.Equal(new PyStr("CustomNotify"), error.Key);
        var details = Assert.Single(Assert.IsType<PyDict>(error.Value).Entries);
        Assert.Equal(new PyStr("notify"), details.Key);
        Assert.Equal(new PyStr("That drone is too far away to reconnect."), details.Value);
        Assert.Empty(Events.Of(flying.Session));
        await Task.Delay(SpaceDrones.LaunchSettle + TimeSpan.FromMilliseconds(100));
        Assert.Empty(Events.Of(flying.Session));

        rig.Sim.DroneAnswer = (sessionId, command, _, ids) =>
        {
            if (command == SimDroneCommands.Reconnect)
            {
                var id = Assert.Single(ids);
                rig.Sim.Say(new SimNotify(sessionId, "OnDroneStateChange", "charid",
                    MarshalCodec.Encode(Py.Tuple([InventoryWire.Id(id)]))));
            }
            return new CommandReply(true, 0, null) { Drones = [.. ids.Select(id => new SimDroneResult(id, ""))] };
        };
        var reconnectStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = Assert.IsType<PyDict>(await rig.EntityCallAsync(flying.Session, "CmdReconnectToDrones", flying.Entity, selected));
        Assert.Empty(result.Entries);
        var immediate = Events.Of(flying.Session);
        Assert.Equal(["OnGodmaPrimeItem", "OnDroneStateChange"], immediate.Select(notification => notification.Name));
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.DoesNotContain(Events.Of(flying.Session, clear: false), notification => notification.Name == "OnItemChange");
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false)
            .Any(notification => IsItemChangeTo(notification, flying.Drone, flying.System, CharacterShips.InSpaceFlag)));
        var delayed = Events.Of(flying.Session);
        var notifications = immediate.Concat(delayed).ToArray();
        Assert.Equal(["OnGodmaPrimeItem", "OnDroneStateChange", "OnItemChange"], notifications.Select(notification => notification.Name));
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(reconnectStarted) >= SpaceDrones.LaunchSettle);
        var itemChange = Assert.Single(delayed, notification => notification.Name == "OnItemChange");
        var row = Assert.IsType<PyPackedRow>(itemChange.Args[0]);
        Assert.Equal((long)flying.System, Events.Number(row.Values[3]));
        Assert.Equal((long)CharacterShips.InSpaceFlag, Events.Number(row.Values[4]));
        var changedFrom = Assert.IsType<PyDict>(itemChange.Args[1]);
        Assert.Equal(InventoryWire.Id(flying.Session.GetInt("shipid")!.Value),
            changedFrom.Entries.Single(entry => Events.Number(entry.Key) == 3).Value);
        Assert.Equal(new PyInt(CharacterShips.DroneBayFlag),
            changedFrom.Entries.Single(entry => Events.Number(entry.Key) == 4).Value);
        var reconnect = rig.Sim.Heard.OfType<SimDroneCommand>().Last(command => command.Command == SimDroneCommands.Reconnect);
        Assert.Equal((ulong)flying.Session.SessionId, reconnect.SessionId);
        Assert.Equal([flying.Drone], reconnect.DroneIds);
        var stillInSpace = Assert.IsType<Item>(await rig.Items.GetAsync(flying.Drone));
        Assert.Equal((flying.Character, flying.System, CharacterShips.InSpaceFlag), (stillInSpace.OwnerId, stillInSpace.LocationId, stillInSpace.Flag));
        Assert.DoesNotContain(await rig.Items.InContainerAsync(flying.Session.GetInt("shipid")!.Value), item => item.Id == flying.Drone);

        await rig.Drones.CommandAsync(flying.Session, SimDroneCommands.ReturnHome, flying.Session.GetInt("shipid")!.Value, [flying.Drone], CancellationToken.None);
        Assert.Contains(rig.Sim.Heard.OfType<SimDroneCommand>(), command => command.Command == SimDroneCommands.ReturnHome && command.DroneIds.Contains(flying.Drone));
    }

    [PgFact]
    public async Task A_reconnected_drone_returns_to_its_owners_bay_through_the_return_order()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        var ids = new PyList([InventoryWire.Id(flying.Drone)]);
        rig.Sim.Say(new SimDroneReleased((ulong)flying.Session.SessionId, flying.Drone, [0, 0, 0]));
        rig.Sim.DroneAnswer = (sessionId, command, _, droneIds) =>
        {
            if (command == SimDroneCommands.ReturnBay)
                rig.Sim.Say(new SimDroneScooped(sessionId, Assert.Single(droneIds), SimCondition.Full));
            return new CommandReply(true, 0, null) { Drones = [.. droneIds.Select(id => new SimDroneResult(id, ""))] };
        };

        var reconnect = await rig.EntityCallAsync(flying.Session, "CmdReconnectToDrones", flying.Entity, ids);
        Assert.Empty(Assert.IsType<PyDict>(reconnect).Entries);
        var scoop = await rig.ShipCallAsync(flying.Session, "ScoopDrone", flying.Ship, ids);
        Assert.Equal("That drone cannot currently be scooped into the drone bay.", Assert.Single(Refusals(scoop)));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimDroneCommand>(), order => order.Command == SimDroneCommands.Scoop);

        var result = await rig.EntityCallAsync(flying.Session, "CmdReturnBay", flying.Entity, ids);
        Assert.Empty(Assert.IsType<PyDict>(result).Entries);
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDroneCommand>().Any(order =>
            order.Command == SimDroneCommands.FinishScoop && order.TargetId == 1 && order.DroneIds.Contains(flying.Drone)));
        var stored = Assert.IsType<Item>(await rig.Items.GetAsync(flying.Drone));
        Assert.Equal((flying.Character, flying.Session.GetInt("shipid")!.Value, CharacterShips.DroneBayFlag),
            (stored.OwnerId, stored.LocationId, stored.Flag));
        Assert.Contains(rig.Sim.Heard.OfType<SimDroneCommand>(), order =>
            order.Command == SimDroneCommands.FinishScoop && order.TargetId == 1 && order.DroneIds.Contains(flying.Drone));
    }

    [PgFact]
    public async Task A_reconnected_drone_scooped_before_settle_is_not_announced_in_space_afterwards()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false)
            .Any(notification => IsItemChangeTo(notification, flying.Drone, flying.System, CharacterShips.InSpaceFlag)));
        Events.Of(flying.Session);

        await rig.Drones.CommandAsync(flying.Session, SimDroneCommands.Abandon, 0, [flying.Drone], CancellationToken.None);
        rig.Sim.Say(new Eve.Space.SimDroneReleased((ulong)flying.Session.SessionId, flying.Drone, [0, 0, 0]));
        Events.Of(flying.Session);

        rig.Sim.DroneAnswer = (sessionId, command, _, ids) =>
        {
            if (command == SimDroneCommands.Reconnect)
            {
                var id = Assert.Single(ids);
                rig.Sim.Say(new SimNotify(sessionId, "OnDroneStateChange", "charid",
                    MarshalCodec.Encode(Py.Tuple([InventoryWire.Id(id)]))));
            }
            return new CommandReply(true, 0, null) { Drones = [.. ids.Select(id => new SimDroneResult(id, ""))] };
        };
        var reconnectStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        await rig.EntityCallAsync(flying.Session, "CmdReconnectToDrones", flying.Entity, new PyList([InventoryWire.Id(flying.Drone)]));
        var immediate = Events.Of(flying.Session);
        Assert.Equal(["OnGodmaPrimeItem", "OnDroneStateChange"], immediate.Select(notification => notification.Name));

        rig.Drones.ReturnToBay = (characterId, shipId, droneId, solarSystemId, _, _, _) =>
        {
            var bayItem = new Item(droneId, Hobgoblin, characterId, shipId, CharacterShips.DroneBayFlag, 1, true, null);
            return Task.FromResult<DroneScoop>(new DroneScooped(new ItemChanged(bayItem, solarSystemId, CharacterShips.InSpaceFlag, 1)));
        };
        rig.Sim.Say(new SimDroneScooped((ulong)flying.Session.SessionId, flying.Drone, SimCondition.Full));
        var shipId = flying.Session.GetInt("shipid")!.Value;
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false)
            .Any(notification => IsItemChangeTo(notification, flying.Drone, shipId, CharacterShips.DroneBayFlag)));
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(reconnectStarted) < SpaceDrones.LaunchSettle);
        var scoopNotifications = Events.Of(flying.Session);
        Assert.Contains(scoopNotifications, notification => IsItemChangeTo(notification, flying.Drone, shipId, CharacterShips.DroneBayFlag));
        Assert.DoesNotContain(scoopNotifications, notification => IsItemChangeTo(notification, flying.Drone, flying.System, CharacterShips.InSpaceFlag));

        var remaining = SpaceDrones.LaunchSettle + TimeSpan.FromMilliseconds(50)
            - System.Diagnostics.Stopwatch.GetElapsedTime(reconnectStarted);
        if (remaining > TimeSpan.Zero)
            await Task.Delay(remaining);
        Assert.DoesNotContain(Events.Of(flying.Session, clear: false),
            notification => IsItemChangeTo(notification, flying.Drone, flying.System, CharacterShips.InSpaceFlag));
    }

    [PgFact]
    public async Task Letting_a_drone_go_notifies_the_client_that_control_and_its_activity_were_lost()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        Events.Of(flying.Session);
        rig.Sim.DroneAnswer = (sessionId, command, _, droneIds) =>
        {
            if (command == SimDroneCommands.Abandon)
            {
                foreach (var id in droneIds)
                {
                    rig.Sim.Say(new SimDroneReleased(sessionId, id, [0, 0, 0]));
                }
            }
            return new CommandReply(true, 0, null) { Drones = [.. droneIds.Select(id => new SimDroneResult(id, ""))] };
        };

        var answer = await rig.EntityCallAsync(flying.Session, "CmdAbandonDrone", flying.Entity, new PyList([InventoryWire.Id(flying.Drone)]));

        Assert.Empty(Assert.IsType<PyDict>(answer).Entries);
        var notices = Events.Of(flying.Session);
        Assert.Equal(["OnDroneStateChange", "OnDroneActivityChange"], notices.Select(notice => notice.Name));
        Assert.All(notices, notice => Assert.Equal("charid", notice.IdType));
        var state = notices[0].Args;
        Assert.Equal(flying.Drone, Events.Number(state[0]));
        Assert.Equal(new PyInt(0), state[1]);
        Assert.Equal(new PyInt(0), state[2]);
        Assert.Equal(new PyInt(0), state[3]);
        Assert.Equal(new PyInt(Hobgoblin), state[4]);
        Assert.Equal(new PyInt(0), state[5]);
        Assert.Same(PyNone.Instance, state[6]);
        Assert.Equal([InventoryWire.Id(flying.Drone), PyNone.Instance, PyNone.Instance], notices[1].Args);

        var reconnect = Assert.IsType<PyDict>(await rig.EntityCallAsync(flying.Session, "CmdReconnectToDrones", flying.Entity, new PyList([InventoryWire.Id(flying.Drone)])));
        Assert.Empty(reconnect.Entries);
        var reconnectOrder = Assert.Single(rig.Sim.Heard.OfType<SimDroneCommand>(), command => command.Command == SimDroneCommands.Reconnect);
        Assert.Equal(((ulong)flying.Session.SessionId, 0L, flying.Drone),
            (reconnectOrder.SessionId, reconnectOrder.TargetId, Assert.Single(reconnectOrder.DroneIds)));
    }

    [PgFact]
    public async Task A_lost_simulation_returns_untracked_space_drones_to_a_docked_owners_hangar()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        rig.Sim.Say(new SimDroneReleased((ulong)flying.Session.SessionId, flying.Drone, [0, 0, 0]));
        await rig.Ships.DockAsync(flying.Character, Rig.Station);

        long stranded;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            stranded = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(Hobgoblin, flying.Character, flying.System, CharacterShips.InSpaceFlag, 1, true));
            await transaction.CommitAsync();
        }

        Events.Of(flying.Session);
        rig.Sim.LoseLink();

        await Rig.UntilAsync(() =>
        {
            var recovered = rig.Items.GetAsync(flying.Drone).GetAwaiter().GetResult();
            var oldStray = rig.Items.GetAsync(stranded).GetAwaiter().GetResult();
            return recovered is { LocationId: Rig.Station, Flag: ItemFlags.Hangar }
                && oldStray is { OwnerId: var owner, LocationId: Rig.Station, Flag: ItemFlags.Hangar }
                && owner == flying.Character;
        });
        var returned = Assert.IsType<Item>(await rig.Items.GetAsync(flying.Drone));
        Assert.Equal((flying.Character, Rig.Station, ItemFlags.Hangar), (returned.OwnerId, returned.LocationId, returned.Flag));
        var recovered = Assert.IsType<Item>(await rig.Items.GetAsync(stranded));
        Assert.Equal((Hobgoblin, flying.Character, Rig.Station, ItemFlags.Hangar),
            (recovered.TypeId, recovered.OwnerId, recovered.LocationId, recovered.Flag));
        Assert.Null(rig.Drones.DamageOwnerOf(flying.Drone));
        Assert.Null(rig.Drones.DamageOwnerOf(stranded));
        Assert.Contains(Events.Of(flying.Session, clear: false), notice => notice.Name == "OnItemChange"
            && notice.Args[0] is PyPackedRow row && Events.Number(row.Values[0]) == flying.Drone);
    }

    [PgTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_missing_scoop_releases_entry_and_recovers_only_the_missing_drone(bool committed)
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        var shipId = flying.Session.GetInt("shipid")!.Value;
        await LaunchAsync(flying);
        long other;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            other = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(Hobgoblin, flying.Character, flying.System, CharacterShips.InSpaceFlag, 1, true));
            await transaction.CommitAsync();
        }
        if (!committed)
            rig.Drones.ReturnToBay = (_, _, _, _, _, _, _) => Task.FromResult<DroneScoop>(new DroneNotThere());
        rig.Sim.DroneAnswer = (_, _, _, ids) => new CommandReply(true, 0, null)
        {
            Drones = [new SimDroneResult(ids.Single(), "NOT_CONTROLLED")],
        };

        rig.Sim.Say(new SimDroneScooped((ulong)flying.Session.SessionId, flying.Drone, SimCondition.Full));
        await rig.Drones.WaitForPendingScoopsAsync(flying.Character, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        var finish = Assert.Single(rig.Sim.Heard.OfType<SimDroneCommand>(), command => command.Command == SimDroneCommands.FinishScoop);
        Assert.Equal(committed ? 1L : 0L, finish.TargetId);
        Assert.False(rig.Drones.IsScoopPending(flying.Drone));
        Assert.Null(rig.Drones.DamageOwnerOf(flying.Drone));
        var recovered = Assert.IsType<Item>(await rig.Items.GetAsync(flying.Drone));
        Assert.Equal((shipId, CharacterShips.DroneBayFlag), (recovered.LocationId, recovered.Flag));
        Assert.Equal(CharacterShips.InSpaceFlag, (await rig.Items.GetAsync(other))!.Flag);
    }

    [PgFact]
    public async Task A_returning_pilot_keeps_the_scooped_drone_and_can_reconnect_to_the_one_left_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig, skill: 2);
        var shipId = (long)flying.Session.GetInt("shipid")!.Value;
        long farDrone;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            farDrone = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(Hobgoblin, flying.Character, shipId, CharacterShips.DroneBayFlag, 1, true));
            await transaction.CommitAsync();
        }
        await LaunchAsync(flying);
        await LaunchAsync(flying with { Drone = farDrone });
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(new Eve.Crimewatch.CombatState(
            0, 0, rig.Now + Eve.Crimewatch.CombatState.NpcDurationMs, 0, Eve.Crimewatch.Flag.None, 0, flying.System));

        flying.Session.Close();
        await rig.Space.QuiesceAsync();

        var leave = Assert.Single(rig.Sim.Heard.OfType<SimLeave>(),
            message => message.SessionId == (ulong)flying.Session.SessionId);
        Assert.Equal(LeaveWhy.CombatLogoff, leave.Why);

        var persist = rig.Drones.ReturnToBay;
        var storeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowStore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Drones.ReturnToBay = async (characterId, storedShipId, droneId, systemId, stillOut, condition, token) =>
        {
            storeStarted.TrySetResult();
            await allowStore.Task.WaitAsync(token);
            return await persist(characterId, storedShipId, droneId, systemId, stillOut, condition, token);
        };
        try
        {
            var departure = new SimDroneReleased((ulong)flying.Session.SessionId, farDrone, [7500, 0, 0]);
            rig.Sim.Say(departure);
            rig.Sim.Say(new SimDroneScooped((ulong)flying.Session.SessionId, flying.Drone, SimCondition.Full));
            await storeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            rig.Now += 7_000;
            var reconnecting = await rig.SessionAsync(new Eve.Characters.Created(flying.Character, shipId), 2);
            reconnecting.Set("stationid", PyNone.Instance);
            reconnecting.Set("stationid2", PyNone.Instance);
            reconnecting.Set("structureid", PyNone.Instance);
            reconnecting.Set("worldspaceid", PyNone.Instance);
            reconnecting.Set("solarsystemid", new PyInt(flying.System));
            reconnecting.Set("solarsystemid2", new PyInt(flying.System));
            reconnecting.Set("locationid", new PyInt(flying.System));
            var character = (await rig.Characters.GetAsync(flying.Character))!;
            reconnecting.Set("constellationid", new PyInt(character.ConstellationId));
            reconnecting.Set("regionid", new PyInt(character.RegionId));
            reconnecting.Set("shipid", new PyLong(shipId));

            var waitingForStore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Space.WaitForDroneScoopsAsync = async (characterId, token) =>
            {
                waitingForStore.TrySetResult();
                await rig.Drones.WaitForPendingScoopsAsync(characterId, token);
            };
            var reentry = rig.Space.OnCharacterEnteredAsync(reconnecting, flying.Character, CancellationToken.None).AsTask();
            await waitingForStore.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(reentry.IsCompleted, "space entry waits until the drone's bay move commits");

            allowStore.TrySetResult();
            await reentry.WaitAsync(TimeSpan.FromSeconds(5));

            var bay = await rig.Ships.DroneBayConditionsAsync(flying.Character, shipId, [flying.Drone]);
            Assert.Single(bay, drone => drone.Drone.Id == flying.Drone);
            var item = (await rig.Items.GetAsync(flying.Drone))!;
            Assert.Equal((flying.Character, shipId, CharacterShips.DroneBayFlag), (item.OwnerId, item.LocationId, item.Flag));

            var far = Assert.IsType<Item>(await rig.Items.GetAsync(farDrone));
            Assert.Equal((flying.Character, (long)flying.System, CharacterShips.InSpaceFlag), (far.OwnerId, far.LocationId, far.Flag));
            var entity = await rig.BindEntityAsync(reconnecting);
            var result = Assert.IsType<PyDict>(await rig.EntityCallAsync(reconnecting, "CmdReconnectToDrones", entity,
                new PyList([InventoryWire.Id(farDrone)])));
            Assert.Empty(result.Entries);
            Assert.Contains(rig.Sim.Heard.OfType<SimDroneCommand>(), command =>
                command.SessionId == (ulong)reconnecting.SessionId && command.Command == SimDroneCommands.Reconnect &&
                command.DroneIds.SequenceEqual([farDrone]));

            // The old session's release cannot revoke control granted to the returning pilot.
            rig.Sim.Say(departure);
            await rig.Drones.CommandAsync(reconnecting, SimDroneCommands.ReturnHome, shipId, [farDrone], CancellationToken.None);
            Assert.Contains(rig.Sim.Heard.OfType<SimDroneCommand>(), command =>
                command.SessionId == (ulong)reconnecting.SessionId && command.Command == SimDroneCommands.ReturnHome &&
                command.DroneIds.SequenceEqual([farDrone]));
        }
        finally
        {
            allowStore.TrySetResult();
        }
    }

    [PgFact]
    public async Task A_pilot_scoops_a_nearby_abandoned_drone_before_destiny_removes_it_and_concurrent_retries_are_refused()
    {
        await using var rig = await Rig.CreateAsync();
        var owner = await FlyingWithADroneAsync(rig, characterName: "Drone Owner", sessionId: 1);
        var scooper = await FlyingWithADroneAsync(rig, characterName: "Drone Scooper", sessionId: 2);
        await LaunchAsync(owner);

        await rig.Drones.CommandAsync(owner.Session, SimDroneCommands.Abandon, 0, [owner.Drone], CancellationToken.None);
        rig.Sim.Say(new SimDroneReleased((ulong)owner.Session.SessionId, owner.Drone, [0, 0, 0]));

        rig.Sim.DroneAnswer = (sessionId, command, _, droneIds) =>
        {
            var results = droneIds.Select(id => new SimDroneResult(id, "")).ToArray();
            if (command == SimDroneCommands.Scoop)
            {
                var droneId = Assert.Single(droneIds);
                rig.Sim.Say(new SimDroneScooped(sessionId, droneId, SimCondition.Full));
            }
            return new CommandReply(true, 0, null) { Drones = results };
        };

        var attempts = await Task.WhenAll(
            rig.ShipCallAsync(scooper.Session, "ScoopDrone", scooper.Ship, new PyList([InventoryWire.Id(owner.Drone)])),
            rig.ShipCallAsync(scooper.Session, "ScoopDrone", scooper.Ship, new PyList([InventoryWire.Id(owner.Drone)])));
        var results = attempts.Select(attempt => Assert.IsType<PyDict>(attempt)).ToArray();
        Assert.Single(results, result => result.Entries.Count == 0);
        var retry = Assert.Single(results, result => result.Entries.Count > 0);
        Assert.Contains(Events.Of(scooper.Session, clear: false), e => e.Name == "OnItemChange");
        Assert.Contains(rig.Sim.Heard.OfType<SimDroneCommand>(), order =>
            order.Command == SimDroneCommands.FinishScoop && order.TargetId == 1 && order.DroneIds.Contains(owner.Drone));
        var command = Assert.Single(rig.Sim.Heard.OfType<SimDroneCommand>(), order => order.Command == SimDroneCommands.Scoop);
        Assert.Equal(((ulong)scooper.Session.SessionId, SimDroneCommands.Scoop, (long)scooper.Session.GetInt("shipid")!.Value, owner.Drone),
            (command.SessionId, command.Command, command.TargetId, Assert.Single(command.DroneIds)));

        var captured = (await rig.Items.GetAsync(owner.Drone))!;
        Assert.Equal((scooper.Character, (long)scooper.Session.GetInt("shipid")!.Value, CharacterShips.DroneBayFlag),
            (captured.OwnerId, captured.LocationId, captured.Flag));

        var refusal = Assert.IsType<PyTuple>(Assert.Single(retry.Entries).Value);
        Assert.Equal(new PyStr("CustomNotify"), refusal.Items[0]);
        Assert.Equal(new PyStr("That drone is not in local space."), Assert.Single(Assert.IsType<PyDict>(refusal.Items[1]).Entries).Value);
    }

    [PgFact]
    public async Task A_scooped_drone_stays_hidden_from_the_bay_until_the_simulation_finishes_the_scoop()
    {
        await using var rig = await Rig.CreateAsync();
        var owner = await FlyingWithADroneAsync(rig, characterName: "Drone Owner", sessionId: 1);
        var scooper = await FlyingWithADroneAsync(rig, characterName: "Drone Scooper", sessionId: 2);
        await LaunchAsync(owner);
        await rig.Drones.CommandAsync(owner.Session, SimDroneCommands.Abandon, 0, [owner.Drone], CancellationToken.None);
        rig.Sim.Say(new SimDroneReleased((ulong)owner.Session.SessionId, owner.Drone, [0, 0, 0]));

        var finishStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sim.DroneFinishScoopAdmission = async token =>
        {
            finishStarted.TrySetResult();
            await allowFinish.Task.WaitAsync(token);
        };
        rig.Sim.DroneAnswer = (sessionId, command, _, droneIds) =>
        {
            if (command == SimDroneCommands.Scoop)
                rig.Sim.Say(new SimDroneScooped(sessionId, Assert.Single(droneIds), SimCondition.Full));
            return new CommandReply(true, 0, null) { Drones = [.. droneIds.Select(id => new SimDroneResult(id, ""))] };
        };

        var inventory = await rig.BindInventoryShipInSpaceAsync(scooper.Session);
        Events.Of(scooper.Session);
        var scoop = rig.ShipCallAsync(scooper.Session, "ScoopDrone", scooper.Ship, new PyList([InventoryWire.Id(owner.Drone)]));
        try
        {
            await finishStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(CharacterShips.DroneBayFlag, (await rig.Items.GetAsync(owner.Drone))!.Flag);
            var pendingItems = Assert.IsType<PyList>(await rig.InventoryCallAsync(
                scooper.Session, "GetItems", inventory, [new PyList([InventoryWire.Id(owner.Drone)])]));
            Assert.Empty(pendingItems.Items);
            Assert.DoesNotContain(Events.Of(scooper.Session, clear: false), notice => notice.Name == "OnItemChange");

            allowFinish.TrySetResult();
            Assert.Empty(Assert.IsType<PyDict>(await scoop.WaitAsync(TimeSpan.FromSeconds(5))).Entries);
            var visibleItems = Assert.IsType<PyList>(await rig.InventoryCallAsync(
                scooper.Session, "GetItems", inventory, [new PyList([InventoryWire.Id(owner.Drone)])]));
            var visible = Assert.IsType<PyPackedRow>(Assert.Single(visibleItems.Items));
            Assert.Equal(owner.Drone, Events.Number(visible.Values[0]));
            Assert.Contains(rig.Sim.Heard.OfType<SimDroneCommand>(), order =>
                order.Command == SimDroneCommands.FinishScoop && order.DroneIds.Contains(owner.Drone));
        }
        finally
        {
            allowFinish.TrySetResult();
        }
    }

    [PgFact]
    public async Task A_pilot_receives_the_reference_range_refusal_for_an_abandoned_drone()
    {
        await using var rig = await Rig.CreateAsync();
        var owner = await FlyingWithADroneAsync(rig, characterName: "Drone Owner", sessionId: 1);
        var scooper = await FlyingWithADroneAsync(rig, characterName: "Drone Scooper", sessionId: 2);
        await LaunchAsync(owner);

        await rig.Drones.CommandAsync(owner.Session, SimDroneCommands.Abandon, 0, [owner.Drone], CancellationToken.None);
        rig.Sim.Say(new SimDroneReleased((ulong)owner.Session.SessionId, owner.Drone, [0, 0, 0]));
        rig.Sim.DroneAnswer = (sessionId, command, _, droneIds) => new CommandReply(true, 0, null)
        {
            Drones = droneIds.Select(id => new SimDroneResult(id, command == SimDroneCommands.Scoop ? "OUT_OF_RANGE" : "")).ToArray(),
        };

        var result = Assert.IsType<PyDict>(await rig.ShipCallAsync(
            scooper.Session, "ScoopDrone", scooper.Ship, new PyList([InventoryWire.Id(owner.Drone)])));
        var refusal = Assert.IsType<PyTuple>(Assert.Single(result.Entries).Value);
        Assert.Equal(new PyStr("CustomNotify"), refusal.Items[0]);
        Assert.Equal(new PyStr("Drone is too far away to scoop into the bay."),
            Assert.Single(Assert.IsType<PyDict>(refusal.Items[1]).Entries).Value);
        Assert.Single(rig.Sim.Heard.OfType<SimDroneCommand>(), order => order.Command == SimDroneCommands.Scoop);

        var drone = (await rig.Items.GetAsync(owner.Drone))!;
        Assert.Equal((owner.Character, owner.System, CharacterShips.InSpaceFlag), (drone.OwnerId, (int)drone.LocationId, drone.Flag));
    }

    [PgFact]
    public async Task A_pilot_cannot_scoop_an_abandoned_drone_when_the_bay_is_full()
    {
        await using var rig = await Rig.CreateAsync();
        var owner = await FlyingWithADroneAsync(rig, characterName: "Drone Owner", sessionId: 1);
        var scooper = await FlyingWithADroneAsync(rig, characterName: "Drone Scooper", sessionId: 2);
        await LaunchAsync(owner);

        await rig.Drones.CommandAsync(owner.Session, SimDroneCommands.Abandon, 0, [owner.Drone], CancellationToken.None);
        rig.Sim.Say(new SimDroneReleased((ulong)owner.Session.SessionId, owner.Drone, [0, 0, 0]));

        var shipId = scooper.Session.GetInt("shipid")!.Value;
        var room = await rig.Ships.DroneBayRoomInSpaceAsync(scooper.Character, shipId, scooper.System);
        Assert.NotNull(room);
        await rig.Statics.EnsureTypesAsync([Hobgoblin]);
        var droneType = rig.Statics.Type(Hobgoblin);
        Assert.NotNull(droneType);
        var volumeAttribute = rig.Statics.AttributeId("volume");
        Assert.NotNull(volumeAttribute);
        var droneVolume = droneType!.Attributes.GetValueOrDefault(volumeAttribute.Value);
        Assert.True(droneVolume > 0);
        var quantity = checked((long)Math.Ceiling(room.Value.Free / droneVolume) + 1);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.CreateAsync(connection, transaction,
                new NewItem(Hobgoblin, scooper.Character, shipId, CharacterShips.DroneBayFlag, quantity, false));
            await transaction.CommitAsync();
        }

        var result = Assert.IsType<PyDict>(await rig.ShipCallAsync(
            scooper.Session, "ScoopDrone", scooper.Ship, new PyList([InventoryWire.Id(owner.Drone)])));
        var error = Assert.IsType<PyTuple>(Assert.Single(result.Entries).Value);
        Assert.Equal(new PyStr("NotEnoughDroneBaySpace"), error.Items[0]);
        Assert.Empty(Assert.IsType<PyDict>(error.Items[1]).Entries);
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimDroneCommand>(), order => order.Command == SimDroneCommands.Scoop);

        var drone = (await rig.Items.GetAsync(owner.Drone))!;
        Assert.Equal((owner.Character, owner.System, CharacterShips.InSpaceFlag), (drone.OwnerId, (int)drone.LocationId, drone.Flag));
    }

    [PgFact]
    public async Task An_online_drone_damage_amplifier_increases_hobgoblin_weapon_damage_by_ten_percent()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig, withDroneDamageAmplifier: true);
        var snapshot = await rig.Ships.LoadAsync(flying.Character);
        Assert.NotNull(snapshot);
        var amplifier = Assert.Single(snapshot.Fitted, item => item.TypeId == DroneDamageAmplifier);
        Assert.Equal(Eve.Dogma.ItemState.Online, snapshot.World.Item(amplifier.Id)?.State);

        var baseWeapon = Eve.Npc.NpcArmament.HullWeapon(rig.Statics.Type(Hobgoblin)!, flying.Drone, rig.Statics)!;
        await LaunchAsync(flying);

        var launch = Assert.Single(rig.Sim.Heard.OfType<SimLaunchDrone>());
        Assert.NotNull(launch.Weapon);
        var expectedDamage = baseWeapon.RawDamage.Select(damage => Eve.Npc.NpcArmament.Round6(damage * 1.1)).ToArray();
        Assert.Equal(expectedDamage, launch.Weapon.RawDamage);

        Assert.Equal(ModuleResult.Done, await rig.Space.OfflineAsync(flying.Session, amplifier.Id, CancellationToken.None));
        Assert.IsType<ShipChanged>(await rig.Ships.SetOnlineAsync(flying.Character, snapshot.Ship.Id, amplifier.Id, false));
        await rig.Space.RefreshShipAsync(flying.Session, CancellationToken.None);
        var refreshed = Assert.Single(rig.Sim.Heard.OfType<SimShipChanged>().Last().DroneWeapons!);
        Assert.Equal(launch.Weapon.ModuleId, refreshed.ModuleId);
        Assert.Equal(baseWeapon.RawDamage, refreshed.RawDamage);
        Assert.Single(rig.Sim.Heard.OfType<SimLaunchDrone>());
    }

    // The drones of the SDE whose remote effects are the projected ones of the ship modules. Their numbers below are the attributes of each type in the SDE (3396210):
    // a web's speedFactor, a neutralizer's energyNeutralizerAmount and its range (98) and duration (942), a repairer's amount (shieldBonus 68, armorDamageAmount 84,
    // structureDamageAmount 83) with its maxRange (54) and duration (73), an ECM's sensor strengths (238-241) with its range (936), duration (929) and ecmJamDuration (2822),
    // a dampener's maxTargetRangeBonus (309) and scanResolutionBonus (566), a weapon disruptor's maxRangeBonus (351), falloffBonus (349), a painter's signatureRadiusBonus (554).
    private const int WarriorSw300 = 23731, AcolyteEv300 = 23659, LightShieldBotI = 23719, LightArmorBotI = 23711, LightHullBotI = 33706, WaspEc900 = 23473,
        HobgoblinSd300 = 23715, AcolyteTd300 = 23727, WarriorTp300 = 23723;

    /// <summary>The drone of that type launched from the bay: what the scene is asked for, and the drone is flown with no weapon (its effect is the remote one).</summary>
    private static async Task<SimLaunchDrone> LaunchedAsync(int droneTypeId)
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig, droneTypeId: droneTypeId);
        await LaunchAsync(flying);
        var launch = Assert.Single(rig.Sim.Heard.OfType<SimLaunchDrone>());
        Assert.Null(launch.Weapon);
        return launch;
    }

    [PgFact]
    public async Task A_stasis_webifier_drone_is_launched_with_the_web_of_its_type_at_the_speed_factor_and_range_of_its_dogma()
    {
        var launch = await LaunchedAsync(WarriorSw300);

        // entityAttackRange 10000 is at least its web's 5000 m reach
        Assert.Equal(10000.0, launch.AttackRange);
        var effect = Assert.IsType<SimDroneEffect>(launch.Effect);
        Assert.Equal((6690, "effects.ModifyTargetSpeed", 5000.0, 5000.0), (effect.EffectId, effect.Fx, effect.CycleMs, effect.LastingMs));
        var remote = Assert.IsType<SimAction.Remote>(effect.Action);
        Assert.Equal((5000.0, 0.0, false, "webify"), (remote.Optimal, remote.Falloff, remote.AtCycleEnd, remote.Jam));
        Assert.Equal(-5.0, Assert.IsType<SimRemote.Web>(remote.What).Percent);
    }

    [PgFact]
    public async Task An_energy_neutralizer_drone_takes_its_amount_from_the_target_as_each_cycle_begins_within_its_own_range_and_duration()
    {
        var effect = Assert.IsType<SimDroneEffect>((await LaunchedAsync(AcolyteEv300)).Effect);

        Assert.Equal((6691, "effects.EnergyDestabilization", 6000.0, 6000.0), (effect.EffectId, effect.Fx, effect.CycleMs, effect.LastingMs));
        var remote = Assert.IsType<SimAction.Remote>(effect.Action);
        Assert.Equal((5000.0, false, "ewEnergyNeut"), (remote.Optimal, remote.AtCycleEnd, remote.Jam));
        var neutralize = Assert.IsType<SimRemote.Neutralize>(remote.What);
        Assert.Equal((5.0, 0.0), (neutralize.Amount, neutralize.SignatureResolution));
    }

    [PgFact]
    public async Task A_remote_shield_booster_drone_gives_its_shield_points_as_each_cycle_begins()
    {
        var effect = Assert.IsType<SimDroneEffect>((await LaunchedAsync(LightShieldBotI)).Effect);

        Assert.Equal((6688, "effects.ShieldTransfer", 5000.0, 5000.0), (effect.EffectId, effect.Fx, effect.CycleMs, effect.LastingMs));
        var remote = Assert.IsType<SimAction.Remote>(effect.Action);
        Assert.Equal((5000.0, false, "shieldTransfer"), (remote.Optimal, remote.AtCycleEnd, remote.Jam));
        var repair = Assert.IsType<SimRemote.Repair>(remote.What);
        Assert.Equal((SimLayer.Shield, 12.0), (repair.Layer, repair.Amount));
    }

    [PgFact]
    public async Task A_remote_armor_repairer_drone_mends_the_armor_of_its_target_as_each_cycle_ends()
    {
        var effect = Assert.IsType<SimDroneEffect>((await LaunchedAsync(LightArmorBotI)).Effect);

        Assert.Equal((6687, "effects.RemoteArmorRepairDrone", 5000.0, 5000.0), (effect.EffectId, effect.Fx, effect.CycleMs, effect.LastingMs));
        var remote = Assert.IsType<SimAction.Remote>(effect.Action);
        Assert.Equal((5000.0, true, "remoteArmorRepair"), (remote.Optimal, remote.AtCycleEnd, remote.Jam));
        var repair = Assert.IsType<SimRemote.Repair>(remote.What);
        Assert.Equal((SimLayer.Armor, 12.0), (repair.Layer, repair.Amount));
    }

    [PgFact]
    public async Task A_remote_hull_repairer_drone_mends_the_structure_of_its_target_as_each_cycle_ends()
    {
        var effect = Assert.IsType<SimDroneEffect>((await LaunchedAsync(LightHullBotI)).Effect);

        Assert.Equal((6689, "effects.RemoteArmorRepairDrone", 5000.0, 5000.0), (effect.EffectId, effect.Fx, effect.CycleMs, effect.LastingMs));
        var remote = Assert.IsType<SimAction.Remote>(effect.Action);
        Assert.Equal((5000.0, true, "remoteHullRepair"), (remote.Optimal, remote.AtCycleEnd, remote.Jam));
        var repair = Assert.IsType<SimRemote.Repair>(remote.What);
        Assert.Equal((SimLayer.Structure, 6.0), (repair.Layer, repair.Amount));
    }

    [PgFact]
    public async Task An_ECM_drone_jams_with_its_sensor_strengths_over_its_own_range_and_its_cycle_while_the_jam_lasts_its_own_duration()
    {
        var effect = Assert.IsType<SimDroneEffect>((await LaunchedAsync(WaspEc900)).Effect);

        // the cycle is ECMDuration (929) of 20 s, a jam lands for ecmJamDuration (2822) of 5 s
        Assert.Equal((6695, "effects.ElectronicAttributeModifyTarget", 20000.0, 5000.0), (effect.EffectId, effect.Fx, effect.CycleMs, effect.LastingMs));
        var remote = Assert.IsType<SimAction.Remote>(effect.Action);
        Assert.Equal((15000.0, 0.0, false), (remote.Optimal, remote.Falloff, remote.AtCycleEnd));
        // scanGravimetricStrengthBonus, scanLadarStrengthBonus, scanMagnetometricStrengthBonus, scanRadarStrengthBonus: 2 each on this type
        var jam = Assert.IsType<SimRemote.Jam>(remote.What);
        Assert.Equal((2.0, 2.0, 2.0, 2.0), (jam.Gravimetric, jam.Ladar, jam.Magnetometric, jam.Radar));
    }

    [PgFact]
    public async Task A_sensor_dampener_drone_shortens_the_lock_range_and_slows_the_scan_resolution_of_its_target()
    {
        var effect = Assert.IsType<SimDroneEffect>((await LaunchedAsync(HobgoblinSd300)).Effect);

        Assert.Equal((6693, 5000.0, 5000.0), (effect.EffectId, effect.CycleMs, effect.LastingMs));
        var remote = Assert.IsType<SimAction.Remote>(effect.Action);
        Assert.Equal((5000.0, "ewRemoteSensorDamp"), (remote.Optimal, remote.Jam));
        var damp = Assert.IsType<SimRemote.Damp>(remote.What);
        Assert.Equal((-8.0, -8.0), (damp.RangePercent, damp.ResolutionPercent));
    }

    [PgFact]
    public async Task A_weapon_disruptor_drone_shortens_the_range_and_falloff_of_the_turrets_of_its_target()
    {
        var effect = Assert.IsType<SimDroneEffect>((await LaunchedAsync(AcolyteTd300)).Effect);

        Assert.Equal((6694, 5000.0, 5000.0), (effect.EffectId, effect.CycleMs, effect.LastingMs));
        var remote = Assert.IsType<SimAction.Remote>(effect.Action);
        Assert.Equal((5000.0, "ewTrackingDisrupt"), (remote.Optimal, remote.Jam));
        var disrupt = Assert.IsType<SimRemote.Disrupt>(remote.What);
        // maxRangeBonus 351, falloffBonus 349 and trackingSpeedBonus 767 are all -5 on this type in the SDE
        Assert.Equal((-5.0, -5.0, -5.0), (disrupt.RangePercent, disrupt.FalloffPercent, disrupt.TrackingPercent));
    }

    [PgFact]
    public async Task A_target_painter_drone_makes_its_target_bigger_to_the_sensors_by_its_signature_bonus()
    {
        var effect = Assert.IsType<SimDroneEffect>((await LaunchedAsync(WarriorTp300)).Effect);

        Assert.Equal((6692, "effects.TargetPaint", 5000.0, 5000.0), (effect.EffectId, effect.Fx, effect.CycleMs, effect.LastingMs));
        var remote = Assert.IsType<SimAction.Remote>(effect.Action);
        Assert.Equal((5000.0, "ewTargetPaint"), (remote.Optimal, remote.Jam));
        Assert.Equal(4.0, Assert.IsType<SimRemote.Paint>(remote.What).Percent);
    }

    [PgFact]
    public async Task A_drone_with_untrained_prerequisites_stays_in_the_bay()
    {
        const int techTwoDrone = 2456;
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig, droneTypeId: techTwoDrone, trainDroneSkills: false);

        var answer = Assert.IsType<PyDict>(await LaunchAsync(flying));
        var outcomes = Assert.IsType<PyList>(Assert.Single(answer.Entries).Value);
        var refusal = Assert.IsType<PyTuple>(Assert.Single(outcomes.Items));
        Assert.Equal(new PyStr("SkillPrerequisitesForLaunching"), refusal.Items[0]);
        var values = Assert.IsType<PyDict>(refusal.Items[1]);
        Assert.Contains(values.Entries, entry => entry.Key == new PyStr("requiredSkills") &&
            Assert.IsType<PyStr>(entry.Value).Value.Contains(" : Level ", StringComparison.Ordinal));
        Assert.Contains(values.Entries, entry => entry.Key == new PyStr("skillCount") && entry.Value is PyInt { Value: > 0 });
        Assert.Empty(rig.Sim.Heard.OfType<SimLaunchDrone>());
        Assert.Equal(CharacterShips.DroneBayFlag, (await rig.Items.GetAsync(flying.Drone))!.Flag);
    }

    [PgFact]
    public async Task A_pilot_flies_as_many_drones_as_its_skills_allow_and_is_refused_the_rest()
    {
        await using var rig = await Rig.CreateAsync();
        // a new character has Drones at level 1 from the start: one drone in space (the Drones skill gives one drone a level)
        var flying = await FlyingWithADroneAsync(rig, skill: 0);

        var answer = await rig.ShipCallAsync(flying.Session, "LaunchDrones", flying.Ship, new PyList([Py.Tuple(InventoryWire.Id(flying.Drone), new PyInt(2))]), PyNone.Instance, PyBool.False);

        // the first goes out, the second is refused with the reason (the answer lists, for the item, what became of each try)
        var tries = Assert.IsType<PyList>(Assert.Single(Assert.IsType<PyDict>(answer).Entries).Value).Items;
        Assert.Equal(flying.Drone, Events.Number(tries[0]));
        Assert.Equal("Maximum active drones already in space.", Refusals(answer).Last());
        Assert.Single(rig.Sim.Heard.OfType<SimLaunchDrone>());
    }

    [PgFact]
    public async Task An_order_is_given_to_the_drones_of_the_pilot_and_what_they_refuse_is_told_for_each()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        var ids = new PyList([InventoryWire.Id(flying.Drone)]);

        var engage = await rig.EntityCallAsync(flying.Session, "CmdEngage", flying.Entity, ids, PyNone.Instance);
        Assert.Empty(Assert.IsType<PyDict>(engage).Entries);
        var engageOrder = rig.Sim.Heard.OfType<SimDroneCommand>().Last();
        Assert.Equal((SimDroneCommands.Engage, 0L), (engageOrder.Command, engageOrder.TargetId));
        Assert.Equal([flying.Drone], engageOrder.DroneIds);
        Assert.Equal(25_000.0, engageOrder.ControlRange);

        rig.Sim.DroneAnswer = (_, _, _, drones) =>
            new CommandReply(true, 0, null) { Drones = [.. drones.Select(id => new SimDroneResult(id, "NO_OPPONENT"))] };
        var refused = await rig.EntityCallAsync(flying.Session, "CmdEngage", flying.Entity, ids, PyNone.Instance);
        Assert.Equal(["The drones found nothing to attack."], Refusals(refused));
        rig.Sim.DroneAnswer = null;

        var commandStart = rig.Sim.Heard.OfType<SimDroneCommand>().Count();
        var assist = await rig.EntityCallAsync(flying.Session, "CmdAssist", flying.Entity, new PyInt(flying.Character), ids);
        var guard = await rig.EntityCallAsync(flying.Session, "CmdGuard", flying.Entity, new PyInt(flying.Character), ids);
        const long mineTarget = 7_100_001;
        var mine = await rig.EntityCallAsync(flying.Session, "CmdMineRepeatedly", flying.Entity, ids, new PyLong(mineTarget));
        const long wreckTarget = 7_100_002;
        var salvage = await rig.EntityCallAsync(flying.Session, "CmdSalvage", flying.Entity, ids, new PyLong(wreckTarget));

        foreach (var answer in new[] { assist, guard, mine, salvage })
        {
            Assert.Empty(Assert.IsType<PyDict>(answer).Entries);
        }

        var commands = rig.Sim.Heard.OfType<SimDroneCommand>().Skip(commandStart).ToList();
        Assert.Collection(commands,
            order => Assert.Equal(((ulong)flying.Session.SessionId, SimDroneCommands.Assist, flying.Character, flying.Drone),
                (order.SessionId, order.Command, order.TargetId, Assert.Single(order.DroneIds))),
            order => Assert.Equal(((ulong)flying.Session.SessionId, SimDroneCommands.Guard, flying.Character, flying.Drone),
                (order.SessionId, order.Command, order.TargetId, Assert.Single(order.DroneIds))),
            order => Assert.Equal(((ulong)flying.Session.SessionId, SimDroneCommands.MineRepeatedly, mineTarget, flying.Drone),
                (order.SessionId, order.Command, order.TargetId, Assert.Single(order.DroneIds))),
            order => Assert.Equal(((ulong)flying.Session.SessionId, SimDroneCommands.Salvage, wreckTarget, flying.Drone),
                (order.SessionId, order.Command, order.TargetId, Assert.Single(order.DroneIds))));

        rig.Sim.DroneAnswer = (_, command, _, drones) =>
            new CommandReply(true, 0, null)
            {
                Drones = [.. drones.Select(id => new SimDroneResult(id, command == SimDroneCommands.Salvage ? "NO_WRECK" : ""))]
            };
        var autoSalvage = await rig.EntityCallAsync(flying.Session, "CmdSalvage", flying.Entity, ids, PyNone.Instance);
        Assert.Equal(["No salvageable wreck was found."], Refusals(autoSalvage));
        var autoOrder = rig.Sim.Heard.OfType<SimDroneCommand>().Last();
        Assert.Equal((SimDroneCommands.Salvage, 0L, flying.Drone),
            (autoOrder.Command, autoOrder.TargetId, Assert.Single(autoOrder.DroneIds)));
    }

    [PgFact]
    public async Task A_drone_link_augmentor_adds_its_fitted_dogma_range_to_drone_commands()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig, withDroneLinkAugmentor: true);
        await LaunchAsync(flying);

        var ids = new PyList([InventoryWire.Id(flying.Drone)]);
        var answer = await rig.EntityCallAsync(flying.Session, "CmdEngage", flying.Entity, ids, PyNone.Instance);

        Assert.Empty(Assert.IsType<PyDict>(answer).Entries);
        var order = Assert.Single(rig.Sim.Heard.OfType<SimDroneCommand>());
        Assert.Equal(45_000.0, order.ControlRange);
    }

    [PgFact]
    public async Task An_abandoned_drone_lost_with_its_abyssal_room_is_deleted_from_inventory()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        var launched = Assert.IsType<Item>(await rig.Items.GetAsync(flying.Drone));
        Assert.Equal(CharacterShips.InSpaceFlag, launched.Flag);

        rig.Sim.Say(new SimDroneReleased((ulong)flying.Session.SessionId, flying.Drone, [0, 0, 0]));
        rig.Sim.Say(new SimDestroyed(1UL << 62, flying.Drone, 0, [0, 0, 0], [1, 0, 0], 15, 0));

        await Rig.UntilAsync(() => rig.Items.GetAsync(flying.Drone).GetAwaiter().GetResult() is null);
    }

    [PgFact]
    public async Task A_drone_keeps_its_armor_and_hull_damage_through_a_retried_scoop_and_relaunch()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        Events.Of(flying.Session);

        var persist = rig.Drones.ReturnToBay;
        bool BayNotice(Events.Event notice) => notice.Name == "OnItemChange" && notice.Args[0] is PyPackedRow row
            && Events.Number(row.Values[0]) == flying.Drone && Events.Number(row.Values[4]) == CharacterShips.DroneBayFlag;
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        rig.Drones.ReturnToBay = async (owner, ship, drone, system, reserved, condition, token) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new IOException("temporary write failure");
            retryStarted.TrySetResult();
            await allowCommit.Task.WaitAsync(token);
            return await persist(owner, ship, drone, system, reserved, condition, token);
        };
        var damage = new SimCondition(0.25, 1, 0, 0.5);
        var ready = new SimDroneScooped((ulong)flying.Session.SessionId, flying.Drone, damage);
        await Task.Run(() => rig.Sim.Say(ready)).WaitAsync(TimeSpan.FromSeconds(5));
        await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Sim.Say(ready);
        Assert.NotNull(rig.Drones.DamageOwnerOf(flying.Drone));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimDroneCommand>(), order => order.Command == SimDroneCommands.FinishScoop);
        Assert.DoesNotContain(Events.Of(flying.Session), BayNotice);
        allowCommit.SetResult();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDroneCommand>().Any(order => order.Command == SimDroneCommands.FinishScoop));
        Assert.Equal(2, attempts);
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false).Count(BayNotice) == 2);
        Assert.Equal(2, Events.Of(flying.Session, clear: false).Count(BayNotice));
        await Rig.UntilAsync(() => rig.Items.GetAsync(flying.Drone).GetAwaiter().GetResult() is { Flag: CharacterShips.DroneBayFlag });
        var back = (await rig.Items.GetAsync(flying.Drone))!;
        Assert.Equal((flying.Character == back.OwnerId, back.Singleton), (true, true));
        var stored = (await rig.Modules.ModuleConditionsAsync([flying.Drone]))[flying.Drone];
        Assert.Equal((damage.Damage, damage.ArmorDamage, 1d), (stored.Damage, stored.ArmorDamage, stored.ShieldCharge));
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false).Any(e => e.Name == "OnItemChange"));
        Assert.Contains(Events.Of(flying.Session, clear: false), e => e.Name == "OnItemChange");

        // out again, and destroyed: the item is deleted and the client is told it went to the junkyard
        await LaunchAsync(flying);
        var relaunch = rig.Sim.Heard.OfType<SimLaunchDrone>().Last();
        Assert.Equal(flying.Drone, relaunch.Ship.ShipId);
        Assert.Equal(damage with { ShieldCharge = 1, Charge = 1 }, relaunch.Ship.Condition);
        Events.Of(flying.Session);
        rig.Sim.Say(new SimDestroyed(1UL << 62, flying.Drone, 0, [0, 0, 0], [1, 0, 0], 15, 0));
        await Rig.UntilAsync(() => rig.Items.GetAsync(flying.Drone).GetAwaiter().GetResult() is null);
        Assert.Empty(await rig.Modules.ModuleConditionsAsync([flying.Drone]));
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false).Any(e => e.Name == "OnItemChange"));
        Assert.Contains(Events.Of(flying.Session, clear: false), e => e.Name == "OnItemChange");
    }

    [PgFact]
    public async Task Inventory_add_and_get_capacity_use_the_drone_scene_and_complete_the_normal_scoop_notifications()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        var inventory = await rig.BindInventoryShipInSpaceAsync(flying.Session);

        var capacity = Assert.IsType<PyObject>(await rig.InventoryCallAsync(flying.Session, "GetCapacity", inventory, [new PyInt(CharacterShips.DroneBayFlag)]));
        Assert.Equal(new PyStr("util.KeyVal"), capacity.Name);
        var room = Assert.IsType<PyDict>(capacity.Args);
        Assert.Equal(500_000d, Numeric(room.Entries.Single(e => e.Key == new PyStr("capacity")).Value));
        Assert.Equal(0d, Numeric(room.Entries.Single(e => e.Key == new PyStr("used")).Value));

        Events.Of(flying.Session);
        var added = await rig.InventoryCallAsync(
            flying.Session,
            "Add",
            inventory,
            [InventoryWire.Id(flying.Drone), new PyInt(flying.System)],
            new PyDict([new(new PyStr("flag"), new PyInt(CharacterShips.DroneBayFlag))]));
        Assert.Equal(flying.Drone, Events.Number(added));
        var command = Assert.Single(rig.Sim.Heard.OfType<SimDroneCommand>());
        Assert.Equal(((ulong)flying.Session.SessionId, SimDroneCommands.ReturnBay, (long)flying.Session.GetInt("shipid")!.Value, flying.Drone),
            (command.SessionId, command.Command, command.TargetId, Assert.Single(command.DroneIds)));
        Assert.Equal((flying.System, CharacterShips.InSpaceFlag), ((await rig.Items.GetAsync(flying.Drone))!.LocationId, (await rig.Items.GetAsync(flying.Drone))!.Flag));

        rig.Sim.Say(new SimDroneScooped((ulong)flying.Session.SessionId, flying.Drone, SimCondition.Full));
        await Rig.UntilAsync(() => rig.Items.GetAsync(flying.Drone).GetAwaiter().GetResult() is { LocationId: var location, Flag: CharacterShips.DroneBayFlag }
            && location == flying.Session.GetInt("shipid"));
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false).Any(e => e.Name == "OnItemChange"));
        Assert.Contains(Events.Of(flying.Session, clear: false), e => e.Name == "OnItemChange");
    }

    [PgFact]
    public async Task Inventory_add_does_not_move_a_database_only_drone_and_rejects_a_scene_refusal()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig);
        await LaunchAsync(flying);
        var inventory = await rig.BindInventoryShipInSpaceAsync(flying.Session);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.CreateAsync(connection, transaction, new NewItem(Hobgoblin, flying.Character, flying.System, CharacterShips.InSpaceFlag, 1, true));
            await transaction.CommitAsync();
        }
        var unsupported = (await rig.Items.InLocationAsync(flying.System, flying.Character)).Single(i => i.TypeId == Hobgoblin && i.Id != flying.Drone);
        var moveCommands = rig.Sim.Heard.OfType<SimDroneCommand>().Count();

        var orphan = await rig.InventoryCallAsync(
            flying.Session,
            "Add",
            inventory,
            [InventoryWire.Id(unsupported.Id), new PyInt(flying.System)],
            new PyDict([new(new PyStr("flag"), new PyInt(CharacterShips.DroneBayFlag))]));
        Assert.Same(PyNone.Instance, orphan);
        Assert.Equal(moveCommands, rig.Sim.Heard.OfType<SimDroneCommand>().Count());
        Assert.Equal((flying.System, CharacterShips.InSpaceFlag), ((await rig.Items.GetAsync(unsupported.Id))!.LocationId, (await rig.Items.GetAsync(unsupported.Id))!.Flag));
        rig.Sim.DroneAnswer = (_, _, _, drones) => new CommandReply(true, 0, null)
        {
            Drones = [.. drones.Select(id => new SimDroneResult(id, "OUT_OF_RANGE"))],
        };
        var refused = await rig.InventoryCallAsync(
            flying.Session,
            "Add",
            inventory,
            [InventoryWire.Id(flying.Drone), new PyInt(flying.System)],
            new PyDict([new(new PyStr("flag"), new PyInt(CharacterShips.DroneBayFlag))]));
        Assert.Same(PyNone.Instance, refused);
        Assert.Equal((flying.System, CharacterShips.InSpaceFlag), ((await rig.Items.GetAsync(flying.Drone))!.LocationId, (await rig.Items.GetAsync(flying.Drone))!.Flag));
    }

    [PgFact]
    public async Task A_mining_drone_cycle_depletes_its_asteroid_and_persists_ore_before_acknowledgement()
    {
        await using var rig = await Rig.CreateAsync();
        var types = await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync();
        var droneTypeId = SdeTypeId(types, "Mining Drone I");
        var oreTypeId = SdeTypeId(types, "Veldspar");
        await rig.Statics.EnsureTypesAsync([droneTypeId, oreTypeId]);
        Assert.Equal("Drone", rig.Statics.CategoryName(rig.Statics.Type(droneTypeId)!.CategoryId));
        Assert.Equal("Asteroid", rig.Statics.CategoryName(rig.Statics.Type(oreTypeId)!.CategoryId));

        var flying = await FlyingWithADroneAsync(rig, droneTypeId: droneTypeId);
        await LaunchAsync(flying);
        var asteroid = await rig.Ships.CreateAsteroidAsync(
            oreTypeId, flying.System, 0, 3, [0d, 0d, 0d], [0d, 0d, 1d], 10d, rig.SpaceItems);
        var reads = Eve.Services.Core.MiningLedgerQueries.Register(new Eve.ReadSide.ReadSide(rig.Source,
            new Dictionary<string, string> { [Eve.Services.Core.MiningLedgerQueries.SpaceSchema] = rig.SpaceSchema }));
        var ledger = new Eve.Services.Core.CharacterMiningLedgerService(reads, () => MiningLedgerStore.FileTimeOf(rig.Now));
        var request = new Eve.Services.ServiceCall
        {
            Session = flying.Session,
            Method = "GetCharacterLogs",
            Args = [],
        };
        Assert.Empty(Assert.IsType<PyList>(await ledger.CallAsync(request)).Items);

        var order = await rig.EntityCallAsync(
            flying.Session, "CmdMineRepeatedly", flying.Entity, new PyList([InventoryWire.Id(flying.Drone)]), new PyLong(asteroid.Item.Id));
        Assert.Empty(Assert.IsType<PyDict>(order).Entries);
        Events.Of(flying.Session);
        for (ulong cycleId = 7; cycleId <= 9; cycleId++)
        {
            rig.Sim.Say(DroneWorkCycle(flying, asteroid.Item.Id, SimDroneCommands.MineRepeatedly, cycleId, 0.5d)
                with { MiningAmountM3 = 0.1 });
            await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDroneWorkResult>().Any(result => result.CycleId == cycleId));
            var result = Assert.Single(rig.Sim.Heard.OfType<SimDroneWorkResult>(), result => result.CycleId == cycleId);
            Assert.True(result.Accepted);
            Assert.Equal((long)(9 - cycleId), result.UnitsRemaining);
            Assert.Equal(1, result.DeliveredUnits);
            Assert.Equal(cycleId == 9, result.Complete);
        }
        Assert.Equal(0, (await rig.Items.GetAsync(asteroid.Item.Id))!.Quantity);
        Assert.NotNull(await rig.SpaceItems.GetAsync(asteroid.Item.Id));
        var heardAfterDepletion = rig.Sim.Heard.Count;
        await rig.Containers.RestoreAsync(flying.System);
        Assert.Empty(rig.Sim.Heard.Skip(heardAfterDepletion).OfType<SimPlaceAsteroid>());

        var shipId = flying.Session.GetInt("shipid")!.Value;
        var ore = Assert.Single(await rig.Items.InLocationAsync(shipId, flying.Character),
            item => item.Flag == 182 && item.TypeId == oreTypeId);
        Assert.Equal(3, ore.Quantity);
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false).Any(e => e.Name == "OnItemChange"));

        var entries = Assert.IsType<PyList>(await ledger.CallAsync(request)).Items;
        Assert.Equal(3, entries.Count);
        Assert.All(entries, entry =>
        {
            var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(entry).Args);
            Assert.Equal(1, Events.Number(fields.Entries.Single(field => field.Key == new PyStr("quantity")).Value));
            Assert.Equal(oreTypeId, Events.Number(fields.Entries.Single(field => field.Key == new PyStr("typeID")).Value));
        });
    }

    [PgFact]
    public async Task A_salvage_drone_cycle_consumes_a_wreck_and_persists_an_sde_salvage_product()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Ships.SalvageRewardRoll = () => 0.99;
        var types = await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync();
        var droneTypeId = SdeTypeId(types, "Salvage Drone I");
        var wreckTypeId = Assert.Single(types, type => type.Name == "Amarr Frigate Wreck").TypeId;
        await rig.Statics.EnsureTypesAsync([droneTypeId, wreckTypeId]);
        Assert.Equal("Drone", rig.Statics.CategoryName(rig.Statics.Type(droneTypeId)!.CategoryId));
        var wreckType = rig.Statics.Type(wreckTypeId)!;
        Assert.Contains("Wreck", rig.Statics.GroupName(wreckType.GroupId), StringComparison.OrdinalIgnoreCase);

        var flying = await FlyingWithADroneAsync(rig, droneTypeId: droneTypeId);
        await LaunchAsync(flying);
        var made = await rig.Ships.LeaveWreckAsync(wreckTypeId, flying.Character, flying.System, []);
        var wreckId = made.Wreck.Id;
        await rig.SpaceItems.SaveAsync(new SpaceItem(
            wreckId, flying.System, [0d, 0d, 0d], [0d, 0d, 1d], 10d, wreckType.GroupId,
            0, flying.Character, 0, 0, 0, long.MaxValue));

        var order = await rig.EntityCallAsync(
            flying.Session, "CmdSalvage", flying.Entity, new PyList([InventoryWire.Id(flying.Drone)]), new PyLong(wreckId));
        Assert.Empty(Assert.IsType<PyDict>(order).Entries);
        Events.Of(flying.Session);
        const ulong cycleId = 8;
        rig.Sim.Say(DroneWorkCycle(flying, wreckId, SimDroneCommands.Salvage, cycleId));

        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDroneWorkResult>().Any(result => result.CycleId == cycleId));
        var result = Assert.Single(rig.Sim.Heard.OfType<SimDroneWorkResult>(), result => result.CycleId == cycleId);
        Assert.True(result.Accepted);
        Assert.Equal(1, result.DeliveredUnits);
        Assert.True(result.Complete);
        Assert.Null(await rig.Items.GetAsync(wreckId));
        Assert.Null(await rig.SpaceItems.GetAsync(wreckId));

        var shipId = flying.Session.GetInt("shipid")!.Value;
        var cargo = (await rig.Items.InLocationAsync(shipId, flying.Character))
            .Where(item => item.Flag == CharacterShips.CargoFlag).ToArray();
        await rig.Statics.EnsureTypesAsync(cargo.Select(item => item.TypeId));
        var product = Assert.Single(cargo, item =>
        {
            var type = rig.Statics.Type(item.TypeId);
            return type is not null && rig.Statics.GroupName(type.GroupId).Equals("Salvaged Materials", StringComparison.OrdinalIgnoreCase);
        });
        Assert.Equal(1, product.Quantity);
        await Rig.UntilAsync(() => Events.Of(flying.Session, clear: false).Any(e => e.Name == "OnItemChange"));
    }

    internal static int SdeTypeId(IReadOnlyList<Eve.Sde.SdeTypeSummary> types, string name) =>
        Assert.Single(types, type => type.Published && type.Name == name).TypeId;

    private static SimDroneWorkCycle DroneWorkCycle(Flying flying, long targetId, byte command, ulong cycleId, double roll = 0)
    {
        var profile = Assert.Single(flying.Rig.Sim.Heard.OfType<SimLaunchDrone>()).Work;
        return new SimDroneWorkCycle(
            (ulong)flying.Session.SessionId, flying.Character, flying.Session.GetInt("shipid")!.Value, flying.System,
            flying.Drone, targetId, cycleId, command, profile.MiningAmountM3, profile.MiningWasteVolumeMultiplier,
            profile.MiningWasteProbability, profile.SalvageAccessDifficultyBonus, roll);
    }

    private static double Numeric(PyValue value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        PyReal real => real.Value,
        _ => throw new InvalidOperationException(value.ToString()),
    };

    [PgFact]
    public async Task Inventory_turret_slot_rpc_returns_the_active_ships_nonnegative_remaining_count()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithADroneAsync(rig, skill: 0);
        var inventory = await rig.BindInventoryShipInSpaceAsync(flying.Session);
        var snapshot = await rig.Ships.LoadAsync(flying.Character);
        Assert.NotNull(snapshot);
        var expected = Math.Max(0L, (long)snapshot.World.Get(snapshot.Ship.Id, Eve.Dogma.BuiltInEffects.TurretSlotsLeft));

        var answer = await rig.InventoryCallAsync(flying.Session, "GetAvailableTurretSlots", inventory, []);

        Assert.IsType<PyInt>(answer);
        Assert.Equal(expected, Events.Number(answer));
    }
}
