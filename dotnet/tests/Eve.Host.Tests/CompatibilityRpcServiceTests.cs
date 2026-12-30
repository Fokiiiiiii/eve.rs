using Eve.Characters;
using Eve.Data;
using Eve.GameStore;
using Eve.Inventory;
using Eve.Macho;
using Eve.Host;
using Eve.Marshal;
using Eve.Services;
using Eve.Sde;
using Npgsql;
using System.Text.Json.Nodes;
using System.Text;
using Xunit;

namespace Eve.Host.Tests;

public sealed class CompatibilityRpcServiceTests
{
    private static ClientSession Session(long? characterId = null)
    {
        var session = new ClientSession();
        if (characterId is { } id) session.Set("charid", new PyInt(id));
        return session;
    }

    private static PyValue Field(PyValue value, string name)
    {
        var dict = Assert.IsType<PyDict>(Assert.IsType<PyObject>(value).Args);
        return dict.Entries.Single(pair => JsSemantics.StringValue(pair.Key) == name).Value;
    }

    private sealed class PaperDollPacketSink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private static ServiceCall Call(string method, ClientSession? session = null, params PyValue[] args) => new()
    {
        Method = method,
        Args = args,
        Session = session ?? Session(),
    };

    [Fact]
    public void Every_assigned_rpc_is_advertised_by_its_service()
    {
        var services = new IService[]
        {
            new ShipCosmeticsMgrRpcService(),
            new CharacterEnergyMgrRpcService(), new PaperDollServerRpcService(),
            new IndustryMonitorRpcService(),
            new ClientStatLoggerRpcService(),
        };
        var expected = new Dictionary<string, string[]>
        {
            ["shipCosmeticsMgr"] = ["ActivateSkinLicense", "ApplySkinToShip", "GMExpireSkinLicense", "GetEnabledCosmetics", "GetFirstPartySkinData", "GiveSkin", "RemoveSkin"],
            ["characterEnergyMgr"] = ["GetMyEnergyState"],
            ["paperDollServer"] = ["GetMyPaperDollData", "GetPaperDollData", "GetPaperDollDataBatch", "GetPaperDollPortraitDataFor", "UpdateExistingCharacterFull", "UpdateExistingCharacterLimited"],
            ["industryMonitor"] = ["ConnectJob", "DisconnectJob"],
            ["clientStatLogger"] = ["LogString"],
        };
        Assert.Equal(expected.Keys.Order(), services.Select(service => service.Name).Order());
        foreach (var service in services)
            foreach (var method in expected[service.Name])
                Assert.True(service.HasMethod(method), $"{service.Name}.{method}");
    }

    [Fact]
    public async Task Client_stat_log_records_the_message_and_answers_none()
    {
        var messages = new List<string>();
        var service = new ClientStatLoggerRpcService(messages.Add);

        var response = await service.CallAsync(Call("LogString", args: [new PyStr("ballpark startup failed")]));

        Assert.IsType<PyNone>(response);
        Assert.Equal(["ballpark startup failed"], messages);

        var refusals = new (ServiceCall Call, string Error)[]
        {
            (Call("LogString", args: []), "CLIENT_LOG_ARGUMENTS_INVALID"),
            (Call("LogString", args: [new PyInt(7)]), "CLIENT_LOG_MESSAGE_INVALID"),
            (Call("LogString", args: [new PyStr(new string('あ', 1366))]), "CLIENT_LOG_MESSAGE_LIMIT_EXCEEDED"),
            (Call("LogString", args: [new PyStr("ok"), new PyStr("extra")]), "CLIENT_LOG_ARGUMENTS_INVALID"),
            (new ServiceCall { Method = "LogString", Args = [new PyStr("ok")], Kwargs = new PyDict([]), Session = Session() }, "CLIENT_LOG_ARGUMENTS_INVALID"),
        };
        foreach (var (call, error) in refusals)
        {
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal(MachoErrors.UserErrorClass, refusal.Error.ClassName);
            Assert.Equal(error, refusal.Error.UserErrorMessage);
        }
        Assert.Equal(["ballpark startup failed"], messages);
    }

