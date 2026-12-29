using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Characters;
using Eve.Corporations;
using Eve.GameStore;
using Eve.Host;
using Eve.Host.MercenaryDens;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Planets;
using Eve.Services.Planets;
using Eve.Space;
using Eve.Services.Space.Entosis;
using Eve.Structures;

namespace Eve.Services.Space.Tests;

public sealed class OrbitalOwnershipTests
{
    private const int SystemId = 30_000_021;
    private const long PlanetId = 40_001_495;

    [PgFact]
    public async Task Bound_sovereignty_hub_transfer_requires_current_alliance_director_and_restores_committed_owner()
    {
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var corporationsSchema = $"shc_{suffix}";
        var structuresSchema = $"sht_{suffix}";
        var planetsSchema = $"shp_{suffix}";
        var gameStoreSchema = $"shg_{suffix}";
        rig.KeepSchemas(corporationsSchema, structuresSchema, planetsSchema, gameStoreSchema);
        await CorporationStore.MigrateAsync(rig.Source, corporationsSchema);
        await StructureStore.MigrateAsync(rig.Source, structuresSchema);
        await PlanetStore.MigrateAsync(rig.Source, planetsSchema);

        var corporations = new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.WalletTransactions, rig.Skills,
            () => rig.Now, corporationsSchema);
        var director = await rig.NewCharacterAsync("Hub Director");
        var observer = await rig.NewCharacterAsync("Hub Observer");
        var from = await FoundAsync(rig, corporations, director.CharacterId, "Hub Transfer Source", "HTSRC");
        var to = await FoundAsync(rig, corporations, observer.CharacterId, "Hub Transfer Target", "HTDST");
        const long alliance = 99_000_001;
        const long foreignAlliance = 99_000_002;
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET alliance_id = {alliance} WHERE id = {from.Id}");
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET alliance_id = {foreignAlliance} WHERE id = {to.Id}");

