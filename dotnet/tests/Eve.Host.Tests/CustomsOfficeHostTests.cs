using Eve.Characters;
using Eve.AccessGroups;
using Eve.Corporations;
using Eve.Identity;
using Eve.Data;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Planets;
using Eve.Services;
using Eve.Services.Inventory;
using Eve.Services.Planets;
using Eve.Services.Ships;
using Eve.Skills;
using Eve.Structures;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host.Tests;

[Collection("host-composition")]
public sealed class CustomsOfficeHostTests : IAsyncLifetime
{
    private const long CorporationId = 98_000_010;
    private const int AccountId = 98_000_011;
    private const int Jita = 30_000_142;
    private readonly string _prefix = "co" + Guid.NewGuid().ToString("N")[..10];
    private readonly Dictionary<string, string?> _saved = [];
    private readonly List<string> _schemas = [];

    private static readonly string[] SchemaVariables =
    [
        "EVE_IDENTITY_SCHEMA", "EVE_GLOBAL_CONFIG_SCHEMA", "EVE_CHARACTERS_SCHEMA", "EVE_INVENTORY_SCHEMA", "EVE_SKILLS_SCHEMA", "EVE_WALLET_SCHEMA",
        "EVE_FITTING_SCHEMA", "EVE_NPC_SCHEMA", "EVE_SPACE_SCHEMA", "EVE_GAMESTORE_SCHEMA", "EVE_ASSET_SAFETY_SCHEMA", "EVE_CORPORATIONS_SCHEMA",
        "EVE_MARKET_SCHEMA", "EVE_FLEET_SCHEMA", "EVE_INDUSTRY_SCHEMA", "EVE_SCHEDULER_SCHEMA", "EVE_EVENTS_SCHEMA", "EVE_RELATIONS_SCHEMA",
        "EVE_CONTENT_SCHEMA", "EVE_CRIMEWATCH_SCHEMA", "EVE_STRUCTURES_SCHEMA", "EVE_TRADE_SCHEMA", "EVE_BOOKMARKS_SCHEMA", "EVE_ESS_SCHEMA",
        "EVE_CONTRABAND_SCHEMA", "EVE_PLANETS_SCHEMA", "EVE_ACCESS_GROUPS_SCHEMA",
    ];

    private static string Url => Environment.GetEnvironmentVariable("EVE_PG_URL")!;
    private string Schema(string variable) => $"{_prefix}_{variable["EVE_".Length..^"_SCHEMA".Length].ToLowerInvariant()}";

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
        if (Environment.GetEnvironmentVariable("EVE_PG_URL") is { } url)
        {
            await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(url));
            foreach (var schema in _schemas)
            {
                await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
        foreach (var (name, value) in _saved) Environment.SetEnvironmentVariable(name, value);
    }