    [Fact]
    public async Task Character_energy_read_refuses_client_selected_targets()
    {
        var service = new CharacterEnergyMgrRpcService(nowUnixMs: () => 1_700_000_000_000L);
        var session = Session(20);
        var valid = await service.CallAsync(Call("GetMyEnergyState", session));
        Assert.IsType<PyObjectEx>(valid);

        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(
            Call("GetMyEnergyState", session, new PyLong(21))).AsTask());
        Assert.Equal(MachoErrors.UserErrorClass, refusal.Error.ClassName);
        Assert.Equal("CHARACTER_ENERGY_ARGUMENTS_INVALID", refusal.Error.UserErrorMessage);
    }

    [Fact]
    public async Task Paper_doll_batch_reads_require_bounded_positive_integral_character_ids()
    {
        var service = new PaperDollServerRpcService();
        var session = Session(20);
        var valid = Assert.IsType<PyDict>(await service.CallAsync(Call("GetPaperDollDataBatch", session,
            new PyList([new PyInt(20), new PyLong(21), new PyLong(20)]))));
        Assert.Equal(2, valid.Entries.Count);

        var oversized = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(Call(
            "GetPaperDollDataBatch", session, new PyList(Enumerable.Repeat<PyValue>(new PyLong(20), 501).ToArray()))).AsTask());
        Assert.Equal("PAPERDOLL_BATCH_LIMIT_EXCEEDED", oversized.Error.UserErrorMessage);

        var wrongShape = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(
            Call("GetPaperDollDataBatch", session, new PyStr("20"))).AsTask());
        Assert.Equal("PAPERDOLL_BATCH_ARGUMENT_INVALID", wrongShape.Error.UserErrorMessage);

        foreach (var invalidIdValue in new PyValue[]
        {
            new PyLong(-20),
            new PyReal(20.5),
        })
        {
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(
                Call("GetPaperDollDataBatch", session, new PyList([invalidIdValue]))).AsTask());
            Assert.Equal("PAPERDOLL_CHARACTER_ID_INVALID", refusal.Error.UserErrorMessage);
        }
    }

    [Fact]
    public async Task Paper_doll_single_reads_validate_target_ids_and_session_scope()
    {
        var service = new PaperDollServerRpcService();
        var session = Session(20);
        Assert.IsType<PyNone>(await service.CallAsync(Call("GetPaperDollData", session, new PyInt(21))));
        Assert.IsType<PyTuple>(await service.CallAsync(Call("GetPaperDollPortraitDataFor", session, new PyLong(21))));
        Assert.IsType<PyNone>(await service.CallAsync(Call("GetMyPaperDollData", session, new PyInt(20))));

        foreach (var (method, badId) in new (string Method, PyValue BadId)[]
        {
            ("GetPaperDollData", PyNone.Instance),
            ("GetPaperDollData", new PyReal(20.5)),
            ("GetPaperDollPortraitDataFor", new PyInt(-20)),
        })
        {
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(Call(method, session, badId)).AsTask());
            Assert.Equal("PAPERDOLL_CHARACTER_ID_INVALID", refusal.Error.UserErrorMessage);
        }

        var forgedSessionTarget = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(
            Call("GetMyPaperDollData", session, new PyInt(21))).AsTask());
        Assert.Equal("PAPERDOLL_SESSION_CHARACTER_INVALID", forgedSessionTarget.Error.UserErrorMessage);
    }

    [Fact]
    public async Task Handlers_return_reference_shapes()
    {
        var cosmetics = new ShipCosmeticsMgrRpcService();
        var energy = new CharacterEnergyMgrRpcService(nowUnixMs: () => 1_700_000_000_000L);
        var paperDoll = new PaperDollServerRpcService();
        var industry = new IndustryMonitorRpcService(availableMaterials: (_, _) => ValueTask.FromResult<IReadOnlyDictionary<int, long>>(new Dictionary<int, long> { [34] = 5 }));

        Assert.IsType<PyDict>(await cosmetics.CallAsync(Call("GetEnabledCosmetics", args: [new PyInt(10)])));
        Assert.IsType<PyNone>(await cosmetics.CallAsync(Call("GetFirstPartySkinData", args: [new PyInt(20), new PyInt(30)])));
        var gmSession = Session(20);
        gmSession.Set("accountRole", new PyLong(Eve.Services.GameMasterRoles.Gml));
        Assert.IsType<PyNone>(await cosmetics.CallAsync(Call("GiveSkin", gmSession, new PyInt(30))));

        var state = Assert.IsType<PyObjectEx>(await energy.CallAsync(Call("GetMyEnergyState", Session(20))));
        Assert.Equal(ObjectExKind.Ex1, state.Kind);
        Assert.IsType<PyNone>(await paperDoll.CallAsync(Call("GetPaperDollData", Session(20), new PyInt(20))));
        Assert.IsType<PyNone>(await paperDoll.CallAsync(Call("GetMyPaperDollData", Session(20), new PyInt(20))));
        Assert.IsType<PyDict>(await paperDoll.CallAsync(Call("GetPaperDollDataBatch", args: [new PyList([new PyInt(20)])])));
        Assert.IsType<PyTuple>(await paperDoll.CallAsync(Call("GetPaperDollPortraitDataFor", Session(20), new PyInt(20))));
        Assert.IsType<PyNone>(await paperDoll.CallAsync(Call("UpdateExistingCharacterFull", Session(20), new PyInt(20))));
        Assert.IsType<PyNone>(await paperDoll.CallAsync(Call("UpdateExistingCharacterLimited", Session(20), new PyInt(20))));

        var connected = Assert.IsType<PyTuple>(await industry.CallAsync(Call("ConnectJob", Session(20),
            Py.KeyVal(("blueprintID", new PyInt(10)), ("activityID", new PyInt(1)), ("facilityID", new PyInt(20))))));
        Assert.Equal(new PyInt(1), connected.Items[0]);
        Assert.Contains(Assert.IsType<PyDict>(connected.Items[1]).Entries, entry => entry.Key == new PyInt(34) && entry.Value == new PyInt(5));
        Assert.IsType<PyNone>(await industry.CallAsync(Call("DisconnectJob", Session(20), connected.Items[0])));
        var secondMonitor = Assert.IsType<PyTuple>(await industry.CallAsync(Call("ConnectJob", Session(20), Py.KeyVal(("activityID", new PyInt(1))))));
        Assert.Equal(new PyInt(2), secondMonitor.Items[0]);
    }


    [Fact]
    public async Task Config_blacklisted_planets_returns_the_reference_empty_list()
    {
        IService config = new Eve.Services.CharacterInfo.ConfigService(null!, null!, null!, null!);

        Assert.True(config.HasMethod("GetBlackListedPlanets"));
        var blacklist = PyValue.PythonSetItems(await config.CallAsync(Call("GetBlackListedPlanets")));
        Assert.NotNull(blacklist);
        Assert.Contains(new PyInt(40_009_077), blacklist.Items);
    }


    [Fact]
    public void Paper_doll_normalization_defaults_missing_sculpt_weights_and_header_fields()
    {
        var source = Py.Dict(
            ("sculptLocationID", new PyInt(4)),
            ("weightUpDown", PyNone.Instance),
            ("weightLeftRight", new PyReal(0.25d)));
        var normalized = Assert.IsType<PyDict>(
            PaperDollServerRpcService.NormalizePaperDollPayload(source));
        var fields = normalized.Entries
            .ToDictionary(entry => Assert.IsType<PyStr>(entry.Key).Value, entry => entry.Value);
        Assert.Equal(new PyReal(0d), fields["weightUpDown"]);
        Assert.Equal(new PyReal(0.25d), fields["weightLeftRight"]);
        Assert.Equal(new PyReal(0d), fields["weightForwardBack"]);

        var sculptingRow = new PyObjectEx(
            ObjectExKind.Ex2,
            Py.Tuple(Py.Tuple(new PyToken("eve.client.script.paperDoll.SculptingRow"), new PyInt(4),
                PyNone.Instance, PyNone.Instance), Py.Dict()),
            [],
            []);
        var normalizedRow = Assert.IsType<PyObjectEx>(
            PaperDollServerRpcService.NormalizePaperDollPayload(sculptingRow));
        var objectHeader = Assert.IsType<PyTuple>(normalizedRow.Header);
        var rowHeader = Assert.IsType<PyTuple>(objectHeader.Items[0]);
        Assert.Equal(5, rowHeader.Items.Count);
        Assert.Equal((new PyInt(0), new PyInt(0), new PyInt(0)),
            (rowHeader.Items[2], rowHeader.Items[3], rowHeader.Items[4]));
    }

    private sealed class MonitorIdStore(long nextId) : IIndustryMonitorIdStore
    {
        public long NextId { get; set; } = nextId;
        public List<long> Writes { get; } = [];
        public long ReadNextId() => NextId;
        public void WriteNextId(long next)
        {
            Writes.Add(next);
            NextId = next;
        }
    }

    [Fact]
    public async Task Industry_monitor_ids_use_the_stored_high_water_mark_across_service_recreation()
    {
        var ids = new MonitorIdStore(41);
        var first = new IndustryMonitorRpcService(ids);
        var session = Session(20);
        var request = Py.KeyVal(("activityID", new PyInt(1)));

        var firstMonitor = Assert.IsType<PyTuple>(await first.CallAsync(Call("ConnectJob", session, request)));
        Assert.Equal(new PyInt(41), firstMonitor.Items[0]);
        Assert.Equal(new[] { 42L }, ids.Writes);
        await first.CallAsync(Call("DisconnectJob", session, firstMonitor.Items[0]));
        Assert.Equal(new[] { 42L }, ids.Writes);

        // A stale snapshot must not rewind the service's local sequence.
        ids.NextId = 1;
        var secondMonitor = Assert.IsType<PyTuple>(await first.CallAsync(Call("ConnectJob", session, request)));
        Assert.Equal(new PyInt(42), secondMonitor.Items[0]);

        var recreated = new IndustryMonitorRpcService(ids);
        var thirdMonitor = Assert.IsType<PyTuple>(await recreated.CallAsync(Call("ConnectJob", Session(20), request)));
        Assert.Equal(new PyInt(43), thirdMonitor.Items[0]);
        Assert.Equal(new[] { 42L, 43L, 44L }, ids.Writes);
        Assert.Equal(44L, ids.NextId);
    }

    [PgFact]
    public async Task Game_store_backed_calls_read_and_write_the_existing_runtime_tables()
    {
        var pgUrl = Environment.GetEnvironmentVariable("EVE_PG_URL");
        Assert.False(string.IsNullOrWhiteSpace(pgUrl));
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(pgUrl!));
        var sde = new SdeReader(source);
        Assert.NotNull(await sde.BuildAsync());
        var skinCatalog = await ShipCosmeticsCatalog.LoadAsync(sde);
        Assert.NotEmpty(skinCatalog.Skins);
        Assert.NotEmpty(skinCatalog.LicenseTypes);
        var schema = "rpc_test_" + Guid.NewGuid().ToString("N");
        var inventorySchema = "rpc_inv_" + Guid.NewGuid().ToString("N");
        var store = new PersistenceStore(source, schema);
        try
        {
            await store.EnsureSchemaAsync();
            await using var owner = await OwnerSession.StartAsync(store, PersistenceRoles.World, "rpc-test-" + Guid.NewGuid().ToString("N"));
            await using var cache = new GameStoreCache(store, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World, FlushDelay = TimeSpan.FromHours(1) });
            await cache.RecoverAsync();
            foreach (var table in new[] { "characterEnergyState", "shipCosmetics", "shipLogoFittings", "planetRuntimeState", "industryRuntime" })
                await cache.LoadAsync(table);
            await PgItemStore.MigrateAsync(source, inventorySchema);
            await SkinLicenseActivationIntents.MigrateAsync(source, inventorySchema);
            var items = new PgItemStore(source, inventorySchema);

            const long now = 1_700_000_000_000L;
            var nowFileTime = Py.FileTimeFromUnixMs(now);
            cache.Write("characterEnergyState", "/characters/20", new JsonObject
            {
                ["energyLevel"] = 20, ["lastRechargeTickTimestamp"] = nowFileTime - 792L * 10_000_000,
                ["energyIncreasePerRechargeTick"] = 2, ["rechargeTickPeriod"] = 792,
                ["minEnergyLevel"] = 0, ["quiescentEnergyLevel"] = 100,
            });
            cache.Write("shipLogoFittings", "/ships/55", new JsonObject
            {
                ["enabledByBackendSlot"] = new JsonObject { ["3"] = new JsonObject { ["cosmeticType"] = 900 } },
            });
            cache.Write("planetRuntimeState", "/launchesByID/77", new JsonObject
            {
                ["launchID"] = 77, ["itemID"] = 77, ["ownerID"] = 20, ["solarSystemID"] = 30000142,
                ["planetID"] = 40000001, ["status"] = 1, ["launchTime"] = nowFileTime.ToString(), ["x"] = 1.25,
            });
            cache.Write("planetRuntimeState", "/coloniesByKey/40000001:20", new JsonObject
            {
                ["planetID"] = 40000001, ["ownerID"] = 20, ["solarSystemID"] = 30000142,
                ["typeID"] = 2016, ["numberOfPins"] = 4, ["celestialIndex"] = 2,
            });

            var session = Session(20);
            var energy = Assert.IsType<PyObjectEx>(await new CharacterEnergyMgrRpcService(cache, () => now).CallAsync(Call("GetMyEnergyState", session)));
