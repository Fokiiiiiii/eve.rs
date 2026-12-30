using Eve.Characters;
using Eve.Data;
using Eve.Dogma;
using Eve.Events;
using Eve.Fitting;
using Eve.Host;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Skills;
using Eve.Space;
using Eve.Structures;
using Eve.Universe;
using Npgsql;
using System.Text.Json.Nodes;
using Xunit;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    private const long ServiceToggleCorporation = 98_710_001;
    private const long ServiceToggleStructure = 8_710_001;
    private const long ServiceToggleStation = 60_015_249;
    private const int ServiceToggleSystem = 30_000_142;
    private const int ServiceToggleAstrahus = 35_832;
    private const int MarketHubModule = 35_892;
    private const int HydrogenFuelBlock = 4_246;
    private const int StructureFuelBayFlag = 172;
    private const long StationManagerRole = 1L << 11;

    private sealed class ServiceToggleRules : IStructureRulesSource
    {
        public StructureRules RulesOf(int typeId, int solarSystemId) => StructureRules.Of(StructureSize.Medium, SecurityBand.HighSec);
    }

    private static (string Name, string IdType, PyTuple Args) DecodeClientNotification(Send packet)
    {
        var fields = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(MarshalCodec.Decode(packet.Payload)).Args).Items;
        Assert.Equal(MachoMessage.Notification, Assert.IsType<PyInt>(fields[0]).Value);
        var address = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(fields[2]).Args).Items;
        var envelope = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(fields[4]).Items[0]);
        var call = Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(envelope.Items[1]).Value));
        var callArguments = Assert.IsType<PyTuple>(call.Items[1]);
        return (
            JsSemantics.StringValue(address[1]) ?? "",
            JsSemantics.StringValue(address[3]) ?? "",
            Assert.IsType<PyTuple>(callArguments.Items[1]));
    }

    [StructureControlPgFact]
    public async Task Structure_service_module_rpc_refuses_without_fuel_then_retries_and_commits_notifications_in_order()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL") ?? throw new InvalidOperationException("EVE_PG_URL is required");
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(url));
        var prefix = "service_toggle_" + Guid.NewGuid().ToString("N")[..12];
        var characterSchema = prefix + "c";
        var itemSchema = prefix + "i";
        var skillSchema = prefix + "s";
        var fittingSchema = prefix + "f";
        var structureSchema = prefix + "r";
        var schedulerSchema = prefix + "q";
        var eventSchema = prefix + "e";
        var schemas = new[] { characterSchema, itemSchema, skillSchema, fittingSchema, structureSchema, schedulerSchema, eventSchema };
        try
        {
            await PgCharacterStore.MigrateAsync(source, characterSchema);
            await PgItemStore.MigrateAsync(source, itemSchema);
            await PgSkillStore.MigrateAsync(source, skillSchema);
            await PgModuleStateStore.MigrateAsync(source, fittingSchema);
            await StructureStore.MigrateAsync(source, structureSchema);
            await DurableScheduler.MigrateAsync(source, schedulerSchema);
            await EventBus.MigrateAsync(source, eventSchema);

            var sde = new SdeReader(source);
            Assert.NotNull(await sde.BuildAsync());
            var dogma = await DogmaStatic.LoadAsync(sde);
            await dogma.EnsureTypesAsync([HydrogenFuelBlock]);
            var characters = new PgCharacterStore(source, characterSchema);
            var items = new PgItemStore(source, itemSchema);
            var skills = new PgSkillStore(source, skillSchema);
            var modules = new PgModuleStateStore(source, fittingSchema);
            var structures = new StructureStore(source, structureSchema);
            var pilots = new StructurePilotStore(structures);
            var nowMs = FixedNowMs;
            var scheduler = new DurableScheduler(source, () => nowMs, new SchedulerOptions { Concurrency = 1 }, schedulerSchema, _ => { });
            var events = new EventBus(source, scheduler, new EventBusOptions { MaxAttempts = 3 }, eventSchema, _ => { });
            var rules = new ServiceToggleRules();
            var timers = new StructureTimers(structures, scheduler, events, rules);
            timers.Register();
            var bay = new InventoryStructureFuelBay(items, dogma, events);
            var serviceFuelRules = await ServiceFuelRulesSource.LoadAsync(dogma, sde);
            var fuel = new StructureFuel(structures, scheduler, timers, serviceFuelRules, bay, new PgStructureServiceModuleStates(modules));
            fuel.Register();
            var control = new StructureControlReadModel(source, structures, pilots, items, modules, dogma,
                (_, _, _, _) => ValueTask.FromResult(true));
            var profile = new JsonObject
            {
                ["profilesByID"] = new JsonObject
                {
                    ["1"] = new JsonObject
                    {
                        ["corporationID"] = ServiceToggleCorporation,
                        ["isDefault"] = true,
                        ["settingsBySettingID"] = new JsonObject
                        {
                            ["4"] = new JsonArray(new JsonObject { ["groupID"] = 0, ["value"] = 1 }),
                        },
                    },
                },
            };
            Task<JsonObject> ReadTable(string table, CancellationToken token) => table switch
            {
                "structures" => structures.ReadLegacyTableAsync(token),
                "structureProfiles" => Task.FromResult((JsonObject)profile.DeepClone()),
                _ => Task.FromResult(new JsonObject()),
            };
            var structureSettings = new StructureSettingsService(new PersistenceStructureDirectoryReadModel(
                ReadTable,
                (_, _) => Task.FromResult(new Eve.Relations.Affiliation(ServiceToggleCorporation, null, null))));
            var characterSessions = new CharacterSessions();
            StructureNotifications.Subscribe(events, structures, characterSessions,
                (_, _) => ValueTask.FromResult<PyValue?>(null));
            await events.PumpAsync();
            var ships = new CharacterShips(source, dogma, characters, items, skills, modules);
            var authority = new StructureServiceModuleAuthority(source, structures, pilots, control, items, modules, dogma, fuel, ships);
            var sim = System.Reflection.DispatchProxy.Create<ISimulation, StructureControlBackendTests.ControlSim>();
            var systems = new SolarSystemCatalog([]);
            using var space = new SpaceSessions(sim, ships, dogma, new StationCatalog([]), systems, () => nowMs);
            var controlBackend = new StructureControlBackend(source, structures, pilots, items, dogma, space,
                (_, _, _, _) => ValueTask.FromResult(true), new ConnectedSessions());
            var structureInventory = new StructureCoreInventoryAuthority(source, structures, items, ships, dogma, timers, scheduler, events);
            var service = new DogmaIMService(dogma, ships, () => nowMs,
                (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(null),
                controlledStructureSnapshot: control.DogmaAsync,
                structureServiceModuleToggle: authority.ToggleAsync,
                dockedStructureHull: structureInventory.HullAsync,
                dockedStructureSnapshot: control.FittingDogmaAsync);

            long characterId;
            long personalShipId;
            long moduleId;
            long wrongOwnerModuleId;
            long shipGunId;
            long fuelToMove;
            long ammoToMove;
            long moduleToFit;
            long rigsToFit;
            long oversizedRig;
            const int rigType = 37_146;
            var oversizedRigType = Assert.Single(await sde.ReadTypeSummariesAsync(),
                type => type.Published && type.Name == "Standup L-Set Moon Drilling Proficiency I").TypeId;
            const int moduleToFitType = 35_899;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                characterId = await characters.InsertAsync(connection, transaction,
                    new NewCharacter(1, "Service Module Test", 1, 1, 1, 1, 1, 1, ServiceToggleCorporation, null,
                        ServiceToggleStructure, ServiceToggleSystem, 20_000_020, 10_000_002, null, null));
                // Normal docking stores the Upwell ID in station_id, with structure_id unset.
                personalShipId = await items.CreateAsync(connection, transaction,
                    new NewItem(587, characterId, ServiceToggleStructure, ItemFlags.Hangar, 1, true));
                await characters.SetShipAsync(connection, transaction, characterId, personalShipId);
                shipGunId = await items.CreateAsync(connection, transaction,
                    new NewItem(3_636, characterId, personalShipId, 27, 1, true)); // Civilian Gatling Railgun
                await skills.GrantAsync(connection, transaction, characterId, [new CharacterSkill(3_300, 1, 250)]); // Gunnery
                Assert.True(await structures.CreateAsync(connection, transaction,
                    new NewStructure(ServiceToggleStructure, ServiceToggleAstrahus, ServiceToggleSystem, 1, 2, 3, 0,
                        ServiceToggleCorporation, 0, "Service Module Test Astrahus", "")));
                await structures.SaveAsync(connection, transaction, new StructureSnapshot
                {
                    StructureId = ServiceToggleStructure,
                    State = StructureState.ShieldVulnerable,
                    CoreInstalled = true,
                });
                moduleId = await items.CreateAsync(connection, transaction,
                    new NewItem(MarketHubModule, ServiceToggleCorporation, ServiceToggleStructure,
                        StructureServiceIds.ServiceSlotFirst, 1, true));
                wrongOwnerModuleId = await items.CreateAsync(connection, transaction,
                    new NewItem(MarketHubModule, ServiceToggleCorporation + 1, ServiceToggleStructure,
                        StructureServiceIds.ServiceSlotFirst + 1, 1, true));
                _ = await items.CreateAsync(connection, transaction,
                    new NewItem(HydrogenFuelBlock, ServiceToggleCorporation, ServiceToggleStructure,
                        StructureFuelBayFlag, 2_159, false));
                fuelToMove = await items.CreateAsync(connection, transaction,
                    new NewItem(HydrogenFuelBlock, characterId, personalShipId, CharacterShips.CargoFlag, 3, false));
                ammoToMove = await items.CreateAsync(connection, transaction,
                    new NewItem(185, characterId, ServiceToggleStructure, ItemFlags.Hangar, 10, false));
                moduleToFit = await items.CreateAsync(connection, transaction,
                    new NewItem(moduleToFitType, characterId, ServiceToggleStructure, ItemFlags.Hangar, 2, false));
                rigsToFit = await items.CreateAsync(connection, transaction,
                    new NewItem(rigType, characterId, ServiceToggleStructure, ItemFlags.Hangar, 3, false));
                oversizedRig = await items.CreateAsync(connection, transaction,
                    new NewItem(oversizedRigType, characterId, ServiceToggleStructure, ItemFlags.Hangar, 1, false));
                _ = await items.CreateAsync(connection, transaction,
                    new NewItem(56_201, ServiceToggleCorporation, ServiceToggleStructure, ItemFlags.StructureDeed, 1, true));
                await transaction.CommitAsync();
            }

            var rule = Assert.IsType<StructureServiceModuleFuelRule>(serviceFuelRules.RuleOfModule(MarketHubModule, ServiceToggleAstrahus));
            Assert.Equal(30, rule.FuelPerHour);
            Assert.Equal(2_160, rule.FuelToOnline);

            ClientSession? client = null;
            Start(configure: registry =>
            {
                registry.Register(service);
                registry.Register(structureSettings);
                registry.Register(new InvBrokerService(items, new ItemTypeCatalog(sde), new StationCatalog([]), ships, dogma, () => nowMs,
                    controlledStructureInventory: control.InventoryAsync)
                {
                    StructureCores = structureInventory,
                    MoveControlledFittingAsync = (session, id, item, flag, token) =>
                        controlBackend.MoveFittingAsync(session, id, item, flag, ships, control, systems, token, fuel),
                    DestroyControlledRigAsync = (session, id, item, token) =>
                        controlBackend.DestroyRigAsync(session, id, item, ships, control, token),
                });
            }, sessionOpened: session =>
            {
                client = session;
                session.Set("charid", new PyLong(characterId));
                session.Set("corpid", new PyLong(ServiceToggleCorporation));
                session.Set("corprole", new PyLong(StationManagerRole));
                session.Set("solarsystemid", new PyInt(ServiceToggleSystem));
                session.Set("solarsystemid2", new PyInt(ServiceToggleSystem));
                session.Set("shipid", new PyLong(ServiceToggleStructure));
                session.Set("structureid", new PyLong(ServiceToggleStructure));
                characterSessions.Enter(characterId, session);
            });
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            _ = await front.ReceiveAsync();
            Assert.NotNull(client);
            Assert.True(client!.SessionId > 0);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var pilot = await pilots.AcquireAsync(connection, transaction,
                    new StructurePilotRequest(ServiceToggleStructure, characterId, client.SessionId,
                        personalShipId, ServiceToggleStation, false), false);
                Assert.Equal(StructurePilotAcquireStatus.Acquired, pilot.Status);
                await transaction.CommitAsync();
            }

            async Task<string> BindAsync(uint callId)
            {
                await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                    open, callId, "dogmaIM", "MachoBindObject",
                    new PyTuple([
                        new PyTuple([new PyInt(ServiceToggleSystem), new PyInt(5)]),
                        new PyTuple([new PyStr("GetRequiredSkillLevels"), new PyTuple([new PyInt(MarketHubModule)]), PyNone.Instance]),
                    ]), MachoVersion()))));
                var reply = Assert.IsType<Send>(await front.ReceiveAsync());
                Assert.Equal(MachoMessage.CallRsp, Envelope(reply).Type);
                var result = Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(reply.Payload)));
                var bound = Assert.IsType<PySubStruct>(result.Items[0]);
                var boundTuple = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(bound.Value).Decoded);
                return System.Text.Encoding.UTF8.GetString(Assert.IsType<PyBytes>(boundTuple.Items[0]).Value.Span);
            }

            async Task<(Send Response, IReadOnlyList<Send> Notices)> ToggleAsync(uint callId, string oid, bool online = true, long? targetModuleId = null, long shipId = ServiceToggleStructure)
            {
                await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                    open, callId, oid, online ? "SetModuleOnline" : "TakeModuleOffline",
                    new PyTuple([new PyLong(shipId), new PyLong(targetModuleId ?? moduleId)]), MachoVersion()))));
                var notices = new List<Send>();
                for (var i = 0; i < 4; i++)
                {
                    var packet = Assert.IsType<Send>(await front.ReceiveAsync());
                    var type = Envelope(packet).Type;
                    if (type is MachoMessage.CallRsp or MachoMessage.ErrorResponse)
                        return (packet, notices);
                    notices.Add(packet);
                }
                throw new Xunit.Sdk.XunitException("The module toggle did not return a Macho response.");
            }

            async Task<IReadOnlyList<(string Name, string IdType, PyTuple Args)>> DrainNotificationsAsync()
            {
                var notices = new List<(string Name, string IdType, PyTuple Args)>();
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                while (true)
                {
                    try
                    {
                        var packet = await front.ReceiveAsync(timeout.Token);
                        if (packet is Send send && Envelope(send).Type == MachoMessage.Notification)
                            notices.Add(DecodeClientNotification(send));
                    }
                    catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                    {
                        return notices;
                    }
                }
            }

            var oid = await BindAsync(1);
            var wrongOwner = await ToggleAsync(2, oid, targetModuleId: wrongOwnerModuleId);
            Assert.Equal(MachoMessage.ErrorResponse, Envelope(wrongOwner.Response).Type);
            Assert.Empty(wrongOwner.Notices);
            // A pilot docked in the structure switches the modules of its own ship: the structure has no say in it.
            var shipGun = await ToggleAsync(900, oid, targetModuleId: shipGunId, shipId: personalShipId);
            Assert.Equal(MachoMessage.CallRsp, Envelope(shipGun.Response).Type);
            Assert.Equal(ItemState.Online, (await modules.StatesAsync([shipGunId]))[shipGunId]);
            shipGun = await ToggleAsync(901, oid, online: false, targetModuleId: shipGunId, shipId: personalShipId);
            Assert.Equal(MachoMessage.CallRsp, Envelope(shipGun.Response).Type);
            Assert.Equal(ItemState.Offline, (await modules.StatesAsync([shipGunId]))[shipGunId]);
            Assert.Null(await authority.ToggleAsync(client!, personalShipId, personalShipId, moduleId, true, default));
            var refused = await ToggleAsync(3, oid);
            Assert.Equal(MachoMessage.ErrorResponse, Envelope(refused.Response).Type);
            Assert.Empty(refused.Notices);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Equal(2_159, await bay.QuantityAsync(connection, transaction, ServiceToggleStructure, default));
                Assert.Equal(ItemState.Offline, await modules.StateAsync(connection, transaction, moduleId));
                Assert.False((await structures.ServicesAsync(connection, transaction, ServiceToggleStructure)).ContainsKey(StructureServiceIds.Market));
                Assert.Null(await structures.ServiceModuleFuelCycleAsync(connection, transaction, ServiceToggleStructure, moduleId));
                await using var count = new NpgsqlCommand($"SELECT count(*) FROM {eventSchema}.outbox", connection, transaction);
                Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
                await transaction.CommitAsync();
            }

            client!.Set("shipid", InventoryWire.Id(personalShipId));
            uint inventoryCallId = 40;
            async Task<(PyValue Result, IReadOnlyList<string> Notices)> InventoryCall(PyValue packet, Action<Send>? observeNotice = null)
            {
                await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(packet)));
                var notices = new List<string>();
                while (true)
                {
                    var reply = Assert.IsType<Send>(await front.ReceiveAsync());
                    if (Envelope(reply).Type == MachoMessage.Notification)
                    {
                        observeNotice?.Invoke(reply);
                        notices.Add(DecodeClientNotification(reply).Name);
                        continue;
                    }
                    Assert.Equal(MachoMessage.CallRsp, Envelope(reply).Type);
                    return (Result(MarshalCodec.Decode(reply.Payload)) ?? PyNone.Instance, notices);
                }
            }
            string InventoryOid(PyValue value)
            {
                var bound = Assert.IsType<PySubStruct>(value);
                var tuple = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(bound.Value).Decoded);
                return System.Text.Encoding.UTF8.GetString(Assert.IsType<PyBytes>(tuple.Items[0]).Value.Span);
            }
            async Task<PyDict> ReadStructureDogmaAsync()
            {
                var prime = Assert.IsType<PyTuple>((await InventoryCall(Packets.CallWithKwargs(
                    open, ++inventoryCallId, "dogmaIM", "MachoBindObject",
                    Py.Tuple(Py.Tuple(new PyInt(ServiceToggleSystem), new PyInt(5)),
                        Py.Tuple(new PyStr("GetAllInfo"), Py.Tuple(PyBool.False, PyBool.False, PyBool.True), PyNone.Instance)),
                    MachoVersion()))).Result);
                var fields = Assert.IsType<PyDict>(Assert.IsType<PyObject>(prime.Items[1]).Args).Entries;
                return Assert.IsType<PyDict>(Assert.Single(fields,
                    field => JsSemantics.StringValue(field.Key) == "structureInfo").Value);
            }

            var structureInfo = await ReadStructureDogmaAsync();
            Assert.Contains(structureInfo.Entries, entry => entry.Key == InventoryWire.Id(ServiceToggleStructure));
            Assert.Contains(structureInfo.Entries, entry => entry.Key == InventoryWire.Id(moduleId));
            Assert.DoesNotContain(structureInfo.Entries, entry => entry.Key == InventoryWire.Id(wrongOwnerModuleId));
            var manager = Assert.IsType<PyTuple>((await InventoryCall(Packets.CallWithKwargs(
                open, ++inventoryCallId, "invbroker", "MachoBindObject",
                Py.Tuple(Py.Tuple(new PyInt(ServiceToggleSystem), new PyInt(5)), PyNone.Instance), MachoVersion()))).Result);
            async Task<PyValue> OpenInventory(long id) => (await InventoryCall(Packets.BoundCall(
                open, ++inventoryCallId, InventoryOid(manager.Items[0]), "GetInventoryFromId",
                Py.Tuple(InventoryWire.Id(id), new PyInt(0)), MachoVersion()))).Result;
            var structureOid = InventoryOid(await OpenInventory(ServiceToggleStructure));
            var shipInventory = InventoryOid(await OpenInventory(personalShipId));
            var listed = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, structureOid, "List",
                Py.Tuple(new PyInt(StructureFuelBayFlag)), MachoVersion()));
            Assert.Single(Assert.IsType<PyList>(listed.Result).Items);
            var coreRoom = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, structureOid, "List",
                Py.Tuple(new PyInt(ItemFlags.StructureDeed)), MachoVersion()));
            Assert.Single(Assert.IsType<PyList>(coreRoom.Result).Items);

            PyDict MoveKwargs(int flag, int quantity) => new([
                .. MachoVersion().Entries,
                new(new PyStr("flag"), new PyInt(flag)),
                new(new PyStr("qty"), new PyInt(quantity)),
            ]);
            client.Set("corpid", InventoryWire.Id(ServiceToggleCorporation + 1));
            var hidden = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, structureOid, "List",
                Py.Tuple(new PyInt(StructureFuelBayFlag)), MachoVersion()));
            Assert.Empty(Assert.IsType<PyObjectEx>(hidden.Result).List);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                open, ++inventoryCallId, structureOid, "Add",
                Py.Tuple(InventoryWire.Id(fuelToMove), InventoryWire.Id(personalShipId)), MoveKwargs(StructureFuelBayFlag, 3)))));
            var refusedDeposit = Assert.IsType<Send>(await front.ReceiveAsync());
            Assert.Equal(MachoMessage.ErrorResponse, Envelope(refusedDeposit).Type);
            Assert.Contains("CrpAccessDenied", System.Text.Encoding.UTF8.GetString(refusedDeposit.Payload.Span));
            Assert.Equal(personalShipId, (await items.GetAsync(fuelToMove))?.LocationId);
            client.Set("corpid", InventoryWire.Id(ServiceToggleCorporation));

            var ammoDeposit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, structureOid, "MultiAdd",
                Py.Tuple(new PyList([InventoryWire.Id(ammoToMove)]), InventoryWire.Id(ServiceToggleStructure)),
                MoveKwargs(CharacterShips.CargoFlag, 10)));
            Assert.Equal(PyBool.True, ammoDeposit.Result);
            Assert.Contains("OnItemChange", ammoDeposit.Notices);
            var ammoBay = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, structureOid, "List",
                Py.Tuple(new PyInt(CharacterShips.CargoFlag)), MachoVersion()));
            Assert.Single(Assert.IsType<PyList>(ammoBay.Result).Items);
            var ammoWithdrawal = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, structureOid, "Add",
                Py.Tuple(InventoryWire.Id(ammoToMove), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(ItemFlags.Hangar, 10)));
            Assert.Equal(InventoryWire.Id(ammoToMove), ammoWithdrawal.Result);
            var restoredAmmo = Assert.IsType<Item>(await items.GetAsync(ammoToMove));
            Assert.Equal((characterId, ItemFlags.Hangar), (restoredAmmo.OwnerId, restoredAmmo.Flag));

            var deposit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, structureOid, "Add",
                Py.Tuple(InventoryWire.Id(fuelToMove), InventoryWire.Id(personalShipId)), MoveKwargs(StructureFuelBayFlag, 3)));
            Assert.Equal(InventoryWire.Id(fuelToMove), deposit.Result);
            Assert.Contains("OnItemChange", deposit.Notices);
            var depositedFuel = Assert.IsType<Item>(await items.GetAsync(fuelToMove));
            Assert.Equal((ServiceToggleCorporation, ServiceToggleStructure, StructureFuelBayFlag, 3L),
                (depositedFuel.OwnerId, depositedFuel.LocationId, depositedFuel.Flag, depositedFuel.Quantity));

            var withdrawal = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, shipInventory, "MultiAdd",
                Py.Tuple(new PyList([InventoryWire.Id(fuelToMove)]), InventoryWire.Id(ServiceToggleStructure)),
                MoveKwargs(CharacterShips.CargoFlag, 2)));
            Assert.Equal(PyBool.True, withdrawal.Result);
            Assert.Contains("OnItemChange", withdrawal.Notices);
            var returned = Assert.Single(await items.InContainerAsync(personalShipId), item => item.TypeId == HydrogenFuelBlock);
            Assert.Equal((characterId, CharacterShips.CargoFlag, 2L), (returned.OwnerId, returned.Flag, returned.Quantity));
            var noticesFromFit = new List<Send>();
            var dragged = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, shipInventory, "Add",
                Py.Tuple(InventoryWire.Id(rigsToFit), InventoryWire.Id(ServiceToggleStructure)),
                MoveKwargs(Slots.RigFirst, 1)), noticesFromFit.Add);
            var fittedRig = Assert.Single(await items.InLocationAsync(ServiceToggleStructure, ServiceToggleCorporation),
                item => item.TypeId == rigType);
            Assert.Equal(InventoryWire.Id(fittedRig.Id), dragged.Result);
            Assert.Equal(Slots.RigFirst, fittedRig.Flag);
            var movedRigNotice = Assert.Single(noticesFromFit.Select(DecodeClientNotification), notice => notice.Name == "OnItemsChanged");
            Assert.Equal("charid", movedRigNotice.IdType);
            var movedRig = Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyList>(movedRigNotice.Args.Items[0]).Items));
            Assert.Equal(InventoryWire.Id(fittedRig.Id), movedRig.Values[0]);
            Assert.Equal(InventoryWire.Id(ServiceToggleStructure), movedRig.Values[3]);
            Assert.Equal(new PyInt(Slots.RigFirst), movedRig.Values[4]);

            var reopened = InventoryOid(await OpenInventory(ServiceToggleStructure));
            var rigList = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, reopened, "List",
                Py.Tuple(new PyInt(Slots.RigFirst)), MachoVersion()));
            var rigRow = Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyList>(rigList.Result).Items));
            Assert.Equal(InventoryWire.Id(fittedRig.Id), rigRow.Values[0]);
            Assert.Contains((await ReadStructureDogmaAsync()).Entries, entry => entry.Key == InventoryWire.Id(fittedRig.Id));

            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.BoundCall(
                open, ++inventoryCallId, shipInventory, "Add",
                Py.Tuple(InventoryWire.Id(oversizedRig), InventoryWire.Id(ServiceToggleStructure)),
                MoveKwargs(Slots.RigFirst + 1, 1)))));
            var refusedRig = Assert.IsType<Send>(await front.ReceiveAsync());
            Assert.Equal(MachoMessage.ErrorResponse, Envelope(refusedRig).Type);
            var untouchedRig = Assert.IsType<Item>(await items.GetAsync(oversizedRig));
            Assert.Equal((characterId, ServiceToggleStructure, ItemFlags.Hangar),
                (untouchedRig.OwnerId, untouchedRig.LocationId, untouchedRig.Flag));

            client.Set("shipid", InventoryWire.Id(ServiceToggleStructure));

            var lease = await control.ControlLeaseGenerationAsync(client, ServiceToggleStructure, CancellationToken.None);
            Assert.NotNull(lease);
            await space.SetStructureObserverAsync(client, ServiceToggleSystem, ServiceToggleStructure, characterId, true,
                controlLeaseGeneration: lease.Value);
            var controlledOid = InventoryOid(await OpenInventory(ServiceToggleStructure));
            long processor;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                processor = await items.CreateAsync(connection, transaction,
                    new NewItem(35_963, ServiceToggleCorporation, ServiceToggleStructure, Slots.LowFirst, 1, true));
                await transaction.CommitAsync();
            }
            var onlineProcessor = await ToggleAsync(++inventoryCallId, oid, targetModuleId: processor);
            Assert.Equal(MachoMessage.CallRsp, Envelope(onlineProcessor.Response).Type);
            Assert.Contains(onlineProcessor.Notices, packet => DecodeClientNotification(packet).Name == "OnMultiEvent");
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Equal(ItemState.Online, await modules.StateAsync(connection, transaction, processor));
                Assert.Null(await structures.ServiceModuleFuelCycleAsync(connection, null, ServiceToggleStructure, processor));
            }
            var offlineProcessor = await ToggleAsync(++inventoryCallId, oid, online: false, targetModuleId: processor);
            Assert.Equal(MachoMessage.CallRsp, Envelope(offlineProcessor.Response).Type);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
                Assert.Equal(ItemState.Offline, await modules.StateAsync(connection, transaction, processor));

            await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "DestroyFitting",
                Py.Tuple(InventoryWire.Id(processor)), MachoVersion()));
            Assert.NotNull(await items.GetAsync(processor));
            var destroyedRig = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "DestroyFitting",
                Py.Tuple(InventoryWire.Id(fittedRig.Id)), MachoVersion()));
            Assert.Contains("OnItemsChanged", destroyedRig.Notices);
            Assert.Null(await items.GetAsync(fittedRig.Id));

            var bulkRigFit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "MultiAdd",
                Py.Tuple(new PyList([InventoryWire.Id(rigsToFit)]), InventoryWire.Id(ServiceToggleStructure)),
                MoveKwargs(0, 1)));
            Assert.Equal(PyBool.True, bulkRigFit.Result);
            var bulkRig = Assert.Single(await items.InLocationAsync(ServiceToggleStructure, ServiceToggleCorporation),
                item => item.TypeId == rigType);
            Assert.Contains((await ReadStructureDogmaAsync()).Entries, entry => entry.Key == InventoryWire.Id(bulkRig.Id));
            await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "DestroyFitting",
                Py.Tuple(InventoryWire.Id(bulkRig.Id)), MachoVersion()));
            Assert.Null(await items.GetAsync(bulkRig.Id));

            var autoRigFit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "Add",
                Py.Tuple(InventoryWire.Id(rigsToFit), InventoryWire.Id(ServiceToggleStructure)), MachoVersion()));
            var autoRig = Assert.Single(await items.InLocationAsync(ServiceToggleStructure, ServiceToggleCorporation),
                item => item.TypeId == rigType);
            Assert.Equal(InventoryWire.Id(autoRig.Id), autoRigFit.Result);
            Assert.Equal(Slots.RigFirst, autoRig.Flag);
            await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "DestroyFitting",
                Py.Tuple(InventoryWire.Id(autoRig.Id)), MachoVersion()));

            var controlledWithdrawal = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId,
                controlledOid, "Add", Py.Tuple(InventoryWire.Id(fuelToMove), InventoryWire.Id(ServiceToggleStructure)),
                MoveKwargs(ItemFlags.Hangar, 1)));
            Assert.Equal(InventoryWire.Id(fuelToMove), controlledWithdrawal.Result);
            Assert.Equal(characterId, Assert.IsType<Item>(await items.GetAsync(fuelToMove)).OwnerId);
            var controlledDeposit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId,
                controlledOid, "Add", Py.Tuple(InventoryWire.Id(fuelToMove), InventoryWire.Id(ServiceToggleStructure)),
                MoveKwargs(StructureFuelBayFlag, 1)));
            Assert.Equal(InventoryWire.Id(fuelToMove), controlledDeposit.Result);
            Assert.Contains("OnItemChange", controlledDeposit.Notices);
            Assert.Equal(ServiceToggleCorporation, Assert.IsType<Item>(await items.GetAsync(fuelToMove)).OwnerId);

            var personalHangar = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "List",
                Py.Tuple(new PyInt(ItemFlags.Hangar)), MachoVersion()));
            Assert.Contains(Assert.IsType<PyList>(personalHangar.Result).Items,
                row => Assert.IsType<PyPackedRow>(row).Values[0] switch
                {
                    PyInt value => value.Value == moduleToFit,
                    PyLong value => value.Value == moduleToFit,
                    _ => false,
                });
            var fit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "MultiAdd",
                Py.Tuple(new PyList([InventoryWire.Id(moduleToFit)]), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(0, 1)));
            Assert.Equal(PyBool.True, fit.Result);
            // The fitted unit and the quantity change on the remaining hangar stack are separate notifications.
            Assert.Equal(["OnItemsChanged", "OnItemChange"], fit.Notices);
            var fitted = Assert.Single(await items.InLocationAsync(ServiceToggleStructure, ServiceToggleCorporation),
                item => item.TypeId == moduleToFitType);
            Assert.NotEqual(moduleToFit, fitted.Id);
            Assert.Equal((ServiceToggleCorporation, ServiceToggleStructure, 1L, true),
                (fitted.OwnerId, fitted.LocationId, fitted.Quantity, fitted.Singleton));
            Assert.Equal(SlotFamily.Service, Slots.FamilyOfFlag(fitted.Flag));
            Assert.Equal(1L, Assert.IsType<Item>(await items.GetAsync(moduleToFit)).Quantity);
            var unfit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(ItemFlags.Hangar, 1)));
            Assert.Equal(InventoryWire.Id(fitted.Id), unfit.Result);
            Assert.Equal(["OnMultiEvent", "OnItemsChanged"], unfit.Notices);
            var unfitted = Assert.IsType<Item>(await items.GetAsync(fitted.Id));
            Assert.Equal((characterId, ServiceToggleStructure, ItemFlags.Hangar),
                (unfitted.OwnerId, unfitted.LocationId, unfitted.Flag));
            var wrongOwnerFitting = Assert.IsType<Item>(await items.GetAsync(wrongOwnerModuleId));
            Assert.Equal(ServiceToggleCorporation + 1, wrongOwnerFitting.OwnerId);
            Assert.Equal(StructureServiceIds.ServiceSlotFirst + 1, wrongOwnerFitting.Flag);

            var explicitFit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(fitted.Flag, 1)));
            Assert.Equal(InventoryWire.Id(fitted.Id), explicitFit.Result);
            Assert.Equal(["OnItemsChanged"], explicitFit.Notices);
            var explicitUnfit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(ItemFlags.Hangar, 1)));
            Assert.Equal(InventoryWire.Id(fitted.Id), explicitUnfit.Result);
            Assert.Equal(["OnMultiEvent", "OnItemsChanged"], explicitUnfit.Notices);
            var automaticFit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)),
                new PyDict([.. MachoVersion().Entries, new(new PyStr("flag"), PyNone.Instance), new(new PyStr("qty"), new PyInt(1))])));
            Assert.Equal(InventoryWire.Id(fitted.Id), automaticFit.Result);
            Assert.Equal(["OnItemsChanged"], automaticFit.Notices);
            Assert.Equal(fitted.Flag, Assert.IsType<Item>(await items.GetAsync(fitted.Id)).Flag);
            var automaticUnfit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(ItemFlags.Hangar, 1)));
            Assert.Equal(InventoryWire.Id(fitted.Id), automaticUnfit.Result);
            Assert.Equal(["OnMultiEvent", "OnItemsChanged"], automaticUnfit.Notices);

            var online = await ToggleAsync(4, oid);
            Assert.Equal(MachoMessage.CallRsp, Envelope(online.Response).Type);
            Assert.IsType<PyNone>(Result(MarshalCodec.Decode(online.Response.Payload)));
            Assert.Equal(new[] { MachoMessage.Notification }, online.Notices.Select(packet => Envelope(packet).Type));
            var dogmaNotification = DecodeClientNotification(online.Notices.Single());
            Assert.Equal("OnMultiEvent", dogmaNotification.Name);
            Assert.Equal("clientID", dogmaNotification.IdType);
            var dogmaEvents = Assert.IsType<PyList>(dogmaNotification.Args.Items[0]).Items;
            Assert.Equal(new[] { "OnModuleAttributeChange", "OnGodmaShipEffect" }, dogmaEvents.Select(value =>
            {
                var eventAndTime = Assert.IsType<PyTuple>(value);
                var dogmaEvent = Assert.IsType<PyTuple>(eventAndTime.Items[0]);
                return JsSemantics.StringValue(dogmaEvent.Items[0]);
            }));
            var duplicateOnline = await ToggleAsync(5, oid);
            Assert.Equal(MachoMessage.CallRsp, Envelope(duplicateOnline.Response).Type);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Equal(0, await bay.QuantityAsync(connection, transaction, ServiceToggleStructure, default));
                Assert.Equal(ItemState.Online, await modules.StateAsync(connection, transaction, moduleId));
                Assert.Equal(ServiceState.Online,
                    (await structures.ServicesAsync(connection, transaction, ServiceToggleStructure))[StructureServiceIds.Market]);
                var cycle = Assert.IsType<StructureServiceModuleFuelCycle>(
                    await structures.ServiceModuleFuelCycleAsync(connection, transaction, ServiceToggleStructure, moduleId));
                Assert.Equal(FixedNowMs + StructureFuel.HourMs, cycle.NextFuelCycleMs);
                await using var topics = new NpgsqlCommand($"SELECT topic, id FROM {eventSchema}.outbox WHERE topic IN ($1, $2) ORDER BY id", connection, transaction);
                topics.Parameters.AddWithValue(StructureFuelBayNotifications.Topic);
                topics.Parameters.AddWithValue(StructureTimers.ServiceChangedTopic);
                var observed = new List<(string Topic, long Id)>();
                await using (var reader = await topics.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync())
                        observed.Add((reader.GetString(0), reader.GetInt64(1)));
                }
                Assert.Equal(2, observed.Count);
                Assert.Equal(StructureFuelBayNotifications.Topic, observed[0].Topic);
                Assert.Equal(StructureTimers.ServiceChangedTopic, observed[1].Topic);
                Assert.True(observed[0].Id < observed[1].Id);
                await transaction.CommitAsync();
            }

            await events.PumpAsync();
            var serviceChanged = DecodeClientNotification(Assert.IsType<Send>(await front.ReceiveAsync()));
            // the service also changes the upkeep, which the owning corporation's directory hears first
            while (serviceChanged.Name == "OnCorporationStructuresUpdated")
                serviceChanged = DecodeClientNotification(Assert.IsType<Send>(await front.ReceiveAsync()));
            Assert.Equal("OnStructureServiceChanged", serviceChanged.Name);
            Assert.Equal("clientID", serviceChanged.IdType);
            Assert.Equal(Py.Tuple(new PyLong(ServiceToggleStructure)), serviceChanged.Args);

            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
                open, 6, "structureSettings", "CharacterGetServices",
                Py.Tuple(new PyLong(ServiceToggleStructure)), MachoVersion()))));
            var servicesReply = Assert.IsType<Send>(await front.ReceiveAsync());
            Assert.Equal(MachoMessage.CallRsp, Envelope(servicesReply).Type);
            var onlineServices = Assert.IsType<PyDict>(Result(MarshalCodec.Decode(servicesReply.Payload)));
            Assert.Contains(onlineServices.Entries, entry => entry.Key == new PyInt(StructureServiceIds.Market) && entry.Value == new PyInt(ServiceState.Online));

            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                _ = await items.CreateAsync(connection, transaction,
                    new NewItem(HydrogenFuelBlock, ServiceToggleCorporation, ServiceToggleStructure,
                        StructureFuelBayFlag, 30, false));
                await transaction.CommitAsync();
            }
            nowMs += StructureFuel.HourMs;
            Assert.Equal(1, await scheduler.RunDueAsync());
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Equal(0, await bay.QuantityAsync(connection, transaction, ServiceToggleStructure, default));
                Assert.Equal(ItemState.Online, await modules.StateAsync(connection, transaction, moduleId));
                Assert.Equal(ServiceState.Online,
                    (await structures.ServicesAsync(connection, transaction, ServiceToggleStructure))[StructureServiceIds.Market]);
                var cycle = Assert.IsType<StructureServiceModuleFuelCycle>(
                    await structures.ServiceModuleFuelCycleAsync(connection, transaction, ServiceToggleStructure, moduleId));
                Assert.Equal(FixedNowMs + 2 * StructureFuel.HourMs, cycle.NextFuelCycleMs);
                await transaction.CommitAsync();
            }

            client!.Set("corprole", new PyLong(0));
            var refusedOffline = await ToggleAsync(7, oid, online: false);
            Assert.Equal(MachoMessage.ErrorResponse, Envelope(refusedOffline.Response).Type);
            Assert.Empty(refusedOffline.Notices);
            Assert.Contains("InsufficientRoles", System.Text.Encoding.UTF8.GetString(refusedOffline.Response.Payload.Span));
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Equal(0, await bay.QuantityAsync(connection, transaction, ServiceToggleStructure, default));
                Assert.Equal(ItemState.Online, await modules.StateAsync(connection, transaction, moduleId));
                Assert.Equal(ServiceState.Online,
                    (await structures.ServicesAsync(connection, transaction, ServiceToggleStructure))[StructureServiceIds.Market]);
                await using var count = new NpgsqlCommand(
                    $"SELECT count(*) FROM {eventSchema}.outbox WHERE topic = $1", connection, transaction);
                count.Parameters.AddWithValue(StructureTimers.ServiceChangedTopic);
                Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
                await transaction.CommitAsync();
            }

            client.Set("corprole", new PyLong(StationManagerRole));
            var offline = await ToggleAsync(8, oid, online: false);
            Assert.Equal(MachoMessage.CallRsp, Envelope(offline.Response).Type);
            Assert.Equal(new[] { MachoMessage.Notification }, offline.Notices.Select(packet => Envelope(packet).Type));
            var duplicateOffline = await ToggleAsync(9, oid, online: false);
            Assert.Equal(MachoMessage.CallRsp, Envelope(duplicateOffline.Response).Type);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Equal(0, await bay.QuantityAsync(connection, transaction, ServiceToggleStructure, default));
                Assert.Equal(ItemState.Offline, await modules.StateAsync(connection, transaction, moduleId));
                Assert.Equal(ServiceState.Offline,
                    (await structures.ServicesAsync(connection, transaction, ServiceToggleStructure))[StructureServiceIds.Market]);
                Assert.Null(await structures.ServiceModuleFuelCycleAsync(connection, transaction, ServiceToggleStructure, moduleId));
                await using var count = new NpgsqlCommand(
                    $"SELECT count(*) FROM {eventSchema}.outbox WHERE topic = $1", connection, transaction);
                count.Parameters.AddWithValue(StructureTimers.ServiceChangedTopic);
                Assert.Equal(2L, (long)(await count.ExecuteScalarAsync())!);
                await transaction.CommitAsync();
            }

            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                _ = await items.CreateAsync(connection, transaction,
                    new NewItem(HydrogenFuelBlock, ServiceToggleCorporation, ServiceToggleStructure,
                        StructureFuelBayFlag, 2_160, false));
                await transaction.CommitAsync();
            }
            var concurrentOnline = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => authority.ToggleAsync(
                client!, ServiceToggleStructure, ServiceToggleStructure, moduleId, true, default).AsTask()));
            Assert.All(concurrentOnline, result => Assert.NotNull(result));
            Assert.All(concurrentOnline, result => Assert.Null(result!.Error));
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Equal(0, await bay.QuantityAsync(connection, transaction, ServiceToggleStructure, default));
                Assert.Equal(ItemState.Online, await modules.StateAsync(connection, transaction, moduleId));
                Assert.Equal(ServiceState.Online,
                    (await structures.ServicesAsync(connection, transaction, ServiceToggleStructure))[StructureServiceIds.Market]);
                Assert.NotNull(await structures.ServiceModuleFuelCycleAsync(connection, transaction, ServiceToggleStructure, moduleId));
                await using var count = new NpgsqlCommand(
                    $"SELECT count(*) FROM {eventSchema}.outbox WHERE topic = $1", connection, transaction);
                count.Parameters.AddWithValue(StructureTimers.ServiceChangedTopic);
                Assert.Equal(3L, (long)(await count.ExecuteScalarAsync())!);
                await transaction.CommitAsync();
            }

            await events.PumpAsync();
            _ = await DrainNotificationsAsync();
            nowMs += StructureFuel.HourMs;
            Assert.Equal(1, await scheduler.RunDueAsync());
            await events.PumpAsync();
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Equal(ItemState.Offline, await modules.StateAsync(connection, transaction, moduleId));
                Assert.Equal(ServiceState.Offline,
                    (await structures.ServicesAsync(connection, transaction, ServiceToggleStructure))[StructureServiceIds.Market]);
                Assert.Null(await structures.ServiceModuleFuelCycleAsync(connection, transaction, ServiceToggleStructure, moduleId));
                var structure = Assert.IsType<StructureRecord>(await structures.GetAsync(connection, transaction, ServiceToggleStructure, false));
                Assert.Equal(UpkeepState.LowPower, structure.Snapshot.Upkeep);
                await transaction.CommitAsync();
            }
            var fuelOutNotices = await DrainNotificationsAsync();
            var moduleOfflineNotice = Assert.Single(fuelOutNotices, notice => notice.Name == "OnMultiEvent");
            Assert.Equal("clientID", moduleOfflineNotice.IdType);
            var offlineEvents = Assert.IsType<PyList>(moduleOfflineNotice.Args.Items[0]).Items;
            Assert.Equal(new[] { "OnModuleAttributeChange", "OnGodmaShipEffect" }, offlineEvents.Select(value =>
            {
                var eventAndTime = Assert.IsType<PyTuple>(value);
                var dogmaEvent = Assert.IsType<PyTuple>(eventAndTime.Items[0]);
                return JsSemantics.StringValue(dogmaEvent.Items[0]);
            }));
            var attributeEvent = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(offlineEvents[0]).Items[0]);
            Assert.Equal(new PyInt(2), attributeEvent.Items[3]);
            Assert.Equal(new PyInt(0), attributeEvent.Items[5]);
            Assert.Equal(new PyInt(1), attributeEvent.Items[6]);
            var effectEvent = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(offlineEvents[1]).Items[0]);
            Assert.Equal(new PyInt(16), effectEvent.Items[2]);
            Assert.Equal(new PyInt(0), effectEvent.Items[4]);

            // Exercise the docked refusal after fuel-out, when the market module's retry fuel is gone.
            client.Set("shipid", InventoryWire.Id(personalShipId));
            var dockedStructureOid = InventoryOid(await OpenInventory(ServiceToggleStructure));
            var refit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, dockedStructureOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(fitted.Flag, 1)));
            Assert.Equal(InventoryWire.Id(fitted.Id), refit.Result);
            Assert.Equal(["OnItemsChanged"], refit.Notices);
            Assert.Equal((ServiceToggleCorporation, fitted.Flag),
                ((await items.GetAsync(fitted.Id))!.OwnerId, (await items.GetAsync(fitted.Id))!.Flag));
            var dockedToggle = await ToggleAsync(++inventoryCallId, oid, targetModuleId: fitted.Id);
            Assert.Equal(MachoMessage.ErrorResponse, Envelope(dockedToggle.Response).Type);
            Assert.Empty(dockedToggle.Notices);
            Assert.Contains("not enough fuel", System.Text.Encoding.UTF8.GetString(dockedToggle.Response.Payload.Span));
            var dockedUnfit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, dockedStructureOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(ItemFlags.Hangar, 1)));
            Assert.Equal(InventoryWire.Id(fitted.Id), dockedUnfit.Result);
            Assert.Equal(["OnMultiEvent", "OnItemsChanged"], dockedUnfit.Notices);
            Assert.Equal(characterId, Assert.IsType<Item>(await items.GetAsync(fitted.Id)).OwnerId);

            var reprocessingRule = Assert.IsType<StructureServiceModuleFuelRule>(
                serviceFuelRules.RuleOfModule(moduleToFitType, ServiceToggleAstrahus));
            var startupFuel = (long)Math.Ceiling(reprocessingRule.FuelToOnline);
            Assert.True(startupFuel > 0);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                _ = await items.CreateAsync(connection, transaction,
                    new NewItem(HydrogenFuelBlock, ServiceToggleCorporation, ServiceToggleStructure,
                        StructureFuelBayFlag, startupFuel + 1, false));
                await transaction.CommitAsync();
            }
            var dockedAutoFit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, dockedStructureOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(0, 1)));
            Assert.Equal(InventoryWire.Id(fitted.Id), dockedAutoFit.Result);
            Assert.Equal(fitted.Flag, Assert.IsType<Item>(await items.GetAsync(fitted.Id)).Flag);
            var dockedAutoUnfit = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, dockedStructureOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(ItemFlags.Hangar, 1)));
            Assert.Equal(InventoryWire.Id(fitted.Id), dockedAutoUnfit.Result);

            // TryFit binds the active ship's inventory, which still names the personal ship while docked.
            var activeShipOid = InventoryOid(await OpenInventory(personalShipId));
            var fittedWhileDocked = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, activeShipOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(fitted.Flag, 1)));
            Assert.Equal(InventoryWire.Id(fitted.Id), fittedWhileDocked.Result);
            Assert.Equal(["OnItemsChanged"], fittedWhileDocked.Notices);
            var dockedDogmaOid = await BindAsync(++inventoryCallId);
            var onlineWhileDocked = await ToggleAsync(++inventoryCallId, dockedDogmaOid, targetModuleId: fitted.Id);
            Assert.Equal(MachoMessage.CallRsp, Envelope(onlineWhileDocked.Response).Type);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Equal(ItemState.Online, await modules.StateAsync(connection, transaction, fitted.Id));
                Assert.Equal(ServiceState.Online,
                    (await structures.ServicesAsync(connection, transaction, ServiceToggleStructure))[StructureServiceIds.Reprocessing]);
                Assert.Equal(1L, await bay.QuantityAsync(connection, transaction, ServiceToggleStructure, default));
                Assert.NotNull(await structures.ServiceModuleFuelCycleAsync(connection, transaction, ServiceToggleStructure, fitted.Id));
                await transaction.CommitAsync();
            }

            client.Set("shipid", InventoryWire.Id(ServiceToggleStructure));
            var removal = await InventoryCall(Packets.BoundCall(open, ++inventoryCallId, controlledOid, "Add",
                Py.Tuple(InventoryWire.Id(fitted.Id), InventoryWire.Id(ServiceToggleStructure)), MoveKwargs(ItemFlags.Hangar, 1)));
            Assert.Equal(InventoryWire.Id(fitted.Id), removal.Result);
            Assert.Equal(["OnMultiEvent", "OnItemsChanged"], removal.Notices);
            Assert.Equal(characterId, Assert.IsType<Item>(await items.GetAsync(fitted.Id)).OwnerId);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.Equal(ItemState.Offline, await modules.StateAsync(connection, transaction, fitted.Id));
                Assert.Equal(ServiceState.Offline,
                    (await structures.ServicesAsync(connection, transaction, ServiceToggleStructure))[StructureServiceIds.Reprocessing]);
                Assert.Null(await structures.ServiceModuleFuelCycleAsync(connection, transaction, ServiceToggleStructure, fitted.Id));
                Assert.Equal(1L, await bay.QuantityAsync(connection, transaction, ServiceToggleStructure, default));
            }
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            foreach (var schema in schemas)
                await using (var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE", connection))
                    await command.ExecuteNonQueryAsync();
        }
    }
}
