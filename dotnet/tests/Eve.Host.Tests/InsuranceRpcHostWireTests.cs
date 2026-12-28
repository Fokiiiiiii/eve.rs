using Eve.Characters;
using Eve.Corporations;
using Eve.Data;
using Eve.GameStore;
using Eve.Identity;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Corporations;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.Tests;

[Collection("host-composition")]
public sealed class InsuranceRpcHostWireTests : IAsyncLifetime
{
    private static readonly string[] SchemaVariables =
    [
        "EVE_IDENTITY_SCHEMA", "EVE_GLOBAL_CONFIG_SCHEMA", "EVE_CHARACTERS_SCHEMA", "EVE_INVENTORY_SCHEMA", "EVE_SKILLS_SCHEMA",
        "EVE_WALLET_SCHEMA", "EVE_FITTING_SCHEMA", "EVE_NPC_SCHEMA", "EVE_SPACE_SCHEMA", "EVE_GAMESTORE_SCHEMA",
        "EVE_ASSET_SAFETY_SCHEMA", "EVE_CORPORATIONS_SCHEMA", "EVE_MARKET_SCHEMA", "EVE_FLEET_SCHEMA", "EVE_INDUSTRY_SCHEMA",
        "EVE_SCHEDULER_SCHEMA", "EVE_EVENTS_SCHEMA", "EVE_RELATIONS_SCHEMA", "EVE_CONTENT_SCHEMA", "EVE_CRIMEWATCH_SCHEMA",
        "EVE_STRUCTURES_SCHEMA", "EVE_CONTRACTS_SCHEMA",
    ];

    private readonly string _prefix = "irw" + Guid.NewGuid().ToString("N")[..10];
    private readonly Dictionary<string, string?> _saved = [];
    private readonly List<string> _schemas = [];
    private HostRuntime? _host;

    private string Schema(string variable) =>
        _prefix + "_" + variable["EVE_".Length..^"_SCHEMA".Length].ToLowerInvariant();