var energyFields = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(energy.Header).Items[1]);
            Assert.Equal(new PyReal(22), energyFields.Items[0]);
            var enabled = Assert.IsType<PyDict>(await new ShipCosmeticsMgrRpcService(cache, cache, nowUnixMs: () => now)
                .CallAsync(Call("GetEnabledCosmetics", session, new PyInt(55))));
            Assert.Equal(new PyInt(900), Assert.Single(enabled.Entries).Value);

            var cosmetics = new ShipCosmeticsMgrRpcService(cache, cache, nowUnixMs: () => now);
            var gmSession = Session(20);
            gmSession.Set("accountRole", new PyLong(Eve.Services.GameMasterRoles.Gml));
            await cosmetics.CallAsync(new ServiceCall
            {
                Method = "GiveSkin", Args = [new PyInt(900)], Session = gmSession,
                Kwargs = Py.Dict(("duration", new PyInt(30)), ("isSingleUse", PyBool.True)),
            });
            Assert.IsType<PyObject>(await cosmetics.CallAsync(Call("GetFirstPartySkinData", session, new PyInt(20), new PyInt(900))));

            var license = skinCatalog.LicenseTypes.Values.First(entry => skinCatalog.Skins.ContainsKey(entry.SkinId));
            long licenseItemId;
            await using (var itemConnection = await source.OpenConnectionAsync())
            await using (var transaction = await itemConnection.BeginTransactionAsync())
            {
                licenseItemId = await items.CreateAsync(itemConnection, transaction, new NewItem(license.LicenseTypeId, 20, 600, 4, 1, true));
                await transaction.CommitAsync();
            }
            long? appliedSkinId = null;
            long? activatedSkinId = null;
            long consumedItemId = 0;
            long consumedQuantity = -1;
            var wiredCosmetics = new ShipCosmeticsMgrRpcService(cache, cache, items, source, skinCatalog, () => now,
                (_, _, _, skinId) =>
                {
                    appliedSkinId = skinId;
                    return Task.CompletedTask;
                },
                (_, skinId) => activatedSkinId = skinId,
                (_, item, quantity, _) => { consumedItemId = item.Id; consumedQuantity = quantity; return ValueTask.CompletedTask; },
                inventorySchema: inventorySchema);
            await wiredCosmetics.CallAsync(Call("ActivateSkinLicense", session, new PyList([new PyLong(licenseItemId)])));
            Assert.Equal((long?)license.SkinId, activatedSkinId);
            Assert.Equal(licenseItemId, consumedItemId);
            Assert.Equal(0L, consumedQuantity);
            Assert.Null(await items.GetAsync(licenseItemId));
            Assert.IsType<PyObject>(await wiredCosmetics.CallAsync(Call("GetFirstPartySkinData", session, new PyInt(20), new PyInt(license.SkinId))));

            var shipTypeId = skinCatalog.Skins[license.SkinId].ShipTypeIds.FirstOrDefault();
            if (shipTypeId <= 0) shipTypeId = 587;
            long shipItemId;
            await using (var shipConnection = await source.OpenConnectionAsync())
            await using (var shipTransaction = await shipConnection.BeginTransactionAsync())
            {
                shipItemId = await items.CreateAsync(shipConnection, shipTransaction, new NewItem(shipTypeId, 20, 600, 4, 1, true));
                await shipTransaction.CommitAsync();
            }
            await wiredCosmetics.CallAsync(Call("ApplySkinToShip", session, new PyInt(shipItemId), new PyInt(license.SkinId)));
            Assert.Equal((long?)license.SkinId, appliedSkinId);
            Assert.True(cache.Read("shipCosmetics", $"/ships/{shipItemId}").Success);
            session.Set("accountRole", new PyLong(GameMasterRoles.Gml));
            await wiredCosmetics.CallAsync(Call("RemoveSkin", session, new PyInt(license.SkinId), new PyInt(20)));
            Assert.IsType<PyNone>(await wiredCosmetics.CallAsync(Call("GetFirstPartySkinData", session, new PyInt(20), new PyInt(license.SkinId))));
            var ordinaryGiveSkinSession = Session(20);
            ordinaryGiveSkinSession.CharacterId = 20;
            await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() => wiredCosmetics.CallAsync(
                Call("GiveSkin", ordinaryGiveSkinSession, new PyInt(license.SkinId))).AsTask());
            var gmSkinSession = Session(20);
            gmSkinSession.CharacterId = 20;
            gmSkinSession.Set("accountRole", new PyLong(Eve.Services.GameMasterRoles.Gml));
            await wiredCosmetics.CallAsync(Call("GiveSkin", gmSkinSession, new PyInt(license.SkinId)));
            var ordinaryExpirySession = Session(20);
            ordinaryExpirySession.CharacterId = 20;
            await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() => wiredCosmetics.CallAsync(
                Call("GMExpireSkinLicense", ordinaryExpirySession, new PyInt(license.SkinId))).AsTask());
            await wiredCosmetics.CallAsync(Call("GMExpireSkinLicense", gmSkinSession, new PyInt(license.SkinId)));
            Assert.IsType<PyNone>(await wiredCosmetics.CallAsync(Call("GetFirstPartySkinData", gmSkinSession, new PyInt(20), new PyInt(license.SkinId))));

            var itemTypes = new ItemTypeCatalog(sde);
            Assert.Equal(9, (await itemTypes.GetAsync(681))?.CategoryId);
            long blueprintItemId;
            await using (var materialsConnection = await source.OpenConnectionAsync())
            await using (var materialsTransaction = await materialsConnection.BeginTransactionAsync())
            {
                blueprintItemId = await items.CreateAsync(materialsConnection, materialsTransaction, new NewItem(681, 20, 20, 4, 1, true));
                await items.CreateAsync(materialsConnection, materialsTransaction, new NewItem(34, 20, 20, 4, 5));
                await items.CreateAsync(materialsConnection, materialsTransaction, new NewItem(34, 20, 20, 5, 7));
                await items.CreateAsync(materialsConnection, materialsTransaction, new NewItem(35, 20, 20, 4, 3));
                await materialsTransaction.CommitAsync();
            }
            var industry = new IndustryMonitorRpcService(new LegacyIndustryMonitorIdStore(cache), items, itemTypes: itemTypes,
                authorizedInputLocation: (caller, request, blueprint, _) => ValueTask.FromResult<IndustryMonitorLocation?>(
                    caller.CharacterId == blueprint.OwnerId && request.FacilityId == request.InputLocation?.ItemId
                        ? request.InputLocation
                        : null));
            var request = Py.KeyVal(("blueprintID", new PyInt(blueprintItemId)), ("blueprintTypeID", new PyInt(681)), ("activityID", new PyInt(1)), ("facilityID", new PyInt(20)), ("inputLocation", Py.KeyVal(("itemID", new PyInt(20)), ("ownerID", new PyInt(20)), ("flagID", new PyInt(4)), ("canTake", PyBool.True))));
            var connected = Assert.IsType<PyTuple>(await industry.CallAsync(Call("ConnectJob", session, request)));
            Assert.Equal(new PyInt(1), connected.Items[0]);
            var availableMaterials = Assert.IsType<PyDict>(connected.Items[1]);
            Assert.Equal(2, availableMaterials.Entries.Count);
            Assert.Contains(availableMaterials.Entries, entry => entry.Key == new PyInt(34) && entry.Value == new PyInt(5));
            Assert.Contains(availableMaterials.Entries, entry => entry.Key == new PyInt(35) && entry.Value == new PyInt(3));
            Assert.False(cache.Read("industryRuntime", "/monitors/1").Success);
            await industry.CallAsync(Call("DisconnectJob", session, connected.Items[0]));
            Assert.False(cache.Read("industryRuntime", "/monitors/1").Success);
            Assert.True(cache.Write("industryRuntime", "/monitors/1", new JsonObject { ["monitorID"] = 1 }).Success);
            await cache.FlushTableAsync("industryRuntime");
            await LegacyIndustryMonitorIdStore.RemoveLegacyMonitorsAsync(cache);
            var persistedIndustry = await store.LoadTableAsync("industryRuntime");
            Assert.Null(persistedIndustry["monitors"]);
            Assert.Equal(2L, persistedIndustry["_meta"]!["nextMonitorID"]!.GetValue<long>());
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
            await command.ExecuteNonQueryAsync();
            await using var inventoryCommand = new NpgsqlCommand($"DROP SCHEMA IF EXISTS {inventorySchema} CASCADE", connection);
            await inventoryCommand.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData("UpdateExistingCharacterFull", true)]
    [InlineData("UpdateExistingCharacterFull", false)]
    [InlineData("UpdateExistingCharacterLimited", true)]
    [InlineData("UpdateExistingCharacterLimited", false)]
    public async Task Paper_doll_save_preserves_new_payload_and_existing_owner_and_update_guards(string method, bool dollExists)
    {
        var pgUrl = Environment.GetEnvironmentVariable("EVE_PG_URL");
        Assert.False(string.IsNullOrWhiteSpace(pgUrl));
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(pgUrl!));
        var schema = "rpc_doll_save_" + Guid.NewGuid().ToString("N");
        try
        {
            await PgCharacterStore.MigrateAsync(source, schema);
            var characters = new PgCharacterStore(source, schema);
            async Task<long> InsertAsync(int accountId, string name)
            {
                await using var connection = await source.OpenConnectionAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                var id = await characters.InsertAsync(connection, transaction, new NewCharacter(
                    accountId, name, 1, 1, 1, 10, 35, 1373, 1_000_006, 500_001,
                    60_000_610, 30_002_775, 20_000_406, 10_000_033, null, null));
                await transaction.CommitAsync();
                return id;
            }

            var activeId = await InsertAsync(20, "Paper Doll Active");
            var targetId = await InsertAsync(20, "Paper Doll Target");
            var foreignId = await InsertAsync(21, "Paper Doll Foreign");
            var session = Session(activeId);
            session.Set("userid", new PyInt(20));
            var notifications = new PaperDollPacketSink();
            session.Sink = notifications;
            var service = new PaperDollServerRpcService(characters);
            var doll = Py.KeyVal(("sculpts", Py.List()));
            var portrait = Py.KeyVal(("cameraX", new PyReal(2.5)), ("backgroundID", new PyInt(4)));
            var expectedDoll = MarshalCodec.Encode(doll);
            var expectedPortrait = MarshalCodec.Encode(portrait);

            Assert.IsType<PyNone>(await service.CallAsync(Call(method, session,
                new PyInt(targetId), doll, portrait, PyValue.Of(dollExists))));
            var reloaded = new PgCharacterStore(source, schema);
            var saved = await reloaded.AppearanceAsync(targetId);
            Assert.Equal(expectedDoll, saved.Doll);
            Assert.Equal(expectedPortrait, saved.Portrait);

            Assert.IsType<PyNone>(await service.CallAsync(Call(method, session,
                new PyInt(foreignId), doll, portrait, PyBool.False)));
            var foreign = await reloaded.AppearanceAsync(foreignId);
            Assert.Null(foreign.Doll);
            Assert.Null(foreign.Portrait);
            const long missingId = long.MaxValue;
            Assert.Null(await reloaded.GetAsync(missingId));
            Assert.IsType<PyNone>(await service.CallAsync(Call(method, session,
                new PyInt(missingId), doll, portrait, PyBool.False)));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await service.CallAsync(new ServiceCall
                {
                    Method = method, Session = session,
                    Args = [new PyInt(targetId), PyNone.Instance, PyNone.Instance, PyBool.False],
                    Cancellation = new CancellationToken(canceled: true),
                }));
            saved = await reloaded.AppearanceAsync(targetId);
            Assert.Equal(expectedDoll, saved.Doll);
            Assert.Equal(expectedPortrait, saved.Portrait);

            Assert.IsType<PyNone>(await service.CallAsync(Call(method, session,
                new PyInt(targetId), PyNone.Instance, PyNone.Instance, PyBool.True)));
            saved = await reloaded.AppearanceAsync(targetId);
            Assert.Equal(expectedDoll, saved.Doll);
            Assert.Equal(expectedPortrait, saved.Portrait);

            Assert.IsType<PyNone>(await service.CallAsync(Call(method, session,
                new PyInt(targetId), PyNone.Instance, PyNone.Instance, PyBool.False)));
            saved = await reloaded.AppearanceAsync(targetId);
            Assert.Null(saved.Doll);
            Assert.Null(saved.Portrait);

            Assert.IsType<PyNone>(await service.CallAsync(Call(method, session,
                new PyInt(targetId), doll, PyNone.Instance, PyBool.False)));
            saved = await reloaded.AppearanceAsync(targetId);
            Assert.Equal(expectedDoll, saved.Doll);
            Assert.Null(saved.Portrait);
            var active = await reloaded.AppearanceAsync(activeId);
            Assert.Null(active.Doll);
            Assert.Null(active.Portrait);
            Assert.Empty(notifications.Packets);
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Paper_doll_Rpcs_round_trip_character_state_and_emit_portrait_dbrows()
    {
        var pgUrl = Environment.GetEnvironmentVariable("EVE_PG_URL");
        Assert.False(string.IsNullOrWhiteSpace(pgUrl));
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(pgUrl!));
        var schema = "rpc_chars_" + Guid.NewGuid().ToString("N");
        try
        {
            await PgCharacterStore.MigrateAsync(source, schema);
            var characters = new PgCharacterStore(source, schema);
            long characterId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                characterId = await characters.InsertAsync(connection, transaction, new NewCharacter(
                    20, "RPC Paper Doll", 1, 1, 1, 10, 35, 1373, 1_000_006, 500_001,
                    60_000_610, 30_002_775, 20_000_406, 10_000_033, null, null));
                await transaction.CommitAsync();
            }
            var service = new PaperDollServerRpcService(characters);
            var session = Session(characterId);
            var doll = Py.KeyVal(("dna", new PyStr("keep-me")));
            var portrait = Py.KeyVal(("cameraX", new PyReal(2.5)), ("backgroundID", new PyInt(4)));
            await service.CallAsync(Call("UpdateExistingCharacterFull", session,
                new PyInt(characterId), doll, portrait, PyBool.True));

            var data = await service.CallAsync(Call("GetPaperDollData", session, new PyInt(characterId)));
            Assert.Equal("keep-me", Encoding.UTF8.GetString(Assert.IsType<PyBytes>(Field(data, "dna")).Value.Span));
            var ownData = await service.CallAsync(Call("GetMyPaperDollData", session, new PyInt(characterId)));
            Assert.Equal("keep-me", Encoding.UTF8.GetString(Assert.IsType<PyBytes>(Field(ownData, "dna")).Value.Span));
            var batch = Assert.IsType<PyDict>(await service.CallAsync(Call("GetPaperDollDataBatch", session,
                new PyList([new PyInt(characterId)]))));
            Assert.Equal("keep-me", Encoding.UTF8.GetString(Assert.IsType<PyBytes>(Field(Assert.Single(batch.Entries).Value, "dna")).Value.Span));

            var portraitResult = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetPaperDollPortraitDataFor", session, new PyInt(characterId))));
            var row = Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyList>(portraitResult.Items[0]).Items));
            Assert.Equal(37, row.Values.Count);
            Assert.Equal(new PyReal(2.5), row.Values[0]);
            Assert.Equal(new PyInt(4), row.Values[7]);
            Assert.IsType<PyNone>(portraitResult.Items[1]);

            await service.CallAsync(Call("UpdateExistingCharacterLimited", session,
                new PyInt(characterId), PyNone.Instance, PyNone.Instance, PyBool.False));
            Assert.IsType<PyNone>(await service.CallAsync(Call("GetPaperDollData", session, new PyInt(characterId))));
            var clearedPortrait = Assert.IsType<PyTuple>(await service.CallAsync(Call("GetPaperDollPortraitDataFor", session, new PyInt(characterId))));
            Assert.Empty(Assert.IsType<PyList>(clearedPortrait.Items[0]).Items);
        }
        finally
        {
            await using var connection = await source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }}
