using System.Reflection;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Data;
using Eve.Marshal;
using Eve.Macho;
using Eve.Identity;
using Eve.Characters;
using Eve.Wallet;
using Eve.Services;
using Eve.Services.Core;
using Npgsql;
using Xunit.Abstractions;

namespace Eve.Host.Tests;

[CollectionDefinition("rpc-fuzz", DisableParallelization = true)]
public sealed class RpcFuzzCollection;

[Collection("rpc-fuzz")]
public sealed class RpcFuzzTests
{
    private const int Seed = 0x455645;
    private static readonly TimeSpan DispatchTimeout = TimeSpan.FromSeconds(10);
    private static readonly ConcurrentDictionary<System.Reflection.Assembly, string[]> MethodNamesByAssembly = new();
    private readonly ITestOutputHelper _output;

    public RpcFuzzTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Registered_service_instances_collapse_aliases()
    {
        var registry = new ServiceRegistry();
        var service = new PingService();
        registry.Register(service);
        registry.RegisterAlias("pingAlias", ((IService)service).Name);

        Assert.Same(service, Assert.Single(registry.RegisteredServices));
    }

    [PgFact]
    public async Task Registered_rpcs_refuse_seeded_hostile_arguments_through_dispatcher()
    {
        var longMode = string.Equals(Environment.GetEnvironmentVariable("EVE_RPC_FUZZ_LONG"), "1", StringComparison.Ordinal);
            var casesPerMethod = longMode ? 64 : 1;
        var elapsed = Stopwatch.StartNew();
        long compositionElapsed = 0;
        long snapshotBeforeElapsed = 0;
        long dispatchElapsed = 0;
        var saved = new Dictionary<string, string?>();
        var schemas = new List<string>();
        HostRuntime? runtime = null;
        var sweeping = false;
        NpgsqlDataSource? snapshotSource = null;
        try
        {
            var pgUrl = Environment.GetEnvironmentVariable("EVE_PG_URL");
            Assert.False(string.IsNullOrWhiteSpace(pgUrl), "RPC fuzzing needs EVE_PG_URL for an isolated Host composition run.");
            saved["EVE_PG_URL"] = pgUrl;
            var taggedConnectionString = new NpgsqlConnectionStringBuilder(Eve.Data.PgConnection.ToConnectionString(pgUrl!))
            {
                ApplicationName = $"RpcFuzz/{Environment.ProcessId}",
            }.ConnectionString;
            Environment.SetEnvironmentVariable("EVE_PG_URL", taggedConnectionString);
            foreach (var variable in SchemaVariables)
            {
                saved[variable] = Environment.GetEnvironmentVariable(variable);
                var schema = "rf" + Guid.NewGuid().ToString("N")[..10] + variable[4..^7].ToLowerInvariant();
                schemas.Add(schema);
                Environment.SetEnvironmentVariable(variable, schema);
            }
            foreach (var (name, value) in new[]
            {
                ("EVE_SIM", "off"), ("EVE_MARKET_SEED", "skip"), ("EVE_WORMHOLES", "off"), ("EVE_XMPP_ENABLED", "0"),
            })
            {
                saved[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, value);
            }
            runtime = await HostComposition.BuildAsync(new HostSettings("", "disabled",
                new ClusterOptions { NewCharacterExperienceEnabled = false, NewCharacterExperienceMode = "disabled" },
                new AccountOptions { AutoCreate = true }, StrictRpc: true));
            compositionElapsed = elapsed.ElapsedMilliseconds;
            var registry = runtime.Registry;
            var services = registry.RegisteredServices;

            var dispatcher = new PacketDispatcher(registry, () => 1_800_000_000_000);
            var random = new Random(Seed);
            var total = 0;
            var methodCount = 0;
            snapshotSource = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
            var databaseBefore = await SnapshotAsync(snapshotSource, schemas);
            snapshotBeforeElapsed = elapsed.ElapsedMilliseconds - compositionElapsed;
            if (services.FirstOrDefault(service => service.Name == "fwWarzoneSolarsystem") is { } fwWarzone &&
                fwWarzone.HasMethod("GetAllWarzonesOccupationStates"))
            {
                // Warm its one-time SDE adjacency cache before measuring hostile RPC allocations.
                var warmCapture = new PacketCapture();
                var warmSession = new ClientSession(warmCapture) { SessionId = 9_876_543, ClientId = 9_876_544 };
                Assert.True(await dispatcher.DispatchAsync(
                    CallPacket("fwWarzoneSolarsystem", "GetAllWarzonesOccupationStates", []), warmSession)
                    .WaitAsync(DispatchTimeout));
                var warmResponses = warmCapture.Packets.Select(MachoPacket.Decode).ToArray()
                    .Where(packet => packet!.Type is MachoMessage.CallRsp or MachoMessage.ErrorResponse);
                Assert.Equal(MachoMessage.CallRsp, Assert.Single(warmResponses)!.Type);
            }
            var dispatchStarted = elapsed.ElapsedMilliseconds;
            // A dedicated thread, outside the thread pool and the test's synchronization context, reports a sweep
            // that stops moving and ends the process after five minutes, so a stuck run names its call.
            var current = "(none yet)";
            var finished = 0L;
            Volatile.Write(ref sweeping, true);
            // EVE_RPC_FUZZ_PROGRESS names a file the watchdog appends to directly, so its lines survive
            // even when the test host's output stops reaching the runner's log.
            var progressPath = Environment.GetEnvironmentVariable("EVE_RPC_FUZZ_PROGRESS");
            void Report(string line)
            {
                var stamped = $"{DateTime.UtcNow:HH:mm:ss} {line}; managed {GC.GetTotalMemory(false) / 1_048_576} MiB, " +
                    $"working set {Environment.WorkingSet / 1_048_576} MiB, threads {System.Diagnostics.Process.GetCurrentProcess().Threads.Count}, " +
                    $"pool pending {ThreadPool.PendingWorkItemCount}";
                if (progressPath is { Length: > 0 })
                    File.AppendAllText(progressPath, stamped + Environment.NewLine);
                Console.Error.WriteLine(stamped);
            }
            var watchdog = new Thread(() =>
            {
                var seen = Interlocked.Read(ref finished);
                var stuckSince = Stopwatch.StartNew();
                while (Volatile.Read(ref sweeping))
                {
                    Thread.Sleep(TimeSpan.FromSeconds(30));
                    var now = Interlocked.Read(ref finished);
                    if (now != seen)
                    {
                        Report($"rpc-fuzz: {now} dispatches finished; now at {Volatile.Read(ref current)}");
                        seen = now;
                        stuckSince.Restart();
                        continue;
                    }
                    if (!Volatile.Read(ref sweeping))
                        break;
                    var where = Volatile.Read(ref current);
                    Report($"rpc-fuzz: no dispatch finished for {stuckSince.Elapsed.TotalSeconds:0} s; the last started is {where}");
                    if (stuckSince.Elapsed >= TimeSpan.FromMinutes(5))
                        Environment.FailFast($"rpc-fuzz: the sweep has been stuck for five minutes at {where}");
                }
            }) { IsBackground = true, Name = "rpc-fuzz watchdog" };
            watchdog.Start();
            foreach (var service in services)
            {
                var serviceStarted = elapsed.ElapsedMilliseconds;
                var methods = RegisteredMethods(service);
                Assert.True(methods.Count > 0, $"No registered method names found for {service.Name} ({service.GetType().FullName}).");
                foreach (var method in methods)
                {
                    // One line per method before its inputs run: a run that takes the whole runner down
                    // (as the extended job did after charUnboundMgr) still shows the method it reached.
                    if (longMode)
                        Report($"rpc-fuzz: starting {service.Name}.{method}");
                    methodCount++;
                    for (var index = 0; index < casesPerMethod; index++)
                    {
                        var capture = new PacketCapture();
                        var session = new ClientSession(capture) { SessionId = 9_876_543, ClientId = 9_876_544 };
                        if (service.Name == "structureAssetSafety" && method == "GetItemsInSafetyForCharacter" && index == 0)
                            session.Set("charid", new PyLong(9_876_546));
                        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: false);
                        var argumentIndex = longMode ? index : methodCount % 7;
                        IReadOnlyList<PyValue> arguments = Arguments(argumentIndex, random, longMode);
                        if (service.Name == "overviewPresetMgr" && method == "StoreLinkAndGetID" &&
                            arguments.FirstOrDefault() is PyDict)
                        {
                            // V24 sends a dictionary here, and EveJS accepts any plain object as
                            // an overview payload. Keep this refusal case malformed by type.
                            arguments = [new PyList([new PyStr("not an overview payload object")])];
                        }
                        if (service.Name == "structureAssetSafety" && method == "GetItemsInSafetyForCharacter" && index == 0)
                            arguments = [];
                        if (service.Name == "facilityManager" && method == "GetFacilitiesByID" &&
                            (longMode ? index == 3 : index == 0))
                            arguments = [new PyList(Enumerable.Repeat<PyValue>(new PyLong(long.MaxValue), 16_384).ToArray())];
                        bool handled;
                        try
                        {
                            // Run the dispatch on the pool so a handler that blocks before its first await
                            // still meets the timeout and is named, in place of holding the run until the job's limit.
                            Volatile.Write(ref current, $"{service.Name}.{method} input {index}");
                            var packet = CallPacket(service.Name, method, arguments);
                            handled = await Task.Run(() => dispatcher.DispatchAsync(packet, session))
                                .WaitAsync(DispatchTimeout);
                        }
                        catch (OutOfMemoryException error)
                        {
                            Report($"rpc-fuzz: {service.Name}.{method} input {index} ran out of memory");
                            throw new Xunit.Sdk.XunitException($"{service.Name}.{method} input {index} ran out of memory: {error.Message}");
                        }
                        catch (TimeoutException error)
                        {
                            // Written at once: a stuck handler can also hold the Host's shutdown in the finally below.
                            Report($"rpc-fuzz: {service.Name}.{method} input {index} timed out");
                            throw new Xunit.Sdk.XunitException($"{service.Name}.{method} input {index} timed out: {error.Message}");
                        }

                        Assert.True(handled, $"{service.Name}.{method} was not handled");
                        var packets = capture.Packets.Select(MachoPacket.Decode).ToArray();
                        Assert.All(packets, packet => Assert.NotNull(packet));
                        var responses = packets.Where(packet => packet!.Type is MachoMessage.CallRsp or MachoMessage.ErrorResponse).ToArray();
                        Assert.Single(responses);
                        Assert.All(packets.Where(packet => packet!.Type is not (MachoMessage.CallRsp or MachoMessage.ErrorResponse)),
                            packet => Assert.True(packet!.Type is MachoMessage.Notification or MachoMessage.SessionChangeNotification,
                                $"{service.Name}.{method} input {index} emitted unexpected packet type {packet.TypeName} ({packet.Type})."));
                        var allocated = GC.GetTotalAllocatedBytes(precise: false) - allocatedBefore;
                        Assert.True(allocated <= 64L * 1024 * 1024,
                            $"{service.Name}.{method} input {index} allocated {allocated} bytes during dispatch.");
                        total++;
                        Interlocked.Increment(ref finished);
                    }
                }
                var serviceElapsed = elapsed.ElapsedMilliseconds - serviceStarted;
                if (serviceElapsed >= 1_000)
                    Report($"rpc-fuzz: {service.Name} took {serviceElapsed} ms for {methods.Count} methods");
            }
            Volatile.Write(ref sweeping, false);
            dispatchElapsed = elapsed.ElapsedMilliseconds - dispatchStarted;
            Console.Error.WriteLine($"rpc-fuzz: {total} dispatches to {methodCount} methods in {dispatchElapsed} ms");

            Assert.True(total > 0);
            _output.WriteLine($"seed={Seed}; services={services.Count}; methods={methodCount}; dispatches={total}; long={longMode}; compositionMs={compositionElapsed}; snapshotBeforeMs={snapshotBeforeElapsed}; dispatchMs={dispatchElapsed}");
            var databaseAfter = await SnapshotAsync(snapshotSource, schemas);
            var changedTables = ChangedTables(databaseBefore, databaseAfter);
            var unexpectedChanges = changedTables.Where(table =>
            {
                var tableName = table[(table.LastIndexOf('.') + 1)..];
                return tableName is not ("_persistence_owners" or "industryRuntime" or "industry_cost_index_state" or
                    "industry_cost_indices" or "jobs");
            }).ToArray();
            Assert.True(unexpectedChanges.Length == 0,
                $"Hostile RPC dispatch changed persistent game data on refusal: {string.Join(", ", unexpectedChanges)}");
            _output.WriteLine($"scratch database tables changed by accepted writes or Host lifecycle: {string.Join(", ", changedTables)}");
        }
        finally
        {
            Volatile.Write(ref sweeping, false);
            try
            {
                if (snapshotSource is not null)
                    await snapshotSource.DisposeAsync();
            }
            finally
            {
                try
                {
                    if (runtime is not null)
                        await runtime.ShutdownAsync();
                }
                finally
                {
                    // These overrides are process-wide; restore them before potentially slow schema teardown.
                    foreach (var (name, value) in saved)
                        Environment.SetEnvironmentVariable(name, value);
                }
            }
            if (schemas.Count > 0 && Environment.GetEnvironmentVariable("EVE_PG_URL") is { } url)
            {
                var cleanupConnectionString = new NpgsqlConnectionStringBuilder(Eve.Data.PgConnection.ToConnectionString(url))
                {
                    ApplicationName = $"RpcFuzzCleanup/{Environment.ProcessId}",
                }.ConnectionString;
                await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(cleanupConnectionString));
                var activeSessions = await ScratchSchemaActivityAsync(source, schemas);
                Assert.True(activeSessions.Length == 0,
                    $"RPC fuzz teardown found sessions using its scratch schemas: {string.Join("; ", activeSessions)}");
                foreach (var schema in schemas)
                    await DropScratchSchemaAsync(source, schema);
            }
        }
    }

    [PgFact]
    public async Task Every_registered_slash_command_handles_hostile_arguments_in_station_structure_ship_and_capsule_contexts()
    {
        var saved = new Dictionary<string, string?>();
        var schemas = new List<string>();
        HostRuntime? runtime = null;
        NpgsqlDataSource? snapshotSource = null;
        try
        {
            var pgUrl = Environment.GetEnvironmentVariable("EVE_PG_URL");
            Assert.False(string.IsNullOrWhiteSpace(pgUrl), "The slash sweep needs the isolated Host test database.");
            saved["EVE_PG_URL"] = pgUrl;
            Environment.SetEnvironmentVariable("EVE_PG_URL",
                new NpgsqlConnectionStringBuilder(Eve.Data.PgConnection.ToConnectionString(pgUrl!))
                {
                    ApplicationName = $"SlashSweep/{Environment.ProcessId}",
                }.ConnectionString);
            foreach (var variable in SchemaVariables)
            {
                saved[variable] = Environment.GetEnvironmentVariable(variable);
                var schema = "ss" + Guid.NewGuid().ToString("N")[..10] + variable[4..^7].ToLowerInvariant();
                schemas.Add(schema);
                Environment.SetEnvironmentVariable(variable, schema);
            }
            foreach (var (name, value) in new[]
            {
                ("EVE_SIM", "off"), ("EVE_MARKET_SEED", "skip"), ("EVE_WORMHOLES", "off"), ("EVE_XMPP_ENABLED", "0"),
            })
            {
                saved[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, value);
            }

            runtime = await HostComposition.BuildAsync(new HostSettings("",
                "disabled",
                new ClusterOptions { NewCharacterExperienceEnabled = false, NewCharacterExperienceMode = "disabled" },
                new AccountOptions { AutoCreate = true },
                StrictRpc: true));
            snapshotSource = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(
                Environment.GetEnvironmentVariable("EVE_PG_URL")!));
            var accountDirectory = new PgAccountDirectory(snapshotSource, new AccountOptions { AutoCreate = true },
                Environment.GetEnvironmentVariable("EVE_IDENTITY_SCHEMA")!);
            var login = Assert.IsType<LoggedIn>(await accountDirectory.LoginAsync(
                new LoginAttempt("slash-sweep-" + Guid.NewGuid().ToString("N"), new byte[] { 9, 9, 9 }, "en", "127.0.0.1"),
                CancellationToken.None));
            var accountId = login.AccountId;
            var characterStore = new PgCharacterStore(snapshotSource,
                Environment.GetEnvironmentVariable("EVE_CHARACTERS_SCHEMA")!);
            var walletTransactions = new WalletTransactions(snapshotSource,
                Environment.GetEnvironmentVariable("EVE_WALLET_SCHEMA")!);
            long characterId;
            await using (var connection = await snapshotSource.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var character = new NewCharacter(
                    AccountId: checked((int)accountId),
                    Name: "SlashSweep" + Guid.NewGuid().ToString("N")[..8],
                    Gender: 0,
                    RaceId: 1,
                    BloodlineId: 1,
                    AncestryId: 1,
                    SchoolId: 35,
                    TypeId: 1373,
                    CorporationId: 1_000_169,
                    FactionId: null,
                    StationId: 60_003_760,
                    SolarSystemId: 30_000_142,
                    ConstellationId: 20_000_020,
                    RegionId: 10_000_002,
                    DollInfo: null,
                    PortraitInfo: null);
                characterId = await characterStore.InsertAsync(connection, transaction, character);
                await walletTransactions.EnsureAsync(connection, transaction, characterId);
                await transaction.CommitAsync();
            }
            var slash = Assert.IsAssignableFrom<IService>(runtime.Registry.Lookup("slash"));
            var catalogSession = new ClientSession
            {
                SessionId = 9_876_543,
                ClientId = 9_876_544,
                UserId = accountId,
            };
            catalogSession.Set("accountRole", new PyLong(long.MaxValue));
            var catalogValue = await slash.CallAsync(new ServiceCall
            {
                Method = "SlashCmd",
                Args = [new PyStr("/help")],
                Session = catalogSession,
            });
            var catalog = Assert.IsType<PyStr>(catalogValue).Value;
            Assert.StartsWith("Commands: [", catalog, StringComparison.Ordinal);
            var commands = catalog["Commands: [".Length..^1]
                .Split(", ", StringSplitOptions.RemoveEmptyEntries)
                .Select(name => name.Trim('\'', ' '))
                .ToArray();
            Assert.NotEmpty(commands);

            var spaceSchema = Environment.GetEnvironmentVariable("EVE_SPACE_SCHEMA")!;
            await using (var createIncursions = snapshotSource.CreateCommand())
            {
                createIncursions.CommandText = $"""
                    CREATE TABLE IF NOT EXISTS {spaceSchema}.incursions (
                        id bigserial PRIMARY KEY,
                        band text NOT NULL,
                        constellation_id integer NOT NULL,
                        staging_system_id integer NOT NULL,
                        systems integer[] NOT NULL,
                        phase text NOT NULL,
                        phase_since_ms bigint NOT NULL,
                        phase_due_ms bigint NOT NULL,
                        influence double precision NOT NULL,
                        reward_group_id bigint NOT NULL,
                        pending_lp bigint NOT NULL DEFAULT 0,
                        started_ms bigint NOT NULL,
                        ended_ms bigint,
                        end_reason text
                    )
                    """;
                await createIncursions.ExecuteNonQueryAsync();
            }
            var databaseBefore = await SnapshotAsync(snapshotSource, schemas);
            var dispatcherProblems = new List<(string Message, Exception? Error)>();
            var dispatcher = new PacketDispatcher(runtime.Registry, () => 1_800_000_000_000)
            {
                StrictRpc = true,
                OnProblem = (message, error) => dispatcherProblems.Add((message, error)),
                MapDomainException = HostRpcErrors.Map,
            };
            var arguments = new[]
            {
                "",
                " garbage",
                " -1",
                " 0",
                " 9223372036854775807",
                " " + new string('9', 1_024),
                " 山田 花子",
                " \"Quoted Pilot Name\"",
            };
            var contexts = new (string Name, long? Docked, long Ship)[]
            {
                ("station", 60_003_760, 9_000_001),
                ("structure", 1_000_000_000_301, 9_000_002),
                ("space-ship", null, 9_000_003),
                ("capsule", null, 9_000_004),
            };
            var checkedCalls = 0;
            foreach (var command in commands)
            {
                foreach (var (contextName, docked, ship) in contexts)
                {
                    foreach (var tail in arguments)
                    {
                        dispatcherProblems.Clear();
                        var capture = new PacketCapture();
                        var session = new ClientSession(capture)
                        {
                            SessionId = 9_876_543,
                            ClientId = 9_876_544,
                            UserId = accountId,
                            CharacterId = characterId,
                        };
                        session.Set("accountRole", new PyLong(long.MaxValue));
                        if (docked is { } dockedId)
                            session.Set(contextName == "structure" ? "structureid" : "stationid", new PyLong(dockedId));
                        session.Set("solarsystemid", new PyLong(30_000_142));
                        session.Set("shipid", new PyLong(ship));
                        var text = $"/{command}{tail}";
                        Assert.True(await dispatcher.DispatchAsync(CallPacket("slash", "SlashCmd", [new PyStr(text)]), session)
                                .WaitAsync(DispatchTimeout),
                            $"{command} did not dispatch in {contextName} with '{tail}'.");
                        Assert.Empty(dispatcherProblems);
                        var packets = capture.Packets.Select(MachoPacket.Decode).ToArray();
                        Assert.All(packets, packet => Assert.NotNull(packet));
                        Assert.Single(packets, packet =>
                            packet!.Type is MachoMessage.CallRsp or MachoMessage.ErrorResponse);
                        Assert.All(packets.Where(packet =>
                                packet!.Type is not (MachoMessage.CallRsp or MachoMessage.ErrorResponse)),
                            packet => Assert.True(packet!.Type is MachoMessage.Notification or MachoMessage.SessionChangeNotification,
                                $"{command} produced unexpected {packet.TypeName} in {contextName}."));
                        checkedCalls++;
                    }
                }
            }

            foreach (var (contextName, docked, ship) in contexts)
            {
                dispatcherProblems.Clear();
                var capture = new PacketCapture();
                var session = new ClientSession(capture)
                {
                    SessionId = 9_876_543,
                    ClientId = 9_876_544,
                    UserId = accountId,
                    CharacterId = characterId,
                };
                session.Set("accountRole", new PyLong(long.MaxValue));
                if (docked is { } dockedId)
                    session.Set(contextName == "structure" ? "structureid" : "stationid", new PyLong(dockedId));
                session.Set("solarsystemid", new PyLong(30_000_142));
                session.Set("shipid", new PyLong(ship));
                Assert.True(await dispatcher.DispatchAsync(
                    CallPacket("slash", "SlashCmd", [new PyStr("/__slash_sweep_unknown__")]), session));
                Assert.Empty(dispatcherProblems);
                Assert.Single(capture.Packets);
            }
            _output.WriteLine($"registered slash commands={commands.Length}; checked command inputs={checkedCalls}; location states={contexts.Length}; unknown command states={contexts.Length}");

            var databaseAfter = await SnapshotAsync(snapshotSource, schemas);
            var acceptedChanges = ChangedTables(databaseBefore, databaseAfter);
            _output.WriteLine($"rows changed by returned command results: {string.Join(", ", acceptedChanges)}");

            var databaseBeforeRefusals = databaseAfter;
            foreach (var command in commands)
            {
                foreach (var (contextName, docked, ship) in contexts)
                {
                    dispatcherProblems.Clear();
                    var capture = new PacketCapture();
                    var session = new ClientSession(capture)
                    {
                        SessionId = 9_876_543,
                        ClientId = 9_876_544,
                        UserId = accountId,
                    };
                    session.Set("accountRole", new PyLong(long.MaxValue));
                    if (docked is { } dockedId)
                        session.Set(contextName == "structure" ? "structureid" : "stationid", new PyLong(dockedId));
                    session.Set("solarsystemid", new PyLong(30_000_142));
                    session.Set("shipid", new PyLong(ship));
                    Assert.True(await dispatcher.DispatchAsync(
                        CallPacket("slash", "SlashCmd", [new PyStr($"/{command} __slash_sweep_unknown_9f2a")]), session)
                        .WaitAsync(DispatchTimeout),
                        $"{command} did not dispatch with garbage input in {contextName}.");
                    Assert.Empty(dispatcherProblems);
                }
            }
            var refusedChanges = ChangedTables(databaseBeforeRefusals, await SnapshotAsync(snapshotSource, schemas));
            var refusedGameplayChanges = refusedChanges.Where(table =>
                table[(table.LastIndexOf('.') + 1)..] is not ("staff_action_audit" or "_persistence_owners" or "jobs")).ToArray();
            Assert.True(refusedGameplayChanges.Length == 0,
                $"Garbage slash calls changed persistent game data: {string.Join(", ", refusedGameplayChanges)}");
        }
        finally
        {
            if (snapshotSource is not null)
                await snapshotSource.DisposeAsync();
            if (runtime is not null)
                await runtime.ShutdownAsync();
            foreach (var (name, value) in saved)
                Environment.SetEnvironmentVariable(name, value);
            if (schemas.Count > 0 && Environment.GetEnvironmentVariable("EVE_PG_URL") is { } url)
            {
                await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url));
                Assert.Empty(await ScratchSchemaActivityAsync(source, schemas));
                foreach (var schema in schemas)
                    await DropScratchSchemaAsync(source, schema);
            }
        }
    }

    [PgFact]
    public async Task Scratch_schema_drop_reports_the_blocking_session_and_recovers_after_it_exits()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL");
        Assert.False(string.IsNullOrWhiteSpace(url), "Scratch-schema cleanup diagnostics need EVE_PG_URL.");
        var schema = $"rfguard_{Guid.NewGuid():N}";
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(url!));
        await using (var createSchema = source.CreateCommand())
        {
            createSchema.CommandText = $"CREATE SCHEMA {schema}";
            await createSchema.ExecuteNonQueryAsync();
        }
        await using (var createTable = source.CreateCommand())
        {
            createTable.CommandText = $"CREATE TABLE {schema}.held (id integer)";
            await createTable.ExecuteNonQueryAsync();
        }

        await using var blocker = await source.OpenConnectionAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        var transactionOpen = true;
        var schemaDropped = false;
        try
        {
            await using (var holdLock = blocker.CreateCommand())
            {
                holdLock.CommandText = $"SELECT count(*) FROM {schema}.held";
                holdLock.Transaction = transaction;
                await holdLock.ExecuteScalarAsync();
            }

            var error = await Assert.ThrowsAsync<Xunit.Sdk.XunitException>(() => DropScratchSchemaAsync(source, schema));
            Assert.Contains($"pid={blocker.ProcessID}", error.Message);
            Assert.Contains(schema, error.Message);

            await transaction.RollbackAsync();
            transactionOpen = false;
            Assert.Empty(await ScratchSchemaActivityAsync(source, [schema]));
            await DropScratchSchemaAsync(source, schema);
            schemaDropped = true;
        }
        finally
        {
            if (transactionOpen)
                await transaction.RollbackAsync();
            if (!schemaDropped)
            {
                await using var drop = source.CreateCommand();
                drop.CommandText = $"DROP SCHEMA IF EXISTS {schema} CASCADE";
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    private static async Task<string[]> ScratchSchemaActivityAsync(NpgsqlDataSource source, IReadOnlyList<string> schemas)
    {
        if (schemas.Count == 0)
            return [];

        await using var command = source.CreateCommand();
        command.CommandText = """
            SELECT format('pid=%s app=%s state=%s xact_age=%s wait=%s/%s query=%s',
                activity.pid,
                coalesce(activity.application_name, ''),
                coalesce(activity.state, ''),
                coalesce(age(now(), activity.xact_start)::text, '-'),
                coalesce(activity.wait_event_type, ''),
                coalesce(activity.wait_event, ''),
                left(coalesce(activity.query, ''), 240))
            FROM pg_stat_activity AS activity
            WHERE activity.datname = current_database()
              AND activity.pid <> pg_backend_pid()
              AND (
                (activity.state IS DISTINCT FROM 'idle' AND EXISTS (
                    SELECT 1 FROM unnest($1::text[]) AS target(schema_name)
                    WHERE position(target.schema_name IN coalesce(activity.query, '')) > 0
                ))
                OR EXISTS (
                    SELECT 1
                    FROM pg_locks AS held
                    JOIN pg_class AS relation ON relation.oid = held.relation
                    JOIN pg_namespace AS namespace ON namespace.oid = relation.relnamespace
                    WHERE held.pid = activity.pid
                      AND held.granted
                      AND namespace.nspname = ANY($1::text[])
                )
              )
            ORDER BY activity.pid
            """;
        command.Parameters.AddWithValue(schemas.ToArray());
        var activity = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            activity.Add(reader.GetString(0));
        return activity.ToArray();
    }

    private static async Task DropScratchSchemaAsync(NpgsqlDataSource source, string schema)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var timeout = connection.CreateCommand())
        {
            timeout.CommandText = "SET LOCAL lock_timeout = '5s'";
            timeout.Transaction = transaction;
            await timeout.ExecuteNonQueryAsync();
        }

        try
        {
            await using var drop = connection.CreateCommand();
            drop.CommandText = $"DROP SCHEMA IF EXISTS {schema} CASCADE";
            drop.Transaction = transaction;
            await drop.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }
        catch (PostgresException error) when (error.SqlState == "55P03")
        {
            await transaction.RollbackAsync();
            var blockers = await ScratchSchemaActivityAsync(source, [schema]);
            var detail = blockers.Length == 0
                ? "No other session with a scratch-schema query or relation lock remained in pg_stat_activity."
                : string.Join("; ", blockers);
            throw new Xunit.Sdk.XunitException(
                $"DROP SCHEMA {schema} remained lock-blocked for 5 seconds (SQLSTATE {error.SqlState}): {detail}");
        }
    }

    private static readonly string[] SchemaVariables =
    [
        "EVE_IDENTITY_SCHEMA", "EVE_GLOBAL_CONFIG_SCHEMA", "EVE_CHARACTERS_SCHEMA", "EVE_INVENTORY_SCHEMA", "EVE_SKILLS_SCHEMA", "EVE_WALLET_SCHEMA",
        "EVE_CONTRACTS_SCHEMA", "EVE_LOGIN_SCHEMA", "EVE_RAFFLE_SCHEMA", "EVE_SKINR_SCHEMA",
        "EVE_PROJECT_DISCOVERY_SCHEMA",
        "EVE_FITTING_SCHEMA", "EVE_NPC_SCHEMA", "EVE_SPACE_SCHEMA", "EVE_GAMESTORE_SCHEMA", "EVE_ASSET_SAFETY_SCHEMA", "EVE_CORPORATIONS_SCHEMA",
        "EVE_MARKET_SCHEMA", "EVE_FLEET_SCHEMA", "EVE_INDUSTRY_SCHEMA", "EVE_SCHEDULER_SCHEMA", "EVE_EVENTS_SCHEMA", "EVE_RELATIONS_SCHEMA",
        "EVE_CONTENT_SCHEMA", "EVE_CRIMEWATCH_SCHEMA", "EVE_STRUCTURES_SCHEMA", "EVE_TRADE_SCHEMA", "EVE_BOOKMARKS_SCHEMA", "EVE_ESS_SCHEMA",
        "EVE_ACCESS_GROUPS_SCHEMA", "EVE_AGENTS_SCHEMA", "EVE_FACTIONWARFARE_SCHEMA", "EVE_INSURGENCY_SCHEMA", "EVE_PLANETS_SCHEMA",
        "EVE_CONTRABAND_SCHEMA", "EVE_WORMHOLE_SCHEMA",
        "EVE_XMPP_SCHEMA",
    ];

    private static async Task<Dictionary<string, string>> SnapshotAsync(NpgsqlDataSource source, IReadOnlyList<string> schemas)
    {
        var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        foreach (var schema in schemas)
        {
            await using var tables = connection.CreateCommand();
            tables.Transaction = transaction;
            tables.CommandText = "SELECT table_name FROM information_schema.tables WHERE table_schema = $1 AND table_type = 'BASE TABLE' ORDER BY table_name";
            tables.Parameters.AddWithValue(schema);
            await using var reader = await tables.ExecuteReaderAsync();
            var names = new List<string>();
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            await reader.DisposeAsync();
            foreach (var table in names)
            {
                var qualified = $"\"{schema.Replace("\"", "\"\"", StringComparison.Ordinal)}\".\"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
                await using var digest = connection.CreateCommand();
                digest.Transaction = transaction;
                digest.CommandText = $"SELECT md5(coalesce(string_agg(to_jsonb(row_data)::text, E'\\n' ORDER BY to_jsonb(row_data)::text), '')) FROM {qualified} AS row_data";
                snapshot[$"{schema}.{table}"] = (string?)await digest.ExecuteScalarAsync() ?? "";
            }
        }
        await transaction.CommitAsync();
        return snapshot;
    }

    private static string[] ChangedTables(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after) =>
        before.Keys.Union(after.Keys, StringComparer.Ordinal)
            .Where(table => !before.TryGetValue(table, out var oldValue) ||
                !after.TryGetValue(table, out var newValue) || !StringComparer.Ordinal.Equals(oldValue, newValue))
            .ToArray();

    private static IReadOnlyList<string> RegisteredMethods(IService service)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<IService>();
        var visited = new HashSet<IService>(ReferenceEqualityComparer.Instance);
        pending.Push(service);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
                continue;
            for (var type = current.GetType(); type is not null && type != typeof(object); type = type.BaseType)
            {
                candidates.UnionWith(MethodNamesByAssembly.GetOrAdd(type.Assembly, AssemblyMethodNames));

                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    var value = field.GetValue(field.IsStatic ? null : current);
                    if (value is IService nested)
                        pending.Push(nested);
                }
            }
        }
        return candidates.Where(service.HasMethod).Order(StringComparer.Ordinal).ToArray();
    }

    private static string[] AssemblyMethodNames(System.Reflection.Assembly assembly)
    {
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException error)
        {
            types = error.Types.OfType<Type>().ToArray();
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                foreach (var attribute in method.GetCustomAttributes<Eve.Services.MethodAttribute>())
                    names.Add(attribute.Name);
                byte[]? body;
                try
                {
                    body = method.GetMethodBody()?.GetILAsByteArray();
                }
                catch (InvalidOperationException)
                {
                    body = null;
                }
                if (body is null)
                    continue;
                for (var offset = 0; offset + 4 < body.Length; offset++)
                {
                    if (body[offset] != 0x72)
                        continue;
                    try
                    {
                        names.Add(method.Module.ResolveString(BitConverter.ToInt32(body, offset + 1)));
                    }
                    catch (ArgumentException)
                    {
                    }
                }
            }
        }
        return names.ToArray();
    }

    private static IReadOnlyList<PyValue> Arguments(int index, Random random, bool longMode) => (index % 7) switch
    {
        0 => [],
        1 => [PyNone.Instance],
        2 => [new PyStr(new string('x', longMode ? 1_048_576 : 65_536))],
        3 => [new PyList(Enumerable.Range(0, longMode ? 16_384 : 1_024)
            .Select(i => (PyValue)new PyLong(i % 2 == 0 ? -i - 1L : long.MaxValue)).ToArray())],
        4 => [new PyList(Enumerable.Range(0, longMode ? 1_024 : 64).Select(i => (PyValue)new PyTuple([
            new PyLong(i % 2 == 0 ? -i - 1L : long.MaxValue), new PyStr("🛰️e\0")
        ])).ToArray())],
        5 => [new PyStr("🛰️�\0é"), new PyDict([
            new(new PyStr("ids"), new PyTuple([new PyLong(long.MinValue), new PyInt(0), new PyInt(-1)])),
            new(new PyStr("value"), new PyReal(random.NextDouble())),
        ]), PyBool.True, new PyTuple([]), new PyInt(0), new PyLong(-1)],
        _ => [new PyDict([
            new(new PyStr("nested"), new PyDict([
                new(new PyStr("ids"), new PyTuple([new PyLong(long.MinValue), new PyInt(0), new PyInt(-1)])),
                new(new PyStr("value"), new PyReal(random.NextDouble())),
            ])),
        ])],
    };

    private static PyValue CallPacket(string service, string method, IReadOnlyList<PyValue> args)
    {
        var source = new PyTuple([new PyInt(MachoAddress.TypeClient), new PyLong(7), new PyInt(9), PyNone.Instance]);
        var body = new PyTuple([new PyInt(1), new PyStr(method), new PyTuple(args), PyNone.Instance]);
        var payload = new PyTuple([new PyTuple([new PyInt(0), new PySubStream(body)])]);
        var head = new PyValue[]
        {
            new PyInt(MachoMessage.CallReq), source, MachoAddress.Any(service).Encode(), new PyInt(9_876_544), payload, PyNone.Instance,
        };
        return new PyObject(new PyStr("carbon.common.script.net.machoNetPacket.CallReq"),
            new PyTuple([.. head, .. Enumerable.Repeat<PyValue>(PyNone.Instance, 14 - head.Length)]));
    }

    private sealed class PacketCapture : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

}