    public Task InitializeAsync()
    {
        foreach (var variable in SchemaVariables)
        {
            _saved[variable] = Environment.GetEnvironmentVariable(variable);
            var schema = Schema(variable);
            _schemas.Add(schema);
            Environment.SetEnvironmentVariable(variable, schema);
        }
        foreach (var (name, value) in new[] { ("EVE_SIM", "off"), ("EVE_MARKET_SEED", "skip"), ("EVE_WORMHOLES", "off") })
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.ShutdownAsync();
            _host = null;
        }
        if (Environment.GetEnvironmentVariable("EVE_PG_URL") is { } url)
        {
            await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
            foreach (var schema in _schemas)
            {
                await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
        foreach (var (name, value) in _saved)
            Environment.SetEnvironmentVariable(name, value);
    }

    private sealed class Sink : IPacketSink
    {
        public void Send(PyValue packet) { }
    }

    private static HostSettings Settings() => new(
        "", "disabled", new ClusterOptions { NewCharacterExperienceEnabled = false, NewCharacterExperienceMode = "disabled" },
        new AccountOptions { AutoCreate = true }, StrictRpc: true);

    private static ServiceCall Call(ClientSession session, string method, long id, params PyValue[] args) =>
        new() { Session = session, Method = method, Args = args, CallId = new PyInt(id) };

    private static PyValue Field(PyObject row, string name) =>
        Assert.IsType<PyDict>(row.Args).Entries.Single(entry => JsSemantics.PlainText(entry.Key) == name).Value;

    private static PyValue Field(PyDict row, string name) =>
        row.Entries.Single(entry => JsSemantics.PlainText(entry.Key) == name).Value;

    private static long Integer(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => throw new Xunit.Sdk.XunitException($"Unexpected integer wire type: {value.GetType().Name}"),
    };

    private static long Cents(PyValue amount) => amount switch
    {
        PyInt value => checked(value.Value * 100),
        PyLong value => checked(value.Value * 100),
        PyReal value => checked((long)decimal.Round((decimal)value.Value * 100m, 0, MidpointRounding.AwayFromZero)),
        _ => throw new Xunit.Sdk.XunitException($"Unexpected insurance price type: {amount.GetType().Name}"),
    };

    private sealed class MutableInsurancePrices : IInsuranceReadModel
    {
        public long FullPayoutCents { get; set; }

        public ValueTask<IReadOnlyDictionary<long, long>> GetInsurancePricesCentsAsync(
            IReadOnlyCollection<long> typeIds, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<long, long>>(typeIds.ToDictionary(id => id, _ => FullPayoutCents));

        public ValueTask<IReadOnlyList<InsuranceContractSnapshot>> GetContractsAsync(
            long ownerId, InsuranceOwnerKind ownerKind, long atFileTime, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<InsuranceContractSnapshot?> GetContractForShipAsync(long shipId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [PgFact]
    public async Task Contract_transfer_voids_insurance_and_a_stale_policy_cannot_pay_its_former_owner_after_restart()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        _host = await HostComposition.BuildAsync(Settings());
        var sde = new SdeReader(source);
        var station = (await StationCatalog.LoadAsync(sde)).All.First();
        var characters = new PgCharacterStore(source, Schema("EVE_CHARACTERS_SCHEMA"));
        var wallets = new PgWalletStore(source, Schema("EVE_WALLET_SCHEMA"));
        var skills = new PgSkillStore(source, Schema("EVE_SKILLS_SCHEMA"));
        var inventory = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
        const int shipTypeId = 587;
        async Task<(long Id, ClientSession Session)> CreatePilotAsync(string role)
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var id = await characters.InsertAsync(connection, transaction,
                new NewCharacter(1, $"{role} {_prefix}", 0, 1, 1, 1, 11, 1376, 1000044, null,
                    station.Id, station.SolarSystemId, station.ConstellationId, station.RegionId, null, null));
            await wallets.OpenAsync(connection, transaction, id, 1_000_000m, 0);
            await skills.GrantAsync(connection, transaction, id, [new CharacterSkill(25235, 1, 0)]);
            await transaction.CommitAsync();
            var session = new ClientSession(new Sink()) { CharacterId = id };
            session.Set("charid", new PyLong(id));
            session.Set("corpid", new PyInt(1000044));
            session.Set("stationid", new PyLong(station.Id));
            session.Set("solarsystemid2", new PyInt(station.SolarSystemId));
            return (id, session);
        }

        var seller = await CreatePilotAsync("Insurance seller");
        var buyer = await CreatePilotAsync("Insurance buyer");
        long hull;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            hull = await inventory.CreateAsync(connection, transaction,
                new NewItem(shipTypeId, seller.Id, station.Id, ItemFlags.Hangar, 1, Singleton: true));
            await transaction.CommitAsync();
        }

        var insurance = _host.Registry.Lookup("insuranceSvc")!;
        var price = Cents(await insurance.CallAsync(Call(seller.Session, "GetInsurancePrice", 1, new PyInt(shipTypeId))));
        var quote = InsuranceQuotes.ForFullPayoutValue(price).Single(tier => tier.FractionPercent == 80);
        Assert.Same(PyNone.Instance, await insurance.CallAsync(Call(seller.Session, "InsureShip", 2,
            new PyLong(hull), new PyReal(quote.PremiumCents / 100d), PyBool.False)));

        var contracts = _host.Registry.Lookup("contractProxy")!;
        var info = new PyObjectEx(ObjectExKind.Ex2, Py.Tuple(
            Py.Tuple(new PyToken("contracts.contractStruct.ContractStruct")),
            Py.Dict(("assignedToID", new PyLong(buyer.Id)), ("startStationID", new PyLong(station.Id)),
                ("description", new PyStr("")), ("minutesExpire", new PyInt(1440)), ("price", new PyInt(1000)),
                ("title", new PyStr("")), ("startStationDivision", new PyInt(ItemFlags.Hangar)), ("forCorp", PyBool.False),
                ("destinationID", PyNone.Instance), ("itemList", new PyList([new PyList([new PyLong(hull), new PyInt(1)])])),
                ("isPrivate", PyBool.True), ("requestItemTypeList", new PyList([])), ("contractType", new PyInt(1)),
                ("reward", new PyInt(0)), ("multiContract", PyBool.False), ("collateral", new PyInt(0)),
                ("numDays", new PyInt(0)))), [], []);
        var created = Assert.IsType<PyList>(await contracts.CallAsync(Call(seller.Session, "CreateContract", 3, info)));
        await contracts.CallAsync(Call(buyer.Session, "AcceptContract", 4, Assert.Single(created.Items), PyBool.False));
        Assert.Equal(buyer.Id, (await inventory.GetAsync(hull))!.OwnerId);
        Assert.Empty(Assert.IsType<PyList>(await insurance.CallAsync(Call(seller.Session, "GetContracts", 5))).Items);

        await _host.ShutdownAsync();
        _host = null;
        // Restore the stale policy that an older server could leave behind after the exchange.
        var storeSchema = Schema("EVE_GAMESTORE_SCHEMA");
        await using (var stale = source.CreateCommand($"""
            UPDATE "{storeSchema}"."{PersistenceInsuranceWriteModel.Table}"
            SET doc = (doc - 'invalidatedAt' - 'invalidationReason') || jsonb_build_object('status', 'active')
            WHERE key = $1
            """))
        {
            stale.Parameters.AddWithValue(PersistenceInsuranceWriteModel.ContractKey(hull));
            Assert.Equal(1, await stale.ExecuteNonQueryAsync());
        }
        _host = await HostComposition.BuildAsync(Settings());
        var sellerBalance = (await wallets.GetAsync(seller.Id))!.Isk;
        var buyerBalance = (await wallets.GetAsync(buyer.Id))!.Isk;
        var ships = new Eve.Ships.CharacterShips(source, await Eve.Dogma.DogmaStatic.LoadAsync(sde),
            characters, inventory, skills, new Eve.Fitting.PgModuleStateStore(source, Schema("EVE_FITTING_SCHEMA")));
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await inventory.MoveAsync(connection, transaction, hull, station.SolarSystemId, Eve.Ships.CharacterShips.InSpaceFlag);
            await characters.SetShipAsync(connection, transaction, buyer.Id, hull);
            await transaction.CommitAsync();
        }
        var death = await ships.DestroyShipAsync(buyer.Id, hull, null, "contract insurance regression");
        Assert.NotNull(death);
        Assert.Null(await inventory.GetAsync(hull));
        var service = Assert.IsType<InsuranceService>(_host.Registry.Lookup("insuranceSvc"));
        var loss = new InsuranceLossSettlementRequest(hull, hull, DateTimeOffset.UtcNow.ToFileTime(),
            false, death.Ship.OwnerId, 0, death.Ship.TypeId);
        var settled = await service.SettleShipLossAsync(loss, CancellationToken.None);
        Assert.Equal((InsuranceMutationStatus.Applied, buyer.Id, price * 40 / 100),
            (settled.Status, settled.RelatedOwnerId, settled.AmountCents));
        Assert.Equal(sellerBalance, (await wallets.GetAsync(seller.Id))!.Isk);
        Assert.Equal(buyerBalance + settled.AmountCents / 100m, (await wallets.GetAsync(buyer.Id))!.Isk);
    }

    [PgFact]
    public async Task A_purchased_policy_pays_the_agreed_payout_after_the_hull_price_changes()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        await store.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, _prefix);
        var inventorySchema = Schema("EVE_INVENTORY_SCHEMA");
        var walletSchema = Schema("EVE_WALLET_SCHEMA");
        await PgItemStore.MigrateAsync(source, inventorySchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        var items = new PgItemStore(source, inventorySchema);
        var wallets = new PgWalletStore(source, walletSchema);
        var prices = new MutableInsurancePrices { FullPayoutCents = 100_000 };
        var writer = new PersistenceInsuranceWriteModel(source, items, store, owner.Fence,
            new WalletTransactions(source, walletSchema), prices, (_, _, _, _, _, _) => Task.CompletedTask, () => 1);
        await writer.MigrateLegacyRowsAsync();
        long ship;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await wallets.OpenAsync(connection, transaction, 400, 10_000, 0);
            ship = await items.CreateAsync(connection, transaction, new NewItem(587, 400, 500, ItemFlags.Hangar, 1, true));
            await transaction.CommitAsync();
        }

        var quote = InsuranceQuotes.ForFullPayoutValue(prices.FullPayoutCents).Single(tier => tier.FractionPercent == 80);
        var purchase = await writer.InsureShipAsync(new(new(400, 0, 0, 500, 0, 0), ship,
            quote.PremiumCents, false, false, 1, 100), CancellationToken.None);
        Assert.Equal(InsuranceMutationStatus.Applied, purchase.Status);

