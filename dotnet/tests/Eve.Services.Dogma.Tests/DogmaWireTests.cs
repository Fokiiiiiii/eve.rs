using Eve.Characters;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Ships;

namespace Eve.Services.Dogma.Tests;

public class DogmaWireTests
{
    [Fact]
    public void Incursion_resonance_and_weapon_attributes_follow_the_client_projection()
    {
        const long characterId = 101, shipId = 102;
        var character = new Character(characterId, 1, "", 0, 1, 1, 1, 1, 1373, 1, null, null,
            600_001, 600_001, 30_000_001, 20_000_001, 10_000_001, shipId, DateTimeOffset.UnixEpoch, null, null);
        var ship = new Item(shipId, 601, characterId, 30_000_001, CharacterShips.InSpaceFlag, 1, true, null);
        var gun = new Item(103, 602, characterId, shipId, 27, 1, true, null);
        var bomb = new Item(104, 603, characterId, shipId, 28, 1, true, null);
        var missile = new Item(105, 604, characterId, shipId, 29, 2, false, null);
        var launcher = new Item(106, 605, characterId, shipId, 29, 1, true, null);
        var statics = new DogmaStatic([], [new EffectDef(1, "turretFitted", EffectDef.Passive, []),
            new EffectDef(2, "missileLaunching", EffectDef.Passive, []), new EffectDef(3, "useMissiles", EffectDef.Passive, [])],
            [new TypeDef(601, 1, 6, new Dictionary<int, double> { [267] = .4, [271] = .6, [113] = .5 }, []),
                new TypeDef(602, 1, 7, new Dictionary<int, double> { [64] = 4 }, [1]),
                new TypeDef(603, 72, 7, new Dictionary<int, double> { [114] = 100 }, []),
                new TypeDef(604, 1, 8, new Dictionary<int, double> { [117] = 80 }, [2]),
                new TypeDef(605, 1, 7, new Dictionary<int, double>(), [3])]);
        var world = new DogmaWorld(statics, characterId, shipId) { ClientIncursionPenalty = .25 };
        foreach (var item in new[] { ship, gun, bomb, launcher, missile })
            world.Add(new DogmaItem(item.Id, item.TypeId, characterId, item.LocationId, item.Flag, ItemState.Online));
        var snapshot = new ShipSnapshot { Character = character, Ship = ship, Fitted = [gun, bomb, launcher],
            Charges = [missile], Skills = [], World = world };
        var info = new DogmaInfo(statics);

        Assert.Equal(.5, info.ShipAttributes(snapshot)[267], 6);
        Assert.Equal(.75, info.ShipAttributes(snapshot)[271], 6);
        Assert.Equal(.5, info.ShipAttributes(snapshot)[113], 6);
        Assert.Equal(3, info.ModuleAttributes(snapshot, gun.Id)[64]);
        Assert.Equal(75, info.ModuleAttributes(snapshot, bomb.Id)[114]);
        Assert.Equal(60, info.ChargeAttributes(snapshot, missile)[117]);
        Assert.Equal(4, world.Get(gun.Id, 64));

        world.ClientIncursionPenalty = 0;
        Assert.Equal(.4, info.ShipAttributes(snapshot)[267], 6);
        Assert.Equal(4, info.ModuleAttributes(snapshot, gun.Id)[64]);
        Assert.Equal(80, info.ChargeAttributes(snapshot, missile)[117]);
    }

    [Theory]
    [InlineData(24)]
    [InlineData(23)]
    public void Character_info_includes_the_clone_jump_cooldown_and_only_changes_are_notified(double cooldown)
    {
        const long characterId = 101, shipId = 102;
        const int characterType = 1373, cooldownAttribute = 1921;
        var statics = new DogmaStatic([], [],
            [new TypeDef(characterType, 1, 1, new Dictionary<int, double> { [cooldownAttribute] = cooldown }, [])]);
        var character = new Character(characterId, 1, "", 0, 1, 1, 1, 1, characterType, 1, null, null,
            600_001, 600_001, 30_000_001, 20_000_001, 10_000_001, shipId, DateTimeOffset.UnixEpoch, null, null);
        var ship = new Item(shipId, 601, characterId, 600_001, ItemFlags.Hangar, 1, true, null);
        var world = new DogmaWorld(statics, characterId, shipId);
        world.Add(new DogmaItem(characterId, characterType, characterId, 600_001, 0, ItemState.Online));
        var snapshot = new ShipSnapshot { Character = character, Ship = ship, Fitted = [], Skills = [], World = world };

        var info = new DogmaInfo(statics);
        Assert.Equal(cooldown, info.CharacterAttributes(snapshot)[cooldownAttribute]);
        Assert.Equal(cooldown, info.ShipModifiedCharacterAttributes(snapshot)[cooldownAttribute]);
        var batches = info.CharacterAttributeEvents(snapshot, 0).Cast<PyList>().ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Equal([196, 219, 385, 387, 398, 467, 1267, 1277, 1959, 2662, 2664],
            batches[0].Items.Cast<PyTuple>().Select(change => Assert.IsType<PyInt>(change.Items[3]).Value));
        Assert.DoesNotContain(batches[1].Items.Cast<PyTuple>(), change => change.Items[3] == new PyInt(cooldownAttribute));

        var update = Assert.Single(info.CharacterAttributeEvents(snapshot, 0, cloneJumpCooldownChanged: true)
            .Cast<PyList>().SelectMany(batch => batch.Items).Cast<PyTuple>(),
            change => change.Items[3] == new PyInt(cooldownAttribute));
        Assert.Equal(new PyReal(cooldown), update.Items[5]);
    }