        var structures = new StructureStore(rig.Source, structuresSchema);
        var planets = new PlanetMgrService(rig.Source, new PlanetStore(rig.Source, planetsSchema),
            await PlanetCatalogLoader.LoadAsync(rig.Source), new DeterministicResourceField(), rig.Items,
            rig.WalletTransactions, rig.Skills, () => rig.Now, (_, _) => Task.CompletedTask,
            _ => Task.CompletedTask, rig.InventorySchema);
        await using var persistence = new PersistenceStore(rig.Source, gameStoreSchema);
        await persistence.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(persistence, PersistenceRoles.World, $"hub-test-{suffix}");
        await using var cache = new GameStoreCache(persistence, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
        await cache.LoadAsync("sovereignty");
        using var deploymentGate = new SemaphoreSlim(1, 1);
        using var sovereigntyGate = new SemaphoreSlim(1, 1);
        var transfers = new OrbitalOwnership(rig.Source, corporations, rig.Items, planets, structures, rig.Statics,
            persistence, owner, cache, null, deploymentGate, sovereigntyGate, rig.Sim, rig.Space, rig.Events, rig.Scheduler);
        transfers.SubscribeOwnership();
        rig.Beyonce.TransferCorpAssetOwnershipAsync = transfers.TransferAsync;

        long hubId;
        const int hubType = SpaceSovHubs.TypeSovereigntyHub;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            hubId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(hubType, from.Id, SystemId, ItemFlags.InSpace, Singleton: true));
            Assert.True(await structures.CreateAsync(connection, transaction,
                new NewStructure(hubId, hubType, SystemId, 0, 0, 0, 0, from.Id, alliance, "Transfer Test Hub", "")));
            await transaction.CommitAsync();
        }
        await ExecuteAsync($"UPDATE {structuresSchema}.structures SET state = {(int)StructureState.ShieldVulnerable} WHERE structure_id = {hubId}");

        const long otherId = 1;
        var systemKey = SystemId.ToString(CultureInfo.InvariantCulture);
        var hubKey = hubId.ToString(CultureInfo.InvariantCulture);
        Assert.True(cache.Write("sovereignty", null, new JsonObject
        {
            ["systems"] = new JsonObject
            {
                [systemKey] = new JsonObject
                {
                    ["infrastructureHubID"] = hubId, ["claimStructureID"] = hubId,
                    ["solarSystemID"] = SystemId, ["allianceID"] = alliance, ["corporationID"] = from.Id,
                    ["currentData"] = new JsonArray(new JsonObject
                    {
                        ["infrastructureHubID"] = hubId, ["corporationID"] = from.Id,
                        ["allianceID"] = alliance, ["ownerID"] = alliance,
                    }),
                    ["structures"] = new JsonArray(
                        new JsonObject { ["itemID"] = hubId, ["typeID"] = hubType, ["ownerID"] = from.Id, ["ownerCorpID"] = from.Id },
                        new JsonObject { ["itemID"] = otherId, ["typeID"] = hubType, ["ownerID"] = from.Id }),
                },
            },
            ["hubs"] = new JsonObject
            {
                [hubKey] = new JsonObject { ["itemID"] = hubId, ["corporationID"] = from.Id, ["allianceID"] = alliance },
            },
        }).Success);

        var session = await EnterAsync(director, 1);
        var observerSession = await EnterAsync(observer, 2);
        var park = await rig.BindBeyonceAsync(session);
        await TransferAsync(hubId, from.Id, to.Id); // Foreign alliance.
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET alliance_id = {alliance} WHERE id = {to.Id}");
        await TransferAsync(hubId, to.Id, from.Id); // The caller does not belong to the asserted owner.
        await TransferAsync(otherId, from.Id, to.Id); // A sibling row is outside the command.
        var observerPark = await rig.BindBeyonceAsync(observerSession);
        Assert.Same(PyNone.Instance, await rig.WireCallAsync(observerSession, "beyonce", "CmdTransferCorpAssetOwnership",
            [new PyLong(hubId), new PyLong(from.Id), new PyLong(to.Id)], observerPark));

        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET ceo_roles_suspended = true WHERE id = {from.Id}");
        await ExecuteAsync($"UPDATE {corporationsSchema}.members SET roles = 0 WHERE character_id = {director.CharacterId}");
        await TransferAsync(hubId, from.Id, to.Id);
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET ceo_roles_suspended = false WHERE id = {from.Id}");

        rig.Sim.PositionAnswers[hubId] = [1_000_000, 0, 0];
        await TransferAsync(hubId, from.Id, to.Id);
        Assert.Equal(from.Id, (await rig.Items.GetAsync(hubId))!.OwnerId);
        await rig.Events.PumpAsync();
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimSetSlimField>(), update => update.ItemId == hubId);

        rig.Sim.PositionAnswers[hubId] = [0, 0, 0];
        await Task.WhenAll(TransferAsync(hubId, from.Id, to.Id), TransferAsync(hubId, from.Id, to.Id));
        await rig.Events.PumpAsync();
        await TransferAsync(hubId, from.Id, to.Id);
        await rig.Events.PumpAsync();
        var update = Assert.Single(rig.Sim.Heard.OfType<SimSetSlimField>(), update => update.ItemId == hubId);
        Assert.Equal("ownerID", update.FieldName);
        Assert.Null(update.Recipient);
        Assert.Equal(new SimSlimValue[] { new SimSlimInt(to.Id), new SimSlimInt(to.Id), new SimSlimInt(alliance) },
            Assert.IsType<SimSlimTuple>(update.Value).Items);

        await using var reopened = new PersistenceStore(rig.Source, gameStoreSchema);
        var saved = await reopened.LoadTableAsync("sovereignty");
        var system = saved["systems"]![systemKey]!;
        Assert.Equal(to.Id, system["corporationID"]!.GetValue<long>());
        Assert.Equal(to.Id, system["currentData"]![0]!["corporationID"]!.GetValue<long>());
        Assert.Equal(alliance, system["currentData"]![0]!["ownerID"]!.GetValue<long>());
        Assert.Equal(to.Id, system["structures"]![0]!["ownerCorpID"]!.GetValue<long>());
        Assert.Equal(from.Id, system["structures"]![1]!["ownerID"]!.GetValue<long>());
        Assert.Equal(to.Id, saved["hubs"]![hubKey]!["corporationID"]!.GetValue<long>());
        Assert.Equal(to.Id, (await new PgItemStore(rig.Source, rig.InventorySchema).GetAsync(hubId))!.OwnerId);
        Assert.Equal(to.Id, (await new StructureStore(rig.Source, structuresSchema).GetAsync(hubId))!.OwnerCorporationId);

        var read = new PersistenceSovFwReadModel((table, token) => reopened.LoadTableAsync(table, false, token),
            (_, _) => throw new InvalidOperationException("The hub scene does not use character affiliation."));
        var restored = new SpaceSovHubs(rig.Sim, rig.Space, rig.Statics, async (id, token) =>
            SpaceSovHubs.HubOf(await read.ReadSnapshotAsync(token), id));
        await restored.RestoreAsync(SystemId);
        var placement = Assert.Single(rig.Sim.Heard.OfType<SimPlaceStructure>(), item => item.StructureId == hubId);
        Assert.Equal(to.Id, placement.OwnerId);

        async Task<Eve.Services.ClientSession> EnterAsync(Created pilot, long sessionId)
        {
            var client = await rig.SessionAsync(pilot, sessionId);
            await rig.ShipCallAsync(client, "Undock", await rig.BindShipAsync(client), new PyLong(pilot.ShipId), PyBool.False);
            client.Set("solarsystemid", new PyInt(SystemId));
            client.Set("solarsystemid2", new PyInt(SystemId));
            _ = await rig.BindShipInSpaceAsync(client);
            return client;
        }

        async Task TransferAsync(long item, long previousOwner, long nextOwner) =>
            Assert.Same(PyNone.Instance, await rig.WireCallAsync(session, "beyonce", "CmdTransferCorpAssetOwnership",
                [new PyLong(item), new PyLong(previousOwner), new PyLong(nextOwner)], park));

        async Task ExecuteAsync(string sql)
        {
            await using var command = rig.Source.CreateCommand(sql);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
    }

    [PgFact]
    public async Task Bound_orbital_and_Upwell_transfers_check_current_authority_and_reload_ownership()
    {
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var corporationsSchema = $"aoc_{suffix}";
        var sovereigntySchema = $"aos_{suffix}";
        var structuresSchema = $"aot_{suffix}";
        var planetsSchema = $"aop_{suffix}";
        var gameStoreSchema = $"aog_{suffix}";
        rig.KeepSchemas(corporationsSchema, sovereigntySchema, structuresSchema, planetsSchema, gameStoreSchema);
        await CorporationStore.MigrateAsync(rig.Source, corporationsSchema);
        await SovDevelopmentIndex.MigrateAsync(rig.Source, sovereigntySchema);
        await StructureStore.MigrateAsync(rig.Source, structuresSchema);
        await PlanetStore.MigrateAsync(rig.Source, planetsSchema);

        var corporations = new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.WalletTransactions, rig.Skills,
            () => rig.Now, corporationsSchema);
        var founder = await rig.NewCharacterAsync("Orbital Founder");
        var recipient = await rig.NewCharacterAsync("Orbital Recipient");
        var from = await FoundAsync(rig, corporations, founder.CharacterId, "Outgoing Orbital Corporation", "OUTGO");
        var to = await FoundAsync(rig, corporations, recipient.CharacterId, "Incoming Orbital Corporation", "INCOM");
        var store = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
        var structures = new StructureStore(rig.Source, structuresSchema);
        var planets = new PlanetMgrService(rig.Source, new PlanetStore(rig.Source, planetsSchema),
            await PlanetCatalogLoader.LoadAsync(rig.Source), new DeterministicResourceField(), rig.Items,
            rig.WalletTransactions, rig.Skills, () => rig.Now, (_, _) => Task.CompletedTask,
            _ => Task.CompletedTask, rig.InventorySchema);
        await using var persistence = new PersistenceStore(rig.Source, gameStoreSchema);
        await persistence.EnsureSchemaAsync();
        await using var owner = await OwnerSession.StartAsync(persistence, PersistenceRoles.World, $"orbital-test-{suffix}");
        await using var cache = new GameStoreCache(persistence, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
        await cache.LoadAsync("sovereignty");
        using var deploymentGate = new SemaphoreSlim(1, 1);
        using var sovereigntyGate = new SemaphoreSlim(1, 1);
        var transfers = new OrbitalOwnership(rig.Source, corporations, rig.Items, planets, structures, rig.Statics,
            persistence, owner, cache, store, deploymentGate, sovereigntyGate, rig.Sim, rig.Space, rig.Events, rig.Scheduler);
        transfers.SubscribeOwnership();
        rig.Beyonce.TransferCorpAssetOwnershipAsync = transfers.TransferAsync;

        var session = await rig.SessionAsync(founder);
        await rig.ShipCallAsync(session, "Undock", await rig.BindShipAsync(session), new PyLong(founder.ShipId), PyBool.False);
        session.Set("solarsystemid", new PyInt(SystemId));
        session.Set("solarsystemid2", new PyInt(SystemId));
        _ = await rig.BindShipInSpaceAsync(session);
        var park = await rig.BindBeyonceAsync(session);
        var officeId = Customs.OfficeId(PlanetId);
        Assert.NotNull(await planets.TaxRateAsync(officeId, founder.CharacterId, CancellationToken.None));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var office = (await rig.Items.LockAndGetAsync(connection, transaction, officeId))!;
            await rig.Items.MoveToOwnerAsync(connection, transaction, officeId, from.Id, office.LocationId, office.Flag);
            await transaction.CommitAsync();
        }
        await ExecuteAsync($"""
            UPDATE {planetsSchema}.customs_offices
            SET owner_corporation_id = {from.Id}, tax_rates = jsonb_build_object('corporation', 0.23)
            WHERE office_id = {officeId}
            """);

        await transfers.TransferAsync(await rig.SessionAsync(recipient), SystemId, officeId, from.Id, to.Id, CancellationToken.None);
        await TransferAsync(officeId, to.Id, from.Id);
        await TransferAsync(officeId, from.Id, long.MaxValue);
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET ceo_roles_suspended = true WHERE id = {from.Id}");
        await ExecuteAsync($"UPDATE {corporationsSchema}.members SET roles = 0 WHERE character_id = {founder.CharacterId}");
        await TransferAsync(officeId, from.Id, to.Id);
        Assert.Equal(from.Id, (await rig.Items.GetAsync(officeId))!.OwnerId);
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimSetSlimField>(), update => update.ItemId == officeId);

        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET ceo_roles_suspended = false WHERE id = {from.Id}");
        await Task.WhenAll(
            TransferAsync(officeId, from.Id, to.Id),
            planets.OfficeSettingsAsync(officeId, CancellationToken.None));
        await TransferAsync(officeId, from.Id, to.Id);
        Assert.Equal(to.Id, (await new PgItemStore(rig.Source, rig.InventorySchema).GetAsync(officeId))!.OwnerId);
        await using (var read = rig.Source.CreateCommand($"""
            SELECT owner_corporation_id FROM {planetsSchema}.customs_offices
            WHERE office_id = {officeId} AND tax_rates->>'corporation' = '0.23'
            """))
            Assert.Equal(to.Id, Assert.IsType<long>(await read.ExecuteScalarAsync()));
        Assert.Single(rig.Sim.Heard.OfType<SimSetSlimField>(), update => update.ItemId == officeId);

        long upwellId;
        const int astrahus = 35_832;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            upwellId = await rig.Items.CreateAsync(connection, transaction, new(astrahus, from.Id, SystemId, ItemFlags.InSpace, Singleton: true));
            Assert.True(await structures.CreateAsync(connection, transaction,
                new NewStructure(upwellId, astrahus, SystemId, 1e11, 0, 0, 0, from.Id, 0, "Transfer Test Upwell", "")));
            await transaction.CommitAsync();
        }
        await ExecuteAsync($"UPDATE {structuresSchema}.structures SET state = 110, upkeep = 1 WHERE structure_id = {upwellId}");
        await TransferAsync(upwellId, to.Id, from.Id);
        Assert.Equal(from.Id, (await structures.GetAsync(upwellId))!.OwnerCorporationId);
        await Task.WhenAll(TransferAsync(upwellId, from.Id, to.Id), TransferAsync(upwellId, from.Id, to.Id));
        await rig.Events.PumpAsync();
        Assert.Equal(to.Id, (await new StructureStore(rig.Source, structuresSchema).GetAsync(upwellId))!.OwnerCorporationId);
        Assert.Equal(to.Id, (await new PgItemStore(rig.Source, rig.InventorySchema).GetAsync(upwellId))!.OwnerId);
        var upwellUpdate = Assert.Single(rig.Sim.Heard.OfType<SimSetSlimField>(), update => update.ItemId == upwellId);
        Assert.Equal("ownerID", upwellUpdate.FieldName);

        // Remove the first orbital to exercise a skyhook at the same planet.
        await ExecuteAsync($"DELETE FROM {rig.InventorySchema}.items WHERE id = {officeId}");
        long skyhookId;
        long siloId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            skyhookId = await rig.Items.CreateAsync(connection, transaction, new(SkyhookRules.TypeId, from.Id, SystemId, ItemFlags.InSpace, Singleton: true));
            siloId = await rig.Items.CreateAsync(connection, transaction, new(SkyhookSilo.TypeId, from.Id, SystemId, ItemFlags.InSpace, Singleton: true));
            Assert.True(await structures.CreateAsync(connection, transaction,
                new NewStructure(skyhookId, SkyhookRules.TypeId, SystemId, 1e11, 0, 0, 0, from.Id, 0, "Transfer Test Skyhook", "")));
            await transaction.CommitAsync();
        }
        await ExecuteAsync($"UPDATE {structuresSchema}.structures SET state = 110, upkeep = 1 WHERE structure_id = {skyhookId}");
        await store.AddAsync(new Skyhook(skyhookId, SystemId, PlanetId, 12, from.Id, 0, [1e11, 0, 0], 1_000, rig.Now, 10)
        {
            State = OrbitalState.ShieldVulnerable,
            Silo = new(siloId, rig.Now),
        });
        var key = skyhookId.ToString(CultureInfo.InvariantCulture);
        Assert.True(cache.Write("sovereignty", "/skyhooks", new JsonObject
        {
            [key] = new JsonObject
            {
                ["itemID"] = skyhookId, ["typeID"] = SkyhookRules.TypeId, ["planetID"] = PlanetId,
                ["solarSystemID"] = SystemId, ["corporationID"] = from.Id, ["ownerCorpID"] = from.Id,
                ["raid"] = new JsonObject { ["siloID"] = siloId },
            },
        }).Success);
        await Task.WhenAll(
            TransferAsync(skyhookId, from.Id, to.Id),
            transfers.TransferAsync(session, SystemId, skyhookId, from.Id, to.Id, CancellationToken.None));

        var reloaded = new OrbitalStore<Skyhook>(rig.Source, sovereigntySchema, "skyhooks");
        await reloaded.LoadAsync();
        Assert.Equal(to.Id, reloaded.Get(skyhookId)!.CorporationId);
        Assert.Equal(siloId, reloaded.Get(skyhookId)!.Silo!.ItemId);
        Assert.Equal(to.Id, (await rig.Items.GetAsync(siloId))!.OwnerId);
        Assert.Equal(to.Id, (await rig.Items.GetAsync(skyhookId))!.OwnerId);
        Assert.Equal(to.Id, (await structures.GetAsync(skyhookId))!.OwnerCorporationId);
        var projection = await persistence.LoadTableAsync("sovereignty");
        Assert.Equal(to.Id, projection["skyhooks"]![key]!["ownerCorpID"]!.GetValue<long>());
        var updates = rig.Sim.Heard.OfType<SimSetSlimField>().Where(update => update.ItemId == skyhookId || update.ItemId == siloId).ToArray();
        Assert.Equal(2, updates.Length);
        Assert.All(updates, update => Assert.Equal("ownerID", update.FieldName));
        Assert.Single(rig.Sim.Heard.OfType<SimGetSceneBody>(), query => query.ItemId == skyhookId);

        // A legacy hook only has the structure and sovereignty records for its deployed state.
        Assert.True(await store.RemoveAsync(skyhookId));
        await transfers.TransferAsync(await rig.SessionAsync(recipient), SystemId, skyhookId, to.Id, from.Id, CancellationToken.None);
        Assert.Equal(from.Id, (await structures.GetAsync(skyhookId))!.OwnerCorporationId);
        Assert.Equal(from.Id, (await rig.Items.GetAsync(skyhookId))!.OwnerId);
        Assert.Equal(from.Id, (await rig.Items.GetAsync(siloId))!.OwnerId);
        var legacyProjection = await persistence.LoadTableAsync("sovereignty");
        Assert.Equal(from.Id, legacyProjection["skyhooks"]![key]!["ownerCorpID"]!.GetValue<long>());

        async Task TransferAsync(long item, long previousOwner, long nextOwner) =>
            Assert.Same(PyNone.Instance, await rig.WireCallAsync(session, "beyonce", "CmdTransferCorpAssetOwnership",
                [new PyLong(item), new PyLong(previousOwner), new PyLong(nextOwner)], park));

        async Task ExecuteAsync(string sql)
        {
            await using var command = rig.Source.CreateCommand(sql);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
    }

    [Fact]
    public void Self_destruct_recovers_hub_fuel_and_preserves_a_separate_claim()
    {
        const long hubId = 201;
        const long claimId = 202;
        const long allianceId = 99_000_001;
        const int fuelType = 81_143;
        var system = new JsonObject
        {
            ["infrastructureHubID"] = hubId,
            ["claimStructureID"] = claimId,
            ["allianceID"] = allianceId,
            ["currentData"] = new JsonArray(new JsonObject { ["infrastructureHubID"] = hubId }),
            ["structures"] = new JsonArray(new JsonObject { ["itemID"] = hubId }, new JsonObject { ["itemID"] = claimId }),
            ["hubReagents"] = new JsonObject { ["81143"] = 50_000 },
        };
        var legacyHub = new JsonObject
        {
            ["fuelByTypeID"] = new JsonObject { ["81144"] = new JsonObject { ["amount"] = 50_000 } },
        };
        var generation = Guid.Parse("20000000-0000-0000-0000-000000000001");
        var expected = DeathOutcome.StackDropCounts(fuelType, ItemFlags.Hangar, 50_000, generation.ToString("N")).Dropped;
        Assert.Equal((fuelType, expected), Assert.Single(PersistenceSovHubGateway.RollDestructionLoot(system, legacyHub, generation)));

        PersistenceSovFwWriteOperations.ApplyHubLoss(system, SystemId, hubId, allianceId, 1, preserveOtherClaim: true);
        Assert.Null(system["infrastructureHubID"]);
        Assert.Null(system["currentData"]![0]!["infrastructureHubID"]);
        Assert.Null(system["hubReagents"]);
        Assert.Equal(allianceId, system["allianceID"]!.GetValue<long>());
        Assert.Equal(claimId, Assert.Single(Assert.IsType<JsonArray>(system["structures"]))!["itemID"]!.GetValue<long>());
    }

    [PgFact]
    public async Task Bound_hub_self_destruct_survives_restart_and_cancel_invalidates_a_claimed_job()
    {
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var corporationsSchema = $"sdc_{suffix}";
        var structuresSchema = $"sds_{suffix}";
        var gameStoreSchema = $"sdg_{suffix}";
        var entosisSchema = $"sde_{suffix}";
        rig.KeepSchemas(corporationsSchema, structuresSchema, gameStoreSchema, entosisSchema);
        await EntosisCaptureService.MigrateAsync(rig.Source, entosisSchema);
        await CorporationStore.MigrateAsync(rig.Source, corporationsSchema);
        await StructureStore.MigrateAsync(rig.Source, structuresSchema);
        var structures = new StructureStore(rig.Source, structuresSchema);
        var corporations = new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.WalletTransactions, rig.Skills,
            () => rig.Now, corporationsSchema);
        var director = await rig.NewCharacterAsync("Self Destruct Director");
        var observer = await rig.NewCharacterAsync("Self Destruct Observer");
        var ownerCorp = await FoundAsync(rig, corporations, director.CharacterId, "Self Destruct Owner", "SDOWN");
        var foreignCorp = await FoundAsync(rig, corporations, observer.CharacterId, "Self Destruct Observer Corp", "SDOBS");
        const long alliance = 99_000_001;
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET alliance_id = {alliance} WHERE id = {ownerCorp.Id}");
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET alliance_id = {alliance + 1} WHERE id = {foreignCorp.Id}");

        const int hubType = SpaceSovHubs.TypeSovereigntyHub;
        long hubId;
        long lootId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            hubId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(hubType, ownerCorp.Id, SystemId, ItemFlags.InSpace, Singleton: true));
            lootId = await rig.Items.CreateAsync(connection, transaction, new NewItem(34, ownerCorp.Id, hubId, ItemFlags.Hangar));
            Assert.True(await structures.CreateAsync(connection, transaction,
                new NewStructure(hubId, hubType, SystemId, 0, 0, 0, 0, ownerCorp.Id, alliance, "Self Destruct Test Hub", "")));
            await transaction.CommitAsync();
        }
        await ExecuteAsync($"UPDATE {structuresSchema}.structures SET state = {(int)StructureState.ShieldVulnerable} WHERE structure_id = {hubId}");

        await using var store = new PersistenceStore(rig.Source, gameStoreSchema);
        await store.EnsureSchemaAsync();
        await using var storeOwner = await OwnerSession.StartAsync(store, PersistenceRoles.World, $"destruct-test-{suffix}");
        var options = new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World };
        await using var cache = new GameStoreCache(store, storeOwner, options);
        await cache.LoadAsync("sovereignty");
        var systemKey = SystemId.ToString(CultureInfo.InvariantCulture);
        var hubKey = hubId.ToString(CultureInfo.InvariantCulture);
        const int suppressionUpgrade = 81_619;
        var definitions = await PersistenceSovHubGateway.LoadDefinitionsAsync(new Eve.Sde.SdeReader(rig.Source));
        var definition = definitions[suppressionUpgrade];
        Assert.True(definition.HourlyFuel > 0);
        Assert.True(definition.Power <= Eve.Services.Core.SovUpgradeBudget.FallbackStarPower);
        Assert.True(definition.Workforce <= 8_860);
        var fuelCheckpoint = rig.Now - 20 * 3_600_000;
        var startingFuel = checked((long)definition.HourlyFuel * 10);
        Assert.True(cache.Write("sovereignty", null, new JsonObject
        {
            ["skyhooks"] = new JsonObject
            {
                ["1"] = new JsonObject { ["itemID"] = 1, ["typeID"] = 81_080, ["solarSystemID"] = SystemId,
                    ["productionActive"] = true, ["workforce"] = 8_860 },
            },
            ["systems"] = new JsonObject
            {
                [systemKey] = new JsonObject
                {
                    ["infrastructureHubID"] = hubId, ["claimStructureID"] = hubId, ["solarSystemID"] = SystemId,
                    ["allianceID"] = alliance, ["corporationID"] = ownerCorp.Id,
                    ["currentData"] = new JsonArray(new JsonObject { ["infrastructureHubID"] = hubId }),
                    ["hubReagents"] = new JsonObject { [definition.FuelTypeId.ToString(CultureInfo.InvariantCulture)] = startingFuel },
                    ["hubReagentsSettledMs"] = fuelCheckpoint,
                    ["hubStartupPaid"] = new JsonArray(JsonValue.Create(suppressionUpgrade)),
                    ["hubUpgradeConfiguration"] = new JsonArray(new JsonObject { ["typeID"] = suppressionUpgrade, ["online"] = true }),
                    ["structures"] = new JsonArray(new JsonObject
                    {
                        ["itemID"] = hubId, ["typeID"] = hubType, ["ownerID"] = ownerCorp.Id,
                    }),
                },
            },
            ["hubs"] = new JsonObject
            {
                [hubKey] = new JsonObject { ["itemID"] = hubId, ["corporationID"] = ownerCorp.Id },
            },
        }).Success);
        using var gate = new SemaphoreSlim(1, 1);
        var loot = new Eve.Host.Persistence.Structures.StructureDestructionLootAuthority(rig.Items, rig.SpaceItems, rig.Statics,
            (_, _, _, _, _, _, _) => Task.FromResult(Eve.Services.Core.AssetSafetyActionState.ItemsEjected));
        var entosis = new EntosisCaptureService(rig.Source, rig.Scheduler, () => rig.Now,
            (_, _) => Task.FromResult<EntosisHubReading?>(null), schema: entosisSchema, events: rig.Events);
        var runtime = Register(cache, rig.Scheduler, rig.Events);
        await ExecuteAsync($"""
            INSERT INTO {entosisSchema}.hubs (hub_id, solar_system_id, checkpoint_ms, activity_defense_multiplier,
                defender_alliance_id, phase, reinforcement_exit_ms)
            VALUES ({hubId}, {SystemId}, {rig.Now}, 1, {alliance}, 'reinforced', {rig.Now})
            """);
        await entosis.CampaignStartAsync(hubId, default);
        Assert.NotEmpty(await entosis.LiveNodesAsync(SystemId, default));
        var (session, park) = await EnterAsync(director, 1);
        var (foreignSession, _) = await EnterAsync(observer, 2);
        rig.Sim.PositionAnswers[hubId] = [0, 0, 0];

        var denied = await Assert.ThrowsAsync<CorporationError>(() => runtime.ChangeAsync(foreignSession, SystemId, hubId, false, default));
        Assert.Equal("CORPORATION_ACCESS_DENIED", denied.Code);
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET ceo_roles_suspended = true WHERE id = {ownerCorp.Id}");
        await ExecuteAsync($"UPDATE {corporationsSchema}.members SET roles = 0 WHERE character_id = {director.CharacterId}");
        await Assert.ThrowsAsync<CorporationError>(() => runtime.ChangeAsync(session, SystemId, hubId, false, default));
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET ceo_roles_suspended = false WHERE id = {ownerCorp.Id}");
        await CallAsync("CmdSelfDestructStructure", hubId + 1);
        Assert.Empty(await rig.Scheduler.ListAsync(SovHubSelfDestruct.JobKind));

        await CallAsync("CmdSelfDestructStructure", hubId);
        await CallAsync("CmdSelfDestructStructure", hubId);
        var first = Assert.Single(await rig.Scheduler.ListAsync(SovHubSelfDestruct.JobKind));
        Assert.Equal(rig.Now + SovHubSelfDestruct.DelayMs, first.RunAtMs);
        Assert.Equal(first.RunAtMs, await StoredDeadlineAsync());
        await rig.Events.PumpAsync();
        var update = Assert.Single(rig.Sim.Heard.OfType<SimSetSlimField>(), msg => msg.ItemId == hubId);
        Assert.Equal("selfDestructTime", update.FieldName);
        Assert.Null(update.Recipient);
        Assert.Equal(new SimSlimInt(Eve.Services.Py.FileTimeFromUnixMs(first.RunAtMs)), update.Value);

        // A worker may have claimed the job before noticing the transactional cancellation.
        await ExecuteAsync($"UPDATE {rig.SchedulerSchema}.jobs SET state = 'running', lease_owner = 'previous-worker', lease_until_ms = {first.RunAtMs - 1} WHERE id = {first.Id}");
        rig.Now = first.RunAtMs - 1;
        await CallAsync("CmdAbortSelfDestructStructure", hubId);
        await CallAsync("CmdAbortSelfDestructStructure", hubId);
        Assert.Null(await StoredDeadlineAsync());
        await rig.Events.PumpAsync();
        Assert.Single(rig.Sim.Heard.OfType<SimSetSlimField>(), msg => msg.ItemId == hubId && msg.Value is SimSlimNone);
        await CallAsync("CmdSelfDestructStructure", hubId);
        var second = Assert.Single(await rig.Scheduler.ListAsync(SovHubSelfDestruct.JobKind, "pending"));
        Assert.NotEqual(first.Key, second.Key);

        await using var reopened = new PersistenceStore(rig.Source, gameStoreSchema);
        await using var restoredCache = new GameStoreCache(reopened, storeOwner, options);
        await restoredCache.LoadAsync("sovereignty");
        await using var restarted = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: rig.SchedulerSchema);
        var restoredEvents = new Eve.Events.EventBus(rig.Source, restarted, null, rig.EventsSchema);
        Register(restoredCache, restarted, restoredEvents);
        var changes = new List<StructureStateChanged>();
        restoredEvents.Subscribe("test.hub-destruction", [StructureTimers.StateChangedTopic], (context, _) =>
        {
            changes.Add(context.Event.Payload<StructureStateChanged>()!);
            return Task.CompletedTask;
        }, startAt: Eve.Events.StartAt.Beginning);
        var restoreSim = new FakeSim();
        var readModel = new PersistenceSovFwReadModel((table, token) => reopened.LoadTableAsync(table, false, token),
            (_, _) => throw new InvalidOperationException("Hub restoration does not use character affiliation."));
        var restore = new SpaceSovHubs(restoreSim, rig.Space, rig.Statics, async (id, token) =>
            SpaceSovHubs.HubOf(await readModel.ReadSnapshotAsync(token), id) is { } hub
                ? hub with { SelfDestructAtMs = await StoredDeadlineAsync() }
                : null, ownershipGate: gate);
        await restore.RestoreAsync(SystemId);
        Assert.Single(restoreSim.Heard.OfType<SimPlaceStructure>(), msg => msg.StructureId == hubId);
        Assert.Equal(new SimSlimInt(Eve.Services.Py.FileTimeFromUnixMs(second.RunAtMs)),
            Assert.Single(restoreSim.Heard.OfType<SimSetSlimField>()).Value);

        rig.Now = first.RunAtMs;
        Assert.Equal(1, await restarted.RunDueAsync());
        Assert.NotNull(await rig.Items.GetAsync(hubId));
        Assert.Equal(second.RunAtMs, await StoredDeadlineAsync());
        await restoredEvents.PumpAsync();
        Assert.Empty(changes);

        // The countdown no longer authorizes a loss after the corporation leaves the alliance.
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET alliance_id = {alliance + 1} WHERE id = {ownerCorp.Id}");
        rig.Now = second.RunAtMs;
        Assert.Equal(1, await restarted.RunDueAsync());
        Assert.NotNull(await rig.Items.GetAsync(hubId));
        Assert.Null(await StoredDeadlineAsync());
        await ExecuteAsync($"UPDATE {corporationsSchema}.corporations SET alliance_id = {alliance} WHERE id = {ownerCorp.Id}");

        await CallAsync("CmdSelfDestructStructure", hubId);
        var final = Assert.Single(await restarted.ListAsync(SovHubSelfDestruct.JobKind, "pending"));
        rig.Now = final.RunAtMs + 60_000;
        await CallAsync("CmdAbortSelfDestructStructure", hubId);
        Assert.Equal(final.RunAtMs, await StoredDeadlineAsync());
        Assert.Equal(1, await restarted.RunDueAsync());
        Assert.Equal(0, await restarted.RunDueAsync());
        using var replay = System.Text.Json.JsonDocument.Parse(final.PayloadJson);
        await restarted.ScheduleAsync(new Eve.Scheduler.JobSpec(SovHubSelfDestruct.JobKind, rig.Now)
        {
            Key = final.Key, Payload = replay.RootElement,
        });
        Assert.Equal(1, await restarted.RunDueAsync());
        await restoredEvents.PumpAsync();
        var destruction = Assert.Single(changes);
        Assert.Equal("destroyed", destruction.Removal);
        Assert.Equal(final.RunAtMs, (await structures.GetAsync(hubId))!.Snapshot.DestroyedMs);
        Assert.Null(await rig.Items.GetAsync(hubId));
        var containerId = destruction.UnanchorDrop!.FittingsContainerItemId;
        Assert.Equal(containerId, (await rig.Items.GetAsync(lootId))!.LocationId);
        Assert.DoesNotContain(await rig.Items.InContainerAsync(containerId), item => item.TypeId == definition.FuelTypeId);
        Assert.Empty(await entosis.LiveNodesAsync(SystemId, default));
        Assert.Empty(await restarted.ListAsync(EntosisCaptureService.NodeSpawnKind));
        var saved = await reopened.LoadTableAsync("sovereignty");
        Assert.Null(saved["systems"]![systemKey]!["infrastructureHubID"]);
        Assert.Empty(Assert.IsType<JsonArray>(saved["systems"]![systemKey]!["structures"]));
        Assert.Single(Assert.IsType<JsonArray>(saved["systems"]![systemKey]!["recentActivity"]));
        Assert.Null(saved["hubs"]?[hubKey]);
        var placements = restoreSim.Heard.OfType<SimPlaceStructure>().Count();
        await restore.RestoreAsync(SystemId);
        Assert.Equal(placements, restoreSim.Heard.OfType<SimPlaceStructure>().Count());

        SovHubSelfDestruct Register(GameStoreCache activeCache, Eve.Scheduler.DurableScheduler scheduler, Eve.Events.EventBus events)
        {
            var accounting = new PersistenceSovHubGateway(rig.Source, store, storeOwner, activeCache, gate, rig.Items,
                definitions, new Eve.Universe.StargateGraph([]), () => rig.Now,
                (_, _) => ValueTask.FromResult((0L, 0L)), (_, _, _, _) => ValueTask.FromResult(false),
                (_, _, _, _) => Task.FromResult(0L), (_, _) => { });
            var provider = new SovHubSelfDestruct(rig.Source, corporations, rig.Items, structures, store, storeOwner,
                activeCache, gate, scheduler, events, rig.Sim, rig.Space, loot, entosis:
                new EntosisCaptureService(rig.Source, scheduler, () => rig.Now,
                    (_, _) => Task.FromResult<EntosisHubReading?>(null), schema: entosisSchema, events: events),
                hubGateway: () => accounting);
            provider.Register();
            rig.Beyonce.SetStructureSelfDestructAsync = provider.ChangeAsync;
            return provider;
        }

        async Task<(Eve.Services.ClientSession, string)> EnterAsync(Created pilot, long sessionId)
        {
            var client = await rig.SessionAsync(pilot, sessionId);
            await rig.ShipCallAsync(client, "Undock", await rig.BindShipAsync(client), new PyLong(pilot.ShipId), PyBool.False);
            client.Set("solarsystemid", new PyInt(SystemId));
            client.Set("solarsystemid2", new PyInt(SystemId));
            _ = await rig.BindShipInSpaceAsync(client);
            return (client, await rig.BindBeyonceAsync(client));
        }

        async Task CallAsync(string method, long item) =>
            Assert.Same(PyNone.Instance, await rig.WireCallAsync(session, "beyonce", method, [new PyLong(item)], park));

        async Task<long?> StoredDeadlineAsync()
        {
            var saved = await store.LoadTableAsync("sovereignty");
            return SovHubSelfDestruct.DeadlineOf(saved["systems"]?[systemKey] as JsonObject, hubId);
        }

        async Task ExecuteAsync(string sql)
        {
            await using var command = rig.Source.CreateCommand(sql);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
    }

    private static async Task<Corporation> FoundAsync(Rig rig, CorporationStore corporations, long pilot, string name, string ticker)
    {
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var system = rig.Systems.Get(SystemId)!;
            await rig.Characters.SetLocationAsync(connection, transaction, pilot, SystemId, system.ConstellationId, system.RegionId);
            await rig.Skills.GrantAsync(connection, transaction, pilot, [new Eve.Skills.CharacterSkill(3363, 1, 1_000)]);
            await rig.WalletTransactions.AdjustAsync(connection, transaction, pilot, 1_000_000_000m, 0, 10, "", rig.Now, $"ownership-test-funds:{pilot}");
            await transaction.CommitAsync();
        }

        return await corporations.CreateAsync(pilot, new NewCorporation(name, ticker, "", "", 0), $"ownership-test-founder:{pilot}");
    }
}
