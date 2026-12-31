using Eve.Characters;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Planets;
using Eve.Services;
using Eve.Space;
using Eve.Ships;

namespace Eve.Services.Space.Tests;

/// <summary>The cans and wrecks beside a pilot's ship: opened from where the ship is, jettisoned into, taken from and put in, and left to expire.</summary>
public class SpaceContainerTests
{
    private const int Tritanium = 34, Pyerite = 35;

    [PgFact]
    public async Task Restoring_customs_offices_places_each_with_its_inventory_owner()
    {
        await using var rig = await Rig.CreateAsync();
        await PlanetStore.MigrateAsync(rig.Source, rig.InventorySchema);
        const int system = 30000001;
        var owners = new Dictionary<long, long>
        {
            [Customs.OfficeId(40000002)] = 98000010,
            [Customs.OfficeId(40000005)] = 1000125,
        };
        foreach (var (office, owner) in owners)
        {
            await using var command = rig.Source.CreateCommand($"""
                INSERT INTO {rig.InventorySchema}.items (id, type_id, owner_id, location_id, flag, singleton)
                VALUES ($1, $2, $3, $4, 0, true)
                """);
            command.Parameters.AddWithValue(office);
            command.Parameters.AddWithValue(Customs.OfficeTypeId);
            command.Parameters.AddWithValue(owner);
            command.Parameters.AddWithValue(system);
            await command.ExecuteNonQueryAsync();
        }
        var service = new Eve.Services.Planets.PlanetMgrService(rig.Source, new PlanetStore(rig.Source, rig.InventorySchema),
            await PlanetCatalogLoader.LoadAsync(rig.Source), new DeterministicResourceField(), rig.Items, rig.WalletTransactions,
            rig.Skills, () => rig.Now, (_, _) => Task.CompletedTask, _ => Task.CompletedTask, rig.InventorySchema, rig.Sim,
            dogma: rig.Statics);
        await rig.Statics.EnsureTypesAsync([Customs.OfficeTypeId]);
        var officeType = Assert.IsType<Eve.Dogma.TypeDef>(rig.Statics.Type(Customs.OfficeTypeId));
        var shield = officeType.Attributes[263];
        var armor = officeType.Attributes[265];
        var hull = officeType.Attributes[9];
        Assert.True(shield > 0 && armor > 0 && hull > 0);

        await service.PlaceOfficesAsync(system);

        var placed = rig.Sim.Heard.OfType<SimPlaceStructure>().ToDictionary(p => p.StructureId);
        Assert.Equal(owners.Count, placed.Count);
        foreach (var (office, owner) in owners)
        {
            Assert.Equal(owner, placed[office].OwnerId);
            Assert.Equal((shield, armor, hull),
                (placed[office].Health.ShieldCapacity, placed[office].Health.ArmorHp, placed[office].Health.StructureHp));
        }
    }

    [PgFact]
    public async Task Ship_drop_deploys_a_corporate_gantry_and_the_material_inventory_upgrades_it_after_restart()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var session = flying.Session;
        var character = flying.Character.CharacterId;
        var ship = flying.Character.ShipId;
        var system = (int)session.GetInt("solarsystemid")!.Value;
        const long corporation = 98_000_010;
        session.Set("corpid", new PyLong(corporation));
        await PlanetStore.MigrateAsync(rig.Source, rig.InventorySchema);
        var store = new PlanetStore(rig.Source, rig.InventorySchema);
        var catalog = await PlanetCatalogLoader.LoadAsync(rig.Source);
        using var planetQuery = rig.Source.CreateCommand("""
            SELECT p.key::bigint FROM sde."mapPlanets" p
            JOIN sde."mapStars" s ON s.key = p.doc->>'orbitID'
            WHERE (s.doc->>'solarSystemID')::integer = $1 ORDER BY p.key LIMIT 1
            """);
        planetQuery.Parameters.AddWithValue(system);
        var planetId = Assert.IsType<long>(await planetQuery.ExecuteScalarAsync());
        var planet = Assert.Single(await PlanetCatalogLoader.PlanetsAsync(rig.Source, [planetId], CancellationToken.None));
        var position = Customs.OfficePosition(planet);
        await TrainBoardingSkillsAsync(rig, character, 3962);

        var gantryCargo = await PutInCargoAsync(3962, 2);
        var requirements = new[] { 2867, 2871, 2872, 2876 };
        var materialCargo = new List<long>();
        foreach (var type in requirements)
            materialCargo.Add(await PutInCargoAsync(type, 8));

        Eve.Services.Planets.PlanetMgrService CreateService(Eve.Scheduler.DurableScheduler scheduler)
        {
            var service = new Eve.Services.Planets.PlanetMgrService(rig.Source, store, catalog, new DeterministicResourceField(),
                rig.Items, rig.WalletTransactions, rig.Skills, () => rig.Now, (_, _) => Task.CompletedTask,
                _ => Task.CompletedTask, rig.InventorySchema, rig.Sim, dogma: rig.Statics,
                canManageCustomsOffice: (pilot, owner, _) => Task.FromResult(pilot == character && owner == corporation));
            service.RegisterJobs(scheduler);
            return service;
        }

        var current = CreateService(rig.Scheduler);
        rig.Inventory.Customs = current;
        rig.Containers.LaunchCustomsGantry = (pilot, item, owner, ct) =>
            current.DeployGantryAsync(pilot, rig.Ships, item, owner, planet, position, ct);
        var bound = await rig.BindShipInSpaceAsync(session);
        async Task<PyList> DropAsync(long owner)
        {
            var reply = Assert.IsType<PyDict>(await rig.ShipCallAsync(session, "Drop", bound,
                Py.List(Py.Tuple(InventoryWire.Id(gantryCargo), new PyInt(1))), new PyLong(owner), PyBool.False));
            return Assert.IsType<PyList>(Assert.Single(reply.Entries).Value);
        }
        Assert.Empty((await DropAsync(corporation + 1)).Items);
        var gantry = Events.Number(Assert.Single((await DropAsync(corporation)).Items));
        Assert.NotEqual(gantryCargo, gantry);
        Assert.Equal(1, (await rig.Items.GetAsync(gantryCargo))!.Quantity);
        Assert.Empty((await DropAsync(corporation)).Items);
        Assert.Equal(1, (await rig.Items.GetAsync(gantryCargo))!.Quantity);
        Assert.Equal((corporation, (long)system, 3962), ((await rig.Items.GetAsync(gantry))!.OwnerId,
            (await rig.Items.GetAsync(gantry))!.LocationId, (await rig.Items.GetAsync(gantry))!.TypeId));
        Assert.Contains(rig.Sim.Heard.OfType<SimPlaceStructure>(), placement =>
            placement.StructureId == gantry && placement.PlanetId == planetId && placement.Position.SequenceEqual(position));