    [Fact]
    public async Task Bound_dogma_diagnostics_report_effective_values_and_exclude_offline_modules()
    {
        const long characterId = 101, shipId = 102, moduleId = 103, offlineId = 104, stationId = 600_001;
        const int moduleType = 105, hullPoints = 9, effectId = 109;
        var modifier = new Modifier(ModifierFunc.Item, "itemID", Operation.ModAdd, hullPoints, 0, Literal: 15);
        var effect = new EffectDef(effectId, "moduleHitpointBonus", EffectDef.Online, [modifier]);
        var statics = new DogmaStatic([], [effect], [new TypeDef(moduleType, 1, 7,
            new Dictionary<int, double> { [hullPoints] = 40, [51] = 2_400 }, [effectId])]);
        var character = new Character(characterId, 1, "", 0, 1, 1, 1, 1, 1373, 1, null, null,
            stationId, stationId, 30_000_001, 20_000_001, 10_000_001, shipId, DateTimeOffset.UnixEpoch, null, null);
        var ship = new Item(shipId, 601, characterId, stationId, ItemFlags.Hangar, 1, true, null);
        var online = new Item(moduleId, moduleType, characterId, shipId, 27, 1, true, null);
        var offline = new Item(offlineId, moduleType, characterId, shipId, 28, 1, true, null);
        var world = new DogmaWorld(statics, characterId, shipId);
        world.Add(new DogmaItem(moduleId, moduleType, characterId, shipId, 27, ItemState.Online));
        world.Add(new DogmaItem(offlineId, moduleType, characterId, shipId, 28));
        var snapshot = new ShipSnapshot { Character = character, Ship = ship, Fitted = [online, offline], Skills = [], World = world };
        var session = new ClientSession { CharacterId = characterId };
        session.Set("stationid", new PyLong(stationId));
        session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
        IService service = new DogmaIMService(statics, null!, () => 0, null!,
            snapshotProvider: (_, _) => ValueTask.FromResult<ShipSnapshot?>(snapshot));
        var binding = Assert.IsType<PyTuple>(await service.CallAsync(new ServiceCall
        {
            Method = "MachoBindObject", Session = session, Args = [Py.Tuple(new PyLong(stationId), new PyInt(5)), PyNone.Instance],
        }));
        var oid = Assert.IsType<string>(BoundObjects.ExtractName(binding.Items[0]));
        ValueTask<PyValue> Call(string method, params PyValue[] args) =>
            service.CallAsync(new ServiceCall { Method = method, Session = session, Args = args, BoundObjectId = oid });

        Assert.Equal(new PyList([new PyInt(moduleId)]), await Call("ShipOnlineModules"));
        var attributes = Assert.IsType<PyDict>(await Call("QueryAllAttributesForItem", new PyLong(moduleId)));
        Assert.Contains(attributes.Entries, pair => pair.Key == new PyInt(hullPoints) && pair.Value == new PyInt(55));
        Assert.Equal(new PyInt(40), await Call("QueryAttributeValue", new PyLong(offlineId), new PyInt(hullPoints)));
        var details = Assert.IsType<PyList>(await Call("FullyDescribeAttribute", new PyLong(moduleId), new PyInt(hullPoints), new PyStr("Inspection")));
        Assert.Equal(new PyStr("Item ID:103"), details.Items[0]);
        Assert.Equal(new PyStr("Server value:55"), details.Items[2]);
        Assert.Equal(new PyStr("Base value:40"), details.Items[3]);
        Assert.Contains(details.Items.Skip(5), line => line is PyStr text && text.Value.Contains("moduleHitpointBonus", StringComparison.Ordinal));

        Assert.Equal(new PyReal(2_400), await Call("QueryAttributeValue", new PyLong(moduleId), new PyInt(51)));
        var realDetails = Assert.IsType<PyList>(await Call("FullyDescribeAttribute", new PyLong(moduleId), new PyInt(51)));
        Assert.Equal(new PyStr("Server value:2400.0"), realDetails.Items[2]);

        session.Set("accountRole", new PyLong(0));
        Assert.Same(PyNone.Instance, await Call("QueryAttributeValue", new PyLong(moduleId), new PyInt(hullPoints)));
    }

