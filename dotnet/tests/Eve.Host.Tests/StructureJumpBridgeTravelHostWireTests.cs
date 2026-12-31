using System.Reflection;
using Eve.Characters;
using Eve.Data;
using Eve.Dogma;
using Eve.Host;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Space;
using Eve.Services.Wallet;
using Eve.Space;
using Eve.Structures;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using System.Text.Json.Nodes;
using Xunit;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    private const long JumpBridgeSource = 1_204_300_001_001;
    private const long JumpBridgeDestination = 1_204_300_001_002;
    private const long JumpBridgeProfile = 604_300_001;
    private const long JumpBridgeAlliance = 99_430_001;

    public class JumpBridgeSimulation : DispatchProxy
    {
        private Action<SimMessage>? _received;
        private readonly Dictionary<long, (int SystemId, double[] Position, double Radius)> _positions = [];
        private readonly HashSet<ulong> _structureJumpAccepted = [];
        public List<(ulong SessionId, byte Command, double[] Args)> Commands { get; } = [];
        public int DestinationSystemId { get; set; }
        public long DestinationStructureId { get; set; }
        public string? StructureJumpRefusal { get; set; }

        public void SetPosition(long itemId, int systemId, double radius, params double[] position) =>
            _positions[itemId] = (systemId, position, radius);

        public void Deliver(SimMessage message)
        {
            if (message is SimJumped jumped)
                _structureJumpAccepted.Remove(jumped.SessionId);
            else if (message is SimRefused { Command: SimCommands.StructureJump, Reason: "DESTINATION_UNAVAILABLE" } refused)
                _structureJumpAccepted.Remove(refused.SessionId);
            _received?.Invoke(message);
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(method);
            if (method.Name == "get_IsConnected") return true;
            if (method.Name == "add_Received") { _received += (Action<SimMessage>)args![0]!; return null; }
            if (method.Name == "remove_Received") { _received -= (Action<SimMessage>)args![0]!; return null; }
            if (method.Name.StartsWith("add_") || method.Name.StartsWith("remove_")) return null;
            if (method.Name == nameof(ISimulation.CommandAsync) && args is [ulong sessionId, byte command, double[] values, CancellationToken])
            {
                Commands.Add((sessionId, command, values));
                if (command == SimCommands.PositionOf && values.Length > 0 && _positions.TryGetValue((long)values[0], out var pose))
                {
                    return Task.FromResult(new CommandReply(true, 0, null)
                    {
                        Position = pose.Position,
                        Radius = pose.Radius,
                    });
                }
                if (command == SimCommands.StructureJump)
                {
                    if (StructureJumpRefusal is { } refusal)
                        return Task.FromResult(new CommandReply(false, 0, refusal));
                    if (!_structureJumpAccepted.Add(sessionId))
                        return Task.FromResult(new CommandReply(false, 0, "STARGATE_JUMP_IN_PROGRESS"));
                    return Task.FromResult(new CommandReply(true, 0, null, null,
                        DestinationSystemId, DestinationStructureId));
                }
                return Task.FromResult(new CommandReply(true, 0, null));
            }
            if (method.Name == nameof(ISimulation.BindAsync))
                return Task.FromResult(new CommandReply(true, 0, null));
            if (method.Name == nameof(ISimulation.TrySetSlimFieldAsync)) return Task.FromResult(true);
            if (method.ReturnType == typeof(Task<string>)) return Task.FromResult<string?>(null);
            if (method.ReturnType == typeof(Task)) return Task.CompletedTask;
            if (method.ReturnType == typeof(void)) return null;
            return method.ReturnType.IsValueType ? Activator.CreateInstance(method.ReturnType) : null;
        }
    }

    private sealed class JumpBridgeFixture : IAsyncDisposable
    {
        private readonly string _structureSchema;
        private readonly string _walletSchema;
        private readonly DogmaStatic _dogma;
        private readonly SolarSystemCatalog _systems;
        private readonly JumpBridgeSimulation _simulation;
        private readonly PersistenceStructureDirectoryReadModel _directory;
        private readonly StructureStore _structures;
        private readonly WalletTransactions _wallets;
        private readonly long _fuelItemId;
        private readonly long _fuelQuantity;
        private readonly long _characterId;
        private readonly long _characterCorporationId;
        private readonly long _shipId;
        private readonly int _shipTypeId;
        private readonly int _originSystemId;
        private readonly int _destinationSystemId;
        private readonly ClientSession?[] _sessions = new ClientSession?[2];
        private int _nextSession;
        private readonly WalletAnnouncer _announcer;

        private JumpBridgeFixture(
            AbyssalHostFlowTests.Rig rig,
            string structureSchema,
            string walletSchema,
            DogmaStatic dogma,
            SolarSystemCatalog systems,
            JumpBridgeSimulation simulation,
            PersistenceStructureDirectoryReadModel directory,
            StructureStore structures,
            WalletTransactions wallets,
            long fuelItemId,
            long fuelQuantity,
            long characterId,
            long characterCorporationId,
            long shipId,
            int shipTypeId,
            int originSystemId,
            int destinationSystemId)
        {
            Rig = rig;
            _structureSchema = structureSchema;
            _walletSchema = walletSchema;
            _dogma = dogma;
            _systems = systems;
            _simulation = simulation;
            _directory = directory;
            _structures = structures;
            _wallets = wallets;
            _fuelItemId = fuelItemId;
            _fuelQuantity = fuelQuantity;
            _characterId = characterId;
            _characterCorporationId = characterCorporationId;
            _shipId = shipId;
            _shipTypeId = shipTypeId;
            _originSystemId = originSystemId;
            _destinationSystemId = destinationSystemId;
            _announcer = new WalletAnnouncer(wallets, rig.Sessions);
        }

        public AbyssalHostFlowTests.Rig Rig { get; }
        public long CharacterId => _characterId;
        public long CharacterCorporationId => _characterCorporationId;
        public long ShipId => _shipId;
        public ClientSession Session(int index) => _sessions[index] ?? throw new InvalidOperationException("Host session is not open");
        public long FuelItemId => _fuelItemId;
        public long FuelQuantity => _fuelQuantity;
        public int OriginSystemId => _originSystemId;
        public int DestinationSystemId => _destinationSystemId;
        public SolarSystemCatalog Systems => _systems;
        public JumpBridgeSimulation Simulation => _simulation;
        public WalletTransactions Wallets => _wallets;
        public PersistenceStructureDirectoryReadModel Directory => _directory;
        public StructureStore Structures => _structures;
        public Action<long> SetSovereignAlliance { get; private set; } = _ => { };

        public static async Task<JumpBridgeFixture> CreateAsync(
            long fuelQuantity = 1_000_000,
            decimal rate = 0.025m,
            decimal characterBalance = 100_000m,
            int? shipTypeId = null)
        {
            var simulationContract = DispatchProxy.Create<ISimulation, JumpBridgeSimulation>();
            var simulation = (JumpBridgeSimulation)(object)simulationContract;
            var rig = await AbyssalHostFlowTests.Rig.Create(simulationContract);
            var run = await rig.CreateRun(enter: false, shipTypeId: shipTypeId);
            var character = await rig.Characters.GetAsync(run.Data.CreatorCharacterId) ?? throw new InvalidOperationException("test character was not created");
            var shipId = character.ShipId ?? throw new InvalidOperationException("test ship was not created");
            var ship = await rig.Items.GetAsync(shipId) ?? throw new InvalidOperationException("test ship item was not created");
            var structureSchema = "jb_travel_s_" + Guid.NewGuid().ToString("N")[..12];
            var walletSchema = "jb_travel_w_" + Guid.NewGuid().ToString("N")[..12];
            try
            {
                await StructureStore.MigrateAsync(rig.Source, structureSchema);
                await PgWalletStore.MigrateAsync(rig.Source, walletSchema);
                var structures = new StructureStore(rig.Source, structureSchema);
                var wallets = new WalletTransactions(rig.Source, walletSchema);
                var walletStore = new PgWalletStore(rig.Source, walletSchema);
                var dogma = await DogmaStatic.LoadAsync(rig.Sde);
                await dogma.EnsureTypesAsync([35_841, 16_273]);
                var systems = await SolarSystemCatalog.LoadAsync(rig.Sde);
                const int origin = 30_000_142;
                var destination = systems.Systems
                    .Select(system => (System: system, Distance: systems.LightYearsBetween(origin, system.Id)))
                    .Where(entry => entry.System.Id != origin && entry.Distance is > 0 and <= 5)
                    .OrderBy(entry => entry.Distance)
                    .FirstOrDefault();
                if (destination.System is null)
                    throw new InvalidOperationException("the pinned SDE has no nearby jump-bridge test system");

                var fuelId = 0L;
                await using (var connection = await rig.Source.OpenConnectionAsync())
                await using (var transaction = await connection.BeginTransactionAsync())
                {
                    foreach (var (id, systemId, name) in new[]
                    {
                        (JumpBridgeSource, origin, "Jump Bridge Test Source"),
                        (JumpBridgeDestination, destination.System.Id, "Jump Bridge Test Destination"),
                    })
                    {
                        await structures.CreateAsync(connection, transaction,
                            new NewStructure(id, 35_841, systemId, 0, 0, 0, 0, character.CorporationId,
                                0, name, "", JumpBridgeProfile,
                                JumpBridgeDestinationId: id == JumpBridgeSource ? destination.System.Id : origin));
                        await structures.SaveAsync(connection, transaction, new StructureSnapshot
                        {
                            StructureId = id,
                            State = StructureState.ShieldVulnerable,
                            Upkeep = UpkeepState.FullPower,
                        });
                        await structures.SetServiceAsync(connection, transaction, id, StructureServiceIds.JumpBridge,
                            ServiceState.Online, 1_790_000_000_000);
                    }
                    fuelId = await rig.Items.CreateAsync(connection, transaction,
                        new NewItem(16_273, character.CorporationId, JumpBridgeSource, 172, fuelQuantity));
                    await walletStore.OpenAsync(connection, transaction, character.Id, characterBalance, 0);
                    await walletStore.OpenAsync(connection, transaction, character.CorporationId, 0m, 0);
                    await wallets.OpenCorporationDivisionsAsync(connection, transaction, character.CorporationId);
                    await transaction.CommitAsync();
                }

                var structuresState = new JsonObject
                {
                    [JumpBridgeSource.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["structureID"] = JumpBridgeSource,
                        ["typeID"] = 35_841,
                        ["solarSystemID"] = origin,
                        ["ownerCorpID"] = character.CorporationId,
                        ["profileID"] = JumpBridgeProfile,
                        ["serviceStates"] = new JsonObject { ["15"] = ServiceState.Online },
                        ["devFlags"] = new JsonObject { ["destinationSolarsystemID"] = destination.System.Id },
                    },
                    [JumpBridgeDestination.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                    {
                        ["structureID"] = JumpBridgeDestination,
                        ["typeID"] = 35_841,
                        ["solarSystemID"] = destination.System.Id,
                        ["ownerCorpID"] = character.CorporationId,
                        ["profileID"] = JumpBridgeProfile,
                        ["serviceStates"] = new JsonObject { ["15"] = ServiceState.Online },
                        ["devFlags"] = new JsonObject { ["destinationSolarsystemID"] = origin },
                    },
                };
                var profiles = new JsonObject
                {
                    ["profilesByID"] = new JsonObject
                    {
                        [JumpBridgeProfile.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
                        {
                            ["corporationID"] = character.CorporationId,
                            ["settingsBySettingID"] = new JsonObject
                            {
                                ["34"] = new JsonArray(new JsonObject { ["groupID"] = 0, ["value"] = rate }),
                            },
                        },
                    },
                };
                var sovereignty = new JsonObject
                {
                    ["systems"] = new JsonObject
                    {
                        [origin.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject { ["allianceID"] = JumpBridgeAlliance },
                    },
                };
                Task<JsonObject> ReadTable(string table, CancellationToken _) => Task.FromResult(table switch
                {
                    "structures" => (JsonObject)structuresState.DeepClone(),
                    "structureProfiles" => (JsonObject)profiles.DeepClone(),
                    "sovereignty" => (JsonObject)sovereignty.DeepClone(),
                    _ => new JsonObject(),
                });
                Task<Eve.Relations.Affiliation> GetAffiliation(long _, CancellationToken __) =>
                    Task.FromResult(new Eve.Relations.Affiliation(character.CorporationId, JumpBridgeAlliance, null));
                var directory = new PersistenceStructureDirectoryReadModel(ReadTable, GetAffiliation);

                var structureTypeRadius = dogma.Type(35_841)?.Attributes.GetValueOrDefault(162) ?? 0;
                simulation.SetPosition(JumpBridgeSource, origin, structureTypeRadius, 0, 0, 0);
                simulation.SetPosition(shipId, origin, 50, 0, 0, 0);
                simulation.DestinationSystemId = destination.System.Id;
                simulation.DestinationStructureId = JumpBridgeDestination;

                var fixture = new JumpBridgeFixture(rig, structureSchema, walletSchema, dogma, systems, simulation,
                    directory, structures, wallets, fuelId, fuelQuantity, character.Id, character.CorporationId,
                    shipId, ship.TypeId, origin, destination.System.Id);
                fixture.SetSovereignAlliance = alliance =>
                    sovereignty["systems"]![origin.ToString(System.Globalization.CultureInfo.InvariantCulture)]!["allianceID"] = alliance;
                return fixture;
            }
            catch
            {
                await using var command = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {structureSchema} CASCADE; DROP SCHEMA IF EXISTS {walletSchema} CASCADE;");
                await command.ExecuteNonQueryAsync();
                await rig.DisposeAsync();
                throw;
            }
        }

        public StructureTravelRpcService CreateProductionService(Eve.Sde.SdeTypeList? restrictions = null, double[]? zones = null,
            int? capital = null) =>
            CharacterServicesComposition.CreateStructureJumpBridgeTravelService(
                Rig.Source, Structures, Rig.Items, _dogma, Directory,
                Rig.Space, _systems, Wallets, Rig.Foundations.Events, () => Rig.Now,
                Rig.Foundations.Scheduler, readShipRestrictions: _ => Task.FromResult(restrictions),
                zoneMultipliers: zones is null ? null : new(() => Task.FromResult<double[]?>(zones)),
                readCapitalSystem: (_, _) => Task.FromResult(capital));

        public Eve.Scheduler.DurableScheduler RecoveryScheduler()
        {
            var scheduler = new Eve.Scheduler.DurableScheduler(Rig.Source, () => Rig.Now, schema: Rig.Schemas[5]);
            _ = CharacterServicesComposition.CreateStructureJumpBridgeTravelService(
                Rig.Source, Structures, Rig.Items, _dogma, Directory, null, _systems, Wallets,
                Rig.Foundations.Events, () => Rig.Now, scheduler);
            return scheduler;
        }

        public void OpenSession(ClientSession session)
        {
            var index = Interlocked.Increment(ref _nextSession) - 1;
            if (index >= _sessions.Length)
                throw new InvalidOperationException("unexpected additional test front");
            _sessions[index] = session;
            session.CharacterId = _characterId;
            session.Set("charid", new PyLong(_characterId));
            session.Set("corpid", new PyLong(_characterCorporationId));
            session.Set("shipid", new PyLong(_shipId));
            session.Set("solarsystemid", new PyInt(_originSystemId));
            session.Set("solarsystemid2", new PyInt(_originSystemId));
            session.Set("locationid", new PyInt(_originSystemId));
            Rig.Sessions.Enter(_characterId, session);
            Rig.Space.EnterPilotForTest(session, _characterId, _shipId, _shipTypeId, _originSystemId);
        }

        public async Task<long> FuelAfterAsync() => (await Rig.Items.GetAsync(_fuelItemId))?.Quantity ?? 0;

        public async Task SetFuelQuantityAsync(long quantity)
        {
            await using var connection = await Rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Rig.Items.SetQuantityAsync(connection, transaction, _fuelItemId, quantity);
            await transaction.CommitAsync();
        }

        public async Task SeedLegacyReservationAsync(decimal fee)
        {
            await using var connection = await Rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Rig.Items.SetQuantityAsync(connection, transaction, _fuelItemId, _fuelQuantity - 50);
            await Wallets.TransferAsync(connection, transaction, new WalletAccount(_characterId),
                new WalletAccount(_characterCorporationId, 1_001), fee, 140, "Legacy bridge charge", Rig.Now,
                "legacy-bridge-charge", $"structure:{JumpBridgeSource}", CancellationToken.None, referenceId: JumpBridgeSource);
            await Rig.Foundations.Scheduler.ScheduleAsync(connection, transaction,
                new Eve.Scheduler.JobSpec(StructureJumpBridgeTravel.RefundJobKind, Rig.Now + SpaceJumpDrive.SpoolGraceMs)
                {
                    Key = "legacy-bridge:refund",
                    Payload = new
                    {
                        StructureId = JumpBridgeSource,
                        CharacterId = _characterId,
                        CorporationId = _characterCorporationId,
                        Fee = fee,
                        Fuel = new[] { new { ItemId = _fuelItemId, OwnerId = _characterCorporationId, Quantity = 50L } },
                    },
                });
            await transaction.CommitAsync();
        }

        public async Task<decimal> CharacterBalanceAsync() =>
            await Wallets.AccountBalanceAsync(new WalletAccount(_characterId)) ?? 0m;

        public async Task<decimal> CorporationDivisionBalanceAsync() =>
            await Wallets.AccountBalanceAsync(new WalletAccount(_characterCorporationId, 1_001)) ?? 0m;

        public Task<IReadOnlyList<JournalEntry>> CharacterJournalAsync() =>
            Wallets.JournalForAccountAsync(_characterId, 1_000);

        public Task<IReadOnlyList<JournalEntry>> CorporationJournalAsync() =>
            Wallets.JournalForAccountAsync(_characterCorporationId, 1_001);

        public async ValueTask DisposeAsync()
        {
            _announcer.Dispose();
            await Rig.Space.QuiesceAsync();
            foreach (var schema in new[] { _structureSchema, _walletSchema })
            {
                await using var command = Rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
            await Rig.DisposeAsync();
        }
    }

    [PgFact]
    public async Task Ansiblex_panel_reads_capacity_from_the_pinned_static_data()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync();
        var attributes = (await fixture.Rig.Sde.ReadAsync("typeDogma", [35_841])).Single().Doc.GetProperty("dogmaAttributes");
        var capacity = attributes.EnumerateArray().Single(value => value.GetProperty("attributeID").GetInt32() == 482)
            .GetProperty("value").GetDouble();
        Assert.True(capacity > 0);
        Start(configure: registry =>
        {
            registry.Register(fixture.CreateProductionService());
            registry.Register(new BeyonceService(fixture.Rig.Space, () => fixture.Rig.Now));
        }, sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();
        const string componentCall = "CallComponentFromClient";
        var componentArgs = Py.Tuple(new PyLong(JumpBridgeSource), new PyStr("structureJumpBridge"), new PyStr("GetJumpBridgeInfo"));
        var bindArgs = Py.Tuple(Py.Tuple(new PyInt(fixture.OriginSystemId), new PyInt(5)),
            Py.Tuple(new PyStr(componentCall), componentArgs, PyNone.Instance));
        var bound = Assert.IsType<PyTuple>(await CallPanelAsync(Packets.CallWithKwargs(
            open, 1, "beyonce", "MachoBindObject", bindArgs, TransportKwargs())));
        AssertCapacity(bound.Items[1]);

        var oid = BoundObjects.ExtractName(bound.Items[0]);
        Assert.NotNull(oid);
        AssertCapacity(await CallPanelAsync(Packets.BoundCall(open, 2, oid, componentCall, componentArgs, PyNone.Instance)));

        async Task<PyValue?> CallPanelAsync(PyValue request)
        {
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(request)));
            while (true)
            {
                var send = Assert.IsType<Send>(await front.ReceiveAsync());
                var response = MarshalCodec.Decode(send.Payload);
                var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(response));
                if (packet.Type is MachoMessage.Notification or MachoMessage.SessionChangeNotification)
                    continue;
                Assert.True(packet.Type == MachoMessage.CallRsp,
                    packet.Type == MachoMessage.ErrorResponse ? $"GetJumpBridgeInfo failed: {packet.Payload}" : $"Unexpected packet: {packet.Type}");
                return Result(response);
            }
        }

        void AssertCapacity(PyValue? result)
        {
            var info = Assert.IsType<PyObjectEx>(result);
            var header = Assert.IsType<PyTuple>(info.Header);
            Assert.Equal(new PyToken("jumpbridge.common.jump_bridge_authorized_info.JumpBridgeAuthorizedInfo"), header.Items[0]);
            var constructor = Assert.IsType<PyTuple>(header.Items[1]);
            Assert.Equal(PyBool.True, constructor.Items[0]);
            Assert.Equal(capacity, Assert.IsType<PyReal>(constructor.Items[1]).Value);
        }
    }

    [PgFact]
    public async Task Ansiblex_refuses_a_carrier_named_by_the_restriction_list_before_reserving_fuel()
    {
        // V24.02 SDE typeLists row 1000 includes carrier group 547 and excludes Rorqual type 28352.
        using var row = System.Text.Json.JsonDocument.Parse(
            """{"includedGroupIDs":[30,485,883,659,547,1538,4594,5120],"excludedTypeIDs":[28352]}""");
        var restrictions = Eve.Sde.SdeTypeList.Of(row.RootElement);
        await using var fixture = await JumpBridgeFixture.CreateAsync(shipTypeId: 23_757);
        Start(configure: registry => registry.Register(fixture.CreateProductionService(restrictions)),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();

        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
            open, 1, "structureJumpBridgeMgr", "CmdJumpThroughStructureStargate",
            Py.Tuple(new PyLong(JumpBridgeSource)), TransportKwargs()))));

        var refusal = Assert.IsType<Send>(await front.ReceiveAsync());
        AssertWrappedError(refusal, "eveexceptions.UserError", "JumpBridgeRestrictedShip");
        Assert.Contains("Archon", System.Text.Encoding.ASCII.GetString(refusal.Payload.Span));
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.DoesNotContain(fixture.Simulation.Commands, command => command.Command == SimCommands.StructureJump);
    }

    [PgFact]
    public async Task Registered_jump_bridge_travel_moves_the_ship_and_settles_fuel_fee_and_notifications()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync();
        Start(configure: registry => registry.Register(fixture.CreateProductionService()),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();
        var session = fixture.Session(0);
        var (ozone, expectedFee) = await ExpectedBridgeAmountsAsync(fixture);

        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
            open, 1, "structureJumpBridgeMgr", "CmdJumpThroughStructureStargate",
            Py.Tuple(new PyLong(JumpBridgeSource)), TransportKwargs()))));
        var notificationNames = new List<string>();
        PyValue? result = null;
        while (true)
        {
            var send = Assert.IsType<Send>(await front.ReceiveAsync());
            var decoded = MarshalCodec.Decode(send.Payload);
            var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(decoded));
            if (packet.Type == MachoMessage.CallRsp)
            {
                result = Result(decoded);
                break;
            }
            Assert.Equal(MachoMessage.Notification, packet.Type);
            notificationNames.Add(Assert.IsType<string>(packet.Dest.BroadcastId));
        }

        var sessionChange = Assert.IsType<PyTuple>(result);
        Assert.Equal(2, sessionChange.Items.Count);
        Assert.Same(PyNone.Instance, sessionChange.Items[0]);
        Assert.IsType<PyLong>(sessionChange.Items[1]);
        Assert.Equal(["OnAccountChange", "OnJumpQueueUpdate"], notificationNames);
        Assert.Equal(fixture.FuelQuantity - ozone, await fixture.FuelAfterAsync());
        Assert.Equal(100_000m - expectedFee, await fixture.CharacterBalanceAsync());
        Assert.Equal(0m, await fixture.CorporationDivisionBalanceAsync());
        Assert.Contains(await fixture.CharacterJournalAsync(), entry =>
            entry.RefTypeId == 140 && entry.Amount == -expectedFee && entry.ReferenceId == JumpBridgeSource);
        Assert.Empty(await fixture.CorporationJournalAsync());

        var replayResult = Assert.IsType<PyTuple>(await CallJumpSuccessAsync(front, open, 2));
        Assert.Equal(2, replayResult.Items.Count);
        Assert.Equal(sessionChange.Items[0], replayResult.Items[0]);
        Assert.Equal(sessionChange.Items[1], replayResult.Items[1]);
        Assert.Equal(fixture.FuelQuantity - ozone, await fixture.FuelAfterAsync());
        Assert.Equal(100_000m - expectedFee, await fixture.CharacterBalanceAsync());
        Assert.Single(await fixture.CharacterJournalAsync(), entry =>
            entry.RefTypeId == 140 && entry.Amount == -expectedFee && entry.ReferenceId == JumpBridgeSource);
        Assert.Empty(await fixture.CorporationJournalAsync());

        fixture.Simulation.Deliver(new SimJumped((ulong)session.SessionId, fixture.OriginSystemId,
            JumpBridgeSource, fixture.DestinationSystemId, JumpBridgeDestination));
        await WaitUntilAsync(async () =>
        {
            var persistedCharacter = await fixture.Rig.Characters.GetAsync(fixture.CharacterId);
            var persistedShip = await fixture.Rig.Items.GetAsync(fixture.ShipId);
            return fixture.Rig.Space.SolarSystemOf(session) == fixture.DestinationSystemId &&
                persistedCharacter?.SolarSystemId == fixture.DestinationSystemId &&
                persistedShip?.LocationId == fixture.DestinationSystemId;
        });

        Assert.Empty(await fixture.Rig.Foundations.Scheduler.ListAsync(StructureJumpBridgeTravel.RefundJobKind));
        Assert.Equal(expectedFee, await fixture.CorporationDivisionBalanceAsync());
        Assert.Single(await fixture.CorporationJournalAsync(), entry =>
            entry.RefTypeId == 140 && entry.Amount == expectedFee && entry.ReferenceId == JumpBridgeSource);
        fixture.Simulation.Deliver(new SimJumped((ulong)session.SessionId, fixture.DestinationSystemId,
            1, fixture.OriginSystemId, 2));
        await WaitUntilAsync(() => Task.FromResult(fixture.Rig.Space.SolarSystemOf(session) == fixture.OriginSystemId));
        await fixture.Rig.Space.QuiesceAsync();
        fixture.Rig.Space.Transitions.EndSessionChange((ulong)session.SessionId);

        Assert.IsType<PyTuple>(await CallJumpSuccessAsync(front, open, 3, allowNotifications: true));
        Assert.Equal(2, fixture.Simulation.Commands.Count(command => command.Command == SimCommands.StructureJump));
        Assert.Equal(fixture.FuelQuantity - 2 * ozone, await fixture.FuelAfterAsync());
    }

    private static async Task<(long Ozone, decimal Fee)> ExpectedBridgeAmountsAsync(JumpBridgeFixture fixture)
    {
        var ship = Assert.IsType<Item>(await fixture.Rig.Items.GetAsync(fixture.ShipId));
        var statics = await DogmaStatic.LoadAsync(fixture.Rig.Sde);
        await statics.EnsureTypesAsync([ship.TypeId]);
        var mass = Assert.IsType<TypeDef>(statics.Type(ship.TypeId)).Attributes[4];
        var distance = fixture.Systems.LightYearsBetween(fixture.OriginSystemId, fixture.DestinationSystemId);
        Assert.NotNull(distance);
        var units = Math.Max(50L, checked((long)Math.Ceiling(mass * distance.Value * 0.000003 + 50)));
        return (units, decimal.Round(units * 0.025m, 2, MidpointRounding.AwayFromZero));
    }

    [PgFact]
    public async Task Concurrent_duplicate_jump_bridge_calls_settle_once_and_return_the_same_session_change()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync();
        Start(configure: registry => registry.Register(fixture.CreateProductionService()),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();
        var first = MarshalCodec.Encode(Packets.CallWithKwargs(open, 10,
            "structureJumpBridgeMgr", "CmdJumpThroughStructureStargate",
            Py.Tuple(new PyLong(JumpBridgeSource)), TransportKwargs()));
        var second = MarshalCodec.Encode(Packets.CallWithKwargs(open, 11,
            "structureJumpBridgeMgr", "CmdJumpThroughStructureStargate",
            Py.Tuple(new PyLong(JumpBridgeSource)), TransportKwargs()));
        await Task.WhenAll(
            front.SendAsync(new Packet(open.SessionId, first)),
            front.SendAsync(new Packet(open.SessionId, second)));

        var responses = new List<PyValue>();
        var notifications = new List<string>();
        while (responses.Count < 2)
        {
            var send = Assert.IsType<Send>(await front.ReceiveAsync());
            var decoded = MarshalCodec.Decode(send.Payload);
            var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(decoded));
            if (packet.Type == MachoMessage.Notification)
            {
                notifications.Add(Assert.IsType<string>(packet.Dest.BroadcastId));
                continue;
            }
            Assert.Equal(MachoMessage.CallRsp, packet.Type);
            responses.Add(Result(decoded)!);
        }

        var sessionChanges = responses.Select(value => Assert.IsType<PyTuple>(value)).ToArray();
        Assert.Equal(sessionChanges[0].Items[0], sessionChanges[1].Items[0]);
        Assert.Equal(sessionChanges[0].Items[1], sessionChanges[1].Items[1]);
        Assert.Equal(["OnAccountChange", "OnJumpQueueUpdate"], notifications);
        Assert.Single(fixture.Simulation.Commands, command => command.Command == SimCommands.StructureJump);
        Assert.Equal(100_000m - (await ExpectedBridgeAmountsAsync(fixture)).Fee, await fixture.CharacterBalanceAsync());
        Assert.Single(await fixture.CharacterJournalAsync(), entry => entry.RefTypeId == 140 && entry.ReferenceId == JumpBridgeSource);
        Assert.Empty(await fixture.CorporationJournalAsync());
    }

    [PgFact]
    public async Task Jump_bridge_requires_the_current_sovereignty_alliance()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync();
        Start(configure: registry => registry.Register(fixture.CreateProductionService()),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();
        fixture.SetSovereignAlliance(JumpBridgeAlliance + 1);

        var failure = await CallJumpFailureAsync(front, open, 1);
        Assert.Equal("ActivateJumpBridgeDenied", UserErrorKey(failure));
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.DoesNotContain(fixture.Simulation.Commands, command => command.Command == SimCommands.StructureJump);

        fixture.SetSovereignAlliance(JumpBridgeAlliance);
        Assert.IsType<PyTuple>(await CallJumpSuccessAsync(front, open, 2, allowNotifications: true));
        Assert.True(await fixture.FuelAfterAsync() < fixture.FuelQuantity);
    }

    [PgFact]
    public async Task Jump_bridge_without_enough_fuel_is_refused_without_charging_or_moving()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync(fuelQuantity: 1);
        Start(configure: registry => registry.Register(fixture.CreateProductionService()),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();

        var failure = await CallJumpFailureAsync(front, open, 1);

        Assert.Equal("CustomNotify", UserErrorKey(failure));
        Assert.Equal(1, await fixture.FuelAfterAsync());
        Assert.Equal(100_000m, await fixture.CharacterBalanceAsync());
        Assert.DoesNotContain(fixture.Simulation.Commands, command => command.Command == SimCommands.StructureJump);
    }

    [PgFact]
    public async Task Jump_bridge_with_zero_fee_accepts_a_pilot_with_no_isk()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync(rate: 0m, characterBalance: 0m);
        Start(configure: registry => registry.Register(fixture.CreateProductionService()),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();

        Assert.IsType<PyTuple>(await CallJumpSuccessAsync(front, open, 1, allowNotifications: true));
        Assert.True(await fixture.FuelAfterAsync() < fixture.FuelQuantity);
        Assert.Equal(0m, await fixture.CharacterBalanceAsync());
        Assert.Equal(0m, await fixture.CorporationDivisionBalanceAsync());
        Assert.Empty(await fixture.CharacterJournalAsync());
        Assert.Empty(await fixture.CorporationJournalAsync());
        Assert.Single(fixture.Simulation.Commands, command => command.Command == SimCommands.StructureJump);
    }

    [PgFact]
    public async Task Jump_bridge_with_insufficient_isk_is_refused_before_fuel_or_simulation_changes()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync(rate: 2_000m, characterBalance: 0m);
        Start(configure: registry => registry.Register(fixture.CreateProductionService()),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();

        var failure = await CallJumpFailureAsync(front, open, 1);

        Assert.Equal("NotEnoughMoney", UserErrorKey(failure));
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.Equal(0m, await fixture.CharacterBalanceAsync());
        Assert.Empty(await fixture.CharacterJournalAsync());
        Assert.DoesNotContain(fixture.Simulation.Commands, command => command.Command == SimCommands.StructureJump);
    }

    [PgFact]
    public async Task Simulation_refusal_keeps_jump_bridge_fuel_and_wallet_unchanged()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync();
        fixture.Simulation.StructureJumpRefusal = "TOO_FAR_FROM_STRUCTURE";
        Start(configure: registry => registry.Register(fixture.CreateProductionService()),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();

        var failure = await CallJumpFailureAsync(front, open, 1);

        Assert.Equal("NotCloseEnoughToJump", UserErrorKey(failure));
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.Equal(100_000m, await fixture.CharacterBalanceAsync());
        Assert.Single(fixture.Simulation.Commands, command => command.Command == SimCommands.StructureJump);
    }

    [PgFact]
    public async Task Interrupted_Ansiblex_jump_refunds_fuel_and_the_original_wallet_division_once()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync();
        Start(configure: registry => registry.Register(fixture.CreateProductionService()),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();

        const decimal paid = 25m;
        const string refundKey = "legacy-bridge:refund";
        var session = fixture.Session(0);
        var scheduler = fixture.Rig.Foundations.Scheduler;
        await fixture.Rig.Space.StructureJumpAsync(session, JumpBridgeSource, fixture.DestinationSystemId,
            JumpBridgeDestination, null, CancellationToken.None,
            reserve: _ => new ValueTask(fixture.SeedLegacyReservationAsync(paid)),
            complete: (connection, transaction, token) =>
                scheduler.CancelAsync(connection, transaction, StructureJumpBridgeTravel.RefundJobKind, refundKey, token),
            refundKey: refundKey);
        Assert.True(fixture.Rig.Space.IsStructureJumpPending(session, JumpBridgeSource));
        Assert.True(await fixture.FuelAfterAsync() < fixture.FuelQuantity);

        fixture.Rig.Now += SpaceJumpDrive.SpoolGraceMs + 1;
        await fixture.Rig.Foundations.Scheduler.RunDueAsync();
        await fixture.Rig.Foundations.Scheduler.RunDueAsync();
        Assert.Empty(await fixture.Rig.Foundations.Scheduler.ListAsync(StructureJumpBridgeTravel.RefundJobKind));
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.Equal(100_000m, await fixture.CharacterBalanceAsync());
        Assert.Equal(0m, await fixture.CorporationDivisionBalanceAsync());
        await using var restarted = fixture.RecoveryScheduler();
        await restarted.RunDueAsync();
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.Equal(100_000m, await fixture.CharacterBalanceAsync());
        Assert.Equal(0m, await fixture.CorporationDivisionBalanceAsync());
        var pilotEntries = await fixture.CharacterJournalAsync();
        var divisionEntries = await fixture.CorporationJournalAsync();
        Assert.Equal(2, pilotEntries.Count);
        Assert.Equal(2, divisionEntries.Count);
        var pilotRefund = Assert.Single(pilotEntries, entry =>
            entry.RefTypeId == 140 && entry.Amount == paid && entry.ReferenceId == JumpBridgeSource);
        var divisionRefund = Assert.Single(divisionEntries, entry =>
            entry.RefTypeId == 140 && entry.Amount == -paid && entry.ReferenceId == JumpBridgeSource);
        Assert.Equal(fixture.CharacterCorporationId, pilotRefund.CounterpartyId);
        Assert.Equal(fixture.CharacterId, divisionRefund.CounterpartyId);
        Assert.Equal(refundKey + ":0", divisionRefund.OperationKey);
        Assert.Equal(refundKey + ":1", pilotRefund.OperationKey);
        Assert.Empty(await fixture.Wallets.JournalAsync(fixture.CharacterCorporationId));

        Assert.True(session.IsClosed);
        fixture.Simulation.Deliver(new SimJumped((ulong)session.SessionId, fixture.OriginSystemId,
            JumpBridgeSource, fixture.DestinationSystemId, JumpBridgeDestination));
        await fixture.Rig.Space.QuiesceAsync();
        Assert.Equal(fixture.OriginSystemId, (await fixture.Rig.Characters.GetAsync(fixture.CharacterId))!.SolarSystemId);
    }

    [PgFact]
    public Task Ansiblex_without_a_capital_pays_the_last_zone_and_refunds_after_restart() =>
        AssertAnsiblexCapacitorAsync(hasCapital: false, requiredGJ: 247_500);

    [PgFact]
    public Task Ansiblex_jumping_within_five_light_years_of_the_capital_is_free() =>
        AssertAnsiblexCapacitorAsync(hasCapital: true, requiredGJ: 0);

    private async Task AssertAnsiblexCapacitorAsync(bool hasCapital, int requiredGJ)
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync(shipTypeId: 24_692);
        // The Drake spends 16,500 GJ times the zone multiplier (SDE attribute 6364).
        const double capacityGJ = 1_250_000;
        var service = fixture.CreateProductionService(zones: [0, 2, 6, 9, 15], capital: hasCapital ? fixture.OriginSystemId : null);
        var session = new ClientSession { SessionId = 1 };
        fixture.OpenSession(session);
        var call = new ServiceCall
        {
            Method = "CmdJumpThroughStructureStargate",
            Args = [new PyLong(JumpBridgeSource)],
            Session = session,
        };

        if (requiredGJ > 0)
        {
            await SetChargeAsync(5_000);
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal("JumpBridgeCapacitorLow", refusal.Error.UserErrorMessage);
            var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(refusal.Error.Payload).Header);
            var arguments = Assert.IsType<PyTuple>(header.Items[1]);
            Assert.Equal(new KeyValuePair<PyValue, PyValue>(new PyStr("requiredCapacitor"), new PyInt(requiredGJ)),
                Assert.Single(Assert.IsType<PyDict>(arguments.Items[1]).Entries));
        }
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.DoesNotContain(fixture.Simulation.Commands, command => command.Command == SimCommands.StructureJump);

        await SetChargeAsync(capacityGJ);
        Assert.IsType<PyTuple>(await service.CallAsync(call));
        Assert.Equal(capacityGJ - requiredGJ, await ChargeAsync());
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.Equal(100_000m, await fixture.CharacterBalanceAsync());
        await fixture.Rig.Foundations.Scheduler.StopAsync();

        fixture.Rig.Now += SpaceJumpDrive.SpoolGraceMs + 1;
        await using var restarted = fixture.RecoveryScheduler();
        Assert.Equal(1, await restarted.RunDueAsync(maxJobs: 1));
        Assert.Equal(0, await restarted.RunDueAsync(maxJobs: 1));
        Assert.Equal(capacityGJ, await ChargeAsync());
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());

        async Task SetChargeAsync(double charge)
        {
            await using var connection = await fixture.Rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await fixture.Structures.SaveJumpBridgeCapacitorAsync(connection, transaction, JumpBridgeSource, charge, fixture.Rig.Now,
                CancellationToken.None);
            await transaction.CommitAsync();
        }

        async Task<double> ChargeAsync() => StoredJson.Number(
            (await fixture.Structures.GetAsync(JumpBridgeSource))!.Doc["jumpBridgeCapacitor"]!["chargeGJ"]);
    }

    [PgFact]
    public async Task Ansiblex_refunds_reserved_fee_and_fuel_with_an_empty_corporation_wallet()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync();
        Start(configure: registry => registry.Register(fixture.CreateProductionService()),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();

        await CallJumpSuccessAsync(front, open, 1, allowNotifications: true);
        var paid = (await ExpectedBridgeAmountsAsync(fixture)).Fee;
        Assert.True(paid > 0m);
        Assert.Equal(0m, await fixture.CorporationDivisionBalanceAsync());
        Assert.Equal(100_000m - paid, await fixture.CharacterBalanceAsync());
        Assert.True(await fixture.FuelAfterAsync() < fixture.FuelQuantity);
        await fixture.Rig.Foundations.Scheduler.StopAsync();
        await using var restarted = fixture.RecoveryScheduler();
        await using var secondRunner = fixture.RecoveryScheduler();
        var reservation = Assert.Single(await restarted.ListAsync(StructureJumpBridgeTravel.RefundJobKind, "pending"));
        fixture.Rig.Now += SpaceJumpDrive.SpoolGraceMs + 1;
        var runs = await Task.WhenAll(restarted.RunDueAsync(maxJobs: 1), secondRunner.RunDueAsync(maxJobs: 1));
        Assert.Equal(1, runs.Sum());
        Assert.Equal(0, await restarted.RunDueAsync(maxJobs: 1));
        Assert.Empty(await restarted.ListAsync(StructureJumpBridgeTravel.RefundJobKind));
        Assert.Equal(0m, await fixture.CorporationDivisionBalanceAsync());
        Assert.Equal(100_000m, await fixture.CharacterBalanceAsync());
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.Empty(await fixture.CorporationJournalAsync());
        Assert.Empty(await fixture.Wallets.JournalAsync(fixture.CharacterCorporationId));
        var pilotEntries = await fixture.CharacterJournalAsync();
        Assert.Equal(2, pilotEntries.Count);
        Assert.Single(pilotEntries, entry =>
            entry.RefTypeId == 140 && entry.Amount == -paid && entry.ReferenceId == JumpBridgeSource);
        var refund = Assert.Single(pilotEntries, entry =>
            entry.RefTypeId == 140 && entry.Amount == paid && entry.ReferenceId == JumpBridgeSource);
        Assert.Equal(reservation.Key + ":0", refund.OperationKey);
        Assert.Equal(fixture.CharacterCorporationId, refund.CounterpartyId);
    }

    [PgFact]
    public async Task Legacy_Ansiblex_refund_returns_fuel_while_unpaid_fee_remains_durable()
    {
        await using var fixture = await JumpBridgeFixture.CreateAsync();
        Start(configure: registry => registry.Register(fixture.CreateProductionService()),
            sessionOpened: fixture.OpenSession);
        var (front, open) = await OpenFrontAsync();
        await CallJumpSuccessAsync(front, open, 1, allowNotifications: true);
        var fee = (await ExpectedBridgeAmountsAsync(fixture)).Fee;
        Assert.True(fee > 0m);
        Assert.True(await fixture.FuelAfterAsync() < fixture.FuelQuantity);
        await fixture.Rig.Foundations.Scheduler.StopAsync();

        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            // Recreate a reservation from before fee escrow: the corporation received and spent the fee.
            var account = new WalletAccount(fixture.CharacterCorporationId, 1001);
            await fixture.Wallets.AdjustAsync(connection, transaction, account, fee, fixture.CharacterId,
                140, "Test legacy payment", fixture.Rig.Now, "legacy-credit", "test");
            await fixture.Wallets.AdjustAsync(connection, transaction, account, -fee, fixture.CharacterId,
                140, "Test legacy spending", fixture.Rig.Now, "legacy-spend", "test");
            await using var update = new NpgsqlCommand($$"""
                UPDATE {{fixture.Rig.Schemas[5]}}.jobs
                SET payload = jsonb_set(payload, '{feeEscrowed}', 'false'::jsonb)
                WHERE kind = $1 AND state = 'pending'
                """, connection, transaction);
            update.Parameters.AddWithValue(StructureJumpBridgeTravel.RefundJobKind);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
            await transaction.CommitAsync();
        }

        await using var recovery = fixture.RecoveryScheduler();
        fixture.Rig.Now += SpaceJumpDrive.SpoolGraceMs + 1;
        var original = Assert.Single(await recovery.ListAsync(StructureJumpBridgeTravel.RefundJobKind, "pending"));
        Assert.True(await recovery.RunNowAsync(StructureJumpBridgeTravel.RefundJobKind, original.Key!));
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.Equal(100_000m - fee, await fixture.CharacterBalanceAsync());
        Assert.Equal(0m, await fixture.CorporationDivisionBalanceAsync());
        var debt = Assert.Single(await recovery.ListAsync(StructureJumpBridgeTravel.RefundJobKind, "pending"));
        Assert.NotEqual(original.Key, debt.Key);
        Assert.True(await recovery.RunNowAsync(StructureJumpBridgeTravel.RefundJobKind, debt.Key!));
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());

        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await fixture.Wallets.AdjustAsync(connection, transaction,
                new WalletAccount(fixture.CharacterCorporationId, 1001), fee, fixture.CharacterId,
                140, "Test corporation funds", fixture.Rig.Now, "legacy-funds", "test");
            await transaction.CommitAsync();
        }
        fixture.Rig.Now += 2_000;
        await using var restarted = fixture.RecoveryScheduler();
        Assert.True(await restarted.RunNowAsync(StructureJumpBridgeTravel.RefundJobKind, debt.Key!));
        Assert.Empty(await restarted.ListAsync(StructureJumpBridgeTravel.RefundJobKind));
        Assert.Equal(fixture.FuelQuantity, await fixture.FuelAfterAsync());
        Assert.Equal(100_000m, await fixture.CharacterBalanceAsync());
        Assert.Equal(0m, await fixture.CorporationDivisionBalanceAsync());
    }

    private async Task<Send> CallJumpFailureAsync(TestFront front, SessionOpen open, uint callId)
    {
        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
            open, callId, "structureJumpBridgeMgr", "CmdJumpThroughStructureStargate",
            Py.Tuple(new PyLong(JumpBridgeSource)), TransportKwargs()))));
        var failure = Assert.IsType<Send>(await front.ReceiveAsync());
        Assert.Equal(MachoMessage.ErrorResponse,
            Assert.IsType<MachoPacket>(MachoPacket.Decode(MarshalCodec.Decode(failure.Payload))).Type);
        return failure;
    }

    private async Task<PyValue?> CallJumpSuccessAsync(TestFront front, SessionOpen open, uint callId, bool allowNotifications = false)
    {
        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(Packets.CallWithKwargs(
            open, callId, "structureJumpBridgeMgr", "CmdJumpThroughStructureStargate",
            Py.Tuple(new PyLong(JumpBridgeSource)), TransportKwargs()))));
        while (true)
        {
            var send = Assert.IsType<Send>(await front.ReceiveAsync());
            var decoded = MarshalCodec.Decode(send.Payload);
            var type = Assert.IsType<MachoPacket>(MachoPacket.Decode(decoded)).Type;
            if (allowNotifications && type is MachoMessage.Notification or MachoMessage.SessionChangeNotification)
                continue;
            Assert.Equal(MachoMessage.CallRsp, type);
            return Result(decoded);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }
        Assert.True(await condition(), "the persisted jump did not arrive before the deadline");
    }
}