    [PgFact]
    public async Task Customs_office_rates_are_written_through_the_host_and_survive_restart()
    {
        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
            var characters = new PgCharacterStore(source, Schema("EVE_CHARACTERS_SCHEMA"));
            var pilot = await InsertPilotAsync(source, characters);
            var wallets = new WalletTransactions(source, Schema("EVE_WALLET_SCHEMA"));
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, pilot);
                await wallets.AdjustAsync(connection, transaction, pilot, 10_000_000m, 0, 0,
                    "customs office authority test funds", nowMs, $"customs-authority-funds:{Guid.NewGuid():N}");
                await transaction.CommitAsync();
            }
            var corporationStore = new CorporationStore(source, characters,
                new PgWalletStore(source, Schema("EVE_WALLET_SCHEMA")), wallets,
                new PgSkillStore(source, Schema("EVE_SKILLS_SCHEMA")), () => nowMs, Schema("EVE_CORPORATIONS_SCHEMA"));
            var corporation = await corporationStore.CreateAsync(pilot,
                new NewCorporation("Customs Authority Corporation", "CUSAU", "", "", 0.05m),
                $"customs-authority:{Guid.NewGuid():N}");
            var corporationId = corporation.Id;
            var nonDirector = await InsertPilotAsync(source, characters);
            var planetId = await ScalarAsync<long>(source, """
                SELECT p.key::bigint
                FROM sde."mapPlanets" p JOIN sde."mapStars" s ON p.doc->>'orbitID' = s.key
                WHERE s.doc->>'solarSystemID' = '30000142'
                ORDER BY p.key LIMIT 1
                """);
            var officeId = Customs.OfficeId(planetId);
            var beforeRestart = await HostTaxRateAsync(host, pilot, officeId);
            await using (var owner = source.CreateCommand(
                $"UPDATE {Schema("EVE_INVENTORY_SCHEMA")}.items SET owner_id = {corporationId} WHERE id = {officeId}"))
                Assert.Equal(1, await owner.ExecuteNonQueryAsync());
            var denied = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(
                () => UpdateOfficeRatesAsync(host, nonDirector, corporationId, officeId, 0.03));
            Assert.Equal("CustomsOfficeAccessDenied", denied.Error.UserErrorMessage);
            var overLimit = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(
                () => UpdateOfficeRatesAsync(host, pilot, corporationId, officeId, 1.01));
            Assert.Equal("CustomsOfficeAccessDenied", overLimit.Error.UserErrorMessage);
            var underLimit = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(
                () => UpdateOfficeRatesAsync(host, pilot, corporationId, officeId, -0.01));
            Assert.Equal("CustomsOfficeAccessDenied", underLimit.Error.UserErrorMessage);
            await UpdateOfficeRatesAsync(host, pilot, corporationId, officeId, 1.0);
            Assert.Equal(0.10, beforeRestart, 6);
            var rate = await HostTaxRateAsync(host, pilot, officeId);
            Assert.Equal(1.10, rate, 6);

            var items = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
            long shipId;
            const int commandCenterType = 2524;
            const int commandCenterUpgradeType = 2505;
            const int consolidationType = 2495;
            const int launchpadType = 2544;
            const int waterType = 3645;
            long commandCenterId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                shipId = await PlanetTestShips.CreateAtAsync(connection, transaction, items, source, pilot, planetId);
                commandCenterId = await items.CreateAsync(connection, transaction,
                    new NewItem(commandCenterType, pilot, shipId, 5, Singleton: true));
                await using var skills = new NpgsqlCommand($"""
                    INSERT INTO {Schema("EVE_SKILLS_SCHEMA")}.character_skills (character_id, type_id, level, skill_points)
                    VALUES ({pilot}, {consolidationType}, 1, 0), ({pilot}, {commandCenterUpgradeType}, 5, 0)
                    """, connection, transaction);
                await skills.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }

            var constructionWallet = new AccountChangeSink();
            var session = Session(pilot, constructionWallet);
            session.Set("shipid", new PyLong(shipId));
            session.Set("corpid", new PyLong(corporationId));
            host.CharacterSessions!.Enter(pilot, session);
            var planetMgr = host.Registry.Lookup("planetMgr")!;
            async Task UpdateNetwork(params PyValue[] changes)
            {
                var nested = PyTuple.Of(new PyStr("UserUpdateNetwork"), PyTuple.Of(PyList.Of(changes)), PyNone.Instance);
                await planetMgr.CallAsync(new ServiceCall
                {
                    Method = "MachoBindObject",
                    Args = [new PyLong(planetId), nested],
                    Session = session,
                });
            }

            await UpdateNetwork(PyTuple.Of(new PyInt(1),
                PyTuple.Of(new PyLong(commandCenterId), new PyInt(commandCenterType), new PyReal(0.5), new PyReal(1.0))));
            constructionWallet.Packets.Clear();
            var originalBalance = (await wallets.AccountBalanceAsync(new WalletAccount(pilot)))!.Value;
            var upgradeCost = PlanetRules.UpgradeCost(0, 1);
            var shortBalance = upgradeCost - 1m;
            async Task SetBalanceAsync(decimal amount)
            {
                await using var command = source.CreateCommand($"""
                    UPDATE {Schema("EVE_WALLET_SCHEMA")}.balances SET isk = $1 WHERE owner_id = $2 AND account_key = 1000
                    """);
                command.Parameters.AddWithValue(amount);
                command.Parameters.AddWithValue(pilot);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }
            await SetBalanceAsync(shortBalance);
            var failedUpgrade = await Assert.ThrowsAsync<MachoWrappedException>(() =>
                UpdateNetwork(PyTuple.Of(new PyInt(9), PyTuple.Of(new PyLong(commandCenterId), new PyInt(1)))));
            AssertFundsError(failedUpgrade, upgradeCost, shortBalance);
            Assert.Empty(constructionWallet.Packets);
            Assert.Equal(shortBalance, await wallets.AccountBalanceAsync(new WalletAccount(pilot)));
            var unchanged = await new PlanetStore(source, Schema("EVE_PLANETS_SCHEMA")).ReadAsync(pilot, planetId);
            Assert.Equal(0, Assert.IsType<ColonyDocument>(unchanged).Level);
            await SetBalanceAsync(originalBalance);

            await UpdateNetwork(PyTuple.Of(new PyInt(9), PyTuple.Of(new PyLong(commandCenterId), new PyInt(5))));
            AssertAccountChange(constructionWallet, "clientID", pilot,
                (await wallets.AccountBalanceAsync(new WalletAccount(pilot)))!.Value);
            await UpdateNetwork(PyTuple.Of(new PyInt(1),
                PyTuple.Of(PyTuple.Of(new PyInt(1), new PyInt(3)), new PyInt(launchpadType), new PyReal(0.5), new PyReal(1.02))));

            var padId = await ScalarAsync<long>(source, $"""
                SELECT (pin->>'Id')::bigint
                FROM {Schema("EVE_PLANETS_SCHEMA")}.colonies
                CROSS JOIN LATERAL jsonb_array_elements(doc->'Pins') AS pins(pin)
                WHERE owner_id = {pilot} AND planet_id = {planetId} AND (pin->>'TypeId')::integer = {launchpadType}
                """);
            long stockId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                stockId = await items.CreateAsync(connection, transaction, new NewItem(waterType, pilot, officeId, 4, Quantity: 2));
                await transaction.CommitAsync();
            }

            var customs = Assert.IsAssignableFrom<ICustomsOffices>(planetMgr);
            var office = await items.GetAsync(officeId) ?? throw new InvalidOperationException("customs office item is missing");
            var inventory = new InvBrokerService(items, null!, null!, null!, null!, () => nowMs, new CustomsOfficeTestSpace(office))
            {
                Customs = customs,
            };
            var customerFeesBefore = (await wallets.JournalForAccountAsync(pilot, 1000))
                .Where(row => row.RefTypeId is 96 or 97).Sum(row => row.Amount);
            var ownerCreditsBefore = (await wallets.JournalForAccountAsync(corporationId, 1000))
                .Where(row => row.RefTypeId is 96 or 97).Sum(row => row.Amount);
            constructionWallet.Packets.Clear();
            await ImportExportWithPlanetAsync(inventory, session, officeId, padId,
                new PyDict([new KeyValuePair<PyValue, PyValue>(new PyLong(stockId), new PyLong(1))]),
                new PyDict([new KeyValuePair<PyValue, PyValue>(new PyInt(waterType), new PyLong(1))]), rate);
            AssertAccountChange(constructionWallet, "clientID", pilot,
                (await wallets.AccountBalanceAsync(new WalletAccount(pilot)))!.Value);
            var customerFeesAfter = (await wallets.JournalForAccountAsync(pilot, 1000))
                .Where(row => row.RefTypeId is 96 or 97).Sum(row => row.Amount);
            var ownerCreditsAfter = (await wallets.JournalForAccountAsync(corporationId, 1000))
                .Where(row => row.RefTypeId is 96 or 97).Sum(row => row.Amount);
            var customerTax = Math.Abs(customerFeesAfter - customerFeesBefore);
            var ownerTax = ownerCreditsAfter - ownerCreditsBefore;
            Assert.True(customerTax > ownerTax);
            Assert.InRange(Math.Abs(customerTax - ownerTax * 1.10m), 0m, 2.20m);

            var journalDate = DateTimeOffset.UtcNow;
            var journal = Assert.IsType<PyList>(await host.Registry.Lookup("account")!.CallAsync(new ServiceCall
            {
                Method = "GetTransactions",
                Args = [new PyInt(1000), new PyInt(journalDate.Year), new PyInt(journalDate.Month), PyBool.False],
                Session = session,
            }));
            var constructions = journal.Items.Where(row => JournalField(row, "entryTypeID") is PyInt { Value: 98 }).ToArray();
            Assert.NotEmpty(constructions);
            Assert.All(constructions, row => Assert.Equal(new PyLong(planetId), JournalField(row, "referenceID")));
            var planetaryTaxes = journal.Items.Where(row => JournalField(row, "entryTypeID") is PyInt { Value: 96 or 97 }).ToArray();
            Assert.Equal(4, planetaryTaxes.Length);
            Assert.Equal([96, 96, 97, 97], planetaryTaxes.Select(row => Assert.IsType<PyInt>(JournalField(row, "entryTypeID")).Value).Order());
            Assert.Equal(2, planetaryTaxes.Count(row => JournalField(row, "ownerID2") == new PyLong(office.OwnerId)));
            Assert.Equal(2, planetaryTaxes.Count(row => JournalField(row, "ownerID2") == new PyLong(1000125)));
            Assert.All(planetaryTaxes, row =>
            {
                Assert.Equal(new PyLong(planetId), JournalField(row, "referenceID"));
            });
            var corporateJournal = Assert.IsType<PyList>(await host.Registry.Lookup("account")!.CallAsync(new ServiceCall
            {
                Method = "GetTransactions",
                Args = [new PyInt(1000), new PyInt(journalDate.Year), new PyInt(journalDate.Month), PyBool.True],
                Session = session,
            }));
            var corporateTaxes = corporateJournal.Items.Where(row => JournalField(row, "entryTypeID") is PyInt { Value: 96 or 97 }).ToArray();
            Assert.Equal(2, corporateTaxes.Length);
            Assert.Equal([96, 97], corporateTaxes.Select(row => Assert.IsType<PyInt>(JournalField(row, "entryTypeID")).Value).Order());
            Assert.All(corporateTaxes, row =>
            {
                Assert.Equal(new PyLong(pilot), JournalField(row, "ownerID1"));
                Assert.Equal(new PyLong(corporationId), JournalField(row, "ownerID2"));
                Assert.Equal(new PyLong(planetId), JournalField(row, "referenceID"));
            });
            foreach (var entryType in new[] { 96, 97 })
            {
                var ownerDebit = Assert.Single(planetaryTaxes, row =>
                    JournalField(row, "entryTypeID") == new PyInt(entryType) &&
                    JournalField(row, "ownerID2") == new PyLong(office.OwnerId));
                var concordDebit = Assert.Single(planetaryTaxes, row =>
                    JournalField(row, "entryTypeID") == new PyInt(entryType) &&
                    JournalField(row, "ownerID2") == new PyLong(1000125));
                var corporateCredit = Assert.Single(corporateTaxes, row =>
                    JournalField(row, "entryTypeID") == new PyInt(entryType));
                Assert.True(Assert.IsType<PyReal>(JournalField(concordDebit, "amount")).Value < 0);
                Assert.Equal(-Assert.IsType<PyReal>(JournalField(ownerDebit, "amount")).Value,
                    Assert.IsType<PyReal>(JournalField(corporateCredit, "amount")).Value, 2);
            }

            // only what lies in a hold goes into the office: a fitted module leaves the ship by being unfitted
            const int medSlot = 19;
            long fitted, hold, filler;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                fitted = await items.CreateAsync(connection, transaction, new NewItem(waterType, pilot, shipId, medSlot));
                hold = await items.CreateAsync(connection, transaction, new NewItem(waterType, pilot, shipId, ItemFlags.Cargo));
                await transaction.CommitAsync();
            }
            Assert.Equal(0, await customs.MoveToOfficeAsync(session, officeId, fitted, 1, default));
            Assert.Equal((shipId, medSlot), ((await items.GetAsync(fitted))!.LocationId, (await items.GetAsync(fitted))!.Flag));
            Assert.NotEqual(0, await customs.MoveToOfficeAsync(session, officeId, hold, 1, default));
            // an export does not fill the office over its capacity
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                filler = await items.CreateAsync(connection, transaction, new NewItem(waterType, pilot, officeId, 4, Quantity: 1_000_000));
                await transaction.CommitAsync();
            }
            var stockBefore = (await items.GetAsync(stockId))!.Quantity;
            var full = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(async () => await customs.ImportExportAsync(
                session, officeId, padId, new Dictionary<long, long> { [stockId] = 1 }, new Dictionary<int, long> { [waterType] = 1 }, rate, default));
            Assert.Equal("NotEnoughSpace", full.Error.UserErrorMessage);
            Assert.Equal((stockBefore, 1_000_000L), ((await items.GetAsync(stockId))!.Quantity, (await items.GetAsync(filler))!.Quantity));
            await host.ShutdownAsync();

            host = await HostComposition.BuildAsync(Settings());
            Assert.Equal(rate, await HostTaxRateAsync(host, pilot, officeId), 6);
            Assert.Equal(1L, await ScalarAsync<long>(source,
                $"SELECT count(*) FROM {Schema("EVE_PLANETS_SCHEMA")}.customs_offices WHERE office_id = {officeId} AND owner_corporation_id = {corporationId}"));
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }
    [PgFact]
    public async Task Orbital_settings_read_update_and_survive_restart_for_customs_offices_and_skyhooks()
    {
        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
            var characters = new PgCharacterStore(source, Schema("EVE_CHARACTERS_SCHEMA"));
            var pilot = await InsertPilotAsync(source, characters);
            var wallets = new WalletTransactions(source, Schema("EVE_WALLET_SCHEMA"));
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, pilot);
                await wallets.AdjustAsync(connection, transaction, pilot, 2_000_000m, 0, 0,
                    "orbital settings authority test funds", nowMs, $"orbital-settings-funds:{Guid.NewGuid():N}");
                await transaction.CommitAsync();
            }
            var corporationStore = new CorporationStore(source, characters,
                new PgWalletStore(source, Schema("EVE_WALLET_SCHEMA")), wallets,
                new PgSkillStore(source, Schema("EVE_SKILLS_SCHEMA")), () => nowMs, Schema("EVE_CORPORATIONS_SCHEMA"));
            var corporation = await corporationStore.CreateAsync(pilot,
                new NewCorporation("Orbital Settings Corporation", "ORBST", "", "", 0.05m),
                $"orbital-settings-corp:{Guid.NewGuid():N}");
            var corporationId = corporation.Id;
            var nonOwner = await InsertPilotAsync(source, characters);
            var planetId = await ScalarAsync<long>(source, """
                SELECT p.key::bigint
                FROM sde."mapPlanets" p JOIN sde."mapStars" s ON p.doc->>'orbitID' = s.key
                WHERE s.doc->>'solarSystemID' = '30000142'
                ORDER BY p.key LIMIT 1
                """);
            var officeId = Customs.OfficeId(planetId);
            _ = await HostTaxRateAsync(host, pilot, officeId);
            await using (var owner = source.CreateCommand(
                $"UPDATE {Schema("EVE_INVENTORY_SCHEMA")}.items SET owner_id = {corporationId} WHERE id = {officeId}"))
                Assert.Equal(1, await owner.ExecuteNonQueryAsync());

            const long skyhookId = 98_000_101;
            var structures = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                Assert.True(await structures.CreateAsync(connection, transaction,
                    new NewStructure(skyhookId, 81080, Jita, 0, 0, 0, 0, corporationId, 0, "Orbital Settings Skyhook", "")));
                await using var deployed = new NpgsqlCommand($"UPDATE {Schema("EVE_STRUCTURES_SCHEMA")}.structures SET state = 110, upkeep = 1 WHERE structure_id = $1",
                    connection, transaction) { Parameters = { new() { Value = skyhookId } } };
                Assert.Equal(1, await deployed.ExecuteNonQueryAsync());
                await transaction.CommitAsync();
            }

            var affiliation = new Affiliation(pilot, corporationId, 0);
            var accessGroups = new AccessGroupStore(source, Schema("EVE_ACCESS_GROUPS_SCHEMA"), () => nowMs);
            var groupId = (await accessGroups.CreateAsync(affiliation, "Orbital settings", "Skyhook access")).Result.GroupId;
            var pocoRates = Rates(0.23, 0.19);
            var skyhookRates = Rates(0.31, 0.27);

            var deniedPoco = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() =>
                UpdateOrbitalSettingsAsync(host, nonOwner, corporationId, 1, officeId, 7, pocoRates, 4, false, true, null));
            Assert.Equal("CustomsOfficeAccessDenied", deniedPoco.Error.UserErrorMessage);
            var deniedSkyhook = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() =>
                UpdateOrbitalSettingsAsync(host, pilot, CorporationId, 1, skyhookId, 21, skyhookRates, -3, true, false, groupId));
            Assert.Equal("CrpAccessDenied", deniedSkyhook.Error.UserErrorMessage);
            var invalidHour = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() =>
                UpdateOrbitalSettingsAsync(host, pilot, corporationId, 1, officeId, 24, pocoRates, 4, false, true, null));
            Assert.Equal("CustomsOfficeNotFound", invalidHour.Error.UserErrorMessage);
            var invalidTaxShape = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() =>
                UpdateOrbitalSettingsAsync(host, pilot, corporationId, 1, officeId, 7, Py.Dict(("corporation", new PyReal(0.23))), 4, false, true, null));
            Assert.Equal("CustomsOfficeNotFound", invalidTaxShape.Error.UserErrorMessage);
            var invalidTaxRate = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() =>
                UpdateOrbitalSettingsAsync(host, pilot, corporationId, 1, officeId, 7, Rates(1.01, 0.19), 4, false, true, null));
            Assert.Equal("CustomsOfficeAccessDenied", invalidTaxRate.Error.UserErrorMessage);
            Assert.Equal(0L, await ScalarAsync<long>(source, $"""
                SELECT count(*) FROM {Schema("EVE_EVENTS_SCHEMA")}.outbox WHERE topic = 'structure.reinforcement_changed'
                """));

            await UpdateOrbitalSettingsAsync(host, pilot, corporationId, 1, officeId, 7, pocoRates, 4, false, true, null);
            await UpdateOrbitalSettingsAsync(host, pilot, corporationId, 1, skyhookId, 21, skyhookRates, -3, true, false, groupId);
            await Task.WhenAll(
                UpdateOrbitalSettingsAsync(host, pilot, corporationId, 1, skyhookId, 21, skyhookRates, -3, true, false, groupId),
                UpdateOrbitalSettingsAsync(host, pilot, corporationId, 1, skyhookId, 21, skyhookRates, -3, true, false, groupId));
            Assert.Equal(1L, await ScalarAsync<long>(source, $"""
                SELECT count(*) FROM {Schema("EVE_EVENTS_SCHEMA")}.outbox WHERE topic = 'structure.reinforcement_changed'
                """));
            AssertOrbitalSettings(await HostSettingsInfoAsync(host, pilot, officeId), 7, 0.23, 0.19, 4, false, true, null);
            AssertOrbitalSettings(await HostSettingsInfoAsync(host, pilot, skyhookId), 21, 0.31, 0.27, -3, true, false, groupId);
            Assert.Equal(1L, await ScalarAsync<long>(source, $"""
                SELECT count(*) FROM {Schema("EVE_STRUCTURES_SCHEMA")}.structures
                WHERE structure_id = {skyhookId} AND reinforce_hour = 18 AND pending_hour = 21 AND pending_effective_ms > 0
                  AND doc->>'aclGroupID' = '{groupId}' AND doc->'taxRates'->>'corporation' = '0.31'
                """));

            await host.ShutdownAsync();
            host = await HostComposition.BuildAsync(Settings());
            AssertOrbitalSettings(await HostSettingsInfoAsync(host, pilot, officeId), 7, 0.23, 0.19, 4, false, true, null);
            AssertOrbitalSettings(await HostSettingsInfoAsync(host, pilot, skyhookId), 21, 0.31, 0.27, -3, true, false, groupId);
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [PgFact]
    public async Task Customs_taxes_notify_both_wallets_and_journal_corporation_income_across_restart()
    {
        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
            var characters = new PgCharacterStore(source, Schema("EVE_CHARACTERS_SCHEMA"));
            var pilot = await InsertPilotAsync(source, characters);
            var ownerFounder = await InsertPilotAsync(source, characters);
            var wallets = new WalletTransactions(source, Schema("EVE_WALLET_SCHEMA"));
            var items = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            const long planetId = 40486618;
            long shipId;
            const long ownerAllianceId = 98_000_020;
            const long visitorAllianceId = 98_000_021;
            const int commandCenterType = 2524;
            const int commandCenterUpgradeType = 2505;
            const int consolidationType = 2495;
            const int launchpadType = 2544;
            const int waterType = 3645;
            long commandCenterId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, pilot);
                await wallets.AdjustAsync(connection, transaction, pilot, 10_000_000m, 0, 0,
                    "planetary customs test funds", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), $"poco-test-funds:{Guid.NewGuid():N}");
                await wallets.EnsureAsync(connection, transaction, ownerFounder);
                await wallets.AdjustAsync(connection, transaction, ownerFounder, 2_000_000m, 0, 0,
                    "planetary customs corporation funds", nowMs, $"poco-corporation-funds:{Guid.NewGuid():N}");
                shipId = await PlanetTestShips.CreateAtAsync(connection, transaction, items, source, pilot, planetId);
                commandCenterId = await items.CreateAsync(connection, transaction,
                    new NewItem(commandCenterType, pilot, shipId, 5, Singleton: true));
                await using var skills = new NpgsqlCommand($"""
                    INSERT INTO {Schema("EVE_SKILLS_SCHEMA")}.character_skills (character_id, type_id, level, skill_points)
                    VALUES ({pilot}, {consolidationType}, 1, 0), ({pilot}, {commandCenterUpgradeType}, 5, 0)
                    """, connection, transaction);
                await skills.ExecuteNonQueryAsync();
                await transaction.CommitAsync();
            }

            var corporationStore = new CorporationStore(source, characters,
                new PgWalletStore(source, Schema("EVE_WALLET_SCHEMA")), wallets,
                new PgSkillStore(source, Schema("EVE_SKILLS_SCHEMA")), () => nowMs, Schema("EVE_CORPORATIONS_SCHEMA"));
            var visitorCorporation = await corporationStore.CreateAsync(pilot,
                new NewCorporation("Customs Visitor Corporation", "PCVST", "", "", 0.05m),
                $"poco-visitor:{Guid.NewGuid():N}");
            var ownerCorporation = await corporationStore.CreateAsync(ownerFounder,
                new NewCorporation("Customs Owner Corporation", "PCOWN", "", "", 0.05m),
                $"poco-owner:{Guid.NewGuid():N}");

            var pilotWallet = new AccountChangeSink();
            var ownerWallet = new AccountChangeSink();
            var session = Session(pilot, pilotWallet);
            session.Set("shipid", new PyLong(shipId));
            session.Set("corpid", new PyLong(visitorCorporation.Id));
            var ownerSession = Session(ownerFounder, ownerWallet);
            ownerSession.Set("corpid", new PyLong(ownerCorporation.Id));
            ownerSession.Set("rolesAtAll", new PyLong(CorporationRoles.Director));
            host.CharacterSessions!.Enter(ownerFounder, ownerSession);
            var planetMgr = host.Registry.Lookup("planetMgr")!;
            var customs = Assert.IsAssignableFrom<ICustomsOffices>(planetMgr);
            async Task UpdateNetwork(params PyValue[] changes)
            {
                var nested = PyTuple.Of(new PyStr("UserUpdateNetwork"), PyTuple.Of(PyList.Of(changes)), PyNone.Instance);
                await planetMgr.CallAsync(new ServiceCall
                {
                    Method = "MachoBindObject",
                    Args = [new PyLong(planetId), nested],
                    Session = session,
                });
            }

            await UpdateNetwork(PyTuple.Of(new PyInt(1),
                PyTuple.Of(new PyLong(commandCenterId), new PyInt(commandCenterType), new PyReal(0.5), new PyReal(1.0))));
            await UpdateNetwork(PyTuple.Of(new PyInt(9), PyTuple.Of(new PyLong(commandCenterId), new PyInt(5))));
            await UpdateNetwork(PyTuple.Of(new PyInt(1),
                PyTuple.Of(PyTuple.Of(new PyInt(1), new PyInt(3)), new PyInt(launchpadType), new PyReal(0.5), new PyReal(1.02))));

            var officeId = Customs.OfficeId(planetId);
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using (var owner = new NpgsqlCommand(
                    $"UPDATE {Schema("EVE_INVENTORY_SCHEMA")}.items SET owner_id = $1 WHERE id = $2", connection, transaction)
                {
                    Parameters = { new() { Value = ownerCorporation.Id }, new() { Value = officeId } },
                })
                {
                    Assert.Equal(1, await owner.ExecuteNonQueryAsync());
                }
                await using (var policy = new NpgsqlCommand(
                    $"UPDATE {Schema("EVE_PLANETS_SCHEMA")}.customs_offices SET owner_corporation_id = $1, allow_alliance = false, allow_standings = true, standing_level = 0, tax_rates = $2::jsonb WHERE office_id = $3",
                    connection, transaction)
                {
                    Parameters =
                    {
                        new() { Value = ownerCorporation.Id },
                        new() { Value = """{"corporation":0.03,"alliance":0.04,"standingHigh":0.05,"standingGood":0.06,"standingNeutral":0.07,"standingBad":0.08,"standingHorrible":0.09}""" },
                        new() { Value = officeId },
                    },
                })
                {
                    Assert.Equal(1, await policy.ExecuteNonQueryAsync());
                }
                await using (var ownerAlliance = new NpgsqlCommand(
                    $"UPDATE {Schema("EVE_CORPORATIONS_SCHEMA")}.corporations SET alliance_id = $1 WHERE id = $2", connection, transaction)
                {
                    Parameters = { new() { Value = ownerAllianceId }, new() { Value = ownerCorporation.Id } },
                })
                    Assert.Equal(1, await ownerAlliance.ExecuteNonQueryAsync());
                await using (var visitorAlliance = new NpgsqlCommand(
                    $"UPDATE {Schema("EVE_CORPORATIONS_SCHEMA")}.corporations SET alliance_id = $1 WHERE id = $2", connection, transaction)
                {
                    Parameters = { new() { Value = visitorAllianceId }, new() { Value = visitorCorporation.Id } },
                })
                    Assert.Equal(1, await visitorAlliance.ExecuteNonQueryAsync());
                await using (var visitorCharacter = new NpgsqlCommand(
                    $"UPDATE {Schema("EVE_CHARACTERS_SCHEMA")}.characters SET alliance_id = $1 WHERE id = $2", connection, transaction)
                {
                    Parameters = { new() { Value = visitorAllianceId }, new() { Value = pilot } },
                })
                    Assert.Equal(1, await visitorCharacter.ExecuteNonQueryAsync());
                await using (var contacts = new NpgsqlCommand($"""
                    INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.corporation_contacts (corporation_id, contact_id, relationship_id)
                    VALUES ($1, $2, 10), ($1, $3, 5), ($1, $4, 0)
                    """, connection, transaction)
                {
                    Parameters =
                    {
                        new() { Value = ownerCorporation.Id }, new() { Value = pilot },
                        new() { Value = visitorCorporation.Id }, new() { Value = visitorAllianceId },
                    },
                })
                    Assert.Equal(3, await contacts.ExecuteNonQueryAsync());
                await transaction.CommitAsync();
            }

            var padId = await ScalarAsync<long>(source, $"""
                SELECT (pin->>'Id')::bigint
                FROM {Schema("EVE_PLANETS_SCHEMA")}.colonies
                CROSS JOIN LATERAL jsonb_array_elements(doc->'Pins') AS pins(pin)
                WHERE owner_id = {pilot} AND planet_id = {planetId} AND (pin->>'TypeId')::integer = {launchpadType}
                """);
            long stockId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                stockId = await items.CreateAsync(connection, transaction, new NewItem(waterType, pilot, officeId, 4, Quantity: 2));
                await transaction.CommitAsync();
            }

            async Task SetOfficePolicyAsync(bool allowAlliance, bool allowStandings, int standingLevel)
            {
                await using var command = source.CreateCommand($"""
                    UPDATE {Schema("EVE_PLANETS_SCHEMA")}.customs_offices
                    SET allow_alliance = $1, allow_standings = $2, standing_level = $3
                    WHERE office_id = $4 AND owner_corporation_id = $5
                    """);
                command.Parameters.AddWithValue(allowAlliance);
                command.Parameters.AddWithValue(allowStandings);
                command.Parameters.AddWithValue(standingLevel);
                command.Parameters.AddWithValue(officeId);
                command.Parameters.AddWithValue(ownerCorporation.Id);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

            async Task SetContactAsync(long contactId, int standing)
            {
                await using var command = source.CreateCommand($"""
                    INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.corporation_contacts (corporation_id, contact_id, relationship_id)
                    VALUES ($1, $2, $3)
                    ON CONFLICT (corporation_id, contact_id) DO UPDATE SET relationship_id = EXCLUDED.relationship_id
                    """);
                command.Parameters.AddWithValue(ownerCorporation.Id);
                command.Parameters.AddWithValue(contactId);
                command.Parameters.AddWithValue(standing);
                await command.ExecuteNonQueryAsync();
            }

            async Task RemoveContactAsync(long contactId)
            {
                await using var command = source.CreateCommand($"DELETE FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.corporation_contacts WHERE corporation_id = $1 AND contact_id = $2");
                command.Parameters.AddWithValue(ownerCorporation.Id);
                command.Parameters.AddWithValue(contactId);
                await command.ExecuteNonQueryAsync();
            }

            async Task SetVisitorCorporationAsync(long corporationId)
            {
                await using var command = source.CreateCommand($"UPDATE {Schema("EVE_CHARACTERS_SCHEMA")}.characters SET corporation_id = $1 WHERE id = $2");
                command.Parameters.AddWithValue(corporationId);
                command.Parameters.AddWithValue(pilot);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

            async Task SetVisitorAllianceAsync(long allianceId)
            {
                await using var connection = await source.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                await using (var corporation = new NpgsqlCommand(
                    $"UPDATE {Schema("EVE_CORPORATIONS_SCHEMA")}.corporations SET alliance_id = $1 WHERE id = $2", connection, transaction)
                {
                    Parameters = { new() { Value = allianceId }, new() { Value = visitorCorporation.Id } },
                })
                    Assert.Equal(1, await corporation.ExecuteNonQueryAsync());
                await using (var character = new NpgsqlCommand(
                    $"UPDATE {Schema("EVE_CHARACTERS_SCHEMA")}.characters SET alliance_id = $1 WHERE id = $2", connection, transaction)
                {
                    Parameters = { new() { Value = allianceId }, new() { Value = pilot } },
                })
                    Assert.Equal(1, await character.ExecuteNonQueryAsync());
                await transaction.CommitAsync();
            }

            Task<long> StockQuantityAsync() => ScalarAsync<long>(source,
                $"SELECT quantity FROM {Schema("EVE_INVENTORY_SCHEMA")}.items WHERE id = {stockId}");
            Task<string> ColonyDocumentAsync() => ScalarAsync<string>(source,
                $"SELECT doc::text FROM {Schema("EVE_PLANETS_SCHEMA")}.colonies WHERE owner_id = {pilot} AND planet_id = {planetId}");
            Task<decimal> CharacterBalanceAsync() => ScalarAsync<decimal>(source,
                $"SELECT COALESCE((SELECT isk FROM {Schema("EVE_WALLET_SCHEMA")}.balances WHERE owner_id = {pilot} AND account_key = 1000), 0)");
            Task<decimal> OwnerBalanceAsync() => ScalarAsync<decimal>(source,
                $"SELECT COALESCE((SELECT isk FROM {Schema("EVE_WALLET_SCHEMA")}.balances WHERE owner_id = {ownerCorporation.Id} AND account_key = 1000), 0)");

            async Task<PyValue> TaxRateResultAsync() => await host.Registry.Lookup("planetOrbitalRegistryBroker")!.CallAsync(new ServiceCall
            {
                Method = "GetTaxRate", Args = [new PyLong(officeId)], Session = session,
            });
            async Task<double> TaxRateAsync() => Assert.IsType<PyReal>(await TaxRateResultAsync()).Value;
            async Task AssertDeniedTransferIsUnchangedAsync(double expectedRate)
            {
                var quantity = await StockQuantityAsync();
                var colony = await ColonyDocumentAsync();
                var characterBalance = await CharacterBalanceAsync();
                var ownerBalance = await OwnerBalanceAsync();
                var denied = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                    await customs.ImportExportAsync(session, officeId, padId,
                        new Dictionary<long, long> { [stockId] = 1 }, new Dictionary<int, long> { [waterType] = 1 },
                        expectedRate, CancellationToken.None));
                Assert.Equal("PortStandingCheckFail", denied.Error.UserErrorMessage);
                var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(denied.Error.Payload).Header);
                var args = Assert.IsType<PyTuple>(header.Items[1]);
                var corporation = Assert.Single(Assert.IsType<PyDict>(args.Items[1]).Entries);
                Assert.Equal("corpName", Assert.IsType<PyStr>(corporation.Key).Value);
                var formatted = Assert.IsType<PyTuple>(corporation.Value);
                Assert.Equal(1, Assert.IsType<PyInt>(formatted.Items[0]).Value);
                Assert.Equal(ownerCorporation.Id, Assert.IsType<PyLong>(formatted.Items[1]).Value);
                Assert.Equal(quantity, await StockQuantityAsync());
                Assert.Equal(colony, await ColonyDocumentAsync());
                Assert.Equal(characterBalance, await CharacterBalanceAsync());
                Assert.Equal(ownerBalance, await OwnerBalanceAsync());
            }

            var rate = await TaxRateAsync();
            Assert.Equal(0.05, rate, 6);

            await RemoveContactAsync(pilot);
            Assert.Equal(0.06, await TaxRateAsync(), 6);
            await RemoveContactAsync(visitorCorporation.Id);
            Assert.Equal(0.07, await TaxRateAsync(), 6);
            await SetVisitorCorporationAsync(ownerCorporation.Id);
            Assert.Equal(0.03, await TaxRateAsync(), 6);
            await SetVisitorCorporationAsync(visitorCorporation.Id);
            await SetVisitorAllianceAsync(ownerAllianceId);
            await SetOfficePolicyAsync(allowAlliance: true, allowStandings: false, standingLevel: 1);
            Assert.Equal(0.04, await TaxRateAsync(), 6);
            await SetVisitorAllianceAsync(visitorAllianceId);
            await SetOfficePolicyAsync(allowAlliance: false, allowStandings: true, standingLevel: 0);
            await SetContactAsync(pilot, 10);
            Assert.Equal(rate, await TaxRateAsync(), 6);

            var account = host.Registry.Lookup("account")!;
            var cashBeforeSettlement = Assert.IsType<PyReal>(await account.CallAsync(new ServiceCall
            {
                Method = "GetCashBalance",
                Args = [new PyInt(0)],
                Session = session,
            })).Value;
            host.CharacterSessions!.Enter(pilot, session);
            var colonyBeforeImport = await ColonyDocumentAsync();
            await customs.ImportExportAsync(session, officeId, padId, new Dictionary<long, long> { [stockId] = 1 },
                new Dictionary<int, long>(), rate, CancellationToken.None);
            AssertAccountChange(pilotWallet, "clientID", pilot, await CharacterBalanceAsync());
            AssertAccountChange(ownerWallet, "*corpid&corpAccountKey", ownerCorporation.Id, await OwnerBalanceAsync());
            pilotWallet.Packets.Clear();
            ownerWallet.Packets.Clear();
            Assert.Equal(1L, await StockQuantityAsync());
            var colonyAfterImport = await ColonyDocumentAsync();
            Assert.NotEqual(colonyBeforeImport, colonyAfterImport);
            var importTaxEntries = (await wallets.JournalForAccountAsync(pilot, 1000))
                .Where(row => row.RefTypeId == 96).ToArray();
            Assert.Single(importTaxEntries);
            Assert.Equal(planetId, importTaxEntries[0].ReferenceId);
            var importTax = Math.Abs(importTaxEntries[0].Amount);
            Assert.True(importTax > 0);
            await customs.ImportExportAsync(session, officeId, padId, new Dictionary<long, long>(),
                new Dictionary<int, long> { [waterType] = 1 }, rate, CancellationToken.None);
            AssertAccountChange(pilotWallet, "clientID", pilot, await CharacterBalanceAsync());
            AssertAccountChange(ownerWallet, "*corpid&corpAccountKey", ownerCorporation.Id, await OwnerBalanceAsync());
            pilotWallet.Packets.Clear();
            ownerWallet.Packets.Clear();
            Assert.Equal(2L, await StockQuantityAsync());
            var customerTaxEntries = (await wallets.JournalForAccountAsync(pilot, 1000))
                .Where(row => row.RefTypeId is 96 or 97).ToArray();
            var customerTax = Math.Abs(customerTaxEntries.Sum(row => row.Amount));

            var cash = Assert.IsType<PyReal>(await host.Registry.Lookup("account")!.CallAsync(new ServiceCall
            {
                Method = "GetCashBalance",
                Args = [new PyInt(0)],
                Session = session,
            })).Value;
            Assert.Equal(cashBeforeSettlement - (double)customerTax, cash, 2);
            await host.ShutdownAsync();
            host = await HostComposition.BuildAsync(Settings());
            customs = Assert.IsAssignableFrom<ICustomsOffices>(host.Registry.Lookup("planetMgr")!);
            Assert.Equal(rate, await TaxRateAsync(), 6);

            var reopenedWallets = new WalletTransactions(source, Schema("EVE_WALLET_SCHEMA"));
            Assert.Equal(30m, await ScalarAsync<decimal>(source,
                $"SELECT isk FROM {Schema("EVE_WALLET_SCHEMA")}.balances WHERE owner_id = {ownerCorporation.Id} AND account_key = 1000"));
            var ownerEntries = (await reopenedWallets.JournalForAccountAsync(ownerCorporation.Id, 1000))
                .Where(row => row.RefTypeId is 96 or 97).ToArray();
            Assert.Equal(2, ownerEntries.Length);
            Assert.Equal(30m, ownerEntries.Sum(row => row.Amount));
            Assert.Equal([96, 97], ownerEntries.Select(row => row.RefTypeId).Order());
            Assert.All(ownerEntries, row => Assert.Equal(planetId, row.ReferenceId));
            Assert.Equal(cashBeforeSettlement - (double)customerTax, Assert.IsType<PyReal>(await host.Registry.Lookup("account")!.CallAsync(new ServiceCall
            {
                Method = "GetCashBalance",
                Args = [new PyInt(0)],
                Session = session,
            })).Value, 2);

            await SetContactAsync(pilot, 0);
            await SetOfficePolicyAsync(allowAlliance: false, allowStandings: true, standingLevel: 1);
            Assert.IsType<PyNone>(await TaxRateResultAsync());
            await AssertDeniedTransferIsUnchangedAsync(rate);

            await SetContactAsync(pilot, 10);
            await SetOfficePolicyAsync(allowAlliance: false, allowStandings: false, standingLevel: 0);
            Assert.IsType<PyNone>(await TaxRateResultAsync());
            await AssertDeniedTransferIsUnchangedAsync(rate);

            await SetOfficePolicyAsync(allowAlliance: false, allowStandings: true, standingLevel: 0);
            Assert.Equal(rate, await TaxRateAsync(), 6);
            await using (var emptyWallet = source.CreateCommand($"UPDATE {Schema("EVE_WALLET_SCHEMA")}.balances SET isk = $1 WHERE owner_id = $2 AND account_key = 1000"))
            {
                emptyWallet.Parameters.AddWithValue(importTax);
                emptyWallet.Parameters.AddWithValue(pilot);
                Assert.Equal(1, await emptyWallet.ExecuteNonQueryAsync());
            }
            host.CharacterSessions!.Enter(pilot, session);
            host.CharacterSessions!.Enter(ownerFounder, ownerSession);
            var colonyBeforeFailedSettlement = await ColonyDocumentAsync();
            var ownerBalanceBeforeFailedSettlement = await OwnerBalanceAsync();
            var customerTaxEntriesBeforeFailedSettlement = (await reopenedWallets.JournalForAccountAsync(pilot, 1000))
                .Count(row => row.RefTypeId is 96 or 97);
            var insufficient = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
                await customs.ImportExportAsync(session, officeId, padId,
                    new Dictionary<long, long> { [stockId] = 1 }, new Dictionary<int, long> { [waterType] = 1 },
                    rate, CancellationToken.None));
            AssertFundsError(insufficient, customerTax, importTax);
            Assert.Empty(pilotWallet.Packets);
            Assert.Empty(ownerWallet.Packets);
            Assert.Equal(importTax, await CharacterBalanceAsync());
            Assert.Equal(2L, await StockQuantityAsync());
            Assert.Equal(colonyBeforeFailedSettlement, await ColonyDocumentAsync());
            Assert.Equal(ownerBalanceBeforeFailedSettlement, await OwnerBalanceAsync());
            Assert.Equal(customerTaxEntriesBeforeFailedSettlement,
                (await reopenedWallets.JournalForAccountAsync(pilot, 1000)).Count(row => row.RefTypeId is 96 or 97));
            Assert.Equal(ownerEntries.Length, (await reopenedWallets.JournalForAccountAsync(ownerCorporation.Id, 1000))
                .Count(row => row.RefTypeId is 96 or 97));
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [PgFact]
    public Task Customs_import_starts_an_idle_processor_and_get_planet_info_shows_the_product() =>
        ImportExportAndReadProcessorOutputAsync(useSkyhook: false);

    [PgFact]
    public Task An_active_skyhook_quotes_its_configured_tax_and_imports_and_exports_from_the_same_hangar() =>
        ImportExportAndReadProcessorOutputAsync(useSkyhook: true);

    [PgFact]
    public Task Customs_removes_exports_before_checking_launchpad_capacity_for_imports() =>
        ImportExportAndReadProcessorOutputAsync(useSkyhook: false, swapAtCapacity: true);

    private async Task ImportExportAndReadProcessorOutputAsync(bool useSkyhook, bool swapAtCapacity = false)
    {
        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            // The quote and both directions of transfer must fit in a single pool slot.
            await using var source = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(PgConnection.ForTest(Url))
            {
                MaxPoolSize = 1, Timeout = 3,
            }.ConnectionString);
            var pilot = await InsertPilotAsync(source, new PgCharacterStore(source, Schema("EVE_CHARACTERS_SCHEMA")));
            var session = Session(pilot);
            var inventorySchema = Schema("EVE_INVENTORY_SCHEMA");
            var items = new PgItemStore(source, inventorySchema);
            var wallets = new WalletTransactions(source, Schema("EVE_WALLET_SCHEMA"));
            var skills = new PgSkillStore(source, Schema("EVE_SKILLS_SCHEMA"));
            var store = new PlanetStore(source, Schema("EVE_PLANETS_SCHEMA"));
            var catalog = await PlanetCatalogLoader.LoadAsync(source);
            var field = new DeterministicResourceField();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var importTime = Py.FileTimeFromUnixMs(nowMs);
            const long planetId = 40486618, padId = 2, processorId = 3;
            const int input = 2307, product = 9828;
            var planet = (await PlanetCatalogLoader.PlanetAsync(source, planetId))!;
            var colony = new Colony(catalog, field, planetId, planet.TypeId, planet.Radius, pilot)
            {
                CurrentSimTime = importTime - 2 * PlanetRules.Hour,
            };
            colony.ApplyCommands(
            [
                new CreatePinCommand(1, 2524, 0.5, 1.0),
                new UpgradeCommandCenterCommand(1, 5),
                new CreatePinCommand(padId, 2544, 0.5, 1.01),
                new CreatePinCommand(processorId, 2473, 0.52, 1.01),
                new CreateLinkCommand(padId, processorId, catalog.LinkTypeId, 0),
                new SetSchematicCommand(processorId, 130),
                new CreateRouteCommand(1, [padId, processorId], input, 3000),
                new CreateRouteCommand(2, [processorId, padId], product, 20),
            ], new ColonyContext(0, 1, 5, long.MaxValue));
            colony.RunTo(importTime);
            colony.Pins[processorId].Contents[input] = 20;
            if (swapAtCapacity)
            {
                // SDE 3396210: 1,999,000 Felsic Magma at 0.005 m³ and 20 Silicon at 0.19 m³ occupy
                // 9,998.8 m³. Exporting the Silicon makes room for 1,000 units of Felsic Magma.
                colony.Pins[padId].Contents[input] = 1_999_000;
                colony.Pins[padId].Contents[product] = 20;
            }

            var planets = new PlanetMgrService(source, store, catalog, field, items, wallets, skills, () => nowMs,
                (_, _) => Task.CompletedTask, _ => Task.CompletedTask, inventorySchema);
            var officeId = Customs.OfficeId(planetId);
            if (useSkyhook)
            {
                await using var connection = await source.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                officeId = await items.CreateAsync(connection, transaction,
                    new NewItem(Customs.SkyhookTypeId, CorporationId, planet.SolarSystemId, ItemFlags.InSpace, Singleton: true));
                await wallets.EnsureAsync(connection, transaction, CorporationId);
                await transaction.CommitAsync();
            }

            var registry = new PlanetOrbitalRegistryService(planets, () => nowMs, (_, _) => Task.FromResult<OrbitalSettings?>(null),
                (_, _, _, _) => Task.CompletedTask, (_, _, _) => Task.FromResult(false));
            ValueTask<PyValue> QuoteAsync() => registry.GetTaxRate(new ServiceCall
            {
                Method = "GetTaxRate", Args = [new PyLong(officeId)], Session = session,
            });
            if (useSkyhook)
            {
                Assert.False(await planets.IsOfficeAsync(officeId, CancellationToken.None));
                Assert.Same(PyNone.Instance, await QuoteAsync());
                var settings = new OrbitalSettings(0, Customs.OwnerTaxRates.Default with { Corporation = 0.07 },
                    0, false, false, null);
                planets.ReadActiveSkyhookCustomsAsync = (_, _, id, _) => Task.FromResult(id == officeId
                    ? new SkyhookCustomsSite(planetId, planet.SolarSystemId, CorporationId, settings) : null);
                Assert.True(await planets.IsOfficeAsync(officeId, CancellationToken.None));
            }

            var rate = Assert.IsType<PyReal>(await QuoteAsync()).Value;
            if (useSkyhook)
                Assert.Equal(0.17, rate, precision: 8);
            long stockId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await wallets.EnsureAsync(connection, transaction, pilot);
                await wallets.AdjustAsync(connection, transaction, pilot, 10_000_000m, 0, 0,
                    "planetary customs test funds", nowMs, $"poco-processor:{Guid.NewGuid():N}");
                stockId = await items.CreateAsync(connection, transaction,
                    new NewItem(input, pilot, officeId, ItemFlags.Hangar, Quantity: swapAtCapacity ? 1000 : 6000));
                await store.SaveAsync(connection, transaction, pilot, planetId, ColonyDocument.From(colony), importTime);
                await transaction.CommitAsync();
            }

            var office = Assert.IsType<Item>(await items.GetAsync(officeId));
            var inventory = new InvBrokerService(items, null!, null!, null!, null!, () => nowMs, new CustomsOfficeTestSpace(office))
            {
                Customs = planets,
            };
            if (swapAtCapacity)
            {
                await ImportExportWithPlanetAsync(inventory, session, officeId, padId,
                    new PyDict([new KeyValuePair<PyValue, PyValue>(new PyLong(stockId), new PyLong(1000))]),
                    new PyDict([new KeyValuePair<PyValue, PyValue>(new PyInt(product), new PyLong(20))]), rate);
                Assert.Null(await items.GetAsync(stockId));
                var exported = Assert.Single(await items.InLocationAsync(officeId, pilot));
                Assert.Equal((product, 20L), (exported.TypeId, exported.Quantity));
                // Import 1,000 × 0.5 × 5 × 0.10, export 20 × 1 × 400 × 0.10.
                Assert.Equal(9_998_950m, await wallets.AccountBalanceAsync(new WalletAccount(pilot)));
                return;
            }

            await ImportExportWithPlanetAsync(inventory, session, officeId, padId,
                new PyDict([new KeyValuePair<PyValue, PyValue>(new PyLong(stockId), new PyLong(6000))]), new PyDict([]), rate);
            nowMs += 1000;
            await ImportExportWithPlanetAsync(inventory, session, officeId, padId, new PyDict([]),
                new PyDict([new KeyValuePair<PyValue, PyValue>(new PyInt(input), new PyLong(20))]), rate);
            if (useSkyhook)
            {
                Assert.Null(await items.GetAsync(stockId));
                var exported = Assert.Single(await items.InLocationAsync(officeId, pilot));
                Assert.Equal((input, 20L, ItemFlags.Hangar), (exported.TypeId, exported.Quantity, exported.Flag));
            }

            static PyValue Field(PyValue value, string name) =>
                Assert.IsType<PyDict>(Assert.IsType<PyObject>(value).Args).Entries.Single(pair => pair.Key is PyStr key && key.Value == name).Value;

            nowMs += 30 * 60 * 1000;
            var snapshot = await planets.GetPlanetInfo(new ServiceCall
            {
                Method = "GetPlanetInfo", Args = [new PyLong(planetId)], Session = session,
            });
            var pins = Assert.IsType<PyList>(Field(snapshot, "pins"));
            var pad = Assert.Single(pins.Items, pin => Field(pin, "pinID") is PyLong { Value: padId });
            var contents = Assert.IsType<PyDict>(Field(pad, "contents"));
            Assert.Contains(contents.Entries, pair => pair.Key is PyInt { Value: product } && pair.Value is PyInt { Value: 20 });
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    private static PyValue Rates(double corporation, double alliance) => Py.KeyVal(
        ("corporation", new PyReal(corporation)), ("alliance", new PyReal(alliance)),
        ("standingHigh", new PyReal(0.17)), ("standingGood", new PyReal(0.13)),
        ("standingNeutral", new PyReal(0.09)), ("standingBad", new PyReal(0.07)),
        ("standingHorrible", new PyReal(0.03)));

    private static void AssertFundsError(MachoWrappedException error, decimal amount, decimal balance)
    {
        var expected = MachoErrors.UserError("NotEnoughMoney",
            ("amount", new PyReal((double)amount)), ("balance", new PyReal((double)balance)));
        Assert.Equal(MarshalCodec.Encode(expected.Payload), MarshalCodec.Encode(error.Error.Payload));
    }

    private static async Task UpdateOrbitalSettingsAsync(
        HostRuntime host, long pilot, long corporationId, long roles, long orbitalId, int reinforceHour,
        PyValue rates, int standingLevel, bool allowAlliance, bool allowStandings, long? accessGroupId)
    {
        var session = Session(pilot);
        session.Set("corpid", new PyLong(corporationId));
        session.Set("corprole", new PyLong(roles));
        var wireArgs = RoundTrip(Py.Tuple(
            new PyLong(orbitalId), new PyInt(reinforceHour), rates, new PyInt(standingLevel),
            new PyInt(allowAlliance ? 1 : 0),
            new PyInt(allowStandings ? 1 : 0),
            accessGroupId is { } groupId ? new PyLong(groupId) : PyNone.Instance));
        if (rates is PyObject)
        {
            var keyVal = Assert.IsType<PyObject>(wireArgs.Items[2]);
            Assert.Equal("util.KeyVal", Eve.Macho.JsSemantics.StringValue(keyVal.Name));
            var taxRates = Assert.IsType<PyDict>(keyVal.Args);
            Assert.Equal(7, taxRates.Entries.Count);
            Assert.Equal(
                new[] { "corporation", "alliance", "standingHigh", "standingGood", "standingNeutral", "standingBad", "standingHorrible" }.Order().ToArray(),
                taxRates.Entries.Select(entry => Eve.Macho.JsSemantics.StringValue(entry.Key)).Order().ToArray());
            Assert.All(taxRates.Entries, entry => Assert.IsType<PyReal>(entry.Value));
        }
        var result = await HostOrbitalCallAsync(host, session, "UpdateSettings", wireArgs);
        Assert.Equal(PyNone.Instance, result);
    }

    private static async Task<PyTuple> HostSettingsInfoAsync(HostRuntime host, long pilot, long orbitalId) =>
        Assert.IsType<PyTuple>(await HostOrbitalCallAsync(host, Session(pilot), "GetSettingsInfo", RoundTrip(Py.Tuple(new PyLong(orbitalId)))));

    private static async Task<PyValue> HostOrbitalCallAsync(HostRuntime host, ClientSession session, string method, PyTuple args)
    {
        var response = Assert.IsType<PyTuple>(await host.Registry.Lookup("planetOrbitalRegistryBroker")!.CallAsync(new ServiceCall
        {
            Method = "MachoBindObject",
            Args = WireArgs(new PyLong(Jita), RoundTrip(Py.Tuple(new PyStr(method), args, PyNone.Instance))),
            Session = session,
        }));
        Assert.IsType<PySubStruct>(response.Items[0]);
        return RoundTrip(response.Items[1]);
    }

    private static IReadOnlyList<PyValue> WireArgs(params PyValue[] values) => RoundTrip(Py.Tuple(values)).Items;

    private static PyValue RoundTrip(PyValue value) => MarshalCodec.Decode(MarshalCodec.Encode(value));

    private static PyTuple RoundTrip(PyTuple value) =>
        Assert.IsType<PyTuple>(RoundTrip((PyValue)value));

    private static void AssertOrbitalSettings(
        PyTuple settings, int reinforceHour, double corporationRate, double allianceRate, int standingLevel,
        bool allowAlliance, bool allowStandings, long? accessGroupId)
    {
        Assert.Equal(6, settings.Items.Count);
        Assert.Equal(reinforceHour, Assert.IsType<PyInt>(settings.Items[0]).Value);
        var keyVal = Assert.IsType<PyObject>(settings.Items[1]);
        Assert.Equal("util.KeyVal", Eve.Macho.JsSemantics.StringValue(keyVal.Name));
        var taxRates = Assert.IsType<PyDict>(keyVal.Args);
        var expectedRates = new (string Name, double Value)[]
        {
            ("corporation", corporationRate), ("alliance", allianceRate),
            ("standingHigh", 0.17), ("standingGood", 0.13), ("standingNeutral", 0.09),
            ("standingBad", 0.07), ("standingHorrible", 0.03),
        };
        Assert.Equal(expectedRates.Select(rate => rate.Name).Order(),
            taxRates.Entries.Select(entry => Eve.Macho.JsSemantics.StringValue(entry.Key)).Order());
        foreach (var (name, value) in expectedRates)
        {
            var rate = taxRates.Entries.Single(entry => Eve.Macho.JsSemantics.StringValue(entry.Key) == name);
            Assert.Equal(value, Assert.IsType<PyReal>(rate.Value).Value, 6);
        }
        Assert.Equal(standingLevel, Assert.IsType<PyInt>(settings.Items[2]).Value);
        Assert.Equal(allowAlliance ? PyBool.True : PyBool.False, settings.Items[3]);
        Assert.Equal(allowStandings ? PyBool.True : PyBool.False, settings.Items[4]);
        if (accessGroupId is { } groupId)
            Assert.Equal(groupId, Assert.IsType<PyLong>(settings.Items[5]).Value);
        else
            Assert.IsType<PyNone>(settings.Items[5]);
    }

    private async Task<long> InsertPilotAsync(NpgsqlDataSource source, PgCharacterStore characters)
    {
        var pilot = new NewCharacter(AccountId, $"Customs Host Pilot {Guid.NewGuid():N}", Gender: 1, RaceId: 1, BloodlineId: 1, AncestryId: 10, SchoolId: 35, TypeId: 1373,
            CorporationId: CorporationId, FactionId: 500001, StationId: 60000610, SolarSystemId: Jita, ConstellationId: 20000020, RegionId: 10000002,
            DollInfo: null, PortraitInfo: null);
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await characters.InsertAsync(connection, transaction, pilot);
        await new PgSkillStore(source, Schema("EVE_SKILLS_SCHEMA")).GrantAsync(connection, transaction, id,
            [new Eve.Skills.CharacterSkill(3363, 1, 0)]);
        await transaction.CommitAsync();
        return id;
    }

    private static async Task UpdateOfficeRatesAsync(HostRuntime host, long pilot, long corporationId, long officeId, double rate)
    {
        var service = host.Registry.Lookup("planetOrbitalRegistryBroker")!;
        var session = Session(pilot);
        session.Set("corpid", new PyLong(corporationId));
        session.Set("corprole", new PyInt(1));
        var rates = Py.KeyVal(
            ("corporation", new PyReal(rate)), ("alliance", new PyReal(0.05)),
            ("standingHigh", new PyReal(0.05)), ("standingGood", new PyReal(0.05)),
            ("standingNeutral", new PyReal(0.05)), ("standingBad", new PyReal(0.05)),
            ("standingHorrible", new PyReal(0.05)));
        await service.CallAsync(new ServiceCall
        {
            Method = "UpdateSettings",
            Args = [new PyLong(officeId), new PyInt(0), rates, new PyInt(0), PyBool.True, PyBool.True, PyNone.Instance],
            Session = session,
        });
    }

    private static async Task<double> HostTaxRateAsync(HostRuntime host, long pilot, long officeId)
    {
        var service = host.Registry.Lookup("planetOrbitalRegistryBroker")!;
        var result = await service.CallAsync(new ServiceCall
        {
            Method = "GetTaxRate", Args = [new PyLong(officeId)], Session = Session(pilot),
        });
        return Assert.IsType<PyReal>(result).Value;
    }

    private static async Task ImportExportWithPlanetAsync(
        InvBrokerService inventory, ClientSession session, long officeId, long launchpadId, PyDict imports, PyDict exports, double taxRate)
    {
        var response = Assert.IsType<PyTuple>(await inventory.MachoBindObject(new ServiceCall
        {
            Method = "MachoBindObject",
            Args =
            [
                new PyTuple([new PyLong(officeId)]),
                new PyTuple([
                    new PyStr("ImportExportWithPlanet"),
                    new PyTuple([new PyLong(launchpadId), imports, exports, new PyReal(taxRate)]),
                    PyNone.Instance,
                ]),
            ],
            Session = session,
        }));
        Assert.IsType<PySubStruct>(response.Items[0]);
        Assert.Equal(PyNone.Instance, response.Items[1]);
    }

    private sealed class AccountChangeSink : IPacketSink
    {
        public List<MachoPacket> Packets { get; } = [];

        public void Send(PyValue packet)
        {
            if (MachoPacket.Decode(packet) is { Type: MachoMessage.Notification } notification &&
                notification.Dest.BroadcastId == "OnAccountChange")
                Packets.Add(notification);
        }
    }

    private static void AssertAccountChange(AccountChangeSink sink, string idType, long owner, decimal balance)
    {
        var notice = Assert.Single(sink.Packets);
        Assert.Equal(idType, notice.Dest.IdType);
        var payload = Assert.IsType<PyTuple>(notice.Payload);
        var envelope = Assert.IsType<PyTuple>(Assert.Single(payload.Items));
        var inner = Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(envelope.Items[1]).Value));
        var args = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(inner.Items[1]).Items[1]);
        // a str of the client's Python 2 comes off the wire as bytes
        Assert.Equal("cash"u8.ToArray(), Assert.IsType<PyBytes>(args.Items[0]).Value.ToArray());
        Assert.Equal(owner, args.Items[1] is PyLong large ? large.Value : Assert.IsType<PyInt>(args.Items[1]).Value);
        Assert.Equal(new PyReal((double)balance), args.Items[2]);
    }

    private static ClientSession Session(long pilot, IPacketSink? sink = null)
    {
        var session = new ClientSession(sink) { CharacterId = pilot };
        session.Set("corpid", new PyLong(CorporationId));
        session.Set("solarsystemid2", new PyLong(Jita));
        return session;
    }

    internal sealed class CustomsOfficeTestSpace(Item office) : ISpaceContainers
    {
        public bool IsInSpace(ClientSession session) => true;
        public int? SolarSystemOf(ClientSession session) => (int)office.LocationId;
        public Task<Item?> OpenAsync(ClientSession session, long containerId, CancellationToken cancellationToken) =>
            Task.FromResult(containerId == office.Id ? office : null);
        public Task<long?> MoveAsync(ClientSession session, long itemId, long sourceId, long destinationId, long? quantity,
            CancellationToken cancellationToken) => Task.FromResult<long?>(null);
        public Task<bool?> MoveAllAsync(ClientSession session, IReadOnlyList<long> itemIds, long sourceId, long destinationId,
            CancellationToken cancellationToken) => Task.FromResult<bool?>(null);
        public Task<IReadOnlyList<long>> JettisonAsync(ClientSession session, IReadOnlyList<long> itemIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<long>>([]);
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static PyValue JournalField(PyValue row, string name) =>
        Assert.IsType<PyDict>(Assert.IsType<PyObject>(row).Args).Entries
            .Single(entry => Assert.IsType<PyStr>(entry.Key).Value == name).Value;

    private static HostSettings Settings() => HostTestDatabase.Settings();
}