    [PgFact]
    public async Task Dogma_inspector_reads_owned_hangar_items_by_id()
    {
        const int tritanium = 34, volume = 161;
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = Rig.Session(character.CharacterId);
        session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
        var bound = await rig.BindAsync(session);
        var item = (await rig.Ships.GrantAsync(character.CharacterId, tritanium, 50, singleton: false))!.Single().After;
        var itemId = new PyLong(item.Id);
        var volumeId = new PyInt(volume);

        var values = Assert.IsType<PyDict>(await rig.CallAsync(session, "QueryAllAttributesForItem", bound, itemId));
        Assert.Contains(values.Entries, pair => pair.Key == volumeId && pair.Value == new PyReal(0.01));
        Assert.Equal(new PyReal(0.01), await rig.CallAsync(session, "QueryAttributeValue", bound, itemId, volumeId));
        var details = Assert.IsType<PyList>(await rig.CallAsync(session, "FullyDescribeAttribute", bound, itemId, volumeId));
        Assert.Equal(new PyStr("Server value:0.01"), details.Items[2]);
        Assert.Equal(new PyStr("Base value:0.01"), details.Items[3]);
        Assert.Equal(new PyInt(50), await rig.CallAsync(session, "QueryAttributeValue", bound, itemId, new PyInt(805)));

        const int merlin = 603, mass = 4;
        var spareShip = (await rig.Ships.GrantAsync(character.CharacterId, merlin, 1, singleton: true))!.Single().After;
        Assert.Equal(DogmaWire.AttributeValue(mass, 997_000),
            await rig.CallAsync(session, "QueryAttributeValue", bound, new PyLong(spareShip.Id), new PyInt(mass)));

        session.Set("accountRole", new PyLong(0));
        Assert.Same(PyNone.Instance, await rig.CallAsync(session, "QueryAttributeValue", bound, itemId, volumeId));
    }

    [Fact]
    public void Courier_package_preserves_volume_in_the_inventory_row()
    {
        var wrap = new Item(1, ItemVolumes.PlasticWrapTypeId, 2, 3, ItemFlags.Hangar, -125_000, true, null);

        var packet = MarshalCodec.Encode(InventoryWire.PackedRow(DogmaInfo.RowOf(wrap, null)));
        var row = Assert.IsType<PyPackedRow>(MarshalCodec.Decode(packet));
        Assert.Equal(new PyInt(-125_000), row.Fields().Single(field => field.Key == "quantity").Value);
    }

    [Theory]
    [InlineData(40, 0.5, 20)]
    [InlineData(25, 0.125, 3.125)]
    public void Boarding_reports_fitted_module_damage_in_hit_points(double hitPoints, double damageFraction, double damageHp)
    {
        const long characterId = 101, shipId = 102, moduleId = 103;
        const int moduleType = 104, flag = 27;
        var statics = new DogmaStatic([], [], [new TypeDef(moduleType, 1, 7, new Dictionary<int, double> { [9] = hitPoints }, [])]);
        var character = new Character(characterId, 1, "", 0, 1, 1, 1, 1, 1373, 1, null, null,
            600_001, 600_001, 30_000_001, 20_000_001, 10_000_001, shipId, DateTimeOffset.UnixEpoch, null, null);
        var ship = new Item(shipId, 601, characterId, 600_001, ItemFlags.Hangar, 1, true, null);
        var module = new Item(moduleId, moduleType, characterId, shipId, flag, 1, true, null);
        var world = new DogmaWorld(statics, characterId, shipId);
        world.Add(new DogmaItem(moduleId, moduleType, characterId, shipId, flag, ItemState.Online));
        var snapshot = new ShipSnapshot
        {
            Character = character, Ship = ship, Fitted = [module], Skills = [], World = world,
            ModuleConditions = new Dictionary<long, ModuleCondition> { [moduleId] = new(damageFraction, 0.25, 0.75, false) },
        };
        var info = new DogmaInfo(statics);

        var state = Assert.IsType<PyTuple>(MarshalCodec.Decode(MarshalCodec.Encode(info.ActivationState(snapshot, 0))));
        var rows = Assert.IsType<PyDict>(state.Items[0]);
        var row = Assert.IsType<PyPackedRow>(Assert.Single(rows.Entries, entry => entry.Key == InventoryWire.Id(moduleId)).Value);
        Assert.Equal(damageHp, Assert.IsType<PyReal>(row.Values[2]).Value);
        Assert.Equal(damageHp, info.ModuleAttributes(snapshot, moduleId)[3]);
        Assert.Equal(new PyReal(0.25), row.Values[5]);
        Assert.Equal(new PyReal(0.75), row.Values[6]);
    }

