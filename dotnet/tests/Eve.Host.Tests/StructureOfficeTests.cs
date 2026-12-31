using System.Text.Json.Nodes;
using Eve.Characters;
using Eve.Corporations;
using Eve.Data;
using Eve.GameStore;
using Eve.Identity;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Sde;
using Eve.Structures;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

/// <summary>
/// Corporation offices at an Upwell structure through the real host composition (ST-12), on scratch PostgreSQL schemas: the Corporation Offices service is online
/// with no module or fuel (EVE University wiki); the rent of the profile is quoted and charged once to the renting corporation and credited to the owner; an office
/// the corporation cannot pay for is refused; the rent falls due as a durable job that renews a paid office (auto-pay) or gives an unpaid one up (its items to
/// asset safety), and a Director gives an office up by hand.
/// </summary>
[Collection("host-composition")]
public sealed class StructureOfficeTests : IAsyncLifetime
{
    private const long Corporation = 98_000_001, Outsider = 98_000_002, StructureId = 1_001;
    private const long Jita = 30_000_142, AccessGroup = 500;
    private const int Astrahus = 35_832, OfficesService = StructureServiceIds.Offices, RentalBillType = 2;
    private const long OwnerRent = 25_000, OutsiderRent = 40_000, Balance = 1_000_000;
    private const int OfficeFolderType = 26, Veldspar = 1230, CompressedVeldspar = 62516, CorpSag1 = 115;

    /// <summary>The environment the host reads: every schema on its own scratch name, plus the no-simulation switch.</summary>
    private static readonly string[] SchemaVariables =
    [
        "EVE_IDENTITY_SCHEMA", "EVE_GLOBAL_CONFIG_SCHEMA", "EVE_CHARACTERS_SCHEMA", "EVE_INVENTORY_SCHEMA", "EVE_SKILLS_SCHEMA", "EVE_WALLET_SCHEMA",
        "EVE_FITTING_SCHEMA", "EVE_NPC_SCHEMA", "EVE_SPACE_SCHEMA", "EVE_GAMESTORE_SCHEMA", "EVE_ASSET_SAFETY_SCHEMA", "EVE_CORPORATIONS_SCHEMA",
        "EVE_MARKET_SCHEMA", "EVE_FLEET_SCHEMA", "EVE_INDUSTRY_SCHEMA", "EVE_SCHEDULER_SCHEMA", "EVE_EVENTS_SCHEMA", "EVE_RELATIONS_SCHEMA",
        "EVE_CONTENT_SCHEMA", "EVE_CRIMEWATCH_SCHEMA", "EVE_STRUCTURES_SCHEMA",
        "EVE_TRADE_SCHEMA", "EVE_BOOKMARKS_SCHEMA", "EVE_ESS_SCHEMA",
    ];

    private readonly string _prefix = "so" + Guid.NewGuid().ToString("N")[..10];
    private readonly Dictionary<string, string?> _saved = [];
    private readonly List<string> _schemas = [];

    private string Schema(string variable) => variable["EVE_".Length..^"_SCHEMA".Length].ToLowerInvariant() is var name ? $"{_prefix}_{name}" : "";

    private string Url => Environment.GetEnvironmentVariable("EVE_PG_URL")!;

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
        var url = Environment.GetEnvironmentVariable("EVE_PG_URL");
        if (url is not null)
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
    public async Task Vault_withdrawals_use_station_structure_and_office_hangars_without_double_debit()
    {
        const int plexType = 44992;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        var actor = await SeedPilotAsync(_prefix + "1", Outsider);
        await SeedWorldAsync(source, actor, CorporationRoles.Director, Balance);
        var wallets = new PgWalletStore(source, Schema("EVE_WALLET_SCHEMA"));
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await wallets.OpenAsync(connection, transaction, actor, 0, 30);
            await transaction.CommitAsync();
        }