        prices.FullPayoutCents = 200_000;
        var loss = new InsuranceLossSettlementRequest(20, ship, 50, false, 400, 0, 587);
        var settled = await writer.SettleShipLossAsync(loss, CancellationToken.None);
        Assert.Equal((InsuranceMutationStatus.Applied, quote.PayoutCents), (settled.Status, settled.AmountCents));
        Assert.Equal(10_000m + (quote.PayoutCents - quote.PremiumCents) / 100m, (await wallets.GetAsync(400))!.Isk);
    }

    [PgFact]
    public async Task Two_escrow_transfers_void_both_legacy_policies_and_preserve_prior_settlements()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        await store.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, _prefix);
        await PgItemStore.MigrateAsync(source, Schema("EVE_INVENTORY_SCHEMA"));
        var items = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
        var reads = new PersistenceInsuranceReadModel(source, store, new ItemTypeCatalog(new SdeReader(source)));
        var notifications = new List<(long Recipient, long Ship, decimal Amount, bool Basic, long Loss)>();
        var walletSchema = Schema("EVE_WALLET_SCHEMA");
        await PgWalletStore.MigrateAsync(source, walletSchema);
        var wallets = new PgWalletStore(source, walletSchema);
        var writer = new PersistenceInsuranceWriteModel(source, items, store, owner.Fence,
            new WalletTransactions(source, walletSchema), reads, (recipient, ship, amount, basic, loss, _) =>
            {
                notifications.Add((recipient, ship, amount, basic, loss));
                return Task.CompletedTask;
            }, () => 1);
        items.ShipInsuranceInvalidator = writer;
        long first;
        long second;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var hull = new NewItem(587, 100, 200, ItemFlags.Hangar, 1, true);
            await wallets.OpenAsync(connection, transaction, 100, 10, 0);
            await wallets.OpenAsync(connection, transaction, 300, 20, 0);
            first = await items.CreateAsync(connection, transaction, hull);
            second = await items.CreateAsync(connection, transaction, hull);
            await transaction.CommitAsync();
        }
        var policies = System.Text.Json.JsonSerializer.Serialize(new[] { first, second }.ToDictionary(id => id,
            id => new { contractID = id + 100, shipID = id, ownerID = 100, typeID = 587, fraction = 1, startDate = 1, endDate = 100, status = "active" }));
        await store.ApplyChangesAsync("insuranceContracts",
            [new RowUpsert("contractsByShipID", policies),
             new RowUpsert("settlementsByLossID", """{"19":{"shipID":19,"ownerID":100,"amountCents":12}}""")], [], owner.Fence);
        await writer.MigrateLegacyRowsAsync();
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            foreach (var id in new[] { first, second })
                await items.MoveToOwnerAsync(connection, transaction, id, 300, 400, 0);
            await transaction.CommitAsync();
        }
        foreach (var id in new[] { first, second })
        {
            var contract = await reads.GetContractForShipAsync(id, CancellationToken.None);
            Assert.Equal(id, contract?.ShipId);
            Assert.Equal("void", contract?.Status);
        }
        Assert.Empty(await reads.GetContractsAsync(100, InsuranceOwnerKind.Character, 1, CancellationToken.None));
        Assert.Null(await reads.GetContractForShipAsync(long.MaxValue, CancellationToken.None));
        Assert.Empty(await reads.GetContractsAsync(100, InsuranceOwnerKind.Corporation, 1, CancellationToken.None));
        Assert.Empty(await reads.GetContractsAsync(101, InsuranceOwnerKind.Character, 1, CancellationToken.None));
        await using (var index = source.CreateCommand("SELECT to_regclass($1) IS NOT NULL"))
        {
            index.Parameters.AddWithValue($"{store.Schema}.insurance_contracts_owner");
            Assert.Equal(true, await index.ExecuteScalarAsync());
        }
        await writer.MigrateLegacyRowsAsync();
        var replay = await writer.SettleShipLossAsync(new(19, 19, 1, false, 100, 0), CancellationToken.None);
        Assert.Equal((InsuranceMutationStatus.AlreadyApplied, 12L), (replay.Status, replay.AmountCents));
        Assert.Equal("19", Assert.Single(await store.LoadRowsAsync("insuranceSettlements")).Key);
        var rows = await store.LoadRowsAsync("insuranceContracts");
        Assert.DoesNotContain(rows, row => row.Key == "settlementsByLossID");
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(Math.Max(first, second) + 100),
            Assert.Single(rows, row => row.Key == "lastContractID").Json);

        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await items.DeleteAsync(connection, transaction, first);
            await transaction.CommitAsync();
        }
        var loss = new InsuranceLossSettlementRequest(20, first, 50, false, 300, 0, 587);
        var settled = await writer.SettleShipLossAsync(loss, CancellationToken.None);
        var price = (await reads.GetInsurancePricesCentsAsync([587], CancellationToken.None))[587];
        Assert.Equal((InsuranceMutationStatus.Applied, 300L, price * 40 / 100),
            (settled.Status, settled.RelatedOwnerId, settled.AmountCents));
        var payout = settled.AmountCents / 100m;
        Assert.Equal(10m, (await wallets.GetAsync(100))!.Isk);
        Assert.Equal(20m + payout, (await wallets.GetAsync(300))!.Isk);
        Assert.Equal((300L, first, payout, true, 20L), Assert.Single(notifications, n => n.Loss == 20));
    }

    [PgFact]
    public async Task Contract_list_filters_status_and_filetime_in_the_store_without_removing_history()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        await store.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, _prefix);
        await store.EnsureTableAsync(PersistenceInsuranceWriteModel.Table);
        var reads = new PersistenceInsuranceReadModel(source, store, new ItemTypeCatalog(new SdeReader(source)));
        var rows = new[] { "active", "paid", "void", " Active ", "" }.Select((status, i) => new RowUpsert(
            PersistenceInsuranceWriteModel.ContractKey(i + 1), System.Text.Json.JsonSerializer.Serialize(
                new { status, shipID = i + 1, ownerID = 100, typeID = 587, fraction = 1, startDate = "50", endDate = 60 }))).ToArray();
        await store.ApplyChangesAsync(PersistenceInsuranceWriteModel.Table,
            [.. rows, new RowUpsert(PersistenceInsuranceWriteModel.ContractKey(6),
                """{"ownerID":100,"typeID":587,"fraction":1,"startDate":50,"endDate":"9223372036854775808"}""")], [], owner.Fence);

        async Task<long[]> ListAt(long time) =>
            (await reads.GetContractsAsync(100, InsuranceOwnerKind.Character, time, CancellationToken.None))
                .Select(row => row.ShipId).Order().ToArray();
        Assert.Empty(await ListAt(49));
        Assert.Equal(new long[] { 1, 4, 5 }, await ListAt(50));
        Assert.Empty(await ListAt(60));
        Assert.Equal("paid", (await reads.GetContractForShipAsync(2, CancellationToken.None))?.Status);
    }

    [Fact]
    public void Loss_jobs_run_immediately_and_use_simulation_time_for_policy_coverage()
    {
        const long now = 100_000;
        var lossTime = Py.FileTimeFromUnixMs(now - 1) + 9_999;
        var loss = new ShipLoss(10, 20, 587, ShipLossCause.Npc, 30_000_142, 0) { OccurredAtFiletime = lossTime };
        var job = InsuranceSettlementJob.Spec(loss, now);
        var payload = Assert.IsType<InsuranceLossSettlementRequest>(job.Payload);
        var policy = new InsuranceContractSnapshot(1, loss.ShipId, loss.ShipTypeId, loss.CharacterId,
            InsuranceOwnerKind.Character, 1, lossTime - 10_000, lossTime + 1, "active");
        Assert.Equal(now, job.RunAtMs);
        Assert.Equal(lossTime, payload.LossDateFileTime);
        Assert.Equal(10_000, InsuranceQuotes.PayoutForLoss(10_000, policy, payload.LossDateFileTime, false));
        Assert.Equal(4_000, InsuranceQuotes.PayoutForLoss(10_000, policy, Py.FileTimeFromUnixMs(job.RunAtMs), false));
        Assert.Equal(Py.FileTimeFromUnixMs(now), Assert.IsType<InsuranceLossSettlementRequest>(
            InsuranceSettlementJob.Spec(loss with { OccurredAtFiletime = 0 }, now).Payload).LossDateFileTime);
    }

    [PgFact]
    public async Task Committed_loss_retries_after_restart_and_credits_the_wallet_once()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var jobs = Schema("EVE_SCHEDULER_SCHEMA");
        var walletSchema = Schema("EVE_WALLET_SCHEMA");
        await DurableScheduler.MigrateAsync(source, jobs);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await PgItemStore.MigrateAsync(source, Schema("EVE_INVENTORY_SCHEMA"));
        await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        await store.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, _prefix);
        var time = 100_000L;
        var loss = new ShipLoss(100, 200, 587, ShipLossCause.Npc, 300, 0)
        {
            OccurredAtFiletime = Py.FileTimeFromUnixMs(time - 10) + 1,
        };
        var reads = new PersistenceInsuranceReadModel(source, store, new ItemTypeCatalog(new SdeReader(source)));
        var notified = 0;
        var items = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
        var purchases = new List<InsuranceMutationStatus>();
        long otherShipId = 0;
        var price = (await reads.GetInsurancePricesCentsAsync([587], CancellationToken.None))[587];
        var premium = InsuranceQuotes.ForFullPayoutValue(price).First().PremiumCents;
        PersistenceInsuranceWriteModel writer = null!;
        writer = new PersistenceInsuranceWriteModel(source, items, store, owner.Fence,
            new WalletTransactions(source, walletSchema), reads, async (_, _, _, _, _, token) =>
            {
                // Both the original notification and its retry must allow another pilot to insure a ship.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var purchase = await writer.InsureShipAsync(new(new(400, 0, 0, 500, 0, 0), otherShipId,
                    premium, false, false, 1, 100), timeout.Token);
                purchases.Add(purchase.Status);
                if (++notified == 1) throw new IOException("Notification unavailable");
            }, () => time);
        await writer.MigrateLegacyRowsAsync();
        var policy = System.Text.Json.JsonSerializer.Serialize(new
        {
            contractID = 1, shipID = loss.ShipId, ownerID = loss.CharacterId, typeID = loss.ShipTypeId,
            fraction = 1, status = "active",
            startDate = loss.OccurredAtFiletime - 1, endDate = loss.OccurredAtFiletime + 1,
        });
        await store.ApplyChangesAsync(PersistenceInsuranceWriteModel.Table,
            [new RowUpsert(PersistenceInsuranceWriteModel.ContractKey(loss.ShipId), policy),
             new RowUpsert("lastContractID", "1")], [], owner.Fence);
        var wallets = new PgWalletStore(source, walletSchema);
        await using (var scheduler = new DurableScheduler(source, () => time, schema: jobs))
        await using (var connection = await source.OpenConnectionAsync())
        {
            await using (var rolledBack = await connection.BeginTransactionAsync())
            {
                await InsuranceSettlementJob.ScheduleAsync(scheduler, connection, rolledBack, loss, time, CancellationToken.None);
                await rolledBack.RollbackAsync();
            }
            Assert.Null(await scheduler.FindAsync(InsuranceSettlementJob.Kind, "ship:200"));
            await using var transaction = await connection.BeginTransactionAsync();
            await InsuranceSettlementJob.ScheduleAsync(scheduler, connection, transaction, loss, time, CancellationToken.None);
            await transaction.CommitAsync();
        }
        await using var restarted = new DurableScheduler(source, () => time, schema: jobs);
        InsuranceSettlementJob.Register(restarted, writer.SettleDurableLossAsync);
        Assert.Equal(1, await restarted.RunDueAsync());
        var unpaid = Assert.IsType<JobInfo>(await restarted.FindAsync(InsuranceSettlementJob.Kind, "ship:200"));
        Assert.Empty(await store.LoadRowsAsync("insuranceSettlements"));
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await wallets.OpenAsync(connection, transaction, loss.CharacterId, 0, 0);
            await wallets.OpenAsync(connection, transaction, 400, premium / 100m, 0);
            otherShipId = await items.CreateAsync(connection, transaction, new NewItem(587, 400, 500, ItemFlags.Hangar, 1, true));
            await transaction.CommitAsync();
        }
        time = unpaid.RunAtMs;
        Assert.Equal(1, await restarted.RunDueAsync());
        var pending = Assert.IsType<JobInfo>(await restarted.FindAsync(InsuranceSettlementJob.Kind, "ship:200"));
        var balance = (await wallets.GetAsync(loss.CharacterId))!.Isk;
        Assert.Equal(price / 100m, balance);
        time = pending.RunAtMs;
        Assert.Equal(1, await restarted.RunDueAsync());
        Assert.Null(await restarted.FindAsync(InsuranceSettlementJob.Kind, "ship:200"));
        Assert.Equal(2, notified);
        Assert.Equal(new[] { InsuranceMutationStatus.Applied, InsuranceMutationStatus.AlreadyInsured }, purchases);
        Assert.Equal(balance, (await wallets.GetAsync(loss.CharacterId))!.Isk);
        Assert.Equal("200", Assert.Single(await store.LoadRowsAsync("insuranceSettlements")).Key);
    }

    [PgFact]
    public async Task Purchase_rechecks_assembly_and_accepts_only_cargo_in_the_docked_active_ship()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var walletSchema = Schema("EVE_WALLET_SCHEMA");
        await PgWalletStore.MigrateAsync(source, walletSchema);
        var inventorySchema = Schema("EVE_INVENTORY_SCHEMA");
        await PgItemStore.MigrateAsync(source, inventorySchema);
        var items = new PgItemStore(source, inventorySchema);
        await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        await store.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, _prefix);
        var reads = new PersistenceInsuranceReadModel(source, store, new ItemTypeCatalog(new SdeReader(source)));
        const long now = 1_700_000_000_000, characterId = 100, stationId = 60000004;
        const int hullType = 587, carrierType = 28606;
        const decimal openingBalance = 1_000_000m;
        var wallets = new PgWalletStore(source, walletSchema);
        var writer = new PersistenceInsuranceWriteModel(source, items, store, owner.Fence, new WalletTransactions(source, walletSchema),
            reads, (_, _, _, _, _, _) => Task.CompletedTask, () => now);
        await writer.MigrateLegacyRowsAsync();
        long carrier, cargoHull, packagedHull, otherCargo;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await wallets.OpenAsync(connection, transaction, characterId, openingBalance, 0);
            Task<long> Create(int type, long location, int flag) =>
                items.CreateAsync(connection, transaction, new NewItem(type, characterId, location, flag, Singleton: true));
            carrier = await Create(carrierType, stationId, ItemFlags.Hangar);
            var otherCarrier = await Create(carrierType, stationId, ItemFlags.Hangar);
            cargoHull = await Create(hullType, carrier, Eve.Ships.CharacterShips.CargoFlag);
            otherCargo = await Create(hullType, otherCarrier, Eve.Ships.CharacterShips.CargoFlag);
            packagedHull = await Create(hullType, stationId, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }

        IService service = new InsuranceService(reads, () => now, writer);
        var session = new ClientSession { SessionId = 1, CharacterId = characterId };
        session.Set("stationid", new PyInt(stationId));
        session.Set("shipid", new PyLong(carrier));
        var price = Cents(await service.CallAsync(Call(session, "GetInsurancePrice", 1, new PyInt(hullType))));
        var quote = InsuranceQuotes.ForFullPayoutValue(price).First();
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.False((await items.RepackageAsync(connection, transaction, packagedHull, ship: true))!.Singleton);
            await transaction.CommitAsync();
        }

        Task<PyValue> Buy(long id) => service.CallAsync(Call(session, "InsureShip", 2,
            new PyLong(id), new PyReal(quote.PremiumCents / 100d), PyBool.False)).AsTask();
        foreach (var invalid in new[] { packagedHull, otherCargo })
        {
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => Buy(invalid));
            Assert.Equal("InsCouldNotFindItem", refusal.Error.UserErrorMessage);
            Assert.Null(await reads.GetContractForShipAsync(invalid, CancellationToken.None));
        }
        Assert.Equal(openingBalance, (await wallets.GetAsync(characterId))!.Isk);
        Assert.Same(PyNone.Instance, await Buy(cargoHull));
        Assert.Equal(openingBalance - quote.PremiumCents / 100m, (await wallets.GetAsync(characterId))!.Isk);
        Assert.Equal(characterId, (await reads.GetContractForShipAsync(cargoHull, CancellationToken.None))?.OwnerId);
    }

    [PgFact]
    public async Task Contract_notices_follow_committed_purchases_replacement_repackaging_and_expiry()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var jobSchema = Schema("EVE_SCHEDULER_SCHEMA");
        var walletSchema = Schema("EVE_WALLET_SCHEMA");
        var inventorySchema = Schema("EVE_INVENTORY_SCHEMA");
        await DurableScheduler.MigrateAsync(source, jobSchema);
        await PgWalletStore.MigrateAsync(source, walletSchema);
        await PgItemStore.MigrateAsync(source, inventorySchema);
        var items = new PgItemStore(source, inventorySchema);
        await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        await store.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, _prefix);
        const long actorId = 100, corporationId = 101, stationId = 60000004;
        var time = 100_000L;
        await using var scheduler = new DurableScheduler(source, () => time, schema: jobSchema);
        var notices = new InsuranceContractNotifications(scheduler);
        var reads = new PersistenceInsuranceReadModel(source, store, new ItemTypeCatalog(new SdeReader(source)));
        var writer = new PersistenceInsuranceWriteModel(source, items, store, owner.Fence, new WalletTransactions(source, walletSchema),
            reads, (_, _, _, _, _, _) => Task.CompletedTask, () => time, notices: notices);
        items.ShipInsuranceInvalidator = writer;
        await writer.MigrateLegacyRowsAsync();
        var wallets = new PgWalletStore(source, walletSchema);
        long personalHull, corporationHull;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await wallets.OpenAsync(connection, transaction, actorId, 1_000_000, 0);
            await wallets.OpenAsync(connection, transaction, corporationId, 1_000_000, 0);
            personalHull = await items.CreateAsync(connection, transaction, new NewItem(587, actorId, stationId, ItemFlags.Hangar, Singleton: true));
            corporationHull = await items.CreateAsync(connection, transaction,
                new NewItem(587, corporationId, stationId, ItemFlags.CorpSAG1, Singleton: true));
            await transaction.CommitAsync();
        }

        var price = (await reads.GetInsurancePricesCentsAsync([587], CancellationToken.None))[587];
        var premium = InsuranceQuotes.ForFullPayoutValue(price).First().PremiumCents;
        var actor = new InsuranceActorSnapshot(actorId, corporationId, CorporationRoles.Accountant, stationId, 0, 0);
        var start = Py.FileTimeFromUnixMs(time);
        var end = Py.FileTimeFromUnixMs(time + 10);
        var purchase = new InsurancePurchaseCommand(actor, personalHull, premium, false, false, start, end);
        Assert.Equal(InsuranceMutationStatus.Applied, (await writer.InsureShipAsync(purchase, CancellationToken.None)).Status);
        Assert.Equal(InsuranceMutationStatus.Applied, (await writer.InsureShipAsync(
            purchase with { ReplaceExisting = true }, CancellationToken.None)).Status);
        Assert.Equal(InsuranceMutationStatus.Applied, (await writer.InsureShipAsync(
            purchase with { ShipId = corporationHull, IsCorporation = true }, CancellationToken.None)).Status);

        async Task Repackage(bool commit)
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.NotNull(await items.RepackageAsync(connection, transaction, corporationHull, ship: true));
            if (commit)
                await transaction.CommitAsync();
        }
        await Repackage(commit: false);
        await using var restarted = new DurableScheduler(source, () => time, schema: jobSchema);
        var delivered = new System.Collections.Concurrent.ConcurrentQueue<InsuranceContractNotice>();
        new InsuranceContractNotifications(restarted).Register(writer.QueueExpiredNoticeAsync, (notice, _) =>
        {
            delivered.Enqueue(notice);
            return Task.CompletedTask;
        });
        Assert.Equal(3, await restarted.RunDueAsync());
        Assert.All(delivered, notice =>
        {
            Assert.Equal(InsuranceContractNotice.Issued, notice.NotificationType);
            Assert.Equal(actorId, notice.RecipientId);
        });
        await Repackage(commit: true);
        Assert.Equal(1, await restarted.RunDueAsync());
        var invalidated = Assert.Single(delivered, notice => notice.NotificationType == InsuranceContractNotice.Invalidated);
        Assert.Equal((corporationHull, actorId, (int?)3), (invalidated.ShipId, invalidated.RecipientId, invalidated.Reason));
        time += 10;
        await restarted.RunDueAsync();
        var expired = Assert.Single(delivered, notice => notice.NotificationType == InsuranceContractNotice.Expired);
        Assert.Equal(personalHull, expired.ShipId);
        Assert.Equal((await reads.GetContractForShipAsync(personalHull, CancellationToken.None))?.ContractId, expired.ContractId);
        Assert.Equal(0, await restarted.RunDueAsync());
        Assert.Equal(delivered.Count, delivered.Select(notice => notice.Key).Distinct().Count());
    }

    [PgFact]
    public async Task Insurance_uses_SDE_prices_for_purchase_and_loss_without_a_seeded_price_table()
    {
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL")!;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
        const int rifterTypeId = 587;
        const int ospreyTypeId = 620;
        const int tritaniumTypeId = 34;
        const long fullInsurancePriceCents = 40_000_000;
        const decimal characterInsuranceBalance = 1_000_000m;
        const decimal corporationWalletFunding = 1_000_000m;
        _host = await HostComposition.BuildAsync(Settings());
        var insurance = _host.Registry.Lookup("insuranceSvc") ?? throw new InvalidOperationException("insuranceSvc is not registered");
        foreach (var method in new[] { "GetContractForShip", "GetContracts", "GetInsurancePrice", "GetInsurancePrices", "InsureShip", "UnInsureShip" })
            Assert.True(insurance.HasMethod(method), method);

        var station = (await StationCatalog.LoadAsync(new SdeReader(source))).All.First();
        var walletSchema = Schema("EVE_WALLET_SCHEMA");
        var characters = new PgCharacterStore(source, Schema("EVE_CHARACTERS_SCHEMA"));
        var founderWallets = new PgWalletStore(source, walletSchema);
        var skills = new PgSkillStore(source, Schema("EVE_SKILLS_SCHEMA"));
        long characterId;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            characterId = await characters.InsertAsync(connection, transaction,
                new NewCharacter(1, "Insurance Wire Pilot " + Guid.NewGuid().ToString("N")[..8], 0, 1, 1, 1, 11, 1376,
                    1000044, null, station.Id, station.SolarSystemId, station.ConstellationId, station.RegionId, null, null));
            await skills.GrantAsync(connection, transaction, characterId, [new CharacterSkill(3363, 1, 0)]);
            await founderWallets.OpenAsync(connection, transaction, characterId,
                CorporationStore.CorporationFoundingCost + corporationWalletFunding + characterInsuranceBalance, 0);
            await transaction.CommitAsync();
        }

        var walletTransactions = new WalletTransactions(source, walletSchema);
        var corporations = new CorporationStore(source, characters, founderWallets, walletTransactions, skills,
            () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Schema("EVE_CORPORATIONS_SCHEMA"));
        var corporation = await corporations.CreateAsync(characterId,
            new NewCorporation($"Insurance Wire {_prefix}", $"I{_prefix[^4..].ToUpperInvariant()}", "", "", 0.05m),
            $"insurance-wire:{_prefix}");
        var corporationId = corporation.Id;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await walletTransactions.TransferAsync(connection, transaction, characterId, corporationId,
                corporationWalletFunding, 0, "Insurance test corporation funding",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), $"insurance-funding:{_prefix}");
            await transaction.CommitAsync();
        }
        Assert.Equal(characterInsuranceBalance, (await founderWallets.GetAsync(characterId))!.Isk);
        Assert.Equal(corporationWalletFunding, (await founderWallets.GetAsync(corporationId))!.Isk);

        long shipId;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            shipId = await new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA")).CreateAsync(
                connection, transaction, new NewItem(rifterTypeId, characterId, station.Id, ItemFlags.Hangar, 1, Singleton: true));
            await transaction.CommitAsync();
        }

        var session = new ClientSession(new Sink()) { SessionId = 4103, CharacterId = characterId };
        session.Set("charid", new PyInt(characterId));
        session.Set("stationid", new PyLong(station.Id));
        session.Set("solarsystemid2", new PyInt(station.SolarSystemId));

        var price = await insurance.CallAsync(Call(session, "GetInsurancePrice", 1, new PyInt(rifterTypeId)));
        var prices = Assert.IsType<PyDict>(await insurance.CallAsync(
            Call(session, "GetInsurancePrices", 2, new PyList([new PyInt(rifterTypeId), new PyInt(ospreyTypeId), new PyInt(tritaniumTypeId)]))));
        Assert.Equal(Cents(price), Cents(Assert.Single(prices.Entries, entry => Integer(entry.Key) == rifterTypeId).Value));
        Assert.Equal(640_000_000L, Cents(Assert.Single(prices.Entries, entry => Integer(entry.Key) == ospreyTypeId).Value));
        Assert.Equal(0L, Cents(Assert.Single(prices.Entries, entry => Integer(entry.Key) == tritaniumTypeId).Value));
        Assert.Equal(fullInsurancePriceCents, Cents(price));
        Assert.Same(PyNone.Instance, await insurance.CallAsync(Call(session, "GetContractForShip", 3, new PyLong(shipId))));
        Assert.Empty(Assert.IsType<PyList>(await insurance.CallAsync(Call(session, "GetContracts", 4))).Items);

        var quote = Assert.Single(InsuranceQuotes.ForFullPayoutValue(Cents(price)), item => item.FractionPercent == 50);
        Assert.Same(PyNone.Instance, await insurance.CallAsync(Call(session, "InsureShip", 5, new PyLong(shipId),
            new PyReal(quote.PremiumCents / 100d), PyBool.False)));
        var contract = Assert.IsType<PyObject>(await insurance.CallAsync(Call(session, "GetContractForShip", 6, new PyLong(shipId))));
        Assert.Equal(shipId, Integer(Field(contract, "shipID")));
        Assert.Equal(new PyInt(rifterTypeId), Field(contract, "typeID"));
        Assert.Equal(new PyInt(characterId), Field(contract, "ownerID"));
        Assert.Equal(new PyReal(0.5), Field(contract, "fraction"));
        Assert.Equal(
            new[] { "contractID", "shipID", "typeID", "ownerID", "fraction", "startDate", "endDate" },
            Assert.IsType<PyDict>(contract.Args).Entries.Select(entry => JsSemantics.PlainText(entry.Key)));
        var contracts = Assert.IsType<PyList>(await insurance.CallAsync(Call(session, "GetContracts", 7)));
        var listedContract = Assert.IsType<PyObject>(Assert.Single(contracts.Items));
        Assert.Equal(Field(contract, "contractID"), Field(listedContract, "contractID"));
        Assert.Equal(Field(contract, "shipID"), Field(listedContract, "shipID"));

        long corporationShipId;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            corporationShipId = await new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA")).CreateAsync(
                connection, transaction,
                new NewItem(rifterTypeId, corporationId, station.Id, ItemFlags.CorpSAG1, 1, Singleton: true));
            await transaction.CommitAsync();
        }
        Assert.Null(await new Eve.Corporations.CorporationOfficeStore(source, Schema("EVE_CORPORATIONS_SCHEMA"))
            .ActiveAtStationAsync(corporationId, station.Id));
        var corporationSession = new ClientSession(new Sink()) { SessionId = 4104, CharacterId = characterId };
        corporationSession.Set("charid", new PyInt(characterId));
        await new CorporationLoginHook(corporations, characters).OnCharacterEnteredAsync(corporationSession, characterId, default);
        Assert.Equal(corporationId, corporationSession.GetInt("corpid"));
        Assert.NotEqual(0L, Assert.IsType<PyLong>(corporationSession.Get("corprole")).Value & CorporationRoles.Accountant);
        corporationSession.Set("stationid", new PyLong(station.Id));
        corporationSession.Set("solarsystemid2", new PyInt(station.SolarSystemId));
        Assert.Same(PyNone.Instance, await insurance.CallAsync(Call(corporationSession, "InsureShip", 21,
            new PyLong(corporationShipId), new PyReal(quote.PremiumCents / 100d), PyBool.True)));
        var corporationContract = Assert.IsType<PyObject>(
            await insurance.CallAsync(Call(corporationSession, "GetContractForShip", 22, new PyLong(corporationShipId))));
        Assert.Equal(new PyInt(corporationId), Field(corporationContract, "ownerID"));

        await _host.ShutdownAsync();
        _host = await HostComposition.BuildAsync(Settings());
        insurance = _host.Registry.Lookup("insuranceSvc") ?? throw new InvalidOperationException("insuranceSvc is not registered");
        var persistedContract = Assert.IsType<PyObject>(
            await insurance.CallAsync(Call(session, "GetContractForShip", 15, new PyLong(shipId))));
        Assert.Equal(Field(contract, "contractID"), Field(persistedContract, "contractID"));
        var persistedContracts = Assert.IsType<PyList>(await insurance.CallAsync(Call(session, "GetContracts", 16)));
        Assert.Equal(Field(contract, "contractID"),
            Field(Assert.IsType<PyObject>(Assert.Single(persistedContracts.Items)), "contractID"));

        var duplicate = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            insurance.CallAsync(Call(session, "InsureShip", 17, new PyLong(shipId),
                new PyReal(quote.PremiumCents / 100d), PyBool.False)).AsTask());
        Assert.Equal("InsureShipFailedSingleContract", duplicate.Error.UserErrorMessage);

        Assert.Same(PyNone.Instance, await insurance.CallAsync(new ServiceCall
        {
            Session = session,
            Method = "InsureShip",
            Args = [new PyLong(shipId), new PyReal(quote.PremiumCents / 100d), PyBool.False],
            Kwargs = new PyDict([new(new PyStr("voidOld"), PyBool.True)]),
            CallId = new PyInt(18),
        }));
        var replacement = Assert.IsType<PyObject>(await insurance.CallAsync(Call(session, "GetContractForShip", 19, new PyLong(shipId))));
        Assert.NotEqual(Field(contract, "contractID"), Field(replacement, "contractID"));
        var replacementContracts = Assert.IsType<PyList>(await insurance.CallAsync(Call(session, "GetContracts", 20)));
        Assert.Single(replacementContracts.Items);

        long payoutShipId;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            payoutShipId = await new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA")).CreateAsync(
                connection, transaction, new NewItem(rifterTypeId, characterId, station.Id, ItemFlags.Hangar, 1, Singleton: true));
            await transaction.CommitAsync();
        }
        var payoutQuote = Assert.Single(InsuranceQuotes.ForFullPayoutValue(Cents(price)), item => item.FractionPercent == 50);
        Assert.Same(PyNone.Instance, await insurance.CallAsync(Call(session, "InsureShip", 24, new PyLong(payoutShipId),
            new PyReal(payoutQuote.PremiumCents / 100d), PyBool.False)));
        var lossFileTime = DateTimeOffset.UtcNow.ToFileTime();
        var inventory = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
        async Task RemoveDestroyedHull(long id)
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await inventory.DeleteAsync(connection, transaction, id);
            await transaction.CommitAsync();
        }
        await RemoveDestroyedHull(payoutShipId);
        var walletStore = new PgWalletStore(source, Schema("EVE_WALLET_SCHEMA"));
        var walletBeforeLoss = (await walletStore.GetAsync(characterId))!.Isk;
        var loss = new InsuranceLossSettlementRequest(9_000_000_000_000L + payoutShipId, payoutShipId, lossFileTime,
            IsConcordDestruction: false, FinalOwnerId: characterId, FinalOwnerCorporationId: 0, ShipTypeId: rifterTypeId);
        var insuranceWriter = (InsuranceService)insurance;
        var settlement = await insuranceWriter.SettleShipLossAsync(loss, CancellationToken.None);
        Assert.Equal(InsuranceMutationStatus.Applied, settlement.Status);
        Assert.Equal(payoutQuote.PayoutCents, settlement.AmountCents);
        Assert.Equal(walletBeforeLoss + settlement.AmountCents / 100m, (await walletStore.GetAsync(characterId))!.Isk);
        var journal = await new WalletTransactions(source, Schema("EVE_WALLET_SCHEMA")).JournalAsync(characterId);
        var premiumEntry = Assert.Single(journal, entry => entry is
            { RefTypeId: 19, Reason: "Insurance premium", ReferenceId: { } referenceId } &&
            referenceId == -payoutShipId && entry.Amount == -payoutQuote.PremiumCents / 100m &&
            entry.OperationKey.StartsWith($"insurance:premium:{payoutShipId}:", StringComparison.Ordinal));
        var payoutEntry = Assert.Single(journal, entry => entry is
            { RefTypeId: 19, Reason: "Insurance payout", ReferenceId: rifterTypeId } &&
            entry.Amount == payoutQuote.PayoutCents / 100m);
        Assert.Equal(1_000_113L, premiumEntry.CounterpartyId);
        Assert.Equal(1_000_113L, payoutEntry.CounterpartyId);

        var account = _host.Registry.Lookup("account")
            ?? throw new InvalidOperationException("account is not registered");
        var entryMonth = DateTimeOffset.FromUnixTimeMilliseconds(premiumEntry.TimeMs).UtcDateTime;
        var returnedJournal = Assert.IsType<PyList>(await account.CallAsync(Call(session, "GetTransactions", 28,
            new PyInt(1000), new PyInt(entryMonth.Year), new PyInt(entryMonth.Month), PyBool.False)));
        var returnedPremium = Assert.Single(returnedJournal.Items.OfType<PyObject>(), row =>
            Integer(Field(row, "transactionID")) == premiumEntry.Id);
        // The client names the ship from this value: "for ship {name} (Insurance RefID:{id})".
        Assert.Equal(-payoutShipId, Integer(Field(returnedPremium, "referenceID")));
        Assert.Equal(characterId, Integer(Field(returnedPremium, "ownerID1")));
        Assert.Equal(1_000_113L, Integer(Field(returnedPremium, "ownerID2")));
        var returnedPayout = Assert.Single(returnedJournal.Items.OfType<PyObject>(), row =>
            Integer(Field(row, "referenceID")) == rifterTypeId && Field(row, "description") is PyStr { Value: "Insurance payout" });
        Assert.Equal(19, Integer(Field(returnedPremium, "entryTypeID")));
        Assert.Equal(19, Integer(Field(returnedPayout, "entryTypeID")));
        Assert.Equal(1_000_113L, Integer(Field(returnedPayout, "ownerID1")));
        Assert.Equal(characterId, Integer(Field(returnedPayout, "ownerID2")));
        Assert.Equal("Insurance premium", Assert.IsType<PyStr>(Field(returnedPremium, "description")).Value);
        Assert.Equal(payoutEntry.ReferenceId, Integer(Field(returnedPayout, "referenceID")));

        var notificationMgr = _host.Registry.Lookup("notificationMgr")
            ?? throw new InvalidOperationException("notificationMgr is not registered");
        var unprocessed = Assert.IsType<PyList>(await notificationMgr.CallAsync(Call(session, "GetUnprocessed", 25)));
        var payoutNotification = Assert.Single(unprocessed.Items.OfType<PyObject>(),
            row => Integer(Field(row, "typeID")) == 35);
        Assert.Equal(1000113, Integer(Field(payoutNotification, "senderID")));
        var payoutData = Assert.IsType<PyDict>(Field(payoutNotification, "data"));
        Assert.Equal(payoutShipId, Integer(Field(payoutData, "itemID")));
        Assert.Equal(settlement.AmountCents, Cents(Field(payoutData, "amount")));
        Assert.Same(PyBool.False, Field(payoutData, "payout"));
        var walletAfterLoss = (await walletStore.GetAsync(characterId))!.Isk;
        Assert.Equal(InsuranceMutationStatus.AlreadyApplied,
            (await insuranceWriter.SettleShipLossAsync(loss, CancellationToken.None)).Status);
        var afterRetry = Assert.IsType<PyList>(await notificationMgr.CallAsync(Call(session, "GetUnprocessed", 26)));
        Assert.Single(afterRetry.Items.OfType<PyObject>(), row => Integer(Field(row, "typeID")) == 35);

        Assert.Same(PyNone.Instance, await insurance.CallAsync(Call(session, "UnInsureShip", 21, new PyLong(shipId))));
        Assert.Same(PyNone.Instance, await insurance.CallAsync(Call(session, "GetContractForShip", 22, new PyLong(shipId))));
        Assert.Empty(Assert.IsType<PyList>(await insurance.CallAsync(Call(session, "GetContracts", 23))).Items);
        long uninsuredShipId;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            uninsuredShipId = await inventory.CreateAsync(
                connection, transaction, new NewItem(rifterTypeId, characterId, station.Id, ItemFlags.Hangar, 1));
            await transaction.CommitAsync();
        }
        await RemoveDestroyedHull(uninsuredShipId);
        var defaultLoss = new InsuranceLossSettlementRequest(9_100_000_000_000L + uninsuredShipId, uninsuredShipId,
            DateTimeOffset.UtcNow.ToFileTime(), IsConcordDestruction: false,
            FinalOwnerId: characterId, FinalOwnerCorporationId: 0, ShipTypeId: rifterTypeId);
        var defaultSettlement = await insuranceWriter.SettleShipLossAsync(defaultLoss, CancellationToken.None);
        Assert.Equal(InsuranceMutationStatus.Applied, defaultSettlement.Status);
        Assert.Equal(fullInsurancePriceCents * 40 / 100, defaultSettlement.AmountCents);
        var afterDefaultPayout = Assert.IsType<PyList>(await notificationMgr.CallAsync(Call(session, "GetUnprocessed", 27)));
        var insuranceNotifications = afterDefaultPayout.Items.OfType<PyObject>()
            .Where(row => Integer(Field(row, "typeID")) == 35).ToArray();
        Assert.Equal(2, insuranceNotifications.Length);
        var defaultNotification = Assert.Single(insuranceNotifications, row =>
            Integer(Field(Assert.IsType<PyDict>(Field(row, "data")), "itemID")) == uninsuredShipId);
        Assert.Same(PyBool.True, Field(Assert.IsType<PyDict>(Field(defaultNotification, "data")), "payout"));
        var walletAfterDefaultLoss = (await walletStore.GetAsync(characterId))!.Isk;
        Assert.Equal(walletAfterLoss,
            walletAfterDefaultLoss - defaultSettlement.AmountCents / 100m);
    }
}