    [Fact]
    public void Structure_brain_update_targets_the_same_structure_as_the_get_all_info_brain()
    {
        const long characterId = 140_000_001;
        const long shipId = 900_000_001;
        const long structureId = 9_800_000_001;
        var statics = new DogmaStatic([], [], []);
        var character = new Character(characterId, 1, "Pilot", 0, 1, 1, 1, 1, 1373, 1, null, null,
            600_001, 600_001, 30_000_001, 20_000_001, 10_000_001, shipId, DateTimeOffset.UnixEpoch, null, null);
        var ship = new Item(shipId, 601, characterId, 600_001, ItemFlags.Hangar, 1, true, null);
        var world = new DogmaWorld(statics, characterId, shipId, structureId);
        var snapshot = new ShipSnapshot { Character = character, Ship = ship, Fitted = [], Skills = [], World = world };
        var brain = new Brain([], [], [new BrainEffect(3301, "M", BrainDomain.Structure, 9, 0, [], 1)]);
        var info = new DogmaInfo(statics);

        var response = Assert.IsType<PyObject>(info.GetAllInfo(snapshot, getCharInfo: true, getShipInfo: false,
            getStructureInfo: false, fileTime: 0, brain: brain));
        var fields = Assert.IsType<PyDict>(response.Args);
        var charInfo = fields.Entries.Single(entry => Assert.IsType<PyStr>(entry.Key).Value == "charInfo").Value;
        var responseBrain = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(charInfo).Items[1]);
        var responseEffect = Assert.IsType<PyObjectEx>(Assert.Single(Assert.IsType<PyTuple>(responseBrain.Items[3]).Items));
        var responseArguments = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(responseEffect.Header).Items[1]);

        var update = Assert.IsType<PyTuple>(info.BrainUpdate(snapshot, 1, brain));
        var groups = Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(update.Items[1]).Value.ToArray()));
        var structureEffect = Assert.IsType<PyObjectEx>(Assert.Single(Assert.IsType<PyList>(groups.Items[2]).Items));
        var effectArguments = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(structureEffect.Header).Items[1]);

        Assert.Equal(InventoryWire.Id(structureId), responseArguments.Items[1]);
        Assert.Equal(responseArguments.Items[1], effectArguments.Items[1]);
    }

    [Theory]
    [InlineData(9, 175.0, "int")]      // a whole number is an integer, as JavaScript's marshal writes it
    [InlineData(9, 201.25, "real")]
    [InlineData(73, 5000.0, "real")]   // durations, rates of fire, recharge and capacitor size are real even when whole
    [InlineData(51, 1692.8, "real")]
    [InlineData(55, 65000.0, "real")]
    [InlineData(482, 130.0, "real")]
    [InlineData(73, -1.0, "int")]      // a negative one is cut to an integer
    [InlineData(3, 0.0, "int")]
    public void An_attribute_value_is_typed_as_the_client_reads_it(int attribute, double value, string kind)
    {
        var wire = DogmaWire.AttributeValue(attribute, value);
        Assert.Equal(kind, wire is PyReal ? "real" : wire is PyInt ? "int" : wire.GetType().Name);
    }

    [Fact]
    public void Attributes_go_out_in_the_order_of_their_ids()
    {
        var wire = (PyDict)DogmaWire.Attributes(new Dictionary<int, double> { [55] = 1.5, [9] = 2, [3] = 0 });
        Assert.Equal([3L, 9, 55], wire.Entries.Select(e => ((PyInt)e.Key).Value));
    }

    [Fact]
    public void An_instance_row_survives_the_marshal_round_trip_with_its_column_types()
    {
        var row = DogmaWire.InstanceRow(9_988_400_000_710, online: true, damage: 0.25, charge: 1, skillPoints: 384_036, armorDamage: 0.5, shieldCharge: 0.75, incapacitated: true);
        var decoded = Assert.IsType<PyPackedRow>(MarshalCodec.Decode(MarshalCodec.Encode(row)));
        Assert.Equal(
            ["instanceID", "online", "damage", "charge", "skillPoints", "armorDamage", "shieldCharge", "incapacitated"],
            decoded.Descriptor.Columns.Select(c => c.Name));
        Assert.Equal(
            [new PyInt(9_988_400_000_710), PyBool.True, new PyReal(0.25), new PyReal(1), new PyInt(384_036), new PyReal(0.5), new PyReal(0.75), PyBool.True], // 64-bit values decode as integers
            decoded.Values);
    }

    [Fact]
    public void The_heat_of_the_slots_is_told_as_nothing_built_up()
    {
        var heat = (PyDict)DogmaWire.HeatState(134_351_321_725_850_000);
        Assert.Equal([1176L, 1177, 1175], heat.Entries.Select(e => ((PyInt)e.Key).Value));
        Assert.Equal(
            Py.Tuple(new PyInt(0), new PyInt(100), new PyInt(0), new PyInt(1), new PyReal(0.01), new PyLong(134_351_321_725_850_000)),
            heat.Entries[0].Value);
    }

    [Fact]
    public void A_running_effect_names_the_module_the_character_the_ship_and_when_it_started()
    {
        var effect = (PyTuple)DogmaWire.RunningEffect(9_988_400_000_711, 140_000_154, 9_988_400_000_710, 16, 134_351_321_725_460_000);
        Assert.Equal(
            [new PyLong(9_988_400_000_711), new PyInt(140_000_154), new PyLong(9_988_400_000_710), PyNone.Instance, PyNone.Instance, Py.Tuple(), new PyInt(16), new PyLong(134_351_321_725_460_000), new PyInt(-1), new PyInt(1)],
            effect.Items);
    }

    [Fact]
    public void A_brain_effect_is_an_object_the_client_builds_from_its_arguments_and_its_state()
    {
        var effect = new BrainEffect(3412, "ORS", BrainDomain.Character, 1371, 6, [3412], 15);
        var wire = Assert.IsType<PyObjectEx>(DogmaWire.BrainEffect(effect, 140_000_154));
        var header = (PyTuple)wire.Header;
        Assert.Equal(new PyToken("eve.common.script.dogma.effect.BrainEffect"), header.Items[0]);
        var arguments = (PyTuple)header.Items[1];
        Assert.Equal((new PyInt(140_000_154), new PyStr("ORS"), new PyInt(1371), new PyInt(6), Py.Tuple(new PyInt(3412))), (arguments.Items[1], arguments.Items[2], arguments.Items[3], arguments.Items[4], arguments.Items[5]));
        var state = ((PyDict)header.Items[2]).Entries;
        Assert.Equal(
            ["fromAttrib", "value", "toItemID", "modifierType", "toAttribID", "operation", "extras", "skills"],
            state.Select(e => ((PyStr)e.Key).Value));
        Assert.Equal(new PyList([new PyInt(3412)]), state[7].Value); // the skills are a list, the extras a tuple
        Assert.Equal(Py.Tuple(new PyInt(3412)), state[6].Value);
        Assert.Equal(new PyInt(15), state[1].Value);
        var decoded = Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(wire))); // it survives the round trip
        Assert.Equal(3, ((PyTuple)decoded.Header).Items.Count);
        Assert.Equal(8, ((PyDict)((PyTuple)decoded.Header).Items[2]).Entries.Count);
    }

    [Fact]
    public void A_brain_is_a_version_and_the_effects_on_the_character_the_ship_and_the_structure()
    {
        var brain = new Brain(
            [new BrainEffect(1, "M", BrainDomain.Character, 2, 0, [], 3)],
            [new BrainEffect(4, "M", BrainDomain.Ship, 5, 6, [], 7), new BrainEffect(8, "M", BrainDomain.Ship, 9, 6, [], 1.5)],
            []);
        var wire = (PyTuple)DogmaWire.Brain(brain, 100, 200, 300);
        Assert.Equal((new PyInt(0), 1, 2, 0), (wire.Items[0], ((PyTuple)wire.Items[1]).Items.Count, ((PyTuple)wire.Items[2]).Items.Count, ((PyTuple)wire.Items[3]).Items.Count));
        var onShip = (PyObjectEx)((PyTuple)wire.Items[2]).Items[0];
        Assert.Equal(new PyInt(200), ((PyTuple)((PyTuple)onShip.Header).Items[1]).Items[1]); // aimed at the ship
    }
}