        var npcStation = (await StationCatalog.LoadAsync(new SdeReader(source))).All.First();
        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var inventory = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
            var offices = new CorporationOfficeStore(source, Schema("EVE_CORPORATIONS_SCHEMA"));
            var office = await offices.WriteAsync(async (connection, transaction) =>
            {
                var folder = await inventory.CreateAsync(connection, transaction,
                    new NewItem(OfficeFolderType, Outsider, StructureId, ItemFlags.Hangar, Singleton: true));
                return await offices.RentAsync(connection, transaction, Outsider, folder,
                    new CorporationOfficeStation(StructureId, Astrahus, Corporation, Jita, 0),
                    OwnerRent, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), creditorId: Corporation);
            });

            var sink = new WithdrawalSink();
            var session = new ClientSession(sink) { SessionId = 501, CharacterId = actor, UserId = 1 };
            session.Set("corpid", new PyLong(Outsider));
            session.Set("stationid", new PyLong(npcStation.Id));
            var broker = Assert.IsAssignableFrom<IService>(host.Registry.Lookup("invbroker"));
            async Task<PyStr> Withdraw(long id, long quantity, long destination, int flag) =>
                Assert.IsType<PyStr>(await broker.CallAsync(Call(session, "WithdrawPlexFromVault", id, new PyLong(quantity),
                    new PyLong(destination), new PyStr("VaultToInventory"), new PyInt(flag), PyNone.Instance)));

            var stationReference = await Withdraw(1, 4, npcStation.Id, ItemFlags.Hangar);
            Assert.False(sink.Packets.Reader.TryRead(out _));
            session.RunAfterResponse();
            await sink.ExpectAsync("OnPlexItemAddedToInventory");
            Assert.Equal(stationReference, await Withdraw(1, 4, npcStation.Id, ItemFlags.Hangar));
            session.RunAfterResponse();
            await sink.ExpectAsync("OnPlexItemAddedToInventory");

            session.Set("stationid", PyNone.Instance);
            session.Set("structureid", new PyLong(StructureId));
            await Withdraw(2, 5, StructureId, ItemFlags.Hangar);
            session.RunAfterResponse();
            await sink.ExpectAsync("OnPlexItemAddedToInventory");
            await Withdraw(3, 6, office.OfficeId, ItemFlags.CorpSAG1);
            session.RunAfterResponse();
            await sink.ExpectAsync("OnPlexItemAddedToInventory");

            Assert.Equal(4, Assert.Single(await inventory.InLocationAsync(npcStation.Id, actor),
                item => item.TypeId == plexType && item.Flag == ItemFlags.Hangar).Quantity);
            Assert.Equal(5, Assert.Single(await inventory.InLocationAsync(StructureId, actor),
                item => item.TypeId == plexType && item.Flag == ItemFlags.Hangar).Quantity);
            Assert.Equal(6, Assert.Single(await inventory.InLocationAsync(office.HangarLocationId, Outsider),
                item => item.TypeId == plexType && item.Flag == ItemFlags.CorpSAG1).Quantity);

            await Withdraw(4, 16, StructureId, ItemFlags.Hangar);
            session.RunAfterResponse();
            await sink.ExpectAsync("OnPlexWithdrawFailed");
            Assert.Equal(15, await wallets.ReadPlexVaultBalanceAsync([actor]));
            Assert.Equal(3, (await wallets.ReadPlexLogIdsAsync(1)).Count);
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    private sealed class WithdrawalSink : IPacketSink
    {
        public System.Threading.Channels.Channel<PyValue> Packets { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<PyValue>();

        public void Send(PyValue packet) => Packets.Writer.TryWrite(packet);

        public async Task ExpectAsync(string name)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (await Packets.Reader.WaitToReadAsync(timeout.Token))
                if (Packets.Reader.TryRead(out var packet) && MachoPacket.Decode(packet)?.Dest.BroadcastId == name)
                    return;
            throw new InvalidOperationException($"Expected {name}.");
        }
    }

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private static HostSettings Settings() => HostTestDatabase.Settings();

    /// <summary>A pilot's session at the structure, in the corporation the test names.</summary>
    private static ClientSession PilotAtStructure(long characterId, long corporationId, Sink? sink = null)
    {
        var session = new ClientSession(sink ?? new Sink()) { SessionId = 402, CharacterId = characterId };
        session.Set("charid", new PyInt(characterId));
        session.Set("corpid", new PyInt(corporationId));
        session.Set("corporationID", new PyInt(corporationId));
        session.Set("structureid", new PyInt(StructureId));
        return session;
    }

    private static bool IsBillReceived(PyValue packet) =>
        MachoPacket.Decode(packet) is { Type: MachoMessage.Notification, Dest.BroadcastId: "OnBillReceived" };

    private static ServiceCall Call(ClientSession session, string method, long id, params PyValue[] args) =>
        new() { Session = session, Method = method, Args = args, CallId = new PyInt(id) };

    /// <summary>A structure in the game store's legacy shape: an Astrahus of the corporation in Jita, shield stage, full power.</summary>
    private static JsonObject SeededStructure() => new()
    {
        ["structureID"] = StructureId,
        ["typeID"] = Astrahus,
        ["solarSystemID"] = Jita,
        ["ownerCorpID"] = Corporation,
        ["itemName"] = "Office Structure",
        ["position"] = new JsonObject { ["x"] = 1.0, ["y"] = 2.0, ["z"] = 3.0 },
        ["state"] = StructureState.ShieldVulnerable,
        ["upkeepState"] = UpkeepState.FullPower,
        ["stateStartedAt"] = 0,
        ["stateEndsAt"] = 0,
        ["hasQuantumCore"] = true,
    };

    /// <summary>
    /// The structure, and the owner's default profile: Corporation Office Rent (20) is <see cref="OwnerRent"/> for the owner and <see cref="OutsiderRent"/> for the
    /// members of the access group that names the Outsider corporation.
    /// </summary>
    private async Task SeedAsync(NpgsqlDataSource source, long outsiderRent = OutsiderRent, bool profileOnly = false, bool grantAccess = true)
    {
        await using var store = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        await store.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, "structure-office-" + _prefix);
        await using var cache = new GameStoreCache(store, owner,
            new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World, FlushDelay = TimeSpan.FromHours(1) });
        await cache.RecoverAsync();
        if (!profileOnly)
        {
            await cache.LoadAsync("structures");
            Assert.True(cache.Write("structures", "/" + StructureId, SeededStructure()).Success);
            await cache.FlushTableAsync("structures");
            await cache.LoadAsync("accessGroups");
            Assert.True(cache.Write("accessGroups", "/" + AccessGroup, new JsonObject
            {
                ["groupID"] = AccessGroup,
                ["creatorID"] = Corporation,
                ["members"] = new JsonArray(new JsonObject { ["memberID"] = grantAccess ? Outsider : Corporation, ["membershipType"] = 1 }),
            }).Success);
            await cache.FlushTableAsync("accessGroups");
        }
        await cache.LoadAsync("structureProfiles");
        Assert.True(cache.Write("structureProfiles", "/", new JsonObject
        {
            ["meta"] = new JsonObject { ["version"] = 1 },
            ["nextProfileID"] = 8,
            ["profilesByID"] = new JsonObject
            {
                ["7"] = new JsonObject
                {
                    ["profileID"] = 7, ["corporationID"] = Corporation, ["name"] = "Default Profile", ["description"] = "", ["isDefault"] = true,
                    ["settingsBySettingID"] = new JsonObject
                    {
                        ["20"] = new JsonArray(
                            new JsonObject { ["groupID"] = 0, ["value"] = OwnerRent },
                            new JsonObject { ["groupID"] = AccessGroup, ["value"] = outsiderRent }),
                    },
                },
            },
        }).Success);
        await cache.FlushTableAsync("structureProfiles");
    }

    /// <summary>A pilot in the characters schema (the host reads its corporation from there).</summary>
    private async Task<long> SeedPilotAsync(string name, long corporationId)
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await PgCharacterStore.MigrateAsync(source, Schema("EVE_CHARACTERS_SCHEMA"));
        var station = (await HostTestDatabase.StationsAsync(source)).All.First();
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var characterId = await new PgCharacterStore(source, Schema("EVE_CHARACTERS_SCHEMA")).InsertAsync(connection, transaction,
            new NewCharacter(1, name, 0, 1, 1, 1, 11, 1376, corporationId, null, station.Id, station.SolarSystemId, station.ConstellationId, station.RegionId, null, null));
        await transaction.CommitAsync();
        return characterId;
    }

    /// <summary>A corporation of the test: its row, its member and the member's roles, and its wallet's main account funded with <paramref name="isk"/>.</summary>
    private async Task SeedCorporationAsync(NpgsqlDataSource source, long corporationId, long memberId, long roles, decimal isk)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Exec(connection, transaction,
            $"INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.owner_names (owner_id, name_key, ticker_key, is_npc) VALUES ($1, $2, $3, false) ON CONFLICT DO NOTHING",
            corporationId, $"office test corporation {corporationId}", $"OT{corporationId}");
        await Exec(connection, transaction,
            $"INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.corporations (id, name, ticker, ceo_id, creator_id, station_id, solar_system_id, tax_rate, lp_tax_rate, description, url, member_limit, is_npc, created_ms) " +
            "VALUES ($1, $2, $3, $4, $4, 0, 0, 0, 0, '', '', 100, false, 0) ON CONFLICT DO NOTHING",
            corporationId, $"office test corporation {corporationId}", $"OT{corporationId}", memberId);
        await Exec(connection, transaction,
            $"INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.members (corporation_id, character_id, roles, started_ms) VALUES ($1, $2, $3, 0) ON CONFLICT DO NOTHING",
            corporationId, memberId, roles);
        await Exec(connection, transaction,
            $"INSERT INTO {Schema("EVE_WALLET_SCHEMA")}.balances (owner_id, account_key, isk, plex) VALUES ($1, 1000, $2, 0) ON CONFLICT DO NOTHING",
            corporationId, isk);
        await transaction.CommitAsync();
    }

    private static async Task Exec(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T?> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await using var command = source.CreateCommand(sql);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)Convert.ChangeType(result, typeof(T));
    }

    private async Task<decimal> BalanceAsync(long owner) => await ScalarAsync<decimal>(
        $"SELECT isk FROM {Schema("EVE_WALLET_SCHEMA")}.balances WHERE owner_id = $1 AND account_key = 1000", owner);

    private async Task<bool> OfficeActiveAsync(long corporationId) => await ScalarAsync<bool>(
        $"SELECT count(*) > 0 FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rentals WHERE corporation_id = $1 AND station_id = $2 AND active",
        corporationId, StructureId);

    private async Task<long> WrapCountAsync(long corporationId) => await ScalarAsync<long>(
        $"SELECT count(*) FROM {Schema("EVE_ASSET_SAFETY_SCHEMA")}.asset_safety_wraps WHERE scope = 2 AND corporation_id = $1 AND source_structure_id = $2",
        corporationId, StructureId);

    private async Task<JsonObject> WaitForInboxAsync(NpgsqlDataSource source, long recipient, int type)
    {
        await using var mailbox = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
        JsonObject? notice = null;
        Assert.True(await WaitForAsync(async () =>
        {
            var box = await mailbox.ReadGroupEntityAsync("notifications", "boxes", recipient.ToString(System.Globalization.CultureInfo.InvariantCulture));
            notice = (box?["byID"] as JsonObject)?.Select(row => row.Value).OfType<JsonObject>()
                .SingleOrDefault(row => row["typeID"]!.GetValue<int>() == type);
            return notice is not null;
        }, TimeSpan.FromSeconds(60)));
        return notice!;
    }

    private async Task SetRentDueAsync(long corporationId, long? dueAt = null)
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await using (var bills = source.CreateCommand($"""
            WITH backdated AS (
                UPDATE {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rentals SET rented_at_ms = $2 - $3 WHERE corporation_id = $1 AND active
            )
            UPDATE {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills SET issued_at_ms = $2 - $3, due_at_ms = $2 WHERE corporation_id = $1 AND status = 0
            """))
        {
            bills.Parameters.Add(new NpgsqlParameter { Value = corporationId });
            bills.Parameters.Add(new NpgsqlParameter { Value = dueAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            bills.Parameters.Add(new NpgsqlParameter { Value = CorporationOfficeStore.RentalCycleMs });
            await bills.ExecuteNonQueryAsync();
        }
        await using var jobs = source.CreateCommand(
            $"UPDATE {Schema("EVE_SCHEDULER_SCHEMA")}.jobs SET run_at_ms = 0 WHERE kind = 'office.rent_due' AND state = 'pending'");
        await jobs.ExecuteNonQueryAsync();
    }

    private async Task SetAutoPayAsync(NpgsqlDataSource source, long corporationId, bool enabled)
    {
        await using var command = source.CreateCommand(
            $"INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.corporation_bill_auto_pay_settings (owner_id, division_id, enabled_bill_types) VALUES ($1, 1000, $2::jsonb) " +
            "ON CONFLICT (owner_id) DO UPDATE SET enabled_bill_types = EXCLUDED.enabled_bill_types");
        command.Parameters.Add(new NpgsqlParameter { Value = corporationId });
        command.Parameters.Add(new NpgsqlParameter { Value = enabled ? $"{{\"{RentalBillType}\": true}}" : "{}" });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> WaitForAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (await condition()) return true;
            await Task.Delay(200);
        }
        return await condition();
    }

    private async Task SeedWorldAsync(NpgsqlDataSource source, long renterMember, long renterRoles, decimal renterIsk, bool grantAccess = true)
    {
        // the schemas the corporation rows go to exist before the host starts (the host migrates them again, which does nothing)
        await PgWalletStore.MigrateAsync(source, Schema("EVE_WALLET_SCHEMA"));
        await CorporationStore.MigrateAsync(source, Schema("EVE_CORPORATIONS_SCHEMA"));
        await CorporationOfficeStore.MigrateAsync(source, Schema("EVE_CORPORATIONS_SCHEMA"));
        await SeedAsync(source, grantAccess: grantAccess);
        await SeedCorporationAsync(source, Corporation, await SeedPilotAsync("Owner CEO", Corporation), 0, 0m);
        await SeedCorporationAsync(source, Outsider, renterMember, renterRoles, renterIsk);
    }

    [PgFact]
    public async Task The_office_service_is_online_with_no_module_and_the_structure_is_an_office_site()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await SeedAsync(source);
        var member = await SeedPilotAsync("Office Pilot", Corporation);
        var outsider = await SeedPilotAsync("Outside Pilot", Outsider);

        var host = await HostComposition.BuildAsync(Settings());
        var offices = host.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered");

        // the structure binds (it is not an NPC station); the owner's member is quoted the owner's rent, a group member the group's rent
        Assert.IsType<PyTuple>(await offices.CallAsync(Call(PilotAtStructure(member, Corporation), "MachoBindObject", 1, new PyInt(StructureId))));
        Assert.Equal(new PyLong(OwnerRent), await offices.CallAsync(Call(PilotAtStructure(member, Corporation), "GetPriceQuote", 2, new PyInt(Corporation))));
        Assert.Equal(new PyLong(OutsiderRent), await offices.CallAsync(Call(PilotAtStructure(outsider, Outsider), "GetPriceQuote", 3, new PyInt(Outsider))));
        await host.ShutdownAsync();

        // a restart keeps the profile rent; the office service stays online in the structures schema
        var restarted = await HostComposition.BuildAsync(Settings());
        var again = restarted.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered after the restart");
        Assert.Equal(new PyLong(OutsiderRent), await again.CallAsync(Call(PilotAtStructure(outsider, Outsider), "GetPriceQuote", 4, new PyInt(Outsider))));
        await restarted.ShutdownAsync();

        var legacy = (await new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA")).ReadLegacyTableAsync())[StructureId.ToString()]!.AsObject();
        Assert.Equal(ServiceState.Online, legacy["serviceStates"]![OfficesService.ToString()]!.GetValue<int>());
    }

    [PgFact]
    public async Task Upwell_insurance_lists_office_hulls_and_primes_only_visible_ship_names()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        var actor = await SeedPilotAsync(_prefix + "1", Outsider);
        var denied = await SeedPilotAsync(_prefix + "2", Outsider);
        await SeedWorldAsync(source, actor, CorporationRoles.RentOffice | CorporationRoles.Accountant, Balance);
        await using (var connection = await source.OpenConnectionAsync())
        {
            await Exec(connection, null,
                $"INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.members (corporation_id, character_id, roles, started_ms) VALUES ($1, $2, $3, 0)",
                Outsider, denied, CorporationRoles.Accountant);
        }

        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var session = PilotAtStructure(actor, Outsider);
            session.Set("solarsystemid2", new PyInt(Jita));
            var owner = await ScalarAsync<long>(
                $"SELECT ceo_id FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.corporations WHERE id = $1", Corporation);
            var settings = host.Registry.Lookup("structureSettings")!;
            var services = Assert.IsType<PyDict>(await settings.CallAsync(
                Call(PilotAtStructure(owner, Corporation), "CharacterGetServices", 1, new PyInt(StructureId))));
            Assert.Contains(services.Entries, service => service.Key == new PyInt(StructureServiceIds.Insurance)
                && service.Value == new PyInt(ServiceState.Online));
            Assert.Same(PyBool.False, await settings.CallAsync(
                Call(session, "CharacterHasService", 2, new PyInt(StructureId), new PyInt(StructureServiceIds.Insurance))));

            await host.Registry.Lookup("officeManager")!.CallAsync(Call(session, "RentOffice", 3, new PyLong(OutsiderRent)));
            var office = Assert.IsType<CorporationOffice>(await new CorporationOfficeStore(source, Schema("EVE_CORPORATIONS_SCHEMA"))
                .ActiveAtStationAsync(Outsider, StructureId));
            var items = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
            long personal, shared;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                personal = await items.CreateAsync(connection, transaction,
                    new NewItem(587, actor, StructureId, ItemFlags.Hangar, Singleton: true, CustomName: "Personal Hull"));
                shared = await items.CreateAsync(connection, transaction,
                    new NewItem(587, Outsider, office.OfficeFolderId, CorpSag1, Singleton: true, CustomName: "Office Hull"));
                await transaction.CommitAsync();
            }

            var broker = host.Registry.Lookup("invbroker")!;
            async Task<PyList> ListOffice(ClientSession pilot)
            {
                var bind = Assert.IsType<PySubStruct>(await broker.CallAsync(
                    Call(pilot, "GetInventoryFromId", 4, InventoryWire.Id(office.OfficeId), InventoryWire.Id(StructureId))));
                var fields = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(bind.Value).Decoded);
                var oid = Assert.IsType<PyStr>(fields.Items[0]).Value;
                return Assert.IsType<PyList>(await broker.CallAsync(new ServiceCall
                {
                    Session = pilot, Method = "List", Args = [], CallId = new PyInt(5), BoundObjectId = oid,
                }));
            }
            var itemRow = Assert.IsType<PyPackedRow>(Assert.Single((await ListOffice(session)).Items));
            Assert.Equal(new PyLong(shared), itemRow.Values[0]);
            Assert.Empty((await ListOffice(PilotAtStructure(denied, Outsider))).Items);

            var config = host.Registry.Lookup("config")!;
            var ids = new PyList([InventoryWire.Id(shared), InventoryWire.Id(personal), InventoryWire.Id(StructureId), new PyInt(42)]);
            async Task<string[]> Names(ClientSession pilot)
            {
                var payload = Assert.IsType<PyTuple>(await config.CallAsync(Call(pilot, "GetMultiLocationsEx", 6, ids)));
                return Assert.IsType<PyTuple>(payload.Items[1]).Items
                    .Select(row => Assert.IsType<PyWString>(Assert.IsType<PyTuple>(row).Items[1]).Value).ToArray();
            }
            Assert.Equal(new[] { "Office Hull", "Personal Hull", "Office Structure" }, await Names(session));
            Assert.Equal(new[] { "Office Structure" }, await Names(PilotAtStructure(denied, Outsider)));
            var structureStore = new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA"));
            Assert.Empty(await structureStore.SearchNamesAsync(structureIds: [shared, personal]));
            Assert.Equal(StructureId, Assert.Single(await structureStore.SearchNamesAsync(structureIds: [shared, StructureId])).Id);
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [PgFact]
    public async Task Denied_structure_rental_names_the_structure_without_charging_or_creating_an_office()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        var actor = await SeedPilotAsync(_prefix + "1", Outsider);
        await SeedWorldAsync(source, actor, CorporationRoles.RentOffice | CorporationRoles.Accountant, Balance, grantAccess: false);
        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            var session = PilotAtStructure(actor, Outsider);
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => host.Registry.Lookup("officeManager")!.CallAsync(
                Call(session, "RentOffice", 3, new PyLong(OutsiderRent))).AsTask());
            var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(refusal.Error.Payload).Header);
            var args = Assert.IsType<PyTuple>(header.Items[1]);
            Assert.Equal(new PyStr("StructureCorpOfficesDenied"), args.Items[0]);
            Assert.Contains(Assert.IsType<PyDict>(args.Items[1]).Entries, pair =>
                pair.Key.Equals(new PyStr("structureName")) && pair.Value.Equals(new PyStr("Office Structure")));
            Assert.False(await OfficeActiveAsync(Outsider));
            Assert.Equal(Balance, await BalanceAsync(Outsider));
        }
        finally { await host.ShutdownAsync(); }
    }

    [PgFact]
    public async Task A_changed_structure_rent_requires_a_fresh_quote_before_charging()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await SeedWorldAsync(source, await SeedPilotAsync("Renter", Outsider), CorporationRoles.RentOffice, Balance);
        var renter = await ScalarAsync<long>($"SELECT character_id FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.members WHERE corporation_id = $1", Outsider);

        var host = await HostComposition.BuildAsync(Settings());
        var offices = host.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered");
        var session = PilotAtStructure(renter, Outsider);
        var staleQuote = new PyLong(OwnerRent);
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(
            () => offices.CallAsync(Call(session, "RentOffice", 1, staleQuote)).AsTask());
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(refusal.Error.Payload).Header);
        var args = Assert.IsType<PyTuple>(header.Items[1]);
        Assert.Equal(new PyStr("CustomNotify"), args.Items[0]);
        Assert.False(await OfficeActiveAsync(Outsider));
        Assert.Equal(Balance, await BalanceAsync(Outsider));
        Assert.Equal(0m, await BalanceAsync(Corporation));
        Assert.Equal(0L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills WHERE corporation_id = $1", Outsider));

        var currentQuote = await offices.CallAsync(Call(session, "GetPriceQuote", 2, new PyInt(Outsider)));
        await offices.CallAsync(Call(session, "RentOffice", 3, currentQuote));
        // a second rent of the same office is answered without a charge
        await offices.CallAsync(Call(session, "RentOffice", 4, currentQuote));
        await host.ShutdownAsync();

        Assert.True(await OfficeActiveAsync(Outsider));
        Assert.Equal(Balance - OutsiderRent, await BalanceAsync(Outsider));
        Assert.Equal(OutsiderRent, await BalanceAsync(Corporation));
        Assert.Equal(Corporation, await ScalarAsync<long>(
            $"SELECT counterparty_id FROM {Schema("EVE_WALLET_SCHEMA")}.journal WHERE owner_id = {Outsider} AND ref_type_id = 13 AND amount < 0 ORDER BY id DESC LIMIT 1"));
        Assert.Equal(StructureId, await ScalarAsync<long>(
            $"SELECT reference_id FROM {Schema("EVE_WALLET_SCHEMA")}.journal WHERE owner_id = {Outsider} AND ref_type_id = 13 AND amount < 0 ORDER BY id DESC LIMIT 1"));
        Assert.Equal(Outsider, await ScalarAsync<long>(
            $"SELECT counterparty_id FROM {Schema("EVE_WALLET_SCHEMA")}.journal WHERE owner_id = {Corporation} AND ref_type_id = 13 AND amount > 0 ORDER BY id DESC LIMIT 1"));
        Assert.Equal(StructureId, await ScalarAsync<long>(
            $"SELECT reference_id FROM {Schema("EVE_WALLET_SCHEMA")}.journal WHERE owner_id = {Corporation} AND ref_type_id = 13 AND amount > 0 ORDER BY id DESC LIMIT 1"));
        // the office folder is the corporation's item at the structure, and the first due job is scheduled
        Assert.Equal(1L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_INVENTORY_SCHEMA")}.items WHERE owner_id = $1 AND location_id = $2 AND type_id = $3",
            Outsider, StructureId, OfficeFolderType));
        Assert.Equal(1L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_SCHEDULER_SCHEMA")}.jobs WHERE kind = 'office.rent_due' AND state = 'pending'"));
    }

    [PgFact]
    public async Task A_renter_who_cannot_pay_is_refused_and_nothing_is_written()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await SeedWorldAsync(source, await SeedPilotAsync("Broke Renter", Outsider), CorporationRoles.RentOffice, 100m);
        var renter = await ScalarAsync<long>($"SELECT character_id FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.members WHERE corporation_id = $1", Outsider);

        var host = await HostComposition.BuildAsync(Settings());
        var offices = host.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered");
        await Assert.ThrowsAnyAsync<Exception>(async () => await offices.CallAsync(Call(PilotAtStructure(renter, Outsider), "RentOffice", 1, new PyLong(OutsiderRent))));
        await host.ShutdownAsync();

        Assert.False(await OfficeActiveAsync(Outsider));
        Assert.Equal(100m, await BalanceAsync(Outsider));
        Assert.Equal(0m, await BalanceAsync(Corporation));
        Assert.Equal(0L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills WHERE corporation_id = $1", Outsider));
    }

    [PgFact]
    public async Task A_rent_paid_before_a_restart_is_not_charged_again_after_it()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await SeedWorldAsync(source, await SeedPilotAsync("Renter Again", Outsider), CorporationRoles.RentOffice, Balance);
        var renter = await ScalarAsync<long>($"SELECT character_id FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.members WHERE corporation_id = $1", Outsider);

        var first = await HostComposition.BuildAsync(Settings());
        await (first.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered"))
            .CallAsync(Call(PilotAtStructure(renter, Outsider), "RentOffice", 1, new PyLong(OutsiderRent)));
        await first.ShutdownAsync();

        var restarted = await HostComposition.BuildAsync(Settings());
        await (restarted.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered after the restart"))
            .CallAsync(Call(PilotAtStructure(renter, Outsider), "RentOffice", 2, new PyLong(OutsiderRent)));
        await restarted.ShutdownAsync();

        Assert.Equal(Balance - OutsiderRent, await BalanceAsync(Outsider));
        Assert.Equal(1L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills WHERE corporation_id = $1 AND status = 0", Outsider));
    }

    [PgFact]
    public async Task Rent_and_unrent_refresh_the_bill_list_and_only_rent_delivers_the_bill()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        var actor = await SeedPilotAsync("Bill Refresh Director", Outsider);
        await SeedWorldAsync(source, actor, CorporationRoles.RentOffice | CorporationRoles.Director, Balance);
        var host = await HostComposition.BuildAsync(Settings());
        var sink = new Sink();
        var session = PilotAtStructure(actor, Outsider, sink);
        host.CharacterSessions!.Enter(actor, session);
        var offices = host.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered");

        await offices.CallAsync(Call(session, "RentOffice", 1, new PyLong(OutsiderRent)));
        Assert.DoesNotContain(sink.Packets, IsBillReceived);
        session.RunAfterResponse();
        Assert.Single(sink.Packets, IsBillReceived);
        Assert.Equal(1L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills WHERE corporation_id = $1 AND status = 0", Outsider));
        var issued = await WaitForInboxAsync(source, actor, 10);
        Assert.Equal(Corporation, issued["senderID"]!.GetValue<long>());
        Assert.Equal(Outsider, issued["data"]!["debtorID"]!.GetValue<long>());
        Assert.Equal(StructureId, issued["data"]!["externalID2"]!.GetValue<long>());
        Assert.Equal(26, issued["data"]!["externalID"]!.GetValue<int>());
        Assert.Equal("long", issued["data"]!["dueDate"]!["type"]!.GetValue<string>());

        await offices.CallAsync(Call(session, "UnrentOffice", 2));
        Assert.Single(sink.Packets, IsBillReceived);
        session.RunAfterResponse();
        Assert.Equal(2, sink.Packets.Count(IsBillReceived));
        Assert.Equal(issued["notificationID"]!.GetValue<long>(),
            (await WaitForInboxAsync(source, actor, 10))["notificationID"]!.GetValue<long>());
        Assert.Equal(1L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills WHERE corporation_id = $1 AND status = 2", Outsider));
        await host.ShutdownAsync();
    }

    [PgFact]
    public async Task A_due_rent_is_paid_by_auto_pay_and_renews_the_office_once()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await SeedWorldAsync(source, await SeedPilotAsync("Auto Renter", Outsider), CorporationRoles.RentOffice, Balance);
        var renter = await ScalarAsync<long>($"SELECT character_id FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.members WHERE corporation_id = $1", Outsider);
        await SetAutoPayAsync(source, Outsider, enabled: true);

        var host = await HostComposition.BuildAsync(Settings());
        await (host.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered"))
            .CallAsync(Call(PilotAtStructure(renter, Outsider), "RentOffice", 1, new PyLong(OutsiderRent)));
        await SetRentDueAsync(Outsider);

        // the job pays the due bill from the division and opens the next one; the office stays
        Assert.True(await WaitForAsync(async () => await ScalarAsync<bool>(
            $"SELECT (SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills WHERE corporation_id = $1 AND status = 1) = 1 AND " +
            $"EXISTS (SELECT 1 FROM {Schema("EVE_SCHEDULER_SCHEMA")}.jobs WHERE kind = 'office.rent_due' AND state = 'pending' AND run_at_ms > $2)",
            Outsider, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), TimeSpan.FromSeconds(60)));
        var receipt = await WaitForInboxAsync(source, renter, 13);
        Assert.Equal(Corporation, receipt["senderID"]!.GetValue<long>());
        Assert.Equal(Outsider, receipt["data"]!["debtorID"]!.GetValue<long>());
        Assert.Equal(2, receipt["data"]!["billTypeID"]!.GetValue<int>());
        Assert.Equal("long", receipt["data"]!["paidDateTime"]!["type"]!.GetValue<string>());
        await host.ShutdownAsync();

        Assert.True(await OfficeActiveAsync(Outsider));
        Assert.Equal(1L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills WHERE corporation_id = $1 AND status = 0", Outsider));
        Assert.Equal(Balance - 2 * OutsiderRent, await BalanceAsync(Outsider));
        Assert.Equal(2 * OutsiderRent, await BalanceAsync(Corporation));
        // the renewed bill's job waits for its own due time
        Assert.True(await ScalarAsync<bool>(
            $"SELECT count(*) > 0 FROM {Schema("EVE_SCHEDULER_SCHEMA")}.jobs WHERE kind = 'office.rent_due' AND state = 'pending' AND run_at_ms > $1",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    [PgFact]
    public async Task An_unpaid_office_is_given_up_when_its_rent_falls_due_and_its_items_go_to_asset_safety_after_a_restart()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await SeedWorldAsync(source, await SeedPilotAsync("Late Renter", Outsider), CorporationRoles.RentOffice, Balance);
        var renter = await ScalarAsync<long>($"SELECT character_id FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.members WHERE corporation_id = $1", Outsider);

        var first = await HostComposition.BuildAsync(Settings());
        await (first.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered"))
            .CallAsync(Call(PilotAtStructure(renter, Outsider), "RentOffice", 1, new PyLong(OutsiderRent)));
        await first.ShutdownAsync();

        // the job waits in the scheduler across the restart; when the rent falls due the office is given up
        await SetRentDueAsync(Outsider);
        var restarted = await HostComposition.BuildAsync(Settings());
        Assert.True(await WaitForAsync(async () => !await OfficeActiveAsync(Outsider), TimeSpan.FromSeconds(60)));
        var moved = await WaitForInboxAsync(source, renter, 190);
        var issued = await WaitForInboxAsync(source, renter, 10);
        Assert.Null(issued["data"]!["outcome"]);
        Assert.Equal(Corporation, moved["senderID"]!.GetValue<long>());
        Assert.Equal(StructureId, moved["data"]!["structureID"]!.GetValue<long>());
        Assert.True(moved["data"]!["isCorpOwned"]!.GetValue<bool>());
        Assert.Equal("long", moved["data"]!["assetSafetyMinimumTimestamp"]!["type"]!.GetValue<string>());
        await restarted.ShutdownAsync();

        Assert.Equal(1L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills WHERE corporation_id = $1 AND status = 2", Outsider));
        Assert.Equal(1L, await WrapCountAsync(Outsider));
        Assert.Equal(Balance - OutsiderRent, await BalanceAsync(Outsider));
    }

    [PgFact]
    public async Task A_legacy_station_bill_is_credited_on_startup_and_its_due_job_impounds_office_assets()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        var renter = await SeedPilotAsync("Legacy Office Renter", Outsider);
        await SeedWorldAsync(source, renter, CorporationRoles.RentOffice, Balance);
        var inventorySchema = Schema("EVE_INVENTORY_SCHEMA");
        var corporationSchema = Schema("EVE_CORPORATIONS_SCHEMA");
        await PgItemStore.MigrateAsync(source, inventorySchema);

        var npcStation = (await StationCatalog.LoadAsync(new SdeReader(source))).All.First();
        var station = new CorporationOfficeStation(
            npcStation.Id, npcStation.TypeId, npcStation.OwnerId, npcStation.SolarSystemId, npcStation.Security);
        var items = new PgItemStore(source, inventorySchema);
        var offices = new CorporationOfficeStore(source, corporationSchema);
        var (officeId, assetId) = await offices.WriteAsync(async (connection, transaction) =>
        {
            await offices.LockStationAsync(connection, transaction, station.Id);
            var folder = await items.CreateAsync(connection, transaction,
                new NewItem(OfficeFolderType, Outsider, station.Id, ItemFlags.Hangar, Singleton: true));
            var office = await offices.RentAsync(connection, transaction, Outsider, folder, station,
                CorporationOfficeStore.MinimumRentIsk, 0, creditorId: null);
            var asset = await items.CreateAsync(connection, transaction,
                new NewItem(Veldspar, Outsider, office.HangarLocationId, CorpSag1, 10));
            return (office.OfficeId, asset);
        });
        Assert.Equal(new[] { station.Id }, await offices.StationsWithoutCreditorAsync());

        var host = await HostComposition.BuildAsync(Settings());
        try
        {
            Assert.True(await WaitForAsync(async () => await offices.ActiveAtStationAsync(Outsider, station.Id) is null,
                TimeSpan.FromSeconds(60)));
            Assert.Equal(station.OwnerId, await ScalarAsync<long>(
                $"SELECT creditor_id FROM {corporationSchema}.office_rent_bills WHERE office_id = $1 AND status = 2", officeId));
            Assert.Equal(CorporationOfficeStore.ImpoundedFlag, await ScalarAsync<int>(
                $"SELECT flag FROM {inventorySchema}.items WHERE id = $1 AND owner_id = $2", assetId, Outsider));
            Assert.Equal(1L, await ScalarAsync<long>(
                $"SELECT count(*) FROM {Schema("EVE_EVENTS_SCHEMA")}.outbox WHERE topic = 'office.station_lease_expired' AND key = $1",
                $"office:{officeId}"));

            await using var mailbox = new PersistenceStore(source, Schema("EVE_GAMESTORE_SCHEMA"));
            var recipient = renter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            async Task<JsonObject[]> NoticesAsync()
            {
                var box = await mailbox.ReadGroupEntityAsync("notifications", "boxes", recipient);
                return box?["byID"] is JsonObject records
                    ? records.Select(row => row.Value).OfType<JsonObject>()
                        .Where(row => row["typeID"]?.GetValue<int>() == 50).ToArray()
                    : [];
            }

            Assert.True(await WaitForAsync(async () => (await NoticesAsync()).Length > 0, TimeSpan.FromSeconds(60)));
            await host.Events!.PumpAsync();
            var notice = Assert.Single(await NoticesAsync());
            Assert.Equal(renter, notice["receiverID"]!.GetValue<long>());
            Assert.Equal((long)station.OwnerId, notice["senderID"]!.GetValue<long>());
            var data = Assert.IsType<JsonObject>(notice["data"]);
            Assert.Equal(26, data["typeID"]!.GetValue<int>());
            Assert.Equal(station.Id, data["stationID"]!.GetValue<long>());
            Assert.Equal(Outsider, data["corpID"]!.GetValue<long>());
            Assert.Equal("", data["errorText"]!.GetValue<string>());
        }
        finally
        {
            await host.ShutdownAsync();
        }
    }

    [PgFact]
    public async Task A_director_gives_an_office_up_and_its_items_go_to_asset_safety_while_a_member_cannot()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await SeedWorldAsync(source, await SeedPilotAsync("Office Director", Outsider), CorporationRoles.RentOffice | CorporationRoles.Director, Balance);
        var director = await ScalarAsync<long>($"SELECT character_id FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.members WHERE corporation_id = $1", Outsider);
        var member = await SeedPilotAsync("Plain Member", Outsider);
        await using (var connection = await source.OpenConnectionAsync())
            await Exec(connection, null, $"INSERT INTO {Schema("EVE_CORPORATIONS_SCHEMA")}.members (corporation_id, character_id, roles, started_ms) VALUES ($1, $2, 0, 0)",
                Outsider, member);

        var host = await HostComposition.BuildAsync(Settings());
        var offices = host.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered");
        await offices.CallAsync(Call(PilotAtStructure(director, Outsider), "RentOffice", 1, new PyLong(OutsiderRent)));
        await Assert.ThrowsAnyAsync<Exception>(async () => await offices.CallAsync(Call(PilotAtStructure(member, Outsider), "UnrentOffice", 2)));
        Assert.True(await OfficeActiveAsync(Outsider));
        await offices.CallAsync(Call(PilotAtStructure(director, Outsider), "UnrentOffice", 3));
        await host.ShutdownAsync();

        Assert.False(await OfficeActiveAsync(Outsider));
        Assert.Equal(1L, await WrapCountAsync(Outsider));
    }

    [PgFact]
    public async Task An_office_renewal_uses_the_current_rent_for_its_saved_access_group()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await SeedWorldAsync(source, await SeedPilotAsync("Repriced Renter", Outsider), CorporationRoles.RentOffice, Balance);
        var renter = await ScalarAsync<long>($"SELECT character_id FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.members WHERE corporation_id = $1", Outsider);
        await SetAutoPayAsync(source, Outsider, enabled: true);

        var host = await HostComposition.BuildAsync(Settings());
        await (host.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered"))
            .CallAsync(Call(PilotAtStructure(renter, Outsider), "RentOffice", 1, new PyLong(OutsiderRent)));
        await host.ShutdownAsync();
        const long renewedRent = OutsiderRent + 5_000;
        await SeedAsync(source, renewedRent, profileOnly: true);
        var due = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - CorporationOfficeStore.RentalCycleMs - 1;
        await SetRentDueAsync(Outsider, due);
        var restarted = await HostComposition.BuildAsync(Settings());

        Assert.True(await WaitForAsync(async () => await ScalarAsync<long>(
            $"SELECT due_at_ms FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills WHERE corporation_id = $1 AND status = 0", Outsider)
            == due + 2 * CorporationOfficeStore.RentalCycleMs, TimeSpan.FromSeconds(60)));
        await restarted.ShutdownAsync();

        Assert.True(await OfficeActiveAsync(Outsider));
        Assert.Equal(Balance - 2 * OutsiderRent - renewedRent, await BalanceAsync(Outsider));
        Assert.Equal(2 * OutsiderRent + renewedRent, await BalanceAsync(Corporation));
    }

    [PgFact]
    public async Task A_destroyed_structure_closes_its_rented_office_cancels_the_bill_and_its_items_go_to_asset_safety()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await SeedWorldAsync(source, await SeedPilotAsync("Renter Of A Lost Structure", Outsider), CorporationRoles.RentOffice, Balance);
        var renter = await ScalarAsync<long>($"SELECT character_id FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.members WHERE corporation_id = $1", Outsider);

        var host = await HostComposition.BuildAsync(Settings());
        await (host.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered"))
            .CallAsync(Call(PilotAtStructure(renter, Outsider), "RentOffice", 1, new PyLong(OutsiderRent)));

        // the unanchoring ended long ago: the structure's next timer removes it (unanchored), as the scheduler would deliver it
        await using (var unanchor = source.CreateCommand($"UPDATE {Schema("EVE_STRUCTURES_SCHEMA")}.structures SET unanchor_ends_ms = 1 WHERE structure_id = $1"))
        {
            unanchor.Parameters.Add(new NpgsqlParameter { Value = StructureId });
            await unanchor.ExecuteNonQueryAsync();
        }
        var timers = new StructureTimers(new StructureStore(source, Schema("EVE_STRUCTURES_SCHEMA")), host.Scheduler!, host.Events!, new OfficeTestRules());
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var removal = await timers.ApplyAsync(connection, transaction, StructureId, new TimerDue());
            Assert.Equal(StructureRemoval.Unanchored, removal?.Removal);
            await transaction.CommitAsync();
        }
        Assert.True(await WaitForAsync(async () => !await OfficeActiveAsync(Outsider), TimeSpan.FromSeconds(60)));
        await host.ShutdownAsync();

        Assert.Equal(1L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.office_rent_bills WHERE corporation_id = $1 AND status = 2", Outsider));
        Assert.Equal(1L, await WrapCountAsync(Outsider));
        Assert.Equal(Balance - OutsiderRent, await BalanceAsync(Outsider));
    }

    private sealed class OfficeTestRules : IStructureRulesSource
    {
        public StructureRules RulesOf(int typeId, int solarSystemId) => StructureRules.Of(StructureSize.Medium, SecurityBand.HighSec);
    }

    [PgFact]
    public async Task A_rented_office_hangar_at_a_structure_is_the_corporation_compression_source_through_the_host()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url));
        await SeedWorldAsync(source, await SeedPilotAsync("Office Director", Outsider), CorporationRoles.RentOffice | CorporationRoles.Director, Balance);
        var director = await ScalarAsync<long>($"SELECT character_id FROM {Schema("EVE_CORPORATIONS_SCHEMA")}.members WHERE corporation_id = $1", Outsider);

        var host = await HostComposition.BuildAsync(Settings());
        var offices = host.Registry.Lookup("officeManager") ?? throw new InvalidOperationException("officeManager is not registered");
        var compression = host.Registry.Lookup("structureCompressionMgr") ?? throw new InvalidOperationException("structureCompressionMgr is not registered");

        // the plant (the Reprocessing service) is online, the Veldspar sits in the corporation's hangar at the structure
        await using (var connection = await source.OpenConnectionAsync())
            await Exec(connection, null,
                $"INSERT INTO {Schema("EVE_STRUCTURES_SCHEMA")}.structure_services (structure_id, service_id, state, online_since_ms) VALUES ($1, 4, 1, 0)",
                StructureId);
        var items = new PgItemStore(source, Schema("EVE_INVENTORY_SCHEMA"));
        long veldspar;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            veldspar = await items.CreateAsync(connection, transaction,
                new NewItem(Veldspar, Outsider, StructureId, CorpSag1, 500));
            await transaction.CommitAsync();
        }

        // no office: the compression is refused and the ore stays
        await Assert.ThrowsAnyAsync<Exception>(async () => await compression.CallAsync(Call(PilotAtStructure(director, Outsider), "CompressItemInStructure", 1, new PyLong(veldspar))));
        Assert.Equal(500L, await ScalarAsync<long>($"SELECT quantity FROM {Schema("EVE_INVENTORY_SCHEMA")}.items WHERE id = $1", veldspar));

        // the office is rented: the same call compresses the ore in the office hangar, and the members who may take are told (the result is the compressed stack)
        await offices.CallAsync(Call(PilotAtStructure(director, Outsider), "RentOffice", 2, new PyLong(OutsiderRent)));
        await compression.CallAsync(Call(PilotAtStructure(director, Outsider), "CompressItemInStructure", 3, new PyLong(veldspar)));
        await host.ShutdownAsync();

        Assert.Equal(1L, await ScalarAsync<long>(
            $"SELECT count(*) FROM {Schema("EVE_INVENTORY_SCHEMA")}.items WHERE owner_id = $1 AND location_id = $2 AND type_id = $3 AND quantity = 500",
            Outsider, StructureId, CompressedVeldspar));
        Assert.Equal(0L, await ScalarAsync<long>($"SELECT count(*) FROM {Schema("EVE_INVENTORY_SCHEMA")}.items WHERE id = $1", veldspar));
    }
}