        var materialBay = Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [InventoryWire.Id(gantry)]));
        Assert.IsType<PyBool>(await rig.InventoryCallAsync(session, "MultiAdd", materialBay,
            [new PyList(materialCargo.Select(InventoryWire.Id).ToArray()), InventoryWire.Id(ship)],
            new PyDict([new(new PyStr("flag"), new PyInt(ItemFlags.SpecializedMaterialBay))])));
        var contents = Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "List", materialBay,
            [new PyInt(ItemFlags.SpecializedMaterialBay)]));
        Assert.Equal(4, contents.Items.Count);

        Task<PyValue> OrbitalCallAsync(string method) => current.PosMgrOrbitalOperationAsync(new ServiceCall
        {
            Method = method, Args = [InventoryWire.Id(gantry)], Session = session, CallId = new PyInt(1),
        }).AsTask();

        await OrbitalCallAsync("AnchorOrbital");
        Assert.Equal(-6, (await store.OrbitalStateAsync(gantry))!.State);
        await using var restarted = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: rig.SchedulerSchema);
        current = CreateService(restarted);
        rig.Inventory.Customs = current;
        await current.PlaceOfficesAsync(system);
        Assert.Contains(rig.Sim.Heard.OfType<SimSetSlimField>(), slim =>
            slim.ItemId == gantry && slim.FieldName == "orbitalState" && slim.Value == new SimSlimInt(-6));

        rig.Now += 5_000;
        Assert.Equal(1, await restarted.RunDueAsync());
        Assert.Equal(-4, (await store.OrbitalStateAsync(gantry))!.State);
        await OrbitalCallAsync("OnlineOrbital");
        Assert.Equal(-5, (await store.OrbitalStateAsync(gantry))!.State);
        foreach (var material in materialCargo)
            Assert.Null(await rig.Items.GetAsync(material));
        rig.Now += 900_000;
        Assert.Equal(1, await restarted.RunDueAsync());
        Assert.True(await current.IsOfficeAsync(gantry, CancellationToken.None));
        Assert.NotNull(await current.OfficeSettingsAsync(gantry, CancellationToken.None));
        Assert.Contains(rig.Sim.Heard.OfType<SimPlaceStructure>(), placement =>
            placement.StructureId == gantry && placement.TypeId == 2233 && placement.PlanetId == planetId);
        await current.PlaceOfficesAsync(system);
        Assert.Equal(2233, rig.Sim.Heard.OfType<SimPlaceStructure>().Last(placement => placement.StructureId == gantry).TypeId);
        Assert.NotEmpty(Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [InventoryWire.Id(gantry)])));

        async Task<long> PutInCargoAsync(int type, long quantity)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var id = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(type, character, ship, ItemFlags.Cargo, quantity));
            await transaction.CommitAsync();
            return id;
        }
    }

    [PgFact]
    public async Task Customs_damage_survives_restart_and_destroyed_offices_stay_gone()
    {
        await using var rig = await Rig.CreateAsync();
        await PlanetStore.MigrateAsync(rig.Source, rig.InventorySchema);
        var store = new PlanetStore(rig.Source, rig.InventorySchema);
        var catalog = await PlanetCatalogLoader.LoadAsync(rig.Source);
        const int system = 30_000_001;
        var playerOffice = Customs.OfficeId(40_000_002);
        var npcOffice = Customs.OfficeId(40_000_005);
        await using (var insert = rig.Source.CreateCommand($"""
            INSERT INTO {rig.InventorySchema}.items (id, type_id, owner_id, location_id, flag, singleton)
            OVERRIDING SYSTEM VALUE VALUES ($1, 2233, 98000010, $3, 0, true), ($2, 2233, 1000125, $3, 0, true)
            """))
        {
            insert.Parameters.AddWithValue(playerOffice);
            insert.Parameters.AddWithValue(npcOffice);
            insert.Parameters.AddWithValue(system);
            await insert.ExecuteNonQueryAsync();
        }

        Eve.Services.Planets.PlanetMgrService CreateService(Eve.Scheduler.DurableScheduler scheduler)
        {
            var service = new Eve.Services.Planets.PlanetMgrService(rig.Source, store, catalog, new DeterministicResourceField(),
                rig.Items, rig.WalletTransactions, rig.Skills, () => rig.Now, (_, _) => Task.CompletedTask,
                _ => Task.CompletedTask, rig.InventorySchema, rig.Sim, rig.SpaceItems, rig.Statics, orbitalShips: rig.Ships);
            service.RegisterJobs(scheduler);
            return service;
        }

        await rig.SpaceItems.SaveAsync(new SpaceItem(npcOffice, system, [1000, 2000, 3000], [1, 0, 0], 14,
            1025, LauncherId: 0, CharacterId: 0, CorporationId: 0, AllianceId: 0, WarFactionId: 0, ExpiresAtMs: long.MaxValue));
        var service = CreateService(rig.Scheduler);
        await service.PlaceOfficesAsync(system);
        await service.ApplyCustomsDamageAsync(new SimStructureDamaged(npcOffice, 0, false, new SimStructureAttack(0, 110, .7, 1, 1)));
        await service.ApplyCustomsDamageAsync(new SimStructureDamaged(playerOffice, 1, false, new SimStructureAttack(0, 110, .25, 1, 1)));
        var reinforced = Assert.IsType<OrbitalStateRecord>(await store.OrbitalStateAsync(playerOffice));
        Assert.Equal(12, reinforced.State);
        var ends = Assert.IsType<long>(reinforced.EndsAtMs);
        Assert.InRange(ends - rig.Now, 86_400_000, 172_800_000);

        await using var restarted = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: rig.SchedulerSchema);
        service = CreateService(restarted);
        rig.Sim.Heard.Clear();
        await service.PlaceOfficesAsync(system);
        var rested = rig.Sim.Heard.OfType<SimPlaceStructure>().ToDictionary(ball => ball.StructureId);
        Assert.Equal(.7, rested[npcOffice].Condition!.ShieldCharge);
        Assert.Equal(.25, rested[playerOffice].Condition!.ShieldCharge);
        Assert.Equal(12, rested[playerOffice].Status.State);
        Assert.Contains(rig.Sim.Heard.OfType<SimSetSlimField>(), field =>
            field.ItemId == playerOffice && field.FieldName == "orbitalTimestamp" &&
            field.Value == new SimSlimInt(Py.FileTimeFromUnixMs(ends)));

        rig.Now = ends;
        Assert.Equal(1, await restarted.RunDueAsync());
        Assert.Contains(rig.Sim.Heard.OfType<SimSetStructureState>(), status =>
            status.StructureId == playerOffice && status.Status.State == 11);
        await service.ApplyCustomsDamageAsync(new SimStructureDamaged(playerOffice, 3, false, new SimStructureAttack(0, 11, 0, 0, 0)));
        await service.ApplyCustomsDamageAsync(new SimStructureDamaged(npcOffice, 3, false, new SimStructureAttack(0, 110, 0, 0, 0)));
        foreach (var office in new[] { playerOffice, npcOffice })
        {
            Assert.Null(await rig.Items.GetAsync(office));
            Assert.Null(await service.TaxRateAsync(office, 90_000_001, CancellationToken.None));
        }
        Assert.Null(await rig.SpaceItems.GetAsync(npcOffice));
        await using var afterDestruction = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: rig.SchedulerSchema);
        service = CreateService(afterDestruction);
        rig.Sim.Heard.Clear();
        Assert.Equal(2, await afterDestruction.RunDueAsync());
        Assert.Empty(await afterDestruction.ListAsync("planet.customs.remove", "pending"));
        foreach (var office in new[] { playerOffice, npcOffice })
            Assert.Contains(rig.Sim.Heard.OfType<SimRemoveStructure>(), removal => removal.StructureId == office);
        Assert.Null(await service.TaxRateAsync(npcOffice, 90_000_001, CancellationToken.None));
        await service.PlaceOfficesAsync(system);
        Assert.Empty(rig.Sim.Heard.OfType<SimPlaceStructure>());
    }

    [PgFact]
    public async Task Looting_the_last_stack_from_a_wreck_closes_that_wreck_window()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        var types = await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync();
        var typeId = types.First(type => type.Name == "Amarr Frigate Wreck").TypeId;
        var made = await rig.Ships.LeaveWreckAsync(typeId, flying.Character.CharacterId, system,
            [new WreckContent(Tritanium, 1, false), new WreckContent(Tritanium, 2, false)]);
        var wreckId = made.Wreck.Id;
        await rig.SpaceItems.SaveAsync(new SpaceItem(wreckId, system, [1000, 2000, 3000], [1, 0, 0], 14,
            186, flying.Character.ShipId, flying.Character.CharacterId, 0, 0, 0, long.MaxValue));
        rig.Containers.FleetMembersOfAsync = (characterId, _) =>
            Task.FromResult<IReadOnlyList<long>>([characterId]);
        Assert.True(await rig.Containers.MoveAllAsync(flying.Session, made.Contents.Select(item => item.Id).ToArray(),
            wreckId, flying.Character.ShipId, CancellationToken.None));
        var events = Events.Of(flying.Session);
        var closed = Assert.Single(events, e => e.Name == "OnWreckLootAll");
        var loot = Assert.Single(Assert.IsType<PyDict>(
            Assert.Single(Assert.Single(events, e => e.Name == "OnFleetLootEvent").Args)).Entries);
        Assert.Equal(new long[] { flying.Character.CharacterId, Tritanium }, Events.Items(loot.Key).Select(Events.Number));
        Assert.Equal(3, Events.Number(loot.Value));
        var window = Events.Items(closed.Args[0]);
        Assert.Equal(("ItemWreck", wreckId), (JsSemantics.StringValue(window[0]), Events.Number(window[1])));
    }

    private static async Task TrainBoardingSkillsAsync(Rig rig, long characterId, int shipTypeId)
    {
        await rig.Statics.EnsureTypesAsync([shipTypeId]);
        var type = Assert.IsType<Eve.Dogma.TypeDef>(rig.Statics.Type(shipTypeId));
        var levels = (await rig.Skills.ForCharacterAsync(characterId)).ToDictionary(skill => skill.TypeId, skill => skill.Level);
        var needed = Eve.Fitting.FittingRules.RequiredSkills(type)
            .Where(skill => levels.GetValueOrDefault(skill.Skill) < skill.Level);
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Skills.GrantAsync(connection, transaction, characterId,
            needed.Select(skill => new Eve.Skills.CharacterSkill(skill.Skill, skill.Level, 0)));
        await transaction.CommitAsync();
    }

    private sealed record Flying(Rig Rig, ClientSession Session, Created Character, long Stack);

    /// <summary>A pilot in space with <paramref name="quantity"/> tritanium in its hold.</summary>
    private static async Task<Flying> FlyingWithCargoAsync(Rig rig, long quantity = 100, int type = Tritanium, int shipTypeId = Rig.Cockroach)
    {
        var character = await rig.NewCharacterAsync(shipTypeId: shipTypeId);
        var stack = (await rig.Ships.GrantAsync(character.CharacterId, type, quantity, singleton: false))!.Single().After;
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId, stack.Id, Rig.Station, character.ShipId, Eve.Ships.CharacterShips.CargoFlag, null));
        var session = await rig.SessionAsync(character, 1);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        Events.Of(session);
        return new Flying(rig, session, character, stack.Id);
    }

    private static async Task<long> DroneInSpaceAsync(Rig rig, long characterId, int system, int droneTypeId)
    {
        var drone = (await rig.Ships.GrantAsync(characterId, droneTypeId, 1, singleton: true))!.Single().After;
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Items.MoveAsync(connection, transaction, drone.Id, system, Eve.Ships.CharacterShips.InSpaceFlag);
        await transaction.CommitAsync();
        return drone.Id;
    }

    private static async Task<(string Oid, PyValue Answer)> JettisonAsync(Flying flying, params long[] ids)
    {
        var oid = await flying.Rig.BindShipInSpaceAsync(flying.Session);
        return (oid, await flying.Rig.ShipCallAsync(flying.Session, "Jettison", oid, new PyList([.. ids.Select(InventoryWire.Id)])));
    }

    private static (string Name, Dictionary<string, PyValue> Values) UserError(MachoWrappedException error)
    {
        var args = ((PyTuple)((PyObjectEx)error.Error.Payload).Header is PyTuple header ? (PyTuple)header.Items[1] : throw new InvalidOperationException()).Items;
        return (JsSemantics.StringValue(args[0])!, ((PyDict)args[1]).Entries.ToDictionary(e => JsSemantics.StringValue(e.Key)!, e => e.Value));
    }

    [PgFact]
    public async Task Cargo_that_is_jettisoned_goes_into_a_new_can_ahead_of_the_ship_and_the_client_is_told_what_left_the_hold()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var system = flying.Session.GetInt("solarsystemid")!.Value;
        var heard = rig.Sim.Heard.Count;

        var (_, answer) = await JettisonAsync(flying, flying.Stack);

        // (the ids that went into a can, the ids launched as cans of their own)
        var (jettisoned, launched) = Assert.IsType<PyTuple>(answer).Items switch { [PyTuple a, PyTuple b] => (a, b), var other => throw new InvalidOperationException(string.Join(",", other)) };
        Assert.Equal([Events.Number(InventoryWire.Id(flying.Stack))], jettisoned.Items.Select(Events.Number));
        Assert.Empty(launched.Items);
        // the scene is asked for a can ahead of the ship, then told something is in it
        var placing = Assert.IsType<SimPlaceContainer>(rig.Sim.Heard.ToArray()[heard]);
        Assert.Equal(((ulong)flying.Session.SessionId, 23, "Cargo Container", 1176, 275.0), (placing.SessionId, placing.Kind.TypeId, placing.Kind.Name, placing.Kind.GraphicId, placing.Distance));
        Assert.Equal((flying.Character.ShipId, flying.Character.CharacterId), (placing.LauncherId, placing.Credit.CharacterId));
        Assert.Equal(0, placing.Credit.WarFactionId);
        Assert.Equal(new SimChangeWreck((ulong)flying.Session.SessionId, placing.ContainerId, false), rig.Sim.Heard.ToArray()[heard + 1]);
        // the can is an item in the solar system and the stack is in it with the id it had
        var can = (await rig.Items.GetAsync(placing.ContainerId))!;
        Assert.Equal((23, flying.Character.CharacterId, system, 0), (can.TypeId, can.OwnerId, can.LocationId, can.Flag));
        var stack = (await rig.Items.GetAsync(flying.Stack))!;
        Assert.Equal((can.Id, 0, 100L), (stack.LocationId, stack.Flag, stack.Quantity));
        // the client is told the stack left the hold, as the reference tells it (OnItemsChanged for the ship, what it was: the place and the flag)
        var told = Events.Of(flying.Session).Single(e => e.Name == "OnItemsChanged");
        Assert.Equal("shipid", told.IdType);
        var changes = (PyDict)told.Args[1];
        Assert.Equal([(3L, flying.Character.ShipId), (4L, 5L)], changes.Entries.Select(e => (Events.Number(e.Key), Events.Number(e.Value))));
        Assert.IsType<PyNone>(told.Args[2]);
    }

    [PgFact]
    public async Task Secure_container_name_survives_launch_rename_and_cargo_location_lookups_on_the_wire()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var session = flying.Session;
        var character = flying.Character;
        rig.Registry.Register(rig.Inventory);
        rig.Registry.Register(new Eve.Services.CharacterInfo.ConfigService(null!, null!, rig.Stations, rig.Systems,
            items: rig.Items, dogma: rig.Statics));
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var can = await rig.Items.CreateAsync(connection, transaction,
            new NewItem(11488, character.CharacterId, character.ShipId, CharacterShips.CargoFlag, 1, true, "Tools"));
        await transaction.CommitAsync();
        var gone = can + 1;
        Events.Of(session);

        async Task<PyValue[]> Locations()
        {
            var result = await rig.WireCallAsync(session, "config", "GetMultiLocationsEx",
                [new PyList([InventoryWire.Id(can), InventoryWire.Id(gone)])]);
            var rows = Events.Items(Events.Items(result)[1]);
            Assert.Equal(2, rows.Length);
            var missing = Events.Items(rows[1]);
            Assert.Equal(7, missing.Length);
            Assert.Equal(gone, Events.Number(missing[0]));
            Assert.Equal("", JsSemantics.StringValue(missing[1]));
            Assert.IsType<PyNone>(missing[2]);
            Assert.IsType<PyNone>(missing[6]);
            return Events.Items(rows[0]);
        }

        var cargo = await Locations();
        Assert.Equal(can, Events.Number(cargo[0]));
        Assert.Equal("Tools", JsSemantics.StringValue(cargo[1]));
        Assert.IsType<PyNone>(cargo[2]);
        Assert.Empty(Events.Of(session));
        Assert.Equal(can, await rig.Containers.LaunchFromShipAsync(session, can, CancellationToken.None));
        Assert.Equal(340, Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), m => m.WreckId == can).GroupId);
        Events.Of(session);
        var heard = rig.Sim.Heard.Count;

        const string label = "Mining supplies";
        Assert.IsType<PyNone>(await rig.WireCallAsync(session, "invbroker", "SetLabel",
            [InventoryWire.Id(can), new PyStr(label)]));
        var packets = ((Sink)session.Sink!).Sent.Select(MachoPacket.Decode).OfType<MachoPacket>().ToArray();
        Assert.Equal([MachoMessage.Notification, MachoMessage.CallRsp], packets.Select(p => p.Type));
        var changed = Assert.Single(Events.Of(session));
        Assert.Equal(("OnCfgDataChanged", "charid"), (changed.Name, changed.IdType));
        Assert.Equal("evelocations", JsSemantics.StringValue(changed.Args[0]));
        var row = Assert.IsType<PyList>(changed.Args[1]).Items;
        Assert.Equal(7, row.Count);
        Assert.Equal((can, label), (Events.Number(row[0]), Assert.IsType<PyWString>(row[1]).Value));
        Assert.Equal(new SimSetSlimField(can, "name", new SimSlimText(label)),
            Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimSetSlimField>()));
        Assert.Equal(label, JsSemantics.StringValue((await Locations())[1]));
    }

    [PgFact]
    public async Task Renaming_a_jettisoned_can_updates_the_location_and_the_space_slim_item()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        await JettisonAsync(flying, flying.Stack);
        var can = Assert.Single(rig.Sim.Heard.OfType<SimPlaceContainer>()).ContainerId;
        var heard = rig.Sim.Heard.Count;
        Events.Of(flying.Session);

        const string label = "Salvage supplies";
        Assert.IsType<PyNone>(await rig.InventoryCallAsync(flying.Session, "SetLabel", null,
            [InventoryWire.Id(can), new PyStr(label)]));

        Assert.Equal(label, (await rig.Items.GetAsync(can))!.CustomName);
        var changed = Assert.Single(Events.Of(flying.Session), e => e.Name == "OnCfgDataChanged");
        Assert.Equal("evelocations", JsSemantics.StringValue(changed.Args[0]));
        var notified = Assert.IsType<PyList>(changed.Args[1]).Items;
        Assert.Equal((can, label), (Events.Number(notified[0]), JsSemantics.StringValue(notified[1])));
        Assert.Equal(new SimSetSlimField(can, "name", new SimSlimText(label)),
            Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimSetSlimField>()));

        var config = new Eve.Services.CharacterInfo.ConfigService(null!, null!, rig.Stations, rig.Systems,
            items: rig.Items, dogma: rig.Statics);
        var locations = Events.Items(await config.GetMultiLocationsEx(new ServiceCall
        {
            Session = flying.Session, Method = "GetMultiLocationsEx", Args = [new PyList([InventoryWire.Id(can)])],
        }));
        var fetched = Events.Items(Assert.Single(Events.Items(locations[1])));
        Assert.Equal((can, label), (Events.Number(fetched[0]), JsSemantics.StringValue(fetched[1])));
    }

    [PgFact]
    public async Task Jettison_launches_a_container_itself_and_returns_its_requested_id_during_jetcan_cooldown()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var containerType = (await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync())
            .Single(type => type.Name == "Small Standard Container").TypeId;
        var shipId = flying.Character.ShipId;
        var characterId = flying.Character.CharacterId;
        var system = flying.Session.GetInt("solarsystemid")!.Value;
        var container = (await rig.Ships.GrantAsync(characterId, containerType, 1, singleton: true))!.Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, container.Id, shipId, ItemFlags.Cargo);
            await transaction.CommitAsync();
        }

        await JettisonAsync(flying, flying.Stack);
        var canCount = rig.Sim.Heard.OfType<SimPlaceContainer>().Count();
        var oid = await rig.BindShipInSpaceAsync(flying.Session);
        var answer = Assert.IsType<PyTuple>(await rig.WireCallAsync(flying.Session, "ship", "Jettison",
            [Py.List(InventoryWire.Id(container.Id))], oid));
        Assert.Empty(Assert.IsType<PyTuple>(answer.Items[0]).Items);
        Assert.Equal(container.Id, Events.Number(Assert.Single(Assert.IsType<PyTuple>(answer.Items[1]).Items)));
        var placed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), message => message.WreckId == container.Id);
        Assert.Equal(containerType, placed.Kind.TypeId);
        Assert.Equal(canCount, rig.Sim.Heard.OfType<SimPlaceContainer>().Count());
        var launched = (await rig.Items.GetAsync(container.Id))!;
        Assert.Equal((system, CharacterShips.InSpaceFlag, true), (launched.LocationId, launched.Flag, launched.Singleton));
    }

    [PgFact]
    public async Task A_second_can_is_not_made_for_three_minutes_and_the_pilot_is_told_how_long_is_left()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var other = (await rig.Ships.GrantAsync(flying.Character.CharacterId, Pyerite, 10, singleton: false))!.Single().After;
        await JettisonAsync(flying, flying.Stack);
        rig.Now += 55_000;

        var refused = await Assert.ThrowsAsync<MachoWrappedException>(async () => await JettisonAsync(flying, other.Id));

        var (name, values) = UserError(refused);
        Assert.Equal("ShpJettisonPending", name);
        Assert.Equal("2 minutes and 5 seconds", JsSemantics.StringValue(values["eta"]));
        rig.Now += 125_000;
        // the three minutes are up: a can is made (the pyerite is in the station, not the hold: nothing goes, and the can that was made for it goes again)
        Assert.Empty(Assert.IsType<PyTuple>(Assert.IsType<PyTuple>((await JettisonAsync(flying, other.Id)).Answer).Items[0]).Items);
    }

    [PgFact]
    public async Task A_can_the_scene_will_not_take_is_taken_back_and_nothing_leaves_the_hold()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        rig.Sim.PlaceContainerAnswer = new CommandReply(false, 0, "NO_SHIP_IN_SPACE");

        var (_, answer) = await JettisonAsync(flying, flying.Stack);

        Assert.Empty(Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(answer).Items[0]).Items);
        var system = flying.Session.GetInt("solarsystemid")!.Value;
        Assert.DoesNotContain(await rig.Items.InContainerAsync(system), i => i.TypeId == 23);
        Assert.Equal(flying.Character.ShipId, (await rig.Items.GetAsync(flying.Stack))!.LocationId);
        // the pilot is not made to wait for a can it did not get
        rig.Sim.PlaceContainerAnswer = null;
        Assert.Single(Assert.IsType<PyTuple>(Assert.IsType<PyTuple>((await JettisonAsync(flying, flying.Stack)).Answer).Items[0]).Items);
    }

    [PgFact]
    public async Task What_is_not_in_the_hold_or_not_the_pilots_is_not_jettisoned()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var fitted = flying.Character.ShipId + 1;

        var (_, answer) = await JettisonAsync(flying, fitted, 12345);

        Assert.Empty(Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(answer).Items[0]).Items);
        Assert.Equal(flying.Character.ShipId, (await rig.Items.GetAsync(fitted))!.LocationId);
        Assert.DoesNotContain(await rig.Items.InContainerAsync(flying.Session.GetInt("solarsystemid")!.Value), i => i.TypeId == 23);
    }

    private static async Task<(Flying Flying, long Can)> WithACanAsync(Rig rig, long quantity = 100)
    {
        var flying = await FlyingWithCargoAsync(rig, quantity);
        await JettisonAsync(flying, flying.Stack);
        var can = rig.Sim.Heard.OfType<SimPlaceContainer>().Last().ContainerId;
        Events.Of(flying.Session);
        return (flying, can);
    }

    [PgFact]
    public async Task A_pilot_opens_a_can_it_sees_within_range_and_is_refused_one_that_is_far_or_not_in_view()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);

        Assert.Equal(can, (await rig.Containers.OpenAsync(flying.Session, can, CancellationToken.None))!.Id);
        // not an item that is a container, not an item at all
        Assert.Null(await rig.Containers.OpenAsync(flying.Session, flying.Character.ShipId, CancellationToken.None));
        Assert.Null(await rig.Containers.OpenAsync(flying.Session, 12345, CancellationToken.None));
        rig.Sim.MeasureAnswer = 2501;
        Assert.Equal("NotCloseEnoughToOpen", UserError(await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.Containers.OpenAsync(flying.Session, can, CancellationToken.None))).Name);
        rig.Sim.MeasureAnswer = 2500;
        Assert.NotNull(await rig.Containers.OpenAsync(flying.Session, can, CancellationToken.None));
        rig.Sim.MeasureAnswer = null;
        Assert.Equal("FakeItemNotFound", UserError(await Assert.ThrowsAsync<MachoWrappedException>(async () => await rig.Containers.OpenAsync(flying.Session, can, CancellationToken.None))).Name);
    }

    [PgFact]
    public async Task A_customs_office_is_opened_through_the_same_in_space_range_check_as_other_containers()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        long officeId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            officeId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(Customs.OfficeTypeId, 1_000_125, flying.Session.GetInt("solarsystemid")!.Value, 0, 1, true));
            await transaction.CommitAsync();
        }

        var shipId = flying.Session.GetInt("shipid")!.Value;
        rig.Sim.MeasureAnswer = 2500;
        Assert.Equal(officeId, (await rig.Containers.OpenAsync(flying.Session, officeId, CancellationToken.None))!.Id);
        Assert.Contains(rig.Sim.Heard.OfType<SimCommand>(), command =>
            command.Code == SimCommands.Measure &&
            command.Args.SequenceEqual(new[] { (double)officeId, (double)shipId }));
        rig.Sim.MeasureAnswer = 2501;
        Assert.Equal("NotCloseEnoughToOpen", UserError(await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.Containers.OpenAsync(flying.Session, officeId, CancellationToken.None))).Name);
    }

    [PgFact]
    public async Task Customs_office_inventory_is_private_and_notifies_both_directions_of_a_cargo_move()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig, quantity: 10, type: 3645);
        var session = flying.Session;
        var pilot = flying.Character.CharacterId;
        var ship = flying.Character.ShipId;
        var system = session.GetInt("solarsystemid")!.Value;
        var office = Customs.OfficeId(40_491_241);
        var otherPilot = await rig.NewCharacterAsync("Other Pilot", 2);
        long otherStack;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var insert = new Npgsql.NpgsqlCommand($"""
                INSERT INTO {rig.InventorySchema}.items (id, type_id, owner_id, location_id, flag, quantity, singleton)
                OVERRIDING SYSTEM VALUE VALUES ($1, $2, 1000125, $3, 0, 1, true)
                """, connection, transaction);
            insert.Parameters.AddWithValue(office);
            insert.Parameters.AddWithValue(Customs.OfficeTypeId);
            insert.Parameters.AddWithValue(system);
            await insert.ExecuteNonQueryAsync();
            otherStack = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(3645, otherPilot.CharacterId, office, ItemFlags.Hangar, 100));
            await transaction.CommitAsync();
        }

        rig.Inventory.Customs = new Eve.Services.Planets.PlanetMgrService(rig.Source,
            new PlanetStore(rig.Source, rig.InventorySchema), await PlanetCatalogLoader.LoadAsync(rig.Source),
            new DeterministicResourceField(), rig.Items, rig.WalletTransactions, rig.Skills, () => rig.Now,
            (_, _) => Task.CompletedTask, _ => Task.CompletedTask, rig.InventorySchema, dogma: rig.Statics);
        rig.Sim.MeasureAnswer = 100;
        var officeOid = Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [InventoryWire.Id(office)]));
        var shipOid = await rig.BindInventoryShipInSpaceAsync(session);
        Events.Of(session);

        long Field(PyPackedRow row, string name) => Events.Number(row.Fields().Single(field => field.Key == name).Value);
        void AssertRow(PyValue value, long location, int flag)
        {
            var row = Assert.IsType<PyPackedRow>(value);
            Assert.Equal((flying.Stack, pilot, location, (long)flag, 10L),
                (Field(row, "itemID"), Field(row, "ownerID"), Field(row, "locationID"), Field(row, "flagID"), Field(row, "stacksize")));
        }
        void AssertMove(long previousLocation, int previousFlag, long location, int flag)
        {
            var change = Assert.Single(Events.Of(session), entry => entry.Name == "OnItemChange");
            AssertRow(change.Args[0], location, flag);
            Assert.Equal([(3L, previousLocation), (4L, (long)previousFlag)],
                Assert.IsType<PyDict>(change.Args[1]).Entries.Select(entry => (Events.Number(entry.Key), Events.Number(entry.Value))));
        }

        var deposit = await rig.InventoryCallAsync(session, "Add", officeOid, [InventoryWire.Id(flying.Stack), InventoryWire.Id(ship)]);
        Assert.Equal(flying.Stack, Events.Number(deposit));
        AssertMove(ship, CharacterShips.CargoFlag, office, ItemFlags.Hangar);

        var rows = Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "List", officeOid, [new PyInt(ItemFlags.Hangar)]));
        AssertRow(Assert.Single(rows.Items), office, ItemFlags.Hangar);
        var items = Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "GetItems", officeOid,
            [Py.Tuple(InventoryWire.Id(otherStack), InventoryWire.Id(flying.Stack))]));
        AssertRow(Assert.Single(items.Items), office, ItemFlags.Hangar);
        var set = Assert.IsType<PyObjectEx>(await rig.InventoryCallAsync(session, "ListByFlags", officeOid, [Py.Tuple(new PyInt(ItemFlags.Hangar))]));
        var setArgs = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(set.Header).Items[1]);
        AssertRow(Assert.Single(Assert.IsType<PyList>(setArgs.Items[0]).Items), office, ItemFlags.Hangar);
        var capacity = Assert.IsType<PyObject>(await rig.InventoryCallAsync(session, "GetCapacity", officeOid, []));
        var used = Assert.IsType<PyDict>(capacity.Args).Entries.Single(entry => entry.Key is PyStr { Value: "used" }).Value;
        Assert.Equal(await rig.Ships.VolumeOfAsync([(await rig.Items.GetAsync(flying.Stack))!]), Assert.IsType<PyReal>(used).Value);
        Events.Of(session);

        Assert.IsType<PyNone>(await rig.InventoryCallAsync(session, "Add", shipOid, [InventoryWire.Id(otherStack), InventoryWire.Id(office)]));
        Assert.Empty(Events.Of(session));
        Assert.Equal(office, (await rig.Items.GetAsync(otherStack))!.LocationId);

        var withdrawal = await rig.InventoryCallAsync(session, "Add", shipOid, [InventoryWire.Id(flying.Stack), InventoryWire.Id(office)]);
        Assert.Equal(flying.Stack, Events.Number(withdrawal));
        AssertMove(office, ItemFlags.Hangar, ship, CharacterShips.CargoFlag);
        Assert.Empty(Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "List", officeOid, [])).Items);
    }

    [PgFact]
    public async Task What_is_taken_out_of_a_can_splits_into_the_hold_and_the_client_is_told_in_the_reference_order()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig, 95);
        var ship = flying.Character.ShipId;
        var heard = rig.Sim.Heard.Count;

        var moved = await rig.Containers.MoveAsync(flying.Session, flying.Stack, can, ship, 25, CancellationToken.None);

        Assert.NotEqual(flying.Stack, moved);
        Assert.Equal(70, (await rig.Items.GetAsync(flying.Stack))!.Quantity);
        var taken = (await rig.Items.GetAsync(moved!.Value))!;
        Assert.Equal((ship, Eve.Ships.CharacterShips.CargoFlag, 25L, flying.Character.CharacterId), (taken.LocationId, taken.Flag, taken.Quantity, taken.OwnerId));
        var events = Events.Of(flying.Session);
        // two stacks, each with the place the loot window shows them in, then the refresh of the window
        Assert.Equal(["OnItemsChanged", "OnItemsChanged", "OnClientEvent_MoveFromCargoToHangar"], events.Select(e => e.Name));
        var context = Assert.IsType<PyTuple>(events[0].Args[2]);
        Assert.Equal(("Ship", ship, "ShipCargo"), (JsSemantics.StringValue(context.Items[0]), Events.Number(context.Items[1]), JsSemantics.StringValue(context.Items[2])));
        Assert.Equal([(9L, 95L)], ((PyDict)events[0].Args[1]).Entries.Select(e => (Events.Number(e.Key), Events.Number(e.Value))));
        Assert.Equal([(3L, 0L), (9L, 0L)], ((PyDict)events[1].Args[1]).Entries.Select(e => (Events.Number(e.Key), Events.Number(e.Value))));
        Assert.Equal([can, ship, 5], events[2].Args.Select(Events.Number));
        // the scene is told what is left in the can, once, after the move
        Assert.Equal(new SimChangeWreck((ulong)flying.Session.SessionId, can, false), Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimChangeWreck>()));
    }

    [PgFact]
    public async Task A_can_that_is_emptied_goes_at_once_with_its_ball_and_a_can_that_is_not_the_pilots_is_not_emptied_while_the_safety_is_on()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig, 40);
        var other = await rig.NewCharacterAsync("Other Pilot", 2);

        await rig.Ships.GrantAsync(other.CharacterId, Tritanium, 1, singleton: false);

        var moved = await rig.Containers.MoveAsync(flying.Session, flying.Stack, can, flying.Character.ShipId, 40, CancellationToken.None);

        Assert.Equal(flying.Stack, moved);
        Assert.Null(await rig.Items.GetAsync(can));
        var events = Events.Of(flying.Session);
        Assert.Equal(["OnItemsChanged", "OnClientEvent_MoveFromCargoToHangar", "OnItemsChanged"], events.Select(e => e.Name));
        // the can's own removal is told to the character, the item as gone to the junkyard
        Assert.Equal("charid", events[2].IdType);
        Assert.Equal(new SimRemoveWreck(can, 3), rig.Sim.Heard.Last());
    }

    [PgFact]
    public async Task Goods_put_in_a_can_are_the_pilots_still_and_what_does_not_fit_is_refused_with_the_room()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig, 10);
        var ship = flying.Character.ShipId;
        var more = (await rig.Ships.GrantAsync(flying.Character.CharacterId, Pyerite, 50, singleton: false))!.Single().After;
        // it is in the station: put it in the hold by moving it there (the pilot is in space, so a stack made in the hold)
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, more.Id, ship, Eve.Ships.CharacterShips.CargoFlag);
            await transaction.CommitAsync();
        }
        var heard = rig.Sim.Heard.Count;

        var put = await rig.Containers.MoveAsync(flying.Session, more.Id, ship, can, 20, CancellationToken.None);

        var inside = (await rig.Items.GetAsync(put!.Value))!;
        Assert.Equal((can, 0, 20L, flying.Character.CharacterId), (inside.LocationId, inside.Flag, inside.Quantity, inside.OwnerId));
        Assert.Equal(30, (await rig.Items.GetAsync(more.Id))!.Quantity);
        // what is put in is told as a stack that changed (the reference's OnItemChange), twice
        Assert.Equal(["OnItemChange", "OnItemChange"], Events.Of(flying.Session).Select(e => e.Name));
        // the can was not empty: the scene needs no word
        Assert.DoesNotContain(rig.Sim.Heard.Skip(heard), m => m is SimChangeWreck);
    }

    [PgFact]
    public async Task MultiMerge_combines_matching_stacks_in_the_active_ship_after_undock()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig, 20);
        var target = await CreateTritaniumStackAsync(flying, flying.Character.ShipId, CharacterShips.CargoFlag, 6);
        var ship = await rig.BindInventoryShipInSpaceAsync(flying.Session);
        Events.Of(flying.Session);
        var merge = Py.Tuple(InventoryWire.Id(flying.Stack), InventoryWire.Id(target), new PyInt(4));

        Assert.Equal(PyBool.True, await rig.InventoryCallAsync(flying.Session, "MultiMerge", ship,
            [new PyList([merge]), InventoryWire.Id(flying.Character.ShipId)]));
        Assert.Equal(16, (await rig.Items.GetAsync(flying.Stack))!.Quantity);
        Assert.Equal(10, (await rig.Items.GetAsync(target))!.Quantity);
        Assert.Equal(2, Events.Of(flying.Session).Count(change => change.Name == "OnItemChange"));
    }

    [PgFact]
    public async Task MultiMerge_joins_a_stack_of_a_can_with_the_ships_and_back()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig, 10);
        var hull = flying.Character.ShipId;
        var held = await CreateTritaniumStackAsync(flying, hull, CharacterShips.CargoFlag, 6);
        var loot = await CreateTritaniumStackAsync(flying, can, CharacterShips.ContainerFlag, 9);
        var ship = await rig.BindInventoryShipInSpaceAsync(flying.Session);
        var box = Rig.OidOf(await rig.InventoryCallAsync(flying.Session, "GetInventoryFromId", null, [InventoryWire.Id(can)]));
        PyList Drop(long from, long to, int count) => new([Py.Tuple(InventoryWire.Id(from), InventoryWire.Id(to), new PyInt(count))]);

        Assert.Equal(PyBool.True, await rig.InventoryCallAsync(flying.Session, "MultiMerge", ship, [Drop(loot, held, 4), InventoryWire.Id(can)]));
        Assert.Equal(10, (await rig.Items.GetAsync(held))!.Quantity);
        Assert.Equal(5, (await rig.Items.GetAsync(loot))!.Quantity);

        Assert.Equal(PyBool.True, await rig.InventoryCallAsync(flying.Session, "MultiMerge", box, [Drop(held, loot, 3), InventoryWire.Id(hull)]));
        Assert.Equal(7, (await rig.Items.GetAsync(held))!.Quantity);
        Assert.Equal(8, (await rig.Items.GetAsync(loot))!.Quantity);
    }

    [PgFact]
    public async Task MultiAdd_deposits_an_entire_batch_into_an_ordinary_space_container_only_when_it_fits()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig, 10);
        var hull = flying.Character.ShipId;
        // SDE type 23 has 55,000 m3 capacity and Tritanium takes 0.01 m3 per unit.
        const long unitsInCan = 5_500_000;
        await CreateTritaniumStackAsync(flying, can, CharacterShips.ContainerFlag, unitsInCan - 22);
        var first = await CreateTritaniumStackAsync(flying, hull, CharacterShips.CargoFlag, 7);
        var second = await CreateTritaniumStackAsync(flying, hull, CharacterShips.CargoFlag, 7);
        var bound = Rig.OidOf(await rig.InventoryCallAsync(flying.Session, "GetInventoryFromId", null, [InventoryWire.Id(can)]));
        Events.Of(flying.Session);
        Task<PyValue> Deposit(PyValue kwargs) => rig.InventoryCallAsync(flying.Session, "MultiAdd", bound,
            [new PyList([InventoryWire.Id(first), InventoryWire.Id(second)]), InventoryWire.Id(hull)], kwargs).AsTask();

        var full = await Assert.ThrowsAsync<MachoWrappedException>(() => Deposit(PyNone.Instance));
        Assert.Equal("NoSpaceForThat", UserError(full).Name);
        Assert.Equal(7, (await rig.Items.GetAsync(first))!.Quantity);
        Assert.Equal(7, (await rig.Items.GetAsync(second))!.Quantity);
        Assert.Equal(unitsInCan - 12, (await rig.Items.InContainerAsync(can)).Sum(item => item.Quantity));
        Assert.Empty(Events.Of(flying.Session));

        Assert.Equal(PyBool.True, await Deposit(new PyDict([new(new PyStr("qty"), new PyInt(6))])));
        Assert.Equal(1, (await rig.Items.GetAsync(first))!.Quantity);
        Assert.Equal(1, (await rig.Items.GetAsync(second))!.Quantity);
        var contents = await rig.Items.InContainerAsync(can);
        Assert.Equal(unitsInCan, contents.Sum(item => item.Quantity));
        Assert.All(contents, item => Assert.Equal(flying.Character.CharacterId, item.OwnerId));
        Assert.Equal(4, Events.Of(flying.Session).Count(change => change.Name == "OnItemChange"));
    }

    private static async Task<long> CreateTritaniumStackAsync(Flying flying, long location, int flag, long quantity)
    {
        await using var connection = await flying.Rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await flying.Rig.Items.CreateAsync(connection, transaction,
            new NewItem(Tritanium, flying.Character.CharacterId, location, flag, quantity));
        await transaction.CommitAsync();
        return id;
    }

    [PgFact]
    public async Task A_jettisoned_can_is_kept_where_it_lies_for_two_hours_and_goes_with_what_is_in_it_when_they_are_up()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);

        var kept = (await rig.SpaceItems.GetAsync(can))!;
        Assert.Equal([1000.0, 2000.0, 3000.0], kept.Position);
        Assert.Equal([1.0, 0.0, 0.0], kept.Direction);
        Assert.Equal((12, flying.Character.ShipId), (kept.GroupId, kept.LauncherId));
        Assert.Equal((flying.Character.CharacterId, Rig.ClockMs + (long)SpaceContainers.CanLifetime.TotalMilliseconds), (kept.CharacterId, kept.ExpiresAtMs));

        await rig.Containers.ExpireDueAsync(Rig.ClockMs + (long)SpaceContainers.CanLifetime.TotalMilliseconds - 1);
        Assert.NotNull(await rig.Items.GetAsync(can));
        await rig.Containers.ExpireDueAsync(Rig.ClockMs + (long)SpaceContainers.CanLifetime.TotalMilliseconds);

        Assert.Null(await rig.Items.GetAsync(can));
        Assert.Null(await rig.Items.GetAsync(flying.Stack));
        Assert.Null(await rig.SpaceItems.GetAsync(can));
        Assert.Equal(new SimRemoveWreck(can, 0), rig.Sim.Heard.Last());
    }

    [PgFact]
    public async Task Expired_legacy_boarding_poses_preserve_docked_hulls_fittings_and_cargo()
    {
        using var timers = Rig.CooldownElapsedTimers();
        await using var rig = await Rig.CreateAsync(localTimers: timers);
        var cases = new List<(long Hull, int System, long[] Contents)>();
        for (var index = 0; index < 2; index++)
        {
            var character = await rig.NewCharacterAsync($"Expiry fixture {index}", account: index + 1);
            var session = await rig.SessionAsync(character, index + 1);
            var bound = await rig.BindShipAsync(session);
            await rig.ShipCallAsync(session, "Undock", bound, new PyLong(character.ShipId), PyBool.False);
            var system = checked((int)session.GetInt("solarsystemid")!.Value);
            await rig.GiveCargoAsync(character.CharacterId, character.ShipId);
            var contents = await rig.Items.InContainerAsync(character.ShipId);
            Assert.Contains(contents, item => item.Flag == CharacterShips.CargoFlag);
            Assert.Contains(contents, item => item.Flag != CharacterShips.CargoFlag);
            cases.Add((character.ShipId, system, contents.Select(item => item.Id).ToArray()));

            rig.Space.Transitions.EndSessionChange((ulong)session.SessionId);
            await rig.Space.DockAsync(session, Rig.Station, CancellationToken.None);
            rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station, SimCondition.Full));
            await rig.Space.QuiesceAsync();
            Assert.Equal(Rig.Station, session.GetInt("stationid"));

            // This is the row a previous Host could leave behind after returning to its ship and docking.
            await rig.SpaceItems.SaveAsync(new SpaceItem(character.ShipId, system, [0, 0, 0], [1, 0, 0],
                0, 0, 0, character.CharacterId, 0, 0, 0, Rig.ClockMs + 86_400_000 + index));
        }

        rig.Now = Rig.ClockMs + 86_400_000;
        await rig.Containers.ExpireDueAsync(rig.Now);
        Assert.Null(await rig.SpaceItems.GetAsync(cases[0].Hull));
        Assert.NotNull(await rig.SpaceItems.GetAsync(cases[1].Hull));
        rig.Now++;
        await rig.Containers.RestoreAsync(cases[1].System);

        foreach (var entry in cases)
        {
            var hull = Assert.IsType<Item>(await rig.Items.GetAsync(entry.Hull));
            Assert.Equal((Rig.Station, ItemFlags.Hangar), (hull.LocationId, hull.Flag));
            Assert.Null(await rig.SpaceItems.GetAsync(entry.Hull));
            foreach (var itemId in entry.Contents)
                Assert.Equal(entry.Hull, (await rig.Items.GetAsync(itemId))!.LocationId);
        }
    }

    [PgFact]
    public async Task A_password_protected_container_and_its_locked_contents_expire_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, jetcan) = await WithACanAsync(rig);
        var placement = (await rig.SpaceItems.GetAsync(jetcan))!;
        var owner = flying.Character.CharacterId;
        long container;
        long contents;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            container = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(17363, owner, placement.SolarSystemId, CharacterShips.InSpaceFlag, 1, true));
            contents = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(Tritanium, owner, container, ItemFlags.Locked, 1, false));
            await rig.Items.SetSecurePasswordAsync(connection, transaction, container, 1, new byte[48], Guid.NewGuid(), true, default);
            await rig.SpaceItems.SaveAsync(connection, transaction, placement with { ItemId = container, GroupId = 448 });
            await transaction.CommitAsync();
        }

        await rig.Containers.ExpireDueAsync(placement.ExpiresAtMs - 1);
        Assert.NotNull(await rig.Items.GetAsync(container));
        await rig.Containers.ExpireDueAsync(placement.ExpiresAtMs);
        await rig.Containers.ExpireDueAsync(placement.ExpiresAtMs);

        Assert.Null(await rig.Items.GetAsync(container));
        Assert.Null(await rig.Items.GetAsync(contents));
        Assert.Null(await rig.SpaceItems.GetAsync(container));
        Assert.Single(rig.Sim.Heard.OfType<SimRemoveWreck>(), message => message == new SimRemoveWreck(container, 0));
    }

    [PgFact]
    public async Task A_can_the_simulation_lost_is_put_back_when_a_ship_comes_into_the_scene_of_its_system_and_only_once()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        var kept = (await rig.SpaceItems.GetAsync(can))!;
        var heard = rig.Sim.Heard.Count;

        // the simulation has it: nothing is put back
        await rig.Containers.RestoreAsync(system);
        Assert.Equal(heard, rig.Sim.Heard.Count);

        // the simulation is lost and a scene is made again
        rig.Sim.Lose();
        await rig.Containers.RestoreAsync(system);
        var placed = Assert.IsType<SimPlaceWreck>(Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimPlaceWreck>()));
        Assert.Equal((system, can, 12, kept.LauncherId, false), (placed.Scene.LocationId, placed.WreckId, placed.GroupId, placed.LauncherId, placed.IsEmpty));
        Assert.Equal(new SimWreckKind(23, "Cargo Container", 1176), placed.Kind);
        Assert.Equal([1000.0, 2000.0, 3000.0], placed.Position);
        Assert.Equal(14.0, placed.Radius);
        Assert.Equal(new SimCredit(flying.Character.CharacterId, kept.CorporationId, kept.AllianceId, 0), placed.Credit);
        await rig.Containers.RestoreAsync(system);
        Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimPlaceWreck>());
        // another system has nothing to put back
        await rig.Containers.RestoreAsync(system + 1);
        Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimPlaceWreck>());
    }

    [PgFact]
    public async Task What_is_put_back_is_empty_when_nothing_is_in_it_and_what_ran_out_of_time_or_is_gone_is_forgotten_instead()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;

        await rig.SpaceItems.SaveAsync(new Eve.Ships.SpaceItem(777_000_001, system, [0, 0, 0], [1, 0, 0], 14, 12, 0, 0, 0, 0, 0, Rig.ClockMs + 1_000_000));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.DeleteAsync(connection, transaction, flying.Stack);
            await transaction.CommitAsync();
        }
        rig.Sim.Lose();
        var heard = rig.Sim.Heard.Count;

        await rig.Containers.RestoreAsync(system);

        var placed = Assert.IsType<SimPlaceWreck>(Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimPlaceWreck>()));
        Assert.Equal((can, true), (placed.WreckId, placed.IsEmpty));
        Assert.Null(await rig.SpaceItems.GetAsync(777_000_001));
        // time runs out while the simulation does not have it: it goes instead of being put back
        rig.Sim.Lose();
        rig.Now = Rig.ClockMs + (long)SpaceContainers.CanLifetime.TotalMilliseconds + 1;
        await rig.Containers.RestoreAsync(system);
        Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimPlaceWreck>());
        Assert.Null(await rig.Items.GetAsync(can));
        Assert.Null(await rig.SpaceItems.GetAsync(can));
    }

    [PgFact]
    public async Task A_can_that_is_emptied_is_forgotten_with_its_place()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig, 40);

        await rig.Containers.MoveAsync(flying.Session, flying.Stack, can, flying.Character.ShipId, 40, CancellationToken.None);

        Assert.Null(await rig.SpaceItems.GetAsync(can));
    }

    [PgFact]
    public async Task Saved_asteroid_items_are_restored_to_the_simulation_once()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        var veldspar = Assert.Single(await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync(),
            type => type.Published && type.Name == "Veldspar").TypeId;
        var (asteroid, _) = await rig.Ships.CreateAsteroidAsync(veldspar, system, 0, 1200, [1000, 2000, 3000], [1, 0, 0], 25, rig.SpaceItems);
        var type = rig.Statics.Type(asteroid.TypeId)!;
        var heard = rig.Sim.Heard.Count;
        rig.Sim.Lose();

        await rig.Containers.RestoreAsync(system);

        var placed = Assert.IsType<Eve.Space.SimPlaceAsteroid>(Assert.Single(rig.Sim.Heard.Skip(heard).OfType<Eve.Space.SimPlaceAsteroid>()));
        Assert.Equal((system, asteroid.Id, asteroid.TypeId, type.GroupId, type.CategoryId, type.Name, type.GraphicId, asteroid.Quantity),
            (placed.SolarSystemId, placed.AsteroidId, placed.TypeId, placed.GroupId, placed.CategoryId, placed.Name, placed.GraphicId, placed.UnitsRemaining));
        await rig.Containers.RestoreAsync(system);
        Assert.Single(rig.Sim.Heard.Skip(heard).OfType<Eve.Space.SimPlaceAsteroid>());
    }

    [PgFact]
    public async Task A_belt_arrival_seeds_each_ore_its_system_security_holds_as_a_persisted_sde_asteroid()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        const long beltId = 9_000_000_001;
        var ores = Eve.Ships.BeltOres.For(rig.Systems.Get(system)!.Security);

        rig.Sim.Say(new Eve.Space.SimArrived(
            (ulong)flying.Session.SessionId, beltId, [1000, 2000, 3000]));
        await Rig.UntilAsync(() => ores.All(ore => rig.Sim.Heard.OfType<Eve.Space.SimPlaceAsteroid>().Any(p => p.Name == ore)));

        var placed = rig.Sim.Heard.OfType<Eve.Space.SimPlaceAsteroid>().Where(p => ores.Contains(p.Name)).ToList();
        Assert.Equal(ores.Count, placed.Count);
        foreach (var rock in placed)
        {
            Assert.Equal(system, rock.SolarSystemId);
            Assert.True(rock.AsteroidId > 0);
            var saved = Assert.Single(await rig.SpaceItems.InSystemAsync(system), spaceItem => spaceItem.ItemId == rock.AsteroidId);
            Assert.Equal(beltId, saved.LauncherId);
            var asteroid = (await rig.Items.GetAsync(saved.ItemId))!;
            var unitVolume = rig.Statics.Type(asteroid.TypeId)!.Attributes[rig.Statics.AttributeId("volume")!.Value];
            Assert.Equal(Eve.Ships.BeltOres.UnitsFor(unitVolume), asteroid.Quantity);
            Assert.Equal(asteroid.Quantity, rock.UnitsRemaining);
        }
    }

    [PgFact]
    public async Task Homefront_mutanite_is_placed_again_when_a_pilot_reenters_the_system()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        const long instance = 42;
        const int mutanite = 77524;
        double[] position = [1200, 3400, 5600];
        await rig.Statics.EnsureTypesAsync([mutanite]);
        var rock = await rig.Ships.CreateAsteroidAsync(mutanite, system, instance, 16, position, [1, 0, 0], 25, rig.SpaceItems);
        await rig.Containers.RestoreAsync(system, [rock.Item.Id]);

        await rig.Containers.RestoreAsync(system);

        var placements = rig.Sim.Heard.OfType<SimPlaceAsteroid>().Where(item => item.AsteroidId == rock.Item.Id);
        Assert.Equal(2, placements.Count());
        Assert.All(placements, item =>
        {
            Assert.Equal((mutanite, 4568, 25), (item.TypeId, item.GroupId, item.CategoryId));
            Assert.Equal(16L, item.UnitsRemaining);
            Assert.Equal(position, item.Position);
        });
    }

    [PgFact]
    public async Task Ordinary_wreck_is_restored_after_scene_eviction_without_replacing_a_live_wreck()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        var types = await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync();
        var typeId = types.First(type => type.Name == "Amarr Frigate Wreck").TypeId;
        var made = await rig.Ships.LeaveWreckAsync(typeId, flying.Character.CharacterId, system, []);
        var id = made.Wreck.Id;
        double[] position = [1000, 2000, 3000];
        await rig.SpaceItems.SaveAsync(new SpaceItem(id, system, position, [1, 0, 0], 14, 186,
            flying.Character.ShipId, flying.Character.CharacterId, 0, 0, 0, Rig.ClockMs + 1_000_000));

        await rig.Containers.RestoreAsync(system);
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), wreck => wreck.WreckId == id);
        rig.Sim.Heard.Clear();
        rig.Sim.WreckPresence = query => query.ItemId == id;
        await rig.Containers.RestoreAsync(system);
        Assert.Empty(rig.Sim.Heard.OfType<SimPlaceWreck>());

        rig.Sim.WreckPresence = _ => false;
        await rig.Containers.RestoreAsync(system);
        var restored = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), wreck => wreck.WreckId == id);
        Assert.Equal(position, restored.Position);
    }

    [PgFact]
    public async Task Unsalvaged_research_wreck_is_placed_again_on_system_entry()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        const long instance = 42;
        const int wreckType = 26569;
        double[] position = [1200, 3400, 5600];
        IReadOnlyList<long> wrecks;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            wrecks = await rig.Containers.CreateOperationResourcesAsync(connection, transaction,
                new Homefront.HomefrontState { SolarSystemId = system }, instance, position,
                [new Homefront.HomefrontObject(wreckType, [0, 0, 0])], CancellationToken.None);
            await transaction.CommitAsync();
        }
        var id = Assert.Single(wrecks);
        await rig.Containers.RestoreAsync(system, wrecks);
        await rig.Containers.RestoreAsync(system, wrecks);
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), wreck => wreck.WreckId == id);
        rig.Sim.Heard.Clear();

        await rig.Containers.RestoreAsync(system);

        var restored = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), wreck => wreck.WreckId == id);
        Assert.Equal(position, restored.Position);
        Assert.Equal(instance, restored.LauncherId);
    }

    [PgTheory]
    [InlineData(30_000_119, 5)]
    [InlineData(30_000_120, 7)]
    public async Task Natural_belts_keep_depletion_across_restart_and_replenish_it_at_downtime(int systemId, int expectedBelts)
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        Assert.Null(await rig.Space.RelocateAsync(session, systemId, null, null, CancellationToken.None));

        Task<PyValue> BindAsync() => rig.WireCallAsync(session, "beyonce", "MachoBindObject", [new PyInt(systemId), PyNone.Instance]);

        await BindAsync();
        var messages = rig.Sim.Heard.ToArray();
        var bindIndex = Array.FindIndex(messages, msg => msg is SimBind bind && bind.SessionId == (ulong)session.SessionId);
        Assert.True(bindIndex >= 0);
        var placed = messages.Take(bindIndex).OfType<SimPlaceAsteroid>().ToDictionary(rock => rock.AsteroidId);
        var system = rig.Systems.Get(systemId)!;
        var ores = BeltOres.For(system.Security).Order().ToArray();
        var saved = await rig.SpaceItems.InSystemAsync(systemId);
        Assert.Equal(expectedBelts * ores.Length, placed.Count);
        Assert.Equal(expectedBelts, system.Belts.Count);
        foreach (var belt in system.Belts)
        {
            var rocks = saved.Where(row => row.LauncherId == belt.Id).Select(row => placed[row.ItemId]).ToArray();
            Assert.Equal(ores, rocks.Select(rock => rock.Name).Order().ToArray());
            Assert.All(rocks, rock =>
            {
                Assert.Equal(systemId, rock.SolarSystemId);
                Assert.True(rock.UnitsRemaining > 0);
            });
        }

        var firstBelt = system.Belts[0].Id;
        var depleted = Assert.Single(saved, row => row.LauncherId == firstBelt && placed[row.ItemId].Name == "Veldspar");
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.SetQuantityAsync(connection, transaction, depleted.ItemId, 1);
            await transaction.CommitAsync();
        }
        var types = await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync();
        var droneType = Assert.Single(types, type => type.Published && type.Name == "Mining Drone I").TypeId;
        var drone = await DroneInSpaceAsync(rig, character.CharacterId, systemId, droneType);
        rig.Sim.MeasureAnswer = 100;
        rig.Sim.Say(new SimDroneWorkCycle((ulong)session.SessionId, character.CharacterId, character.ShipId,
            systemId, drone, depleted.ItemId, 1, SimDroneCommands.MineRepeatedly, 25, 0, 0, 0, 0.5));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDroneWorkResult>().Any(result => result.CycleId == 1));
        var mined = Assert.Single(rig.Sim.Heard.OfType<SimDroneWorkResult>(), result => result.CycleId == 1);
        Assert.True(mined.Accepted);
        Assert.Equal((0L, 1L, true), (mined.UnitsRemaining, mined.DeliveredUnits, mined.Complete));
        Assert.Equal(0, (await rig.Items.GetAsync(depleted.ItemId))!.Quantity);

        rig.Containers.Dispose();
        rig.Sim.Heard.Clear();
        using var restarted = new SpaceContainers(rig.Sim, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, rig.Space, () => rig.Now);
        await BindAsync();
        var restored = rig.Sim.Heard.OfType<SimPlaceAsteroid>().OrderBy(rock => rock.AsteroidId).ToArray();
        Assert.Equal(placed.Keys.Where(id => id != depleted.ItemId).Order().ToArray(), restored.Select(rock => rock.AsteroidId).ToArray());
        Assert.All(restored, rock => Assert.Equal(placed[rock.AsteroidId].UnitsRemaining, rock.UnitsRemaining));
        Assert.Equal(saved.Count, (await rig.SpaceItems.InSystemAsync(systemId)).Count);

        rig.Now += (long)TimeSpan.FromDays(1).TotalMilliseconds;
        rig.Sim.Heard.Clear();
        await BindAsync();
        var replacement = Assert.Single(rig.Sim.Heard.OfType<SimPlaceAsteroid>(), rock => !placed.ContainsKey(rock.AsteroidId));
        Assert.Equal("Veldspar", replacement.Name);
        Assert.Equal(placed[depleted.ItemId].UnitsRemaining, replacement.UnitsRemaining);
        await BindAsync();
        var replenished = await rig.SpaceItems.InSystemAsync(systemId);
        Assert.Equal(saved.Count, replenished.Count);
        Assert.DoesNotContain(replenished, row => row.ItemId == depleted.ItemId);
        Assert.Contains(replenished, row => row.ItemId == replacement.AsteroidId && row.LauncherId == firstBelt);
    }

    [PgFact]
    public async Task Integrated_mining_scan_requires_an_online_chipset_and_returns_only_live_in_range_resources()
    {
        const int venture = 32880, chipset = 444, veldspar = 1230, iceType = 16262, cloudType = 30370;
        const double radius = 25;

        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig, shipTypeId: venture);
        var session = flying.Session;
        var shipId = flying.Character.ShipId;
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var scanner = new Eve.Host.MiningScanRpcReadModel(rig.Space, rig.Items, rig.SpaceItems, rig.Statics);
        rig.Registry.Register(new Eve.Services.Core.MiningScanMgrService(scanner.ReadAsync));

        // The HUD scan has no target argument and does not require a target lock.
        Task<PyValue> ScanAsync() => rig.WireCallAsync(session, "miningScanMgr", "perform_scan", []);
        Assert.Same(PyNone.Instance, await ScanAsync());

        long module;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            module = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(chipset, flying.Character.CharacterId, shipId, 21, 1, true));
            await rig.Modules.SetAsync(connection, transaction, module, Eve.Dogma.ItemState.Offline);
            await transaction.CommitAsync();
        }
        Assert.Same(PyNone.Instance, await ScanAsync());

        var ore = await PlaceAsync(veldspar, 249_975, 87);
        var ice = await PlaceAsync(iceType, 5_000, 8);
        var gas = await PlaceAsync(cloudType, 4_000, 71);
        var beyond = await PlaceAsync(veldspar, 249_976, 91);
        var movedBeyond = await PlaceAsync(veldspar, 249_975, 30);
        var depleted = await PlaceAsync(veldspar, 8_000, 2);
        rig.Sim.PositionAnswers[movedBeyond] = [249_976, 0, 0];

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Modules.SetAsync(connection, transaction, module, Eve.Dogma.ItemState.Online);
            await rig.Items.SetQuantityAsync(connection, transaction, ore, 42);
            await rig.Items.SetQuantityAsync(connection, transaction, depleted, 0);
            await transaction.CommitAsync();
        }

        Assert.Equal(new PyList([Row(gas, cloudType, 71), Row(ice, iceType, 8), Row(ore, veldspar, 42)]),
            await ScanAsync());
        Assert.Equal(91L, (await rig.Items.GetAsync(beyond))!.Quantity);
        Assert.Equal(0L, (await rig.Items.GetAsync(depleted))!.Quantity);

        async Task<long> PlaceAsync(int typeId, double x, long quantity)
        {
            double[] position = [x, 0, 0];
            var (rock, _) = await rig.Ships.CreateAsteroidAsync(typeId, system, 0, quantity, position, [1, 0, 0], radius, rig.SpaceItems);
            rig.Sim.PositionAnswers[rock.Id] = position;
            rig.Sim.PositionRadiusAnswers[rock.Id] = radius;
            return rock.Id;
        }

        static PyList Row(long id, int typeId, int quantity) =>
            new([InventoryWire.Id(id), new PyInt(typeId), new PyInt(quantity)]);
    }

    [PgFact]
    public async Task A_belt_whose_rocks_are_all_depleted_is_seeded_again_when_a_pilot_arrives()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        const long beltId = 9_000_000_002;
        var types = await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync();
        var veldspar = Assert.Single(types, type => type.Published && type.Name == "Veldspar").TypeId;
        var ores = Eve.Ships.BeltOres.For(rig.Systems.Get(system)!.Security);
        var (depleted, _) = await rig.Ships.CreateAsteroidAsync(veldspar, system, beltId, 1000, [1000, 2000, 3000], [1, 0, 0], 25, rig.SpaceItems);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.SetQuantityAsync(connection, transaction, depleted.Id, 0);
            await transaction.CommitAsync();
        }

        rig.Sim.Say(new Eve.Space.SimArrived((ulong)flying.Session.SessionId, beltId, [1000, 2000, 3000]));
        await rig.Space.QuiesceAsync();

        var placed = rig.Sim.Heard.OfType<Eve.Space.SimPlaceAsteroid>().Where(p => ores.Contains(p.Name)).ToList();
        Assert.Equal(ores.Count, placed.Count);
        Assert.All(ores, ore => Assert.Contains(placed, rock => rock.Name == ore));
        Assert.DoesNotContain(placed, p => p.AsteroidId == depleted.Id);
    }

    [PgFact]
    public async Task A_reservoir_cloud_keeps_its_stock_across_restart_and_an_asteroid_belt_spawns_no_gas()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        const int system = 30_000_119;
        Assert.Null(await rig.Space.RelocateAsync(session, system, null, null, CancellationToken.None));
        var beltId = rig.Systems.Get(system)!.Belts[0].Id;
        const long reservoirId = 5_300_000_000_002;
        var origin = new double[] { 1000, 2000, 3000 };
        bool IsCloud(SimPlaceAsteroid rock) => rig.Statics.GroupName(rock.GroupId) == "Harvestable Cloud";

        rig.Sim.Say(new SimArrived((ulong)session.SessionId, beltId, origin));
        await rig.Space.QuiesceAsync();
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimPlaceAsteroid>(), IsCloud);

        var reservoir = Eve.Services.Space.Sites.SiteTemplates.Load().ById("wormhole-3555")!;
        await rig.Containers.PlaceSiteResourcesAsync(system, reservoirId, reservoir, origin);
        var cloud = Assert.Single(rig.Sim.Heard.OfType<SimPlaceAsteroid>(), IsCloud);
        Assert.Equal(reservoirId, Assert.Single(await rig.SpaceItems.InSystemAsync(system), row => row.ItemId == cloud.AsteroidId).LauncherId);
        var (legacy, _) = await rig.Ships.CreateAsteroidAsync(cloud.TypeId, system, beltId, 1000,
            origin, [1, 0, 0], cloud.Radius, rig.SpaceItems);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.SetQuantityAsync(connection, transaction, cloud.AsteroidId, 12);
            await transaction.CommitAsync();
        }

        rig.Containers.Dispose();
        rig.Sim.Heard.Clear();
        using var restarted = new SpaceContainers(rig.Sim, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, rig.Space, () => rig.Now);
        await restarted.RestoreAsync(system);

        var restored = Assert.Single(rig.Sim.Heard.OfType<SimPlaceAsteroid>(), IsCloud);
        Assert.Equal((cloud.AsteroidId, 12L), (restored.AsteroidId, restored.UnitsRemaining));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimPlaceAsteroid>(), item => item.AsteroidId == legacy.Id);
    }

    [PgFact]
    public async Task A_mining_crystal_reports_committed_damage_once_and_uses_the_current_preservation_boost()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig, shipTypeId: Rig.Cockroach);
        var character = flying.Character.CharacterId;
        var ship = flying.Character.ShipId;
        var session = (ulong)flying.Session.SessionId;
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        const int stripMiner = 17912, crystalType = 60276, veldspar = 1230, slot = ItemFlags.HiSlot0;
        await rig.Statics.EnsureTypesAsync([stripMiner, crystalType]);
        var crystalAttributes = rig.Statics.Type(crystalType)!.Attributes;
        var chance = crystalAttributes[rig.Statics.AttributeId("crystalVolatilityChance")!.Value];
        var damage = crystalAttributes[rig.Statics.AttributeId("crystalVolatilityDamage")!.Value];
        var damageAttribute = rig.Statics.AttributeId("damage")!.Value;
        long module, crystal;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            module = await rig.Items.CreateAsync(connection, transaction, new NewItem(stripMiner, character, ship, slot, 1, true));
            crystal = await rig.Items.CreateAsync(connection, transaction, new NewItem(crystalType, character, ship, slot, 1, true));
            await transaction.CommitAsync();
        }
        var (rock, _) = await rig.Ships.CreateAsteroidAsync(veldspar, system, 0, 1_000, [1000, 2000, 3000], [1, 0, 0], 25, rig.SpaceItems);
        rig.Space.StartModuleForTest(session, module);
        rig.Containers.VolatilityRoll = () => chance * 0.9;
        rig.Sim.MeasureAnswer = 100;
        rig.Space.Buffs.Apply(ship, rig.Statics.BuffCollections[25], -20, rig.Now, 60_000);
        Events.Of(flying.Session);
        var cycle = new SimModuleWorkCycle(session, character, ship, system, module, rock.Id, 305, SimDroneCommands.MineRepeatedly,
            10, 0, 0, 0, 0, 0, 0.5, 0.5, 0.5);

        var protectedResult = await WorkCycleHostTests.SettleAsync(rig, cycle);
        Assert.True(protectedResult.Accepted, protectedResult.Reason);
        Assert.Equal(0, CrystalDamageState.DamageOf((await rig.Items.GetAsync(crystal))!));
        Assert.DoesNotContain(Events.Of(flying.Session), e => e.Name == "OnModuleAttributeChanges");

        rig.Now += 60_001;
        var shortCycle = cycle with { CycleId = 306, MiningAmountM3 = 5, AccessDifficultyBonus = 0.5 };
        var shortResult = await WorkCycleHostTests.SettleAsync(rig, shortCycle);
        Assert.True(shortResult.Accepted, shortResult.Reason);
        Assert.Equal(0, CrystalDamageState.DamageOf((await rig.Items.GetAsync(crystal))!));
        Assert.DoesNotContain(Events.Of(flying.Session), e => e.Name == "OnModuleAttributeChanges");

        // Veldspar occupies 0.1 m³. A rounding roll of 0.5 rounds 0.025 m³ down to zero units.
        rig.Containers.VolatilityRoll = () => 0;
        var emptyCycle = shortCycle with { CycleId = 307, MiningAmountM3 = 0.025, AccessDifficultyBonus = 0.0025 };
        var emptyResult = await WorkCycleHostTests.SettleAsync(rig, emptyCycle);
        Assert.True(emptyResult.Accepted, emptyResult.Reason);
        Assert.False(emptyResult.Complete);
        Assert.Equal(850L, (await rig.Items.GetAsync(rock.Id))!.Quantity);
        Assert.Equal(0, CrystalDamageState.DamageOf((await rig.Items.GetAsync(crystal))!));
        Assert.DoesNotContain(Events.Of(flying.Session), e => e.Name is "OnOreMined" or "OnModuleAttributeChanges");

        rig.Containers.VolatilityRoll = () => chance * 0.9;
        var expired = cycle with { CycleId = 308, AccessDifficultyBonus = 1 };
        var unprotectedResult = await WorkCycleHostTests.SettleAsync(rig, expired);
        Assert.True(unprotectedResult.Accepted, unprotectedResult.Reason);
        Assert.Equal(damage, CrystalDamageState.DamageOf((await rig.Items.GetAsync(crystal))!));
        var changed = Assert.Single(Events.Of(flying.Session), e => e.Name == "OnModuleAttributeChanges");
        var attribute = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(Assert.Single(changed.Args)).Items));
        Assert.Equal(Py.Tuple(InventoryWire.Id(ship), new PyInt(slot), new PyInt(crystalType)), attribute.Items[2]);
        Assert.Equal(new PyInt(damageAttribute), attribute.Items[3]);
        Assert.Equal(new PyReal(damage), attribute.Items[5]);
        Assert.Equal(new PyReal(0), attribute.Items[6]);

        Assert.Equal(unprotectedResult, await WorkCycleHostTests.SettleAsync(rig, expired));
        Assert.DoesNotContain(Events.Of(flying.Session), e => e.Name == "OnModuleAttributeChanges");
        Assert.Equal(damage, CrystalDamageState.DamageOf((await rig.Items.GetAsync(crystal))!));
    }

    [PgFact]
    public async Task A_mining_crystal_burns_out_with_the_committed_yield_and_unloads_from_client_dogma()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig, shipTypeId: Rig.Cockroach);
        var character = flying.Character.CharacterId;
        var ship = flying.Character.ShipId;
        var session = (ulong)flying.Session.SessionId;
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        const int stripMiner = 17912, crystalType = 60276, veldspar = 1230, slot = ItemFlags.HiSlot0;
        await rig.Statics.EnsureTypesAsync([stripMiner, crystalType]);
        var damage = rig.Statics.Type(crystalType)!.Attributes[rig.Statics.AttributeId("crystalVolatilityDamage")!.Value];
        Assert.True(damage > 0);
        var existingDamage = Math.Max(0, 1 - damage / 2).ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        long module, crystal;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            module = await rig.Items.CreateAsync(connection, transaction, new NewItem(stripMiner, character, ship, slot, 1, true));
            crystal = await rig.Items.CreateAsync(connection, transaction, new NewItem(crystalType, character, ship, slot, 1, true, CustomInfo: existingDamage));
            await transaction.CommitAsync();
        }
        var (rock, _) = await rig.Ships.CreateAsteroidAsync(veldspar, system, 0, 1_000, [1000, 2000, 3000], [1, 0, 0], 25, rig.SpaceItems);
        rig.Space.StartModuleForTest(session, module);
        rig.Containers.VolatilityRoll = () => 0.0;
        rig.Sim.MeasureAnswer = 100;
        Events.Of(flying.Session);
        var cycle = new SimModuleWorkCycle(session, character, ship, system, module, rock.Id, 51, SimDroneCommands.MineRepeatedly,
            10, 0, 0, 0, 0, 0, 0.5, 0.5, 0.5);
        rig.Sim.Say(cycle);
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimModuleWorkResult>().Any(result => result.CycleId == 51));

        var granted = Assert.Single(rig.Sim.Heard.OfType<SimModuleWorkResult>(), result => result.CycleId == 51);
        Assert.True(granted.Accepted);
        Assert.False(granted.Complete);
        Assert.Equal("CRYSTAL_BURNED_OUT", granted.Reason);
        Assert.True(granted.DeliveredUnits > 0);
        Assert.Null(await rig.Items.GetAsync(crystal));
        Assert.Equal(1_000 - granted.DepletedUnits, (await rig.Items.GetAsync(rock.Id))!.Quantity);
        var notices = Events.Of(flying.Session);
        Assert.Contains(notices, e => e.Name == "OnOreMined");
        var changed = Assert.Single(notices, e => e.Name == "OnModuleAttributeChanges");
        var attribute = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(Assert.Single(changed.Args)).Items));
        Assert.Equal(Py.Tuple(InventoryWire.Id(ship), new PyInt(slot), new PyInt(crystalType)), attribute.Items[2]);
        Assert.Equal(new PyInt(ShipSnapshot.QuantityCharge), attribute.Items[3]);
        Assert.Equal(new PyInt(0), attribute.Items[5]);

        rig.Sim.Say(cycle);
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimModuleWorkResult>().Count(result => result.CycleId == 51) == 2);
        Assert.Equal(granted, rig.Sim.Heard.OfType<SimModuleWorkResult>().Last());
        Assert.DoesNotContain(Events.Of(flying.Session), e => e.Name is "OnOreMined" or "OnModuleAttributeChanges");
    }

    [PgTheory]
    [InlineData(43699, 1230, false)]
    [InlineData(10246, 16262, false)]
    [InlineData(43699, 16262, true)]
    [InlineData(10246, 1230, true)]
    public async Task A_drone_harvests_only_a_rock_from_its_mining_family(int droneType, int rockType, bool compatible)
    {
        await using var rig = await Rig.CreateAsync();
        const int endurance = 37135;
        var flying = await FlyingWithCargoAsync(rig, shipTypeId: endurance);
        var character = flying.Character.CharacterId;
        var ship = flying.Character.ShipId;
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        var drone = await DroneInSpaceAsync(rig, character, system, droneType);
        var (rock, _) = await rig.Ships.CreateAsteroidAsync(rockType, system, 0, 20_000,
            [1000, 2000, 3000], [1, 0, 0], 25, rig.SpaceItems);
        rig.Sim.MeasureAnswer = 100;

        rig.Sim.Say(new SimDroneWorkCycle((ulong)flying.Session.SessionId, character, ship, system, drone, rock.Id, 307,
            SimDroneCommands.MineRepeatedly, 1000, 0, 0, 0, 0.5));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDroneWorkResult>().Any(r => r.CycleId == 307));

        var result = Assert.Single(rig.Sim.Heard.OfType<SimDroneWorkResult>(), r => r.CycleId == 307);
        Assert.Equal(compatible, result.Accepted);
        Assert.Equal(compatible ? "" : "NO_TARGET", result.Reason);
        Assert.Equal(compatible, result.DeliveredUnits > 0);
        Assert.Equal(20_000 - result.DeliveredUnits, (await rig.Items.GetAsync(rock.Id))!.Quantity);
        var cargo = await rig.Items.InContainerAsync(ship);
        Assert.Equal(result.DeliveredUnits, cargo.Where(item => item.TypeId == rockType).Sum(item => item.Quantity));
    }

    [PgTheory]
    [InlineData(32880, 134)]
    [InlineData(Rig.Cockroach, 182)]
    [InlineData(601, 5)]
    public async Task Mine_cycles_check_drone_ownership_and_range_then_persist_ore_and_notify_the_pilot(int shipTypeId, int expectedHoldFlag)
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await FlyingWithCargoAsync(rig, shipTypeId: shipTypeId);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        var types = await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync();
        var veldspar = Assert.Single(types, type => type.Published && type.Name == "Veldspar").TypeId;
        var miningDroneI = Assert.Single(types, type => type.Published && type.Name == "Mining Drone I").TypeId;
        var (asteroid, _) = await rig.Ships.CreateAsteroidAsync(veldspar, system, 0, 1000, [1000, 2000, 3000], [1, 0, 0], 25, rig.SpaceItems);
        var other = await rig.NewCharacterAsync("Other Pilot", 2);
        var unownedDrone = await DroneInSpaceAsync(rig, other.CharacterId, system, miningDroneI);
        var drone = await DroneInSpaceAsync(rig, flying.Character.CharacterId, system, miningDroneI);
        Eve.Space.SimDroneWorkCycle Cycle(long droneId, ulong cycleId) => new(
            (ulong)flying.Session.SessionId, flying.Character.CharacterId, flying.Character.ShipId, system, droneId, asteroid.Id, cycleId,
            Eve.Space.SimDroneCommands.MineRepeatedly, 25, 0, 0, 0, 0.5);

        rig.Sim.Say(Cycle(unownedDrone, 10));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Any(r => r.CycleId == 10));
        var ownership = rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Single(r => r.CycleId == 10);
        Assert.False(ownership.Accepted);
        Assert.Equal("NOT_CONTROLLED", ownership.Reason);
        Assert.Equal(1000, (await rig.Items.GetAsync(asteroid.Id))!.Quantity);

        rig.Sim.MeasureAnswer = 30_001;
        rig.Sim.Say(Cycle(drone, 11));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Any(r => r.CycleId == 11));
        var range = rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Single(r => r.CycleId == 11);
        Assert.False(range.Accepted);
        Assert.Equal("OUT_OF_RANGE", range.Reason);
        Assert.Equal(1000, (await rig.Items.GetAsync(asteroid.Id))!.Quantity);

        rig.Sim.MeasureAnswer = 100;
        rig.Sim.Say(Cycle(drone, 12));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Any(r => r.CycleId == 12));
        var mined = rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Single(r => r.CycleId == 12);
        Assert.True(mined.Accepted);
        Assert.Equal((750L, 250L, false), (mined.UnitsRemaining, mined.DeliveredUnits, mined.Complete));
        Assert.Equal(750, (await rig.Items.GetAsync(asteroid.Id))!.Quantity);
        var ore = Assert.Single(await rig.Items.InContainerAsync(flying.Character.ShipId), i => i.TypeId == veldspar);
        Assert.Equal((250L, expectedHoldFlag), (ore.Quantity, ore.Flag));
        Assert.Contains(Events.Of(flying.Session), e => e.Name == "OnItemChange");

        if (expectedHoldFlag != 5)
        {
            var capacity = (await rig.Ships.RoomAsync(flying.Character.CharacterId, flying.Character.ShipId, expectedHoldFlag))!.Value.Capacity;
            var unitVolume = rig.Statics.Type(veldspar)!.Attributes[rig.Statics.AttributeId("volume")!.Value];
            var fill = (long)Math.Floor(capacity / unitVolume) - ore.Quantity;
            if (fill > 0)
            {
                await using var connection = await rig.Source.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await rig.Items.CreateAsync(connection, transaction,
                    new NewItem(veldspar, flying.Character.CharacterId, flying.Character.ShipId, expectedHoldFlag, fill, false));
                await transaction.CommitAsync();
            }

            rig.Sim.Say(Cycle(drone, 13));
            await Rig.UntilAsync(() => rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Any(r => r.CycleId == 13));
            var full = rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Single(r => r.CycleId == 13);
            Assert.False(full.Accepted);
            Assert.Equal("CARGO_FULL", full.Reason);
            Assert.Equal(750, (await rig.Items.GetAsync(asteroid.Id))!.Quantity);
            Assert.DoesNotContain(await rig.Items.InContainerAsync(flying.Character.ShipId), item => item.TypeId == veldspar && item.Flag == 5);
        }
    }

    [PgTheory]
    [InlineData("Amarr Frigate Wreck", 0.0, 0L, true)]
    [InlineData("Amarr Frigate Wreck", 0.99, 1L, false)]
    [InlineData("Amarr Battleship Wreck", 0.99, 9L, false)]
    [InlineData("Caldari Battlecruiser Wreck", 0.15, 1L, false)]
    [InlineData("Caldari Battlecruiser Wreck", 0.99, 4L, false)]
    [InlineData("Caldari Destroyer Wreck", 0.18, 0L, false)]
    [InlineData("Caldari Destroyer Wreck", 0.99, 1L, false)]
    public async Task Salvage_cycles_retry_failed_access_and_preserve_loot_and_rights(
        string wreckName, double rewardRoll, long expectedQuantity, bool abandoned)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Ships.SalvageRewardRoll = () => rewardRoll;
        var flying = await FlyingWithCargoAsync(rig);
        var system = (int)flying.Session.GetInt("solarsystemid")!.Value;
        var sde = new Eve.Sde.SdeReader(rig.Source);
        var types = await sde.ReadTypeSummariesAsync();
        var factions = await sde.ReadAsync("factions");
        var amarrFactionId = (int)Assert.Single(factions, faction =>
            faction.Doc.TryGetProperty("name", out var name)
            && Eve.Sde.SdeReader.English(name).Equals("Amarr Empire", StringComparison.OrdinalIgnoreCase)).Key;
        var wreckTypeId = types.Where(type => type.Name == wreckName).OrderBy(type => type.TypeId).First().TypeId;
        var salvageDroneI = Assert.Single(types, type => type.Published && type.Name == "Salvage Drone I").TypeId;
        await rig.Statics.EnsureTypesAsync([wreckTypeId, Tritanium, salvageDroneI]);
        var wreckType = rig.Statics.Type(wreckTypeId)!;
        var made = await rig.Ships.LeaveWreckAsync(
            wreckTypeId, flying.Character.CharacterId, system, [new Eve.Ships.WreckContent(Tritanium, 5, false)],
            warFactionId: amarrFactionId);
        var wreckId = made.Wreck.Id;
        var lootId = Assert.Single(made.Contents).Id;
        var fleetId = abandoned ? 0L : 42L;
        var rightsOwner = abandoned ? 0 : flying.Character.CharacterId;
        var rightsFaction = abandoned ? 0 : amarrFactionId;
        await rig.SpaceItems.SaveAsync(new Eve.Ships.SpaceItem(
            wreckId, system, [1000, 2000, 3000], [1, 0, 0], 14, wreckType.GroupId, flying.Character.ShipId,
            rightsOwner, 0, 0, rightsFaction, long.MaxValue, LootFleetId: fleetId));
        var savedRewards = await new Eve.Ships.PgWreckSalvageStore(rig.Source, rig.SpaceSchema).GetAsync(wreckId);
        Assert.NotNull(savedRewards);
        Assert.Equal(expectedQuantity, savedRewards!.Sum(reward => reward.Quantity));
        rig.Ships.SalvageRewardRoll = () => 0.0;
        var drone = await DroneInSpaceAsync(rig, flying.Character.CharacterId, system, salvageDroneI);
        Eve.Space.SimDroneWorkCycle Cycle(ulong cycleId, double roll) => new(
            (ulong)flying.Session.SessionId, flying.Character.CharacterId, flying.Character.ShipId, system, drone, wreckId, cycleId,
            Eve.Space.SimDroneCommands.Salvage, 0, 0, 0, 3, roll);

        rig.Sim.Say(Cycle(20, 0.99));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Any(r => r.CycleId == 20));
        var missed = rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Single(r => r.CycleId == 20);
        Assert.True(missed.Accepted);
        Assert.False(missed.Complete);
        Assert.NotNull(await rig.Items.GetAsync(wreckId));
        Assert.Equal(savedRewards, await new Eve.Ships.PgWreckSalvageStore(rig.Source, rig.SpaceSchema).GetAsync(wreckId));

        ulong successCycleId = 21;
        if (expectedQuantity > 0)
        {
            var rewardType = rig.Statics.Type(savedRewards[0].TypeId)!;
            var room = (await rig.Ships.RoomAsync(flying.Character.CharacterId, flying.Character.ShipId, Eve.Ships.CharacterShips.CargoFlag))!.Value;
            var unitVolume = rewardType.Attributes[rig.Statics.AttributeId("volume")!.Value];
            var fillerQuantity = (long)Math.Ceiling(room.Capacity / unitVolume) + 1;
            long fillerId;
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                fillerId = await rig.Items.CreateAsync(connection, transaction, new NewItem(
                    rewardType.TypeId, flying.Character.CharacterId, flying.Character.ShipId,
                    Eve.Ships.CharacterShips.CargoFlag, fillerQuantity, false));
                await transaction.CommitAsync();
            }
            rig.Sim.Say(Cycle(21, 0.0));
            await Rig.UntilAsync(() => rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Any(r => r.CycleId == 21));
            var full = rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Single(r => r.CycleId == 21);
            Assert.False(full.Accepted);
            Assert.Equal("CARGO_FULL", full.Reason);
            Assert.Equal(savedRewards, await new Eve.Ships.PgWreckSalvageStore(rig.Source, rig.SpaceSchema).GetAsync(wreckId));
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await rig.Items.DeleteAsync(connection, transaction, fillerId);
                await transaction.CommitAsync();
            }
            successCycleId = 22;
        }

        var heard = rig.Sim.Heard.Count;
        rig.Sim.Say(Cycle(successCycleId, 0.0));
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Any(r => r.CycleId == successCycleId));
        var salvaged = rig.Sim.Heard.OfType<Eve.Space.SimDroneWorkResult>().Single(r => r.CycleId == successCycleId);
        Assert.True(salvaged.Accepted);
        Assert.True(salvaged.Complete);
        Assert.Equal(1L, salvaged.DeliveredUnits);
        var products = (await rig.Items.InContainerAsync(flying.Character.ShipId)).Where(item =>
            rig.Statics.GroupName(rig.Statics.Type(item.TypeId)!.GroupId) == "Salvaged Materials").ToArray();
        if (expectedQuantity > 0)
        {
            var product = Assert.Single(products);
            Assert.Equal(expectedQuantity, product.Quantity);
            if (rewardRoll == 0.99)
                Assert.Equal(wreckName.StartsWith("Amarr", StringComparison.Ordinal) ? "Armor Plates" : "Ward Console", rig.Statics.Type(product.TypeId)!.Name);
        }
        else
        {
            Assert.Empty(products);
        }
        Assert.DoesNotContain(Events.Of(flying.Session, clear: false), e => e.Name == "OnRemoteMessage"
            && Eve.Macho.JsSemantics.StringValue(e.Args[0]) is "SalvagingFailure" or "CustomNotify");
        Assert.Null(await new Eve.Ships.PgWreckSalvageStore(rig.Source, rig.SpaceSchema).GetAsync(wreckId));
        Assert.Null(await rig.Items.GetAsync(wreckId));
        Assert.Null(await rig.SpaceItems.GetAsync(wreckId));
        var replacement = Assert.IsType<Eve.Space.SimPlaceWreck>(Assert.Single(rig.Sim.Heard.Skip(heard).OfType<Eve.Space.SimPlaceWreck>()));
        var can = (await rig.Items.GetAsync(replacement.WreckId))!;
        Assert.Equal(lootId, Assert.Single(await rig.Items.InContainerAsync(can.Id)).Id);
        var saved = (await rig.SpaceItems.GetAsync(can.Id))!;
        Assert.Equal((can.Id, rightsOwner, fleetId), (saved.ItemId, saved.CharacterId, saved.LootFleetId));
        Assert.Equal(new Eve.Space.SimCredit(rightsOwner, 0, 0, rightsFaction), replacement.Credit);
        Assert.Equal(fleetId, replacement.LootFleetId);
        Assert.Contains(Events.Of(flying.Session), e => e.Name == "OnItemChange");
    }
    [PgFact]
    public async Task A_container_launch_is_transactional_idempotent_and_restored_after_restart()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);
        var system = flying.Session.GetInt("solarsystemid")!.Value;
        var active = (await rig.Items.GetAsync(flying.Character.ShipId))!;
        await TrainBoardingSkillsAsync(rig, flying.Character.CharacterId, active.TypeId);
        var launched = (await rig.Ships.GrantAsync(flying.Character.CharacterId, active.TypeId, 1, singleton: true))!
            .Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, launched.Id, can, 0);
            await transaction.CommitAsync();
        }
        rig.Sim.PositionAnswers[can] = [1000, 2000, 3000];

        await Task.WhenAll(
            rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(flying.Session, can, launched.Id, CancellationToken.None),
            rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(flying.Session, can, launched.Id, CancellationToken.None));

        var stored = (await rig.Items.GetAsync(launched.Id))!;
        Assert.Equal((system, Eve.Ships.CharacterShips.InSpaceFlag), (stored.LocationId, stored.Flag));
        var spaceItem = (await rig.SpaceItems.GetAsync(launched.Id))!;
        Assert.Equal(SpaceItemKind.LaunchedShip, spaceItem.Kind);
        Assert.Equal(flying.Character.ShipId, spaceItem.LauncherId);
        Assert.Equal(can, spaceItem.SourceContainerId);
        Assert.Contains(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == launched.Id);
        Assert.Single(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == launched.Id);
        Assert.Contains(Events.Of(flying.Session), e => e.Name == "OnItemChange");
        var messages = rig.Sim.Heard.ToArray();
        var spawn = Array.FindIndex(messages, message =>
            message is SimSpawn spawned && spawned.Ship.ShipId == launched.Id);
        var sourceRefresh = Array.FindLastIndex(messages, message =>
            message.Equals(new SimChangeWreck((ulong)flying.Session.SessionId, can, false)));
        Assert.True(spawn >= 0 && sourceRefresh > spawn, string.Join(Environment.NewLine, messages));

        var spawnCount = rig.Sim.Heard.OfType<SimSpawn>().Count(spawn => spawn.Ship.ShipId == launched.Id);
        using var restarted = new SpaceContainers(
            rig.Sim, rig.Ships, rig.Items, rig.SpaceItems,
            new Eve.Ships.PgWorkCycleLedger(rig.Source, rig.SpaceSchema),
            new Eve.Services.Space.EventBusFacts(rig.Events), rig.Statics, rig.Space, () => rig.Now,
            source: rig.Source);
        await restarted.RestoreAsync((int)system);
        Assert.Equal(spawnCount + 1, rig.Sim.Heard.OfType<SimSpawn>().Count(spawn => spawn.Ship.ShipId == launched.Id));
        Assert.Equal(spaceItem.Position, (await rig.SpaceItems.GetAsync(launched.Id))!.Position);

        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var bound = await rig.BindShipInSpaceAsync(flying.Session);
        var sessionId = (ulong)flying.Session.SessionId;
        await Rig.UntilAsync(() => !rig.Space.Transitions.SessionChangeActive(sessionId));
        Assert.Same(PyNone.Instance, await rig.ShipCallAsync(flying.Session, "Eject", bound));
        var capsuleId = flying.Session.GetInt("shipid")!.Value;
        await Rig.UntilAsync(() => !rig.Space.Transitions.SessionChangeActive(sessionId));
        Assert.IsType<PyTuple>(await rig.ShipCallAsync(flying.Session, "Board", bound,
            new PyLong(launched.Id), new PyLong(capsuleId)));
        Assert.Equal(launched.Id, flying.Session.GetInt("shipid"));
    }

    [PgFact]
    public async Task Ship_launch_from_maintenance_bay_moves_persists_notifies_and_can_be_boarded()
    {
        const int orcaTypeId = 28_606;
        const int rifterTypeId = 587;
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync(shipTypeId: Eve.Ships.CharacterShips.CapsuleTypeId);
        await TrainBoardingSkillsAsync(rig, character.CharacterId, rifterTypeId);
        var carrier = (await rig.Ships.GrantAsync(character.CharacterId, orcaTypeId, 1, singleton: true))!
            .Single().After;
        var launched = (await rig.Ships.GrantAsync(character.CharacterId, rifterTypeId, 1, singleton: true))!
            .Single().After;
        await rig.Statics.EnsureTypesAsync([orcaTypeId]);
        var session = await rig.SessionAsync(character, id: 1);
        var bound = await rig.BindShipAsync(session);
        Assert.Same(PyNone.Instance, await rig.ShipCallAsync(session, "Undock", bound,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False));
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        bound = await rig.BindShipInSpaceAsync(session);

        var carrierType = rig.Statics.Type(orcaTypeId)!;
        var carrierPosition = new double[] { 0, 0, 0 };
        var carrierDirection = new double[] { 1, 0, 0 };
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, carrier.Id, systemId, Eve.Ships.CharacterShips.InSpaceFlag);
            await rig.Items.MoveAsync(connection, transaction, launched.Id, carrier.Id,
                Eve.Ships.CharacterShips.ShipMaintenanceBayFlag);
            await rig.SpaceItems.SaveAsync(connection, transaction, new Eve.Ships.SpaceItem(
                carrier.Id, systemId, carrierPosition, carrierDirection,
                Math.Max(1, carrierType.Attributes.GetValueOrDefault(162, 0)), carrierType.GroupId,
                session.GetInt("shipid")!.Value, character.CharacterId, 0, 0, 0, long.MaxValue,
                Kind: Eve.Ships.SpaceItemKind.LaunchedShip));
            await transaction.CommitAsync();
        }
        Assert.True(await rig.Space.PlaceLaunchedShipAsync(carrier.Id, character.CharacterId, systemId,
            carrierType, carrierPosition, carrierDirection, CancellationToken.None));
        Events.Of(session);

        var ship = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("ship"));
        Assert.True(ship.HasMethod("LaunchFromContainer"));
        rig.Sim.SpawnUnavailable = true;
        var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await rig.ShipCallAsync(session, "LaunchFromContainer", bound,
                new PyLong(carrier.Id), new PyLong(launched.Id)));
        Assert.Equal("The space container operation lacks simulation or storage state.", unavailable.Message);
        Assert.Equal(((long)systemId, Eve.Ships.CharacterShips.InSpaceFlag),
            ((await rig.Items.GetAsync(launched.Id))!.LocationId, (await rig.Items.GetAsync(launched.Id))!.Flag));
        Assert.Equal(Eve.Ships.SpaceItemKind.MaintenanceBayLaunchedShip,
            (await rig.SpaceItems.GetAsync(launched.Id))!.Kind);
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnItemChange");

        rig.Sim.SpawnUnavailable = false;
        Assert.Same(PyNone.Instance, await rig.ShipCallAsync(session, "LaunchFromContainer", bound,
            new PyLong(carrier.Id), new PyLong(launched.Id)));

        var moved = (await rig.Items.GetAsync(launched.Id))!;
        Assert.Equal(((long)systemId, Eve.Ships.CharacterShips.InSpaceFlag), (moved.LocationId, moved.Flag));
        var spaceItem = (await rig.SpaceItems.GetAsync(launched.Id))!;
        Assert.Equal(Eve.Ships.SpaceItemKind.MaintenanceBayLaunchedShip, spaceItem.Kind);
        Assert.Equal(carrier.Id, spaceItem.SourceContainerId);
        Assert.Contains(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == launched.Id);
        Assert.Contains(Events.Of(session), e => e.Name == "OnItemChange");

        await Task.WhenAll(
            rig.ShipCallAsync(session, "LaunchFromContainer", bound, new PyLong(carrier.Id), new PyLong(launched.Id)),
            rig.ShipCallAsync(session, "LaunchFromContainer", bound, new PyLong(carrier.Id), new PyLong(launched.Id)));
        Assert.Single(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == launched.Id);

        var spawnCount = rig.Sim.Heard.OfType<SimSpawn>().Count(spawn => spawn.Ship.ShipId == launched.Id);
        using var restarted = new SpaceContainers(
            rig.Sim, rig.Ships, rig.Items, rig.SpaceItems,
            new Eve.Ships.PgWorkCycleLedger(rig.Source, rig.SpaceSchema),
            new Eve.Services.Space.EventBusFacts(rig.Events), rig.Statics, rig.Space, () => rig.Now,
            source: rig.Source);
        await restarted.RestoreAsync(systemId);
        Assert.Equal(spawnCount + 1, rig.Sim.Heard.OfType<SimSpawn>().Count(spawn => spawn.Ship.ShipId == launched.Id));

        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var inSpaceBound = await rig.BindShipInSpaceAsync(session);
        Assert.IsType<PyTuple>(await rig.ShipCallAsync(session, "Board", inSpaceBound,
            new PyLong(launched.Id), new PyLong(character.ShipId)));
        Assert.Equal(launched.Id, session.GetInt("shipid"));
        Assert.Equal(systemId, (await rig.Items.GetAsync(launched.Id))!.LocationId);
        Assert.Null(await rig.SpaceItems.GetAsync(launched.Id));
        var placementRequests = rig.Sim.Heard.OfType<SimSpawn>().Count(spawn => spawn.Ship.ShipId == launched.Id);
        await restarted.RestoreAsync(systemId);
        Assert.Equal(placementRequests, rig.Sim.Heard.OfType<SimSpawn>().Count(spawn => spawn.Ship.ShipId == launched.Id));
    }

    [PgTheory]
    [InlineData(12_237, false)]
    [InlineData(24_574, false)]
    [InlineData(12_237, true)]
    public async Task POS_maintenance_array_checks_tower_permissions_and_releases_a_ship_without_a_scene_heading(
        int maintenanceArrayTypeId, bool boardDirectly)
    {
        const int towerTypeId = 12_235;
        const int rifterTypeId = 587;
        const long corporationId = 98_000_651;
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync(shipTypeId: Eve.Ships.CharacterShips.CapsuleTypeId);
        await TrainBoardingSkillsAsync(rig, character.CharacterId, rifterTypeId);
        var session = await rig.SessionAsync(character, id: 9);
        var bound = await rig.BindShipAsync(session);
        Assert.Same(PyNone.Instance, await rig.ShipCallAsync(session, "Undock", bound,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False));
        await rig.BindBeyonceAsync(session);
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        bound = await rig.BindShipInSpaceAsync(session);
        session.Set("corpid", new PyLong(corporationId));
        session.Set("corprole", new PyLong(0));
        session.Set("allianceid", new PyLong(0));
        await rig.Statics.EnsureTypesAsync([towerTypeId, maintenanceArrayTypeId, rifterTypeId]);
        var towerType = rig.Statics.Type(towerTypeId)!;
        var arrayType = rig.Statics.Type(maintenanceArrayTypeId)!;
        var towerPosition = new double[] { 0, 0, 0 };
        var arrayPosition = new double[] { 100, 0, 0 };

        long towerId;
        long arrayId;
        long shipId;
        Item ship;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            towerId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(towerTypeId, corporationId, systemId, Eve.Ships.CharacterShips.InSpaceFlag, 1, true));
            arrayId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(maintenanceArrayTypeId, corporationId, systemId, Eve.Ships.CharacterShips.InSpaceFlag, 1, true));
            shipId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(rifterTypeId, character.CharacterId, arrayId, 0, 1, true));
            await rig.Deployed.SaveAsync(connection, transaction, new DeployedRecord(
                towerId, "control_tower", systemId, "Test control tower", towerTypeId, towerType.GroupId,
                towerPosition, towerType.Attributes.GetValueOrDefault(162), corporationId, checked((int)corporationId),
                0, character.ShipId, long.MaxValue, rig.Now - 1));
            await rig.Deployed.SaveAsync(connection, transaction, new DeployedRecord(
                arrayId, "starbase_module", systemId, "Test maintenance array", maintenanceArrayTypeId, arrayType.GroupId,
                arrayPosition, arrayType.Attributes.GetValueOrDefault(162), corporationId, checked((int)corporationId),
                0, character.ShipId, long.MaxValue, rig.Now - 1, ControlTowerId: towerId));
            await rig.Deployed.SetTowerStateAsync(connection, transaction, towerId, "online");
            await rig.Deployed.SetTowerStateAsync(connection, transaction, arrayId, "online");
            var configuration = System.Text.Json.JsonSerializer.Serialize(new
            {
                usageFlags = new[]
                {
                    new { structureID = arrayId, viewput = 1, viewputtake = 1, use = 1 },
                },
            });
            Assert.True(await rig.Deployed.SetTowerConfigurationAsync(connection, transaction, towerId, configuration));
            await transaction.CommitAsync();
        }
        ship = (await rig.Items.GetAsync(shipId))!;

        rig.Sim.PositionAnswers[towerId] = towerPosition;
        rig.Sim.PositionAnswers[arrayId] = arrayPosition;
        rig.Sim.PositionDirectionAnswers[arrayId] = [];
        rig.Sim.PositionAnswers[session.GetInt("shipid")!.Value] = towerPosition;
        rig.Sim.PlaceControlTower(new SimPlaceControlTower(towerId, systemId, "Test control tower", towerTypeId,
            towerType.GroupId, towerPosition, towerType.Attributes.GetValueOrDefault(162), true,
            corporationId, checked((int)corporationId), 0, character.ShipId));
        rig.Sim.PlaceControlTower(new SimPlaceControlTower(arrayId, systemId, "Test maintenance array", maintenanceArrayTypeId,
            arrayType.GroupId, arrayPosition, arrayType.Attributes.GetValueOrDefault(162), true,
            corporationId, checked((int)corporationId), 0, character.ShipId));
        Events.Of(session);

        var shipService = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("ship"));
        Assert.True(shipService.HasMethod("LaunchFromContainer"));

        async Task SetArrayPermissionsAsync(int viewPutTake, int use)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var configuration = System.Text.Json.JsonSerializer.Serialize(new
            {
                usageFlags = new[]
                {
                    new { structureID = arrayId, viewput = 1, viewputtake = viewPutTake, use },
                },
            });
            Assert.True(await rig.Deployed.SetTowerConfigurationAsync(connection, transaction, towerId, configuration));
            await transaction.CommitAsync();
        }

        async Task AssertPermissionDeniedAsync()
        {
            var denied = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await rig.ShipCallAsync(session, "LaunchFromContainer", bound, new PyLong(arrayId), new PyLong(ship.Id)));
            Assert.Equal("CustomNotify", UserError(denied).Name);
            var refusedShip = (await rig.Items.GetAsync(ship.Id))!;
            Assert.Equal(((long)arrayId, 0), (refusedShip.LocationId, refusedShip.Flag));
            Assert.Null(await rig.SpaceItems.GetAsync(ship.Id));
            Assert.DoesNotContain(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == ship.Id);
            Assert.DoesNotContain(Events.Of(session), notification => notification.Name == "OnItemChange");
        }

        await SetArrayPermissionsAsync(viewPutTake: 1, use: 0);
        await AssertPermissionDeniedAsync();
        await SetArrayPermissionsAsync(viewPutTake: 0, use: 1);
        await AssertPermissionDeniedAsync();

        await SetArrayPermissionsAsync(viewPutTake: 1, use: 1);
        rig.Sim.MeasureAnswer = null; // The tower shield still permits access when the scene supplies no array distance.
        if (arrayType.GroupId == Eve.Ships.CharacterShips.PosShipMaintenanceArrayGroup)
            Assert.Equal(arrayId, (await rig.Containers.OpenAsync(session, arrayId, default))?.Id);
        if (boardDirectly)
        {
            rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
            Assert.IsType<PyTuple>(await rig.ShipCallAsync(session, "BoardStoredShip", bound, new PyLong(arrayId), new PyLong(ship.Id)));
            Assert.Equal(ship.Id, session.GetInt("shipid"));
            var board = Assert.Single(rig.Sim.Heard.OfType<SimRespawn>(), spawn => spawn.Ship.ShipId == ship.Id);
            Assert.Equal(new double[] { 1, 0, 0 }, board.Direction.ToArray());
            var boarded = (await rig.Items.GetAsync(ship.Id))!;
            Assert.Equal(((long)systemId, Eve.Ships.CharacterShips.InSpaceFlag), (boarded.LocationId, boarded.Flag));
            return;
        }
        var spawnCountBeforeLaunch = rig.Sim.Heard.OfType<SimSpawn>().Count();
        var noticesBeforeLaunch = Events.Of(session).Count(notification => notification.Name == "OnItemChange");
        Assert.Same(PyNone.Instance, await rig.ShipCallAsync(session, "LaunchFromContainer", bound,
            new PyLong(arrayId), new PyLong(ship.Id)));

        var moved = (await rig.Items.GetAsync(ship.Id))!;
        Assert.Equal(((long)systemId, Eve.Ships.CharacterShips.InSpaceFlag), (moved.LocationId, moved.Flag));
        var spaceItem = (await rig.SpaceItems.GetAsync(ship.Id))!;
        Assert.Equal(Eve.Ships.SpaceItemKind.MaintenanceBayLaunchedShip, spaceItem.Kind);
        Assert.Equal(arrayId, spaceItem.SourceContainerId);
        Assert.Equal(new double[] { 1, 0, 0 }, spaceItem.Direction.ToArray());
        Assert.Equal(spawnCountBeforeLaunch + 1,
            rig.Sim.Heard.OfType<SimSpawn>().Count(spawn => spawn.Ship.ShipId == ship.Id));
        Assert.Equal(noticesBeforeLaunch + 1,
            Events.Of(session).Count(notification => notification.Name == "OnItemChange"));

        var spawnCountBeforeRestore = rig.Sim.Heard.OfType<SimSpawn>().Count(spawn => spawn.Ship.ShipId == ship.Id);
        using var restarted = new SpaceContainers(
            rig.Sim, rig.Ships, rig.Items, rig.SpaceItems,
            new Eve.Ships.PgWorkCycleLedger(rig.Source, rig.SpaceSchema),
            new Eve.Services.Space.EventBusFacts(rig.Events), rig.Statics, rig.Space, () => rig.Now,
            deployed: rig.Deployed, source: rig.Source);
        await restarted.RestoreAsync(systemId);
        Assert.Equal(spawnCountBeforeRestore + 1,
            rig.Sim.Heard.OfType<SimSpawn>().Count(spawn => spawn.Ship.ShipId == ship.Id));
        Assert.Equal(arrayId, (await rig.SpaceItems.GetAsync(ship.Id))!.SourceContainerId);

        rig.Sim.MeasureAnswer = 100;
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var inSpaceBound = await rig.BindShipInSpaceAsync(session);
        Assert.IsType<PyTuple>(await rig.ShipCallAsync(session, "Board", inSpaceBound,
            new PyLong(ship.Id), new PyLong(character.ShipId)));
        Assert.Equal(ship.Id, session.GetInt("shipid"));
    }

    [PgFact]
    public async Task Ship_launch_from_maintenance_bay_is_refused_while_the_pilot_is_warping()
    {
        const int orcaTypeId = 28_606;
        const int rifterTypeId = 587;
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync(shipTypeId: Eve.Ships.CharacterShips.CapsuleTypeId);
        var carrier = (await rig.Ships.GrantAsync(character.CharacterId, orcaTypeId, 1, singleton: true))!
            .Single().After;
        var launched = (await rig.Ships.GrantAsync(character.CharacterId, rifterTypeId, 1, singleton: true))!
            .Single().After;
        await rig.Statics.EnsureTypesAsync([orcaTypeId]);
        var session = await rig.SessionAsync(character, id: 2);
        var bound = await rig.BindShipAsync(session);
        Assert.Same(PyNone.Instance, await rig.ShipCallAsync(session, "Undock", bound,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False));
        var systemId = checked((int)session.GetInt("solarsystemid")!.Value);
        bound = await rig.BindShipInSpaceAsync(session);

        var carrierType = rig.Statics.Type(orcaTypeId)!;
        var carrierPosition = new double[] { 0, 0, 0 };
        var carrierDirection = new double[] { 1, 0, 0 };
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, carrier.Id, systemId, Eve.Ships.CharacterShips.InSpaceFlag);
            await rig.Items.MoveAsync(connection, transaction, launched.Id, carrier.Id,
                Eve.Ships.CharacterShips.ShipMaintenanceBayFlag);
            await rig.SpaceItems.SaveAsync(connection, transaction, new Eve.Ships.SpaceItem(
                carrier.Id, systemId, carrierPosition, carrierDirection,
                Math.Max(1, carrierType.Attributes.GetValueOrDefault(162, 0)), carrierType.GroupId,
                session.GetInt("shipid")!.Value, character.CharacterId, 0, 0, 0, long.MaxValue,
                Kind: Eve.Ships.SpaceItemKind.LaunchedShip));
            await transaction.CommitAsync();
        }
        Assert.True(await rig.Space.PlaceLaunchedShipAsync(carrier.Id, character.CharacterId, systemId,
            carrierType, carrierPosition, carrierDirection, CancellationToken.None));

        await rig.Space.WarpAsync(session, 40_491_233, 0, CancellationToken.None);
        Assert.True(rig.Space.IsWarping(session));
        var before = await rig.Items.GetAsync(launched.Id);
        var error = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.ShipCallAsync(session, "LaunchFromContainer", bound,
                new PyLong(carrier.Id), new PyLong(launched.Id)));

        Assert.Equal("ShipInWarp", UserError(error).Name);
        Assert.Equal(before, await rig.Items.GetAsync(launched.Id));
        Assert.Null(await rig.SpaceItems.GetAsync(launched.Id));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == launched.Id);
    }

    [PgFact]
    public async Task Launching_from_a_space_container_is_refused_while_the_pilot_is_warping()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);
        var activeShip = (await rig.Items.GetAsync(flying.Session.GetInt("shipid")!.Value))!;
        var launchable = (await rig.Ships.GrantAsync(flying.Character.CharacterId, activeShip.TypeId, 1, singleton: true))!
            .Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, launchable.Id, can, 0);
            await transaction.CommitAsync();
        }

        await rig.Space.WarpAsync(flying.Session, 40_491_233, 0, CancellationToken.None);
        Assert.True(rig.Space.IsWarping(flying.Session));
        var before = await rig.Items.GetAsync(launchable.Id);

        IService eject = new Eve.Host.EjectRpcService((call, sourceId, itemId, token) => new ValueTask(
            rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(call.Session, sourceId, itemId, token)));
        var error = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await eject.CallAsync(new ServiceCall
            {
                Method = "LaunchShipOrContainerFromWreckOrContainer",
                Args = [new PyLong(can), new PyLong(launchable.Id)],
                Session = flying.Session,
            }));

        Assert.Equal("ShipInWarp", UserError(error).Name);
        Assert.Equal(before, await rig.Items.GetAsync(launchable.Id));
        Assert.Null(await rig.SpaceItems.GetAsync(launchable.Id));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == launchable.Id);
    }

    [PgFact]
    public async Task Launch_in_progress_is_refused_if_warp_starts_before_the_inventory_commit()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);
        var activeShip = (await rig.Items.GetAsync(flying.Session.GetInt("shipid")!.Value))!;
        var launchable = (await rig.Ships.GrantAsync(flying.Character.CharacterId, activeShip.TypeId, 1, singleton: true))!
            .Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, launchable.Id, can, 0);
            await transaction.CommitAsync();
        }

        var positionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var positionRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sim.PositionOfCommandStarted = positionStarted;
        rig.Sim.PositionOfCommandRelease = positionRelease;
        var before = await rig.Items.GetAsync(launchable.Id);
        var launch = rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(
            flying.Session, can, launchable.Id, CancellationToken.None);
        await positionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await rig.Space.WarpAsync(flying.Session, 40_491_233, 0, CancellationToken.None);
        Assert.True(rig.Space.IsWarping(flying.Session));
        positionRelease.SetResult();
        var error = await Assert.ThrowsAsync<MachoWrappedException>(async () => await launch);

        Assert.Equal("ShipInWarp", UserError(error).Name);
        Assert.Equal(before, await rig.Items.GetAsync(launchable.Id));
        Assert.Null(await rig.SpaceItems.GetAsync(launchable.Id));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == launchable.Id);
    }

    [PgFact]
    public async Task A_stack_in_a_space_container_is_refused_without_changing_inventory_or_space()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);
        var stack = (await rig.Items.InContainerAsync(can)).Single();
        var before = (await rig.Items.GetAsync(stack.Id))!;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(
                flying.Session, can, stack.Id, CancellationToken.None));
        Assert.Equal(before, await rig.Items.GetAsync(stack.Id));
        Assert.Null(await rig.SpaceItems.GetAsync(stack.Id));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == stack.Id);
    }

    [PgFact]
    public async Task A_single_sde_container_is_launched_as_a_space_container()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);
        var system = flying.Session.GetInt("solarsystemid")!.Value;
        var cargoContainerType = Assert.Single(
            await new Eve.Sde.SdeReader(rig.Source).ReadTypeSummariesAsync(),
            type => type.Name == "Cargo Container").TypeId;
        var nested = (await rig.Ships.GrantAsync(flying.Character.CharacterId, cargoContainerType, 1, singleton: true))!
            .Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, nested.Id, can, 0);
            await transaction.CommitAsync();
        }
        rig.Sim.PositionAnswers[can] = [1000, 2000, 3000];

        await rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(
            flying.Session, can, nested.Id, CancellationToken.None);

        var launched = (await rig.Items.GetAsync(nested.Id))!;
        Assert.Equal((system, Eve.Ships.CharacterShips.InSpaceFlag), (launched.LocationId, launched.Flag));
        Assert.Equal(SpaceItemKind.ContainerOrWreck, (await rig.SpaceItems.GetAsync(nested.Id))!.Kind);
        Assert.Contains(rig.Sim.Heard.OfType<SimPlaceWreck>(), wreck => wreck.WreckId == nested.Id);
    }

    [PgFact]
    public async Task A_launch_committed_before_a_simulation_failure_retries_and_notifies_the_client()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);
        var system = flying.Session.GetInt("solarsystemid")!.Value;
        var active = (await rig.Items.GetAsync(flying.Character.ShipId))!;
        var launched = (await rig.Ships.GrantAsync(flying.Character.CharacterId, active.TypeId, 1, singleton: true))!
            .Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, launched.Id, can, 0);
            await transaction.CommitAsync();
        }
        rig.Sim.PositionAnswers[can] = [1000, 2000, 3000];
        rig.Sim.SpawnUnavailable = true;

        var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(
                flying.Session, can, launched.Id, CancellationToken.None));
        Assert.Equal("The space container operation lacks simulation or storage state.", unavailable.Message);
        Assert.Equal(system, (await rig.Items.GetAsync(launched.Id))!.LocationId);
        Assert.Equal(can, (await rig.SpaceItems.GetAsync(launched.Id))!.SourceContainerId);
        Assert.DoesNotContain(Events.Of(flying.Session), e => e.Name == "OnItemChange");

        rig.Sim.SpawnUnavailable = false;
        await rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(
            flying.Session, can, launched.Id, CancellationToken.None);

        Assert.Single(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.ShipId == launched.Id);
        Assert.Contains(Events.Of(flying.Session), e => e.Name == "OnItemChange");
        Assert.Single(await rig.Items.InContainerAsync(can), item => item.TypeId == Tritanium);
    }

    [PgFact]
    public async Task A_launch_refuses_a_distant_missing_or_inaccessible_source_without_moving_its_item()
    {
        await using var rig = await Rig.CreateAsync();
        var (flying, can) = await WithACanAsync(rig);
        var stack = Assert.Single(await rig.Items.InContainerAsync(can));

        rig.Sim.MeasureAnswer = 2501;
        var distant = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(
                flying.Session, can, stack.Id, CancellationToken.None));
        Assert.Equal("NotCloseEnoughToOpen", UserError(distant).Name);

        rig.Sim.MeasureAnswer = 100;
        var absentItem = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(
                flying.Session, can, long.MaxValue, CancellationToken.None));
        Assert.Equal("FakeItemNotFound", UserError(absentItem).Name);

        var absentSource = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(
                flying.Session, long.MaxValue, stack.Id, CancellationToken.None));
        Assert.Equal("FakeItemNotFound", UserError(absentSource).Name);

        var active = (await rig.Items.GetAsync(flying.Character.ShipId))!;
        var launchable = (await rig.Ships.GrantAsync(flying.Character.CharacterId, active.TypeId, 1, singleton: true))!
            .Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, launchable.Id, can, 0);
            await rig.Items.MoveToOwnerAsync(
                connection, transaction, can, long.MaxValue, flying.Session.GetInt("solarsystemid")!.Value, Eve.Ships.CharacterShips.InSpaceFlag);
            await transaction.CommitAsync();
        }
        var rights = (await rig.SpaceItems.GetAsync(can))!;
        await rig.SpaceItems.SaveAsync(rights with { CharacterId = long.MaxValue, CorporationId = 0 });
        var inaccessible = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.Containers.LaunchShipOrContainerFromWreckOrContainerAsync(
                flying.Session, can, launchable.Id, CancellationToken.None));
        Assert.Equal("SafetyActivated", UserError(inaccessible).Name);
        Assert.Equal(can, (await rig.Items.GetAsync(launchable.Id))!.LocationId);
        Assert.Null(await rig.SpaceItems.GetAsync(launchable.Id));
    }

}
