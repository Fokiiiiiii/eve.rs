using System.Diagnostics;
using Eve.Host;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Skills;
using Eve.Services;
using Eve.Services.Core;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class IndustryFacilityHostFlowTests
{
    private const long CorporationId = 900_001_001;
    private const long StructureId = 1_990_400_001;
    private const long StructureTypeId = 35_832;
    private const long SolarSystemId = 30_000_142;
    private const long RegionId = 10_000_002;
    private const int FactoryServiceId = 22;
    private const int IndustryContainerTypeId = 17_366;
    private const int BlueprintTypeId = 681;

    [PgFact]
    public async Task Complete_many_delivers_501_corporation_jobs_from_multiple_installers()
    {
        await using var fixture = await CreateAsync();
        var rig = fixture.Rig;
        await rig.Scheduler.StopAsync();
        await rig.Events.StopAsync();
        var secondInstaller = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(secondInstaller);
        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        var jobs = new List<long>();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            for (var index = 0; index < 501; index++)
            {
                var blueprint = await inventory.CreateAsync(connection, transaction, new NewItem(
                    BlueprintTypeId, CorporationId, StructureId, ItemFlags.CorpSAG1,
                    Singleton: true, BlueprintLocked: true));
                await using var command = new NpgsqlCommand($$"""
                    INSERT INTO {{rig.IndustrySchema}}.jobs
                        (install_operation_id, install_request_fingerprint, activity_id, blueprint_item_id,
                         blueprint_type_id, blueprint_copy, blueprint_location_id, blueprint_location_flag_id,
                         facility_id, owner_id, installer_id, solar_system_id, input_location_id, input_flag_id,
                         output_location_id, output_flag_id, status, start_date_filetime, end_date_filetime,
                         runs, cost_isk, time_in_seconds, product_type_id, payment_owner_id,
                         payment_account_key, activity_snapshot)
                    VALUES ($1, $1, 1, $2, 681, false, $3, 115, $3, $4, $5, $6, $3, 115,
                            $3, 115, 1, 0, 0, 1, 0, 0, 165, $4, 1000,
                            '{"products":[{"typeID":165,"quantity":1,"probability":1}]}'::jsonb)
                    RETURNING job_id
                    """, connection, transaction);
                command.Parameters.AddWithValue($"bulk-{index}");
                command.Parameters.AddWithValue(blueprint);
                command.Parameters.AddWithValue(StructureId);
                command.Parameters.AddWithValue(CorporationId);
                command.Parameters.AddWithValue(index % 2 == 0 ? fixture.CharacterId : secondInstaller);
                command.Parameters.AddWithValue(SolarSystemId);
                jobs.Add((long)(await command.ExecuteScalarAsync())!);
            }
            await transaction.CommitAsync();
        }

        var batch = new PyList(jobs.Select(id => (PyValue)new PyTuple(
            [new PyLong(id), new PyLong(SolarSystemId)])).ToArray());
        var response = await SendAsync(fixture, "industryManager", "CompleteManyJobs", [batch]);
        Assert.Equal(MachoMessage.CallRsp, MachoPacket.Decode(response)?.Type);
        Assert.Equal(501L, await ScalarLongAsync(rig.Source,
            $"SELECT count(*) FROM {rig.IndustrySchema}.jobs WHERE status = 101 AND cardinality(output_item_ids) = 1"));
        Assert.Equal(501L, await ScalarLongAsync(rig.Source,
            $"SELECT count(*) FROM {rig.InventorySchema}.items WHERE type_id = 165 AND owner_id = {CorporationId} AND location_id = {StructureId} AND flag = {ItemFlags.CorpSAG1} AND quantity = 1"));
        Assert.Equal(501L, await ScalarLongAsync(rig.Source,
            $"SELECT count(DISTINCT output_item_ids[1]) FROM {rig.IndustrySchema}.jobs WHERE status = 101"));
        Assert.Equal(0L, await ScalarLongAsync(rig.Source,
            $"SELECT count(*) FROM {rig.InventorySchema}.items WHERE type_id = {BlueprintTypeId} AND blueprint_locked"));

        await using var reconnected = await RebindAsync(fixture, fixture.Session.SessionId + 1);
        var retry = await SendAsync(reconnected, "industryManager", "CompleteManyJobs", [batch]);
        Assert.Equal(MachoMessage.CallRsp, MachoPacket.Decode(retry)?.Type);
        Assert.Equal(501L, await ScalarLongAsync(rig.Source,
            $"SELECT count(*) FROM {rig.InventorySchema}.items WHERE type_id = 165 AND owner_id = {CorporationId}"));
    }

    [PgFact]
    public async Task A_tenant_corporation_can_install_and_read_its_paused_job_at_a_foreign_structure()
    {
        await using var fixture = await CreateAsync();
        var rig = fixture.Rig;
        await rig.Scheduler.StopAsync();
        await rig.Events.StopAsync();
        const long foreignFacility = StructureId + 1;
        const long landlord = CorporationId + 1;
        const long profile = 7;
        const long accessGroup = 77;
        var structures = new Eve.Structures.StructureStore(rig.Source, rig.StructuresSchema);
        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        var offices = new Eve.Corporations.CorporationOfficeStore(rig.Source, rig.CorporationsSchema);
        var characterId = fixture.CharacterId;
        fixture.Session.Set("corprole", new PyLong(Eve.Corporations.CorporationRoles.Director));
        var startedAt = rig.NowUnixMs;
        await rig.FundAsync(CorporationId, 1_000_000m);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await structures.CreateAsync(connection, transaction, new Eve.Structures.NewStructure(
                foreignFacility, (int)StructureTypeId, (int)SolarSystemId, 0, 0, 0, 0, landlord, 0, "Test facility", "", ProfileId: profile)));
            await structures.SetServiceAsync(connection, transaction, foreignFacility, FactoryServiceId,
                Eve.Structures.ServiceState.Online, startedAt);
            await using var gameStore = new Eve.GameStore.PersistenceStore(rig.Source, rig.GameStoreSchema);
            await SeedAsync("structureProfiles", $"profilesByID{Eve.GameStore.GameStoreTables.RowKeySeparator}{profile}",
                $$$"""{"profileID":{{{profile}}},"corporationID":{{{landlord}}},"settingsBySettingID":{"29":[{"groupID":{{{accessGroup}}},"value":0}]}}""");
            await SeedAsync("accessGroups", accessGroup.ToString(System.Globalization.CultureInfo.InvariantCulture),
                $$"""{"members":[{"memberID":{{CorporationId}},"membershipType":0}]}""");
            await using var update = new NpgsqlCommand(
                $"UPDATE {rig.CorporationsSchema}.members SET roles = $2 WHERE character_id = $1", connection, transaction);
            update.Parameters.AddWithValue(characterId);
            update.Parameters.AddWithValue(Eve.Corporations.CorporationRoles.Director);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
            await transaction.CommitAsync();

            async Task SeedAsync(string table, string key, string json)
            {
                await gameStore.ReadRowAsync(connection, transaction, table, key);
                await using var insert = new NpgsqlCommand(
                    $"INSERT INTO {rig.GameStoreSchema}.\"{table}\" (key,doc) VALUES ($1,$2::jsonb)", connection, transaction);
                insert.Parameters.AddWithValue(key);
                insert.Parameters.AddWithValue(json);
                Assert.Equal(1, await insert.ExecuteNonQueryAsync());
            }
        }
        Assert.Empty(Assert.IsType<PyList>(await CallAsync(fixture, "GetFacilityLocations",
            new PyLong(foreignFacility), new PyLong(CorporationId))).Items);

        long blueprint;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var folder = await inventory.CreateAsync(connection, transaction, new NewItem(
                Eve.Corporations.CorporationOfficeStore.OfficeFolderTypeId, CorporationId, foreignFacility, ItemFlags.Hangar, Singleton: true));
            var office = await offices.RentAsync(connection, transaction, CorporationId, folder,
                new Eve.Corporations.CorporationOfficeStation(foreignFacility, (int)StructureTypeId, landlord, SolarSystemId, 0),
                Eve.Corporations.CorporationOfficeStore.MinimumRentIsk, startedAt, creditorId: landlord);
            blueprint = await inventory.CreateAsync(connection, transaction, new NewItem(
                BlueprintTypeId, CorporationId, office.HangarLocationId, ItemFlags.CorpSAG1, Singleton: true));
            await inventory.CreateAsync(connection, transaction,
                new NewItem(38, CorporationId, office.HangarLocationId, ItemFlags.CorpSAG1, Quantity: 86));
            await transaction.CommitAsync();
        }

        var locations = Assert.IsType<PyList>(await CallAsync(fixture, "GetFacilityLocations",
            new PyLong(foreignFacility), new PyLong(CorporationId)));
        var hangar = Assert.Single(locations.Items, location => Field(location, "flagID") == new PyInt(ItemFlags.CorpSAG1));
        Assert.Equal(new PyLong(foreignFacility), Field(hangar, "itemID"));
        Assert.Equal(PyBool.True, Field(hangar, "canTake"));
        var response = await SendAsync(fixture, "industryManager", "InstallJob", [Py.KeyVal(
            ("activityID", new PyInt(IndustryRules.Manufacturing)), ("blueprintID", new PyLong(blueprint)),
            ("blueprintTypeID", new PyInt(BlueprintTypeId)), ("facilityID", new PyLong(foreignFacility)),
            ("solarSystemID", new PyLong(SolarSystemId)), ("ownerID", new PyLong(CorporationId)),
            ("runs", new PyInt(1)), ("inputLocation", hangar), ("outputLocation", hangar),
            ("productTypeID", new PyInt(165)), ("account", Py.Tuple(new PyLong(CorporationId), new PyInt(1000))))]);
        Assert.Equal(MachoMessage.CallRsp, MachoPacket.Decode(response)?.Type);
        var job = Assert.IsType<PyInt>(ResponseValue(response)).Value;
        var originalEnd = await ScalarLongAsync(rig.Source, $"SELECT end_date_filetime FROM {rig.IndustrySchema}.jobs WHERE job_id = {job}");
        var ready = new IndustryReadyJobs(rig.Source, rig.IndustrySchema, rig.Events, rig.Scheduler, () => rig.NowUnixMs);
        var pausedAt = rig.NowUnixMs + 10_000;
        await SetServiceAsync(false, pausedAt);

        await using var reconnected = await RebindAsync(fixture, fixture.Session.SessionId + 1);
        var jobs = Assert.IsType<PyList>(await CallAsync(reconnected, "industryManager", "GetJobsByOwner",
            new PyLong(CorporationId), PyBool.False));
        Assert.Contains(jobs.Items, row => Field(row, "jobID") == new PyInt(job) && Field(row, "status") == new PyInt(2));
        var offline = await CallAsync(reconnected, "GetFacility", new PyLong(foreignFacility));
        Assert.Equal(PyBool.False, Field(offline, "online"));
        Assert.Empty(Assert.IsType<PyDict>(Field(offline, "activities")).Entries);

        await SetServiceAsync(true, pausedAt + 60_000);
        Assert.Equal(PyBool.True, Field(await CallAsync(reconnected, "GetFacility", new PyLong(foreignFacility)), "online"));
        Assert.Equal(originalEnd + 60_000L * 10_000,
            await ScalarLongAsync(rig.Source, $"SELECT end_date_filetime FROM {rig.IndustrySchema}.jobs WHERE job_id = {job}"));

        async Task SetServiceAsync(bool online, long changedAt)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await structures.SetServiceAsync(connection, transaction, foreignFacility, FactoryServiceId,
                online ? Eve.Structures.ServiceState.Online : Eve.Structures.ServiceState.Offline, changedAt);
            await ready.ChangeStructureServiceAsync(connection, transaction, foreignFacility, FactoryServiceId, online, changedAt, default);
            await transaction.CommitAsync();
        }
    }

    [PgFact]
    public async Task Fresh_facility_reads_only_its_services_and_fitted_rigs_and_sends_manufacturing_targets()
    {
        await using var fixture = await CreateAsync();
        var rig = fixture.Rig;
        var structures = new Eve.Structures.StructureStore(rig.Source, rig.StructuresSchema);
        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        const int ammoRig = 37158;
        long fitted;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            fitted = await inventory.CreateAsync(connection, transaction,
                new NewItem(ammoRig, CorporationId, StructureId, IndustryBonuses.FirstRigSlotFlag, Singleton: true));
            await inventory.CreateAsync(connection, transaction,
                new NewItem(ammoRig, fixture.CharacterId, StructureId, ItemFlags.Hangar));
            await transaction.CommitAsync();
        }

        var queries = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var request = new Activity("fresh industry facility").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == request.TraceId && activity.GetTagItem("db.query.text") is string sql)
                    queries.Enqueue(sql);
            },
        };
        ActivitySource.AddActivityListener(listener);

        var facility = await ReadAsync();
        var manufacturing = ManufacturingRow(facility);
        var materialModifiers = Assert.IsType<PyList>(manufacturing.Items[1]);
        var ammoModifier = Assert.Single(materialModifiers.Items.OfType<PyTuple>(),
            modifier => modifier.Items[1] == new PyInt(8) && modifier.Items[4] == new PyInt(IndustryBonuses.SourceRig));
        Assert.Contains(new PyInt(8), Assert.IsType<PyList>(manufacturing.Items[3]).Items);
        Assert.True(JsSemantics.ToNumber(ammoModifier.Items[0]) < 1);
        Assert.DoesNotContain(new PyInt(485), Assert.IsType<PyList>(manufacturing.Items[4]).Items);
        Assert.DoesNotContain(new PyInt(6), Assert.IsType<PyList>(manufacturing.Items[3]).Items);
        Assert.Contains(Assert.IsType<PyDict>(Field(facility, "serviceAccess")).Entries,
            entry => entry.Key == new PyInt(FactoryServiceId));

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await inventory.DeleteAsync(connection, transaction, fitted);
            foreach (var service in new[] { Eve.Structures.StructureServiceIds.ManufacturingCapital,
                Eve.Structures.StructureServiceIds.ManufacturingSupercapital })
                await structures.SetServiceAsync(connection, transaction, StructureId, service, Eve.Structures.ServiceState.Online, rig.NowUnixMs);
            await transaction.CommitAsync();
        }
        var updated = await ReadAsync();
        Assert.Empty(Assert.IsType<PyDict>(Field(updated, "rigModifiers")).Entries);
        Assert.Contains(new PyInt(6), Assert.IsType<PyList>(ManufacturingRow(updated).Items[3]).Items);
        Assert.Equal(3, Assert.IsType<PyDict>(Field(updated, "serviceAccess")).Entries.Count);
        var stations = await Eve.Universe.StationCatalog.LoadAsync(new SdeReader(rig.Source));
        var npc = stations.All.First(station => stations.ServicesOf(station.Id).Contains(14));
        var npcFacility = await CallAsync(fixture, "GetFacility", new PyLong(npc.Id));
        Assert.True(JsSemantics.ToNumber(Field(npcFacility, "tax")) > 0);
        Assert.NotEmpty(Assert.IsType<PyList>(ManufacturingRow(npcFacility).Items[3]).Items);
        Assert.DoesNotContain(queries, IsStructureScan);
        Assert.Equal(2, queries.Count(sql => sql.Contains(".structure_services WHERE structure_id = ", StringComparison.Ordinal)));
        Assert.Equal(2, queries.Count(sql => sql.Contains("AND flag BETWEEN", StringComparison.Ordinal)));

        async Task<PyValue> ReadAsync() => await CallAsync(fixture, "GetFacility", new PyLong(StructureId));
        static PyTuple ManufacturingRow(PyValue payload) => Assert.IsType<PyTuple>(Assert.Single(
            Assert.IsType<PyDict>(Field(payload, "activities")).Entries,
            entry => entry.Key == new PyInt(IndustryRules.Manufacturing)).Value);
    }

    [PgFact]
    public async Task Facility_cost_gauge_uses_the_maximum_saved_index_per_activity_across_systems()
    {
        await using var fixture = await CreateAsync();
        var indexes = new Eve.Market.IndustryCostIndexStore(fixture.Rig.Source, fixture.Rig.MarketSchema);
        await indexes.ReplaceAsync(
        [
            new Eve.Market.IndustryCostIndexRow(SolarSystemId, IndustryRules.Manufacturing, 0.08),
            new Eve.Market.IndustryCostIndexRow(SolarSystemId + 1, IndustryRules.Manufacturing, 0.23),
            new Eve.Market.IndustryCostIndexRow(SolarSystemId, IndustryRules.Reaction, 0.19),
            new Eve.Market.IndustryCostIndexRow(SolarSystemId + 1, IndustryRules.Reaction, 0.41),
        ], fixture.Rig.NowUnixMs);

        var modifiers = Assert.IsType<PyDict>(await CallAsync(fixture, "GetMaxActivityModifiers"));
        Assert.Equal(new PyReal(0.23), modifiers.Entries.Single(entry =>
            entry.Key == new PyInt(IndustryRules.Manufacturing)).Value);
        Assert.Equal(new PyReal(0.41), modifiers.Entries.Single(entry =>
            entry.Key == new PyInt(IndustryRules.Reaction)).Value);
    }

    [PgFact]
    public async Task Facility_browser_lists_online_industry_structures_from_the_character_region()
    {
        await using var fixture = await CreateAsync();

        const long secondId = StructureId + 1;
        var store = new Eve.Structures.StructureStore(fixture.Rig.Source, fixture.Rig.StructuresSchema);
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            Assert.True(await store.CreateAsync(connection, transaction, new Eve.Structures.NewStructure(
                secondId, (int)StructureTypeId, (int)SolarSystemId, 0, 0, 0, 0, CorporationId, 0, "Second facility", "")));
            await store.SetServiceAsync(connection, transaction, secondId, FactoryServiceId, Eve.Structures.ServiceState.Online, 1_000);
            await transaction.CommitAsync();
        }
        using var request = new Activity("regional facilities").Start();
        var structureScans = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == request.TraceId && activity.GetTagItem("db.query.text") is string sql &&
                    IsStructureScan(sql))
                    Interlocked.Increment(ref structureScans);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var facilities = Assert.IsType<PyList>(await CallAsync(fixture, "GetFacilities"));
        Assert.Equal(1, structureScans);
        Assert.Contains(facilities.Items, item => Field(item, "facilityID") == new PyLong(secondId));
        var facility = Assert.Single(facilities.Items,
            item => Field(item, "facilityID") == new PyLong(StructureId));

        Assert.Equal(new PyInt((int)StructureTypeId), Field(facility, "typeID"));
        Assert.Equal(new PyLong(CorporationId), Field(facility, "ownerID"));
        Assert.Equal(new PyInt((int)SolarSystemId), Field(facility, "solarSystemID"));
        var activities = Assert.IsType<PyDict>(Field(facility, "activities"));
        AssertClientCanReadSystemModifiers(facility);
        var manufacturing = Assert.Single(activities.Entries,
            entry => entry.Key == new PyInt(IndustryRules.Manufacturing));
        var manufacturingColumns = Assert.IsType<PyTuple>(manufacturing.Value).Items;
        var costModifiers = Assert.IsType<PyList>(manufacturingColumns[2]);
        var systemModifier = Assert.Single(costModifiers.Items,
            modifier => Assert.IsType<PyTuple>(modifier).Items[4] == new PyInt(4));
        Assert.Equal(new PyInt(4), Assert.IsType<PyTuple>(systemModifier).Items[4]);

        fixture.Session.Set("regionid", new PyLong(RegionId + 1));
        var otherRegion = Assert.IsType<PyList>(await CallAsync(fixture, "GetFacilities"));
        Assert.DoesNotContain(otherRegion.Items, item => Field(item, "facilityID") == new PyLong(StructureId));
    }

    [PgFact]
    public async Task Facility_browser_batches_region_cost_indexes_and_shares_station_static_reads()
    {
        await using var fixture = await CreateAsync();
        static long FacilityId(PyValue value) => value switch
        {
            PyInt integer => integer.Value,
            PyLong integer => integer.Value,
            _ => throw new Xunit.Sdk.XunitException("Unexpected facility ID wire type."),
        };

        var stationOperationReads = 0;
        var batchedCostIndexReads = 0;
        var individualCostIndexReads = 0;
        using var request = new Activity("concurrent regional facilities").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId != request.TraceId || activity.GetTagItem("db.query.text") is not string sql)
                    return;
                if (sql.Contains("\"stationOperations\"", StringComparison.Ordinal))
                    Interlocked.Increment(ref stationOperationReads);
                if (sql.Contains(".industry_cost_indices", StringComparison.Ordinal))
                {
                    if (sql.Contains("SELECT solar_system_id, cost_index", StringComparison.Ordinal))
                        Interlocked.Increment(ref batchedCostIndexReads);
                    else if (sql.Contains("SELECT cost_index FROM", StringComparison.Ordinal))
                        Interlocked.Increment(ref individualCostIndexReads);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var facilityManager = Assert.IsAssignableFrom<IService>(fixture.Rig.Registry.Lookup("facilityManager"));
        Task<PyValue> GetFacilitiesAsync() => facilityManager.CallAsync(new ServiceCall
        {
            Method = "GetFacilities",
            Args = [],
            Session = fixture.Session,
        }).AsTask();
        var responses = await Task.WhenAll(GetFacilitiesAsync(), GetFacilitiesAsync());
        var facilities = Assert.IsType<PyList>(responses[0]);
        var concurrentFacilities = Assert.IsType<PyList>(responses[1]);
        Assert.Equal(MarshalCodec.Encode(facilities), MarshalCodec.Encode(concurrentFacilities));
        var facilityIds = facilities.Items.Select(item => FacilityId(Field(item, "facilityID"))).ToArray();
        Assert.Equal(facilityIds.OrderBy(id => id), facilityIds);
        Assert.True(stationOperationReads <= 1, $"Expected one shared stationOperations SDE read, got {stationOperationReads}.");
        Assert.True(batchedCostIndexReads <= 10,
            $"Expected at most five batched cost-index reads per concurrent request, got {batchedCostIndexReads}.");
        Assert.True(individualCostIndexReads <= 10,
            $"Expected at most five individual structure cost-index reads per concurrent request, got {individualCostIndexReads}.");
        request.Stop();

        var listedStation = Assert.IsType<PyObject>(facilities.Items.First(item =>
            FacilityId(Field(item, "facilityID")) < StructureId));
        var listedStructure = Assert.Single(facilities.Items.OfType<PyObject>(), item =>
            FacilityId(Field(item, "facilityID")) == StructureId);
        var stationId = FacilityId(Field(listedStation, "facilityID"));
        var directStation = await CallAsync(fixture, "GetFacility", new PyLong(stationId));
        var directStructure = await CallAsync(fixture, "GetFacility", new PyLong(StructureId));
        Assert.Equal(MarshalCodec.Encode(listedStation), MarshalCodec.Encode(directStation));
        Assert.Equal(MarshalCodec.Encode(listedStructure), MarshalCodec.Encode(directStructure));
    }

    [PgFact]
    public async Task Facility_manager_exposes_anchored_online_POS_assembly_arrays_and_corporate_hangars()
    {
        await using var fixture = await CreateAsync();
        const long towerId = 1_990_400_101;
        const long arrayId = 1_990_400_102;
        const int towerTypeId = 12235;
        const int assemblyArrayTypeId = 13780;
        var deployed = new Eve.Ships.PgDeployedStore(fixture.Rig.Source, fixture.Rig.SpaceSchema);
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await deployed.SaveAsync(connection, transaction, new Eve.Ships.DeployedRecord(
                towerId, "control_tower", checked((int)SolarSystemId), "Facility test tower", towerTypeId, 365,
                [1, 2, 3], 50_000, CorporationId, checked((int)CorporationId), 0, 0, long.MaxValue));
            await deployed.SaveAsync(connection, transaction, new Eve.Ships.DeployedRecord(
                arrayId, "starbase_module", checked((int)SolarSystemId), "Facility test assembly array", assemblyArrayTypeId, 397,
                [4, 5, 6], 100, CorporationId, checked((int)CorporationId), 0, 0, long.MaxValue,
                ControlTowerId: towerId));
            await deployed.SetTowerStateAsync(connection, transaction, towerId, "online");
            await deployed.SetTowerStateAsync(connection, transaction, arrayId, "online");
            await transaction.CommitAsync();
        }
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var update = new NpgsqlCommand(
            $"UPDATE {fixture.Rig.CorporationsSchema}.members SET roles_other = $2 WHERE character_id = $1", connection))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = fixture.CharacterId });
            update.Parameters.Add(new NpgsqlParameter { Value = (1L << 20) | (1L << 13) });
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        Exception? facilitiesProblem = null;
        var facilitiesRawResponse = await SendAsync(fixture, "facilityManager", "GetFacilities", [],
            (_, error) => facilitiesProblem = error);
        var facilitiesResponse = ResponseValue(facilitiesRawResponse);
        Assert.True(facilitiesResponse is PyList,
            $"GetFacilities returned {facilitiesResponse.GetType().Name}: {facilitiesResponse switch { PyInt value => value.Value.ToString(), PyLong value => value.Value.ToString(), _ => facilitiesResponse.ToString() }}; packet={MachoPacket.Decode(facilitiesRawResponse)?.TypeName}; dispatch={facilitiesProblem}");
        var facilities = (PyList)facilitiesResponse;
        var fromRegion = Assert.Single(facilities.Items,
            item => Field(item, "facilityID") == new PyLong(arrayId));
        Assert.Equal(new PyInt(assemblyArrayTypeId), Field(fromRegion, "typeID"));
        Assert.DoesNotContain(Assert.IsType<PyDict>(Assert.IsType<PyObject>(fromRegion).Args).Entries,
            entry => JsSemantics.StringValue(entry.Key) == "starbaseTowerID");
        Assert.Equal(PyBool.True, Field(fromRegion, "online"));
        Assert.Contains(Assert.IsType<PyDict>(Field(fromRegion, "activities")).Entries,
            entry => entry.Key == new PyInt(IndustryRules.Manufacturing));

        var byId = Assert.IsType<PyList>(await CallAsync(fixture, "GetFacilitiesByID", new PyList([new PyLong(arrayId)])));
        Assert.Equal(new PyLong(arrayId), Field(Assert.Single(byId.Items), "facilityID"));
        var bySet = Assert.IsType<PyList>(await CallAsync(fixture, "GetFacilitiesByID", PyValue.PythonSet([new PyLong(arrayId)])));
        Assert.Equal(byId, bySet);
        var direct = await CallAsync(fixture, "GetFacility", new PyLong(arrayId));
        Assert.DoesNotContain(Assert.IsType<PyDict>(Assert.IsType<PyObject>(direct).Args).Entries,
            entry => JsSemantics.StringValue(entry.Key) == "starbaseTowerID");

        var locations = Assert.IsType<PyList>(await CallAsync(
            fixture, "GetFacilityLocations", new PyLong(arrayId), new PyLong(CorporationId)));
        var hangar = Assert.Single(locations.Items,
            location => Field(location, "flagID") == new PyInt(IndustryRules.CorporationHangarFirstFlag));
        Assert.Equal(new PyLong(arrayId), Field(hangar, "itemID"));
        Assert.DoesNotContain(Assert.IsType<PyObjectEx>(hangar).Dict,
            entry => JsSemantics.StringValue(entry.Key) == "inventoryLocationID");
        Assert.Equal(PyBool.True, Field(hangar, "canView"));
        Assert.Equal(PyBool.True, Field(hangar, "canTake"));
    }

    [PgFact]
    public async Task Capital_POS_assembly_array_obeys_its_V24_system_security_limit()
    {
        await using var fixture = await CreateAsync();
        const long towerId = 1_990_400_121;
        const long arrayId = 1_990_400_122;
        const int towerTypeId = 12235;
        const int capitalArrayTypeId = 24656;
        var deployed = new Eve.Ships.PgDeployedStore(fixture.Rig.Source, fixture.Rig.SpaceSchema);
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await deployed.SaveAsync(connection, transaction, new Eve.Ships.DeployedRecord(
                towerId, "control_tower", checked((int)SolarSystemId), "Capital array test tower", towerTypeId, 365,
                [1, 2, 3], 50_000, CorporationId, checked((int)CorporationId), 0, 0, long.MaxValue));
            await deployed.SaveAsync(connection, transaction, new Eve.Ships.DeployedRecord(
                arrayId, "starbase_module", checked((int)SolarSystemId), "Capital array", capitalArrayTypeId, 397,
                [4, 5, 6], 100, CorporationId, checked((int)CorporationId), 0, 0, long.MaxValue,
                ControlTowerId: towerId));
            await deployed.SetTowerStateAsync(connection, transaction, towerId, "online");
            await deployed.SetTowerStateAsync(connection, transaction, arrayId, "online");
            await transaction.CommitAsync();
        }
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var update = new NpgsqlCommand(
            $"UPDATE {fixture.Rig.CorporationsSchema}.members SET roles_other = $2 WHERE character_id = $1", connection))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = fixture.CharacterId });
            update.Parameters.Add(new NpgsqlParameter { Value = (1L << 20) | (1L << 13) });
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        var facility = await CallAsync(fixture, "GetFacility", new PyLong(arrayId));
        Assert.Equal(new PyInt(capitalArrayTypeId), Field(facility, "typeID"));
        Assert.Equal(PyBool.False, Field(facility, "online"));
    }

    [PgFact]
    public async Task POS_assembly_facility_taxes_require_station_manager_and_persist_through_host_restart()
    {
        await using var fixture = await CreateAsync();
        const long towerId = 1_990_400_201;
        const long arrayId = 1_990_400_202;
        const int towerTypeId = 12235;
        const int assemblyArrayTypeId = 13780;
        var deployed = new Eve.Ships.PgDeployedStore(fixture.Rig.Source, fixture.Rig.SpaceSchema);
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await deployed.SaveAsync(connection, transaction, new Eve.Ships.DeployedRecord(
                towerId, "control_tower", checked((int)SolarSystemId), "Tax test tower", towerTypeId, 365,
                [1, 2, 3], 50_000, CorporationId, checked((int)CorporationId), 0, 0, long.MaxValue));
            await deployed.SaveAsync(connection, transaction, new Eve.Ships.DeployedRecord(
                arrayId, "starbase_module", checked((int)SolarSystemId), "Tax test assembly array", assemblyArrayTypeId, 397,
                [4, 5, 6], 100, CorporationId, checked((int)CorporationId), 0, 0, long.MaxValue,
                ControlTowerId: towerId));
            await deployed.SetTowerStateAsync(connection, transaction, towerId, "online");
            await deployed.SetTowerStateAsync(connection, transaction, arrayId, "online");
            await transaction.CommitAsync();
        }
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var update = new NpgsqlCommand(
            $"UPDATE {fixture.Rig.CorporationsSchema}.members SET roles_other = $2, roles = $3 WHERE character_id = $1", connection))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = fixture.CharacterId });
            update.Parameters.Add(new NpgsqlParameter { Value = (1L << 20) | (1L << 13) });
            update.Parameters.Add(new NpgsqlParameter { Value = Eve.Corporations.CorporationRoles.FactoryManager });
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        var taxValues = TaxValues(0.025);
        var refused = await SendAsync(fixture, "SetFacilityTaxes",
            new PyLong(arrayId), new PyLong(CorporationId), taxValues);
        Assert.Equal(MachoMessage.ErrorResponse, MachoPacket.Decode(refused)?.Type);
        Assert.DoesNotContain(fixture.Capture.Packets,
            packet => MachoPacket.Decode(packet)?.Type == MachoMessage.Notification);
        Assert.Equal(0L, await ScalarLongAsync(fixture.Rig.Source,
            $"SELECT count(*) FROM {fixture.Rig.IndustrySchema}.facility_taxes WHERE facility_id = {arrayId}"));

        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var update = new NpgsqlCommand(
            $"UPDATE {fixture.Rig.CorporationsSchema}.members SET roles = roles | $2 WHERE character_id = $1", connection))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = fixture.CharacterId });
            update.Parameters.Add(new NpgsqlParameter { Value = Eve.Corporations.CorporationRoles.StationManager });
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }
        fixture.Session.Set("corprole", new PyLong(
            Eve.Corporations.CorporationRoles.FactoryManager | Eve.Corporations.CorporationRoles.StationManager));

        Assert.IsType<PyNone>(await CallAsync(fixture, "SetFacilityTaxes",
            new PyLong(arrayId), new PyLong(CorporationId), taxValues));
        AssertFacilityUpdatedNotification(fixture.Capture, arrayId);
        var taxes = await CallAsync(fixture, "GetFacilityTaxes", new PyLong(arrayId), new PyLong(CorporationId));
        Assert.Equal(new PyReal(0.025), Field(taxes, "taxCorporation"));
        Assert.Equal(1L, await ScalarLongAsync(fixture.Rig.Source,
            $"SELECT count(*) FROM {fixture.Rig.IndustrySchema}.facility_taxes WHERE facility_id = {arrayId} AND owner_id = {CorporationId}"));

        await fixture.Rig.RestartAsync();
        var restarted = await RebindAsync(fixture);
        var persistedTaxes = await CallAsync(restarted, "GetFacilityTaxes", new PyLong(arrayId), new PyLong(CorporationId));
        Assert.Equal(new PyReal(0.025), Field(persistedTaxes, "taxCorporation"));
        var facility = await CallAsync(restarted, "GetFacility", new PyLong(arrayId));
        Assert.Equal(new PyReal(0.025), Field(facility, "tax"));
    }

    [PgFact]
    public async Task Registered_host_installs_and_pauses_a_POS_assembly_job_using_corporate_hangar_state()
    {
        await using var fixture = await CreateAsync();
        await fixture.Rig.FundAsync(CorporationId, 1_000_000m);
        const long towerId = 1_990_400_111;
        const long arrayId = 1_990_400_112;
        const int towerTypeId = 12235;
        const int assemblyArrayTypeId = 13780;
        var deployed = new Eve.Ships.PgDeployedStore(fixture.Rig.Source, fixture.Rig.SpaceSchema);
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await deployed.SaveAsync(connection, transaction, new Eve.Ships.DeployedRecord(
                towerId, "control_tower", checked((int)SolarSystemId), "Industry test tower", towerTypeId, 365,
                [1, 2, 3], 50_000, CorporationId, checked((int)CorporationId), 0, 0, long.MaxValue));
            await deployed.SaveAsync(connection, transaction, new Eve.Ships.DeployedRecord(
                arrayId, "starbase_module", checked((int)SolarSystemId), "Industry test assembly array", assemblyArrayTypeId, 397,
                [4, 5, 6], 100, CorporationId, checked((int)CorporationId), 0, 0, long.MaxValue,
                ControlTowerId: towerId));
            await deployed.SetTowerStateAsync(connection, transaction, towerId, "online");
            await deployed.SetTowerStateAsync(connection, transaction, arrayId, "online");
            await transaction.CommitAsync();
        }
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var update = new NpgsqlCommand(
            $"UPDATE {fixture.Rig.CorporationsSchema}.members SET roles_other = $2, roles = $3 WHERE character_id = $1", connection))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = fixture.CharacterId });
            update.Parameters.Add(new NpgsqlParameter { Value = (1L << 20) | (1L << 13) });
            update.Parameters.Add(new NpgsqlParameter
            {
                Value = Eve.Corporations.CorporationRoles.FactoryManager |
                    Eve.Corporations.CorporationRoles.WalletTakeRole(1000) | (1L << 50),
            });
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }
        fixture.Session.Set("corprole", new PyLong(
            Eve.Corporations.CorporationRoles.FactoryManager |
            Eve.Corporations.CorporationRoles.WalletTakeRole(1000) | (1L << 50)));

        var skills = new PgSkillStore(fixture.Rig.Source, fixture.Rig.SkillsSchema);
        var industrySkill = (await SkillCatalog.LoadAsync(new SdeReader(fixture.Rig.Source))).Get(3380);
        Assert.NotNull(industrySkill);
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await skills.GrantAsync(connection, transaction, fixture.CharacterId,
                [new CharacterSkill(industrySkill.TypeId, 1, SkillPoints.ForTraining(industrySkill.Rank, 1))]);
            await transaction.CommitAsync();
        }

        var inventory = new PgItemStore(fixture.Rig.Source, fixture.Rig.InventorySchema);
        long blueprintId;
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            blueprintId = await inventory.CreateAsync(connection, transaction, new NewItem(
                32859, CorporationId, arrayId, Eve.Inventory.ItemFlags.CorpSAG1,
                Singleton: true, BlueprintCopy: false));
            await inventory.CreateAsync(connection, transaction, new NewItem(
                34, CorporationId, arrayId, Eve.Inventory.ItemFlags.CorpSAG1, Quantity: 222));
            await inventory.CreateAsync(connection, transaction, new NewItem(
                35, CorporationId, arrayId, Eve.Inventory.ItemFlags.CorpSAG1, Quantity: 222));
            await transaction.CommitAsync();
        }

        await AssertBlueprintAtFacilityAsync(fixture, blueprintId, CorporationId, arrayId, arrayId);
        var request = Py.KeyVal(
            ("activityID", new PyInt(IndustryRules.Manufacturing)),
            ("blueprintID", new PyLong(blueprintId)),
            ("blueprintTypeID", new PyInt(32859)),
            ("facilityID", new PyLong(arrayId)),
            ("solarSystemID", new PyLong(SolarSystemId)),
            ("characterID", new PyLong(fixture.CharacterId)),
            ("corporationID", new PyLong(CorporationId)),
            ("runs", new PyInt(1)),
            ("tax", new PyReal(0)),
            ("time", new PyReal(0)),
            ("materials", new PyDict([
                new(new PyInt(34), new PyInt(222)),
                new(new PyInt(35), new PyInt(222)),
            ])),
            ("inputLocation", IndustryLocation(arrayId, assemblyArrayTypeId,
                CorporationId, Eve.Inventory.ItemFlags.CorpSAG1, SolarSystemId)),
            ("outputLocation", IndustryLocation(arrayId, assemblyArrayTypeId,
                CorporationId, Eve.Inventory.ItemFlags.CorpSAG1, SolarSystemId)),
            ("licensedRuns", new PyInt(0)),
            ("productTypeID", new PyInt(3297)),
            ("account", Py.Tuple(new PyLong(CorporationId), new PyInt(1000))));

        Exception? dispatchException = null;
        var response = await SendAsync(fixture, "industryManager", "InstallJob", [request],
            (_, error) => dispatchException = error);
        var packet = MachoPacket.Decode(response);
        var installError = packet?.Type == MachoMessage.ErrorResponse
            ? new Eve.Services.MachoError(MachoErrorType.WrappedException,
                Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(
                    Assert.IsType<PyTuple>(packet.Payload).Items[2]).Items[0]).Decoded!).UserErrorMessage
            : "";
        Assert.True(packet?.Type == MachoMessage.CallRsp,
            $"InstallJob returned {packet?.TypeName} ({installError}); dispatch={dispatchException}");
        var jobId = Assert.IsType<PyInt>(ResponseValue(response)).Value;
        await fixture.Rig.Events.PumpAsync();
        AssertIndustryJobNotification(fixture.Capture, jobId, CorporationId,
            fixture.CharacterId, blueprintId, 1);
        Assert.Equal(1L, await ScalarLongAsync(fixture.Rig.Source,
            $"SELECT count(*) FROM {fixture.Rig.IndustrySchema}.jobs WHERE job_id = {jobId} AND status = 1"));
        Assert.Equal(towerId, await ScalarLongAsync(fixture.Rig.Source,
            $"SELECT (activity_snapshot->>'starbaseTowerID')::bigint FROM {fixture.Rig.IndustrySchema}.jobs WHERE job_id = {jobId}"));
        var afterInstall = await inventory.InContainerAsync(arrayId);
        Assert.DoesNotContain(afterInstall, item => item.TypeId is 34 or 35);

        await deployed.SetTowerStateAsync(towerId, "offline");
        var paused = await CallAsync(fixture, "industryManager", "GetJob", new PyLong(jobId));
        Assert.Equal(new PyInt(2), Field(paused, "status"));
        Assert.DoesNotContain(Assert.IsType<PyDict>(Assert.IsType<PyObject>(paused).Args).Entries,
            entry => JsSemantics.StringValue(entry.Key) == "starbaseTowerID");

        await deployed.SetTowerStateAsync(towerId, "online");
        await using (var makeReady = fixture.Rig.Source.CreateCommand(
            $"UPDATE {fixture.Rig.IndustrySchema}.jobs SET end_date_filetime = 0 WHERE job_id = $1"))
        {
            makeReady.Parameters.Add(new NpgsqlParameter { Value = jobId });
            Assert.Equal(1, await makeReady.ExecuteNonQueryAsync());
        }
        Assert.IsType<PyNone>(await CallAsync(fixture, "industryManager", "CompleteJob",
            new PyLong(jobId), new PyLong(SolarSystemId)));
        await fixture.Rig.Events.PumpAsync();
        AssertIndustryJobNotification(fixture.Capture, jobId, CorporationId,
            fixture.CharacterId, blueprintId, 101);
        Assert.Single(await inventory.InContainerAsync(arrayId), item => item.TypeId == 3297);
        Assert.False((await inventory.GetAsync(blueprintId))!.BlueprintLocked);
        Assert.Equal(101L, await ScalarLongAsync(fixture.Rig.Source,
            $"SELECT status FROM {fixture.Rig.IndustrySchema}.jobs WHERE job_id = {jobId}"));
    }

    [PgFact]
    public async Task Npc_station_material_monitor_accepts_the_hangar_location_and_pushes_gm_grants()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var characterId = await rig.CreateCharacterAsync();
        var sde = new SdeReader(rig.Source);
        var legacyTimeOperations = (await sde.ReadAsync("stationOperations"))
            .Where(row => new[] { "manufacturingFactor", "researchFactor" }.Any(field =>
                row.Doc.TryGetProperty(field, out var factor) && factor.TryGetDouble(out var value) && value > 0 && value != 1d))
            .Select(row => row.Key).ToHashSet();
        var catalog = await Eve.Universe.StationCatalog.LoadAsync(sde);
        var station = catalog.All.First(station => legacyTimeOperations.Contains(station.OperationId) &&
            catalog.ServicesOf(station.Id).Contains(14) && catalog.ServicesOf(station.Id).Contains(15));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var relocate = new NpgsqlCommand(
            $"UPDATE {rig.CharactersSchema}.characters SET station_id = $1 WHERE id = $2", connection))
        {
            relocate.Parameters.Add(new NpgsqlParameter { Value = station.Id });
            relocate.Parameters.Add(new NpgsqlParameter { Value = characterId });
            Assert.Equal(1, await relocate.ExecuteNonQueryAsync());
        }

        var capture = new Capture();
        var session = Session(capture, characterId, role: 0);
        session.Set("stationid", new PyLong(station.Id));
        session.Set("solarsystemid2", new PyInt(station.SolarSystemId));
        session.Set("regionid", new PyInt(station.RegionId));
        rig.Sessions.Enter(characterId, session);
        var fixture = new Fixture(rig, characterId, capture, session, ownsRig: false);

        var facility = await CallAsync(fixture, "GetFacility", new PyLong(station.Id));
        Assert.Equal(new PyReal(0.0025), Field(facility, "tax"));
        var listedFacilities = Assert.IsType<PyList>(await CallAsync(fixture, "GetFacilities"));
        var listedStation = Assert.Single(listedFacilities.Items,
            item => Field(item, "facilityID") == new PyLong(station.Id));
        Assert.Equal(new PyReal(0.0025), Field(listedStation, "tax"));
        var facilityTaxes = await CallAsync(fixture, "GetFacilityTaxes", new PyLong(station.Id));
        Assert.Equal(new PyReal(0.0025), Field(facilityTaxes, "taxCorporation"));
        AssertClientCanReadSystemModifiers(facility);
        var activities = Assert.IsType<PyDict>(Field(facility, "activities"));
        foreach (var activityId in new[] { IndustryRules.Manufacturing, IndustryRules.ResearchMaterial, IndustryRules.Copying })
        {
            var activity = Assert.Single(activities.Entries, entry => entry.Key == new PyInt(activityId)).Value;
            var columns = Assert.IsType<PyTuple>(activity).Items;
            Assert.Equal(6, columns.Count);
            Assert.Empty(Assert.IsType<PyList>(columns[0]).Items);
            var costIndex = Assert.Single(Assert.IsType<PyList>(columns[2]).Items);
            Assert.Equal(new PyInt(4), Assert.IsType<PyTuple>(costIndex).Items[4]);
        }

        session.Set("accountRole", new PyLong(GameMasterRoles.Gmh));
        await CallAsync(fixture, "slash", "SlashCmd", new PyStr($"/giveitem {BlueprintTypeId}"));
        await CallAsync(fixture, "slash", "SlashCmd", new PyStr("/giveitem 38 3"));
        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        var blueprint = Assert.Single(await inventory.InLocationAsync(station.Id, characterId), item => item.TypeId == BlueprintTypeId);
        var locations = Assert.IsType<PyList>(await CallAsync(fixture, "GetFacilityLocations",
            new PyLong(station.Id), new PyLong(characterId)));
        var hangar = Assert.Single(locations.Items);
        Assert.Equal(new PyLong(station.Id), Field(hangar, "itemID"));
        Assert.Equal(new PyInt(ItemFlags.Hangar), Field(hangar, "flagID"));
        Assert.Equal(PyBool.True, Field(hangar, "canTake"));

        var connected = Assert.IsType<PyTuple>(await CallAsync(fixture, "industryMonitor", "ConnectJob", Py.Dict(
            ("blueprintID", new PyLong(blueprint.Id)), ("blueprintTypeID", new PyInt(BlueprintTypeId)),
            ("activityID", new PyInt(IndustryRules.Manufacturing)), ("facilityID", new PyLong(station.Id)),
            ("inputLocation", hangar))));
        Assert.Equal(new KeyValuePair<PyValue, PyValue>(new PyInt(38), new PyInt(3)), Assert.Single(Assert.IsType<PyDict>(connected.Items[1]).Entries));

        await CallAsync(fixture, "slash", "SlashCmd", new PyStr("/giveitem 38 2"));
        var notice = Assert.Single(capture.Packets,
            packet => MachoPacket.Decode(packet) is { Type: MachoMessage.Notification, Dest.BroadcastId: "OnIndustryMaterials" });
        var payload = Assert.IsType<PyTuple>(MachoPacket.Decode(notice)!.Payload);
        var call = Assert.IsType<PyTuple>(Assert.Single(payload.Items));
        var inner = Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(call.Items[1]).Value));
        var noticeArgs = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(inner.Items[1]).Items[1]).Items;
        Assert.Equal(connected.Items[0], noticeArgs[0]);
        Assert.Equal(new KeyValuePair<PyValue, PyValue>(new PyInt(38), new PyInt(5)), Assert.Single(Assert.IsType<PyDict>(noticeArgs[1]).Entries));
    }

    [PgFact]
    public async Task Facility_locations_include_the_personal_hangar_at_an_upwell_structure()
    {
        await using var fixture = await CreateAsync();

        var locations = Assert.IsType<PyList>(await CallAsync(
            fixture, "GetFacilityLocations", new PyLong(StructureId), new PyLong(fixture.CharacterId)));
        var location = Assert.Single(Assert.IsType<PyList>(MarshalCodec.Decode(MarshalCodec.Encode(locations))).Items);

        Assert.DoesNotContain(LocationState(location).Entries,
            entry => JsSemantics.StringValue(entry.Key) == "inventoryLocationID");
        Assert.Equal(new PyLong(StructureId), Field(location, "itemID"));
        Assert.Equal(new PyInt((int)StructureTypeId), Field(location, "typeID"));
        Assert.Equal(new PyLong(fixture.CharacterId), Field(location, "ownerID"));
        Assert.Equal(new PyInt(4), Field(location, "flagID"));
        Assert.Equal(new PyInt((int)SolarSystemId), Field(location, "solarSystemID"));
        Assert.Equal(PyBool.True, Field(location, "canView"));
        Assert.Equal(PyBool.True, Field(location, "canTake"));
    }

    [PgFact]
    public async Task Corporation_station_facility_locations_separate_the_client_office_id_from_its_inventory_folder()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var characterId = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(characterId);
        await rig.AddCorporationOfficeAsync(CorporationId);
        var office = Assert.Single(await new Eve.Corporations.CorporationOfficeStore(
            rig.Source, rig.CorporationsSchema).ForCorporationAsync(CorporationId));
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var update = new NpgsqlCommand(
            $"UPDATE {rig.CorporationsSchema}.members SET roles = $2 WHERE character_id = $1", connection))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = characterId });
            update.Parameters.Add(new NpgsqlParameter { Value = Eve.Corporations.CorporationRoles.Director });
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        var capture = new Capture();
        var session = Session(capture, characterId, Eve.Corporations.CorporationRoles.Director);
        session.Set("regionid", new PyLong(RegionId));
        session.Set("solarsystemid2", new PyLong(SolarSystemId));
        session.Set("stationid", new PyLong(rig.Station));
        rig.Sessions.Enter(characterId, session);
        var fixture = new Fixture(rig, characterId, capture, session, ownsRig: false);

        var locations = Assert.IsType<PyList>(await CallAsync(fixture,
            "GetFacilityLocations", new PyLong(rig.Station), new PyLong(CorporationId)));
        var hangar = Assert.Single(locations.Items,
            location => Field(location, "flagID") == new PyInt(Eve.Services.Core.IndustryRules.CorporationHangarFirstFlag));

        Assert.Equal(new PyLong(office.OfficeId), Field(hangar, "itemID"));
        Assert.Equal(new PyInt(27), Field(hangar, "typeID"));
        Assert.DoesNotContain(LocationState(hangar).Entries,
            entry => JsSemantics.StringValue(entry.Key) == "inventoryLocationID");
        Assert.Equal(new PyLong(CorporationId), Field(hangar, "ownerID"));
        Assert.Equal(PyBool.True, Field(hangar, "canView"));
        Assert.Equal(PyBool.True, Field(hangar, "canTake"));

        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        await using var blueprintConnection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await blueprintConnection.BeginTransactionAsync();
        var blueprintId = await inventory.CreateAsync(blueprintConnection, transaction, new NewItem(BlueprintTypeId,
            CorporationId, office.OfficeFolderId, ItemFlags.CorpSAG1, Singleton: true));
        await transaction.CommitAsync();
        await AssertBlueprintAtFacilityAsync(fixture, blueprintId, CorporationId, rig.Station, office.OfficeId);
        var blueprintData = await CallAsync(fixture, "blueprintManager", "GetBlueprintData", new PyLong(blueprintId));
        Assert.Equal(InventoryWire.Id(office.OfficeId), Field(blueprintData, "locationID"));
        Assert.Equal(new PyInt(27), Field(blueprintData, "locationTypeID"));

        var listing = Assert.IsType<PyTuple>(await CallAsync(fixture, "blueprintManager", "GetBlueprintDataByOwner",
            new PyLong(CorporationId), new PyLong(rig.Station)));
        var listedBlueprint = Assert.Single(Assert.IsType<PyList>(listing.Items[0]).Items,
            item => Field(item, "itemID") == InventoryWire.Id(blueprintId));
        Assert.Equal(InventoryWire.Id(office.OfficeId), Field(listedBlueprint, "locationID"));
        Assert.Equal(new PyInt(27), Field(listedBlueprint, "locationTypeID"));
    }

    [PgFact]
    public async Task Corporation_copying_accepts_a_visible_blueprint_location_without_take_access_when_no_materials_are_used()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        // Only the explicit pumps may dispatch notices into the packet capture.
        await rig.Scheduler.StopAsync();
        await rig.Events.StopAsync();
        var characterId = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(characterId);
        var stations = await Eve.Universe.StationCatalog.LoadAsync(new Eve.Sde.SdeReader(rig.Source));
        var scienceStation = stations.All
            .Where(station => stations.ServicesOf(station.Id).Contains(15))
            .OrderBy(station => station.Id).First();
        var officeFolderId = await rig.AddCorporationOfficeAsync(CorporationId, scienceStation.Id);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetStationAsync(connection, transaction, characterId, scienceStation.Id);
            await rig.Characters.SetLocationAsync(connection, transaction, characterId, scienceStation.SolarSystemId,
                scienceStation.ConstellationId, scienceStation.RegionId);
            await transaction.CommitAsync();
        }
        var office = Assert.Single(await new Eve.Corporations.CorporationOfficeStore(
            rig.Source, rig.CorporationsSchema).ForCorporationAsync(CorporationId));
        const long roles = Eve.Corporations.CorporationRoles.FactoryManager | (1L << 51) | (1L << 27);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var update = new NpgsqlCommand(
            $"UPDATE {rig.CorporationsSchema}.members SET roles = $2, roles_hq = 0 WHERE character_id = $1", connection))
        {
            update.Parameters.Add(new NpgsqlParameter { Value = characterId });
            update.Parameters.Add(new NpgsqlParameter { Value = roles });
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }
        await rig.FundAsync(characterId, 1_000_000m);

        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        long blueprintId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            blueprintId = await inventory.CreateAsync(connection, transaction,
                new NewItem(BlueprintTypeId, CorporationId, officeFolderId,
                    Eve.Inventory.ItemFlags.CorpSAG1, Singleton: true, BlueprintCopy: false,
                    MaterialEfficiency: 4, TimeEfficiency: 6));
            await transaction.CommitAsync();
        }

        var capture = new Capture();
        var session = Session(capture, characterId, roles);
        session.Set("regionid", new PyLong(scienceStation.RegionId));
        session.Set("solarsystemid2", new PyLong(scienceStation.SolarSystemId));
        session.Set("stationid", new PyLong(scienceStation.Id));
        session.Set("corpAccountKey", new PyInt(1000));
        rig.Sessions.Enter(characterId, session);
        var fixture = new Fixture(rig, characterId, capture, session, ownsRig: false);

        var facility = await CallAsync(fixture, "GetFacility", new PyLong(scienceStation.Id));
        AssertClientCanReadSystemModifiers(facility);
        Assert.Contains(Assert.IsType<PyDict>(Field(facility, "activities")).Entries,
            entry => entry.Key == new PyInt(IndustryRules.Copying));
        var locations = Assert.IsType<PyList>(await CallAsync(fixture,
            "GetFacilityLocations", new PyLong(scienceStation.Id), new PyLong(CorporationId)));
        var inputLocation = Assert.Single(locations.Items,
            location => Field(location, "flagID") == new PyInt(Eve.Inventory.ItemFlags.CorpSAG1));
        Assert.Equal(new PyLong(office.OfficeId), Field(inputLocation, "itemID"));
        Assert.DoesNotContain(LocationState(inputLocation).Entries,
            entry => JsSemantics.StringValue(entry.Key) == "inventoryLocationID");
        Assert.Equal(PyBool.True, Field(inputLocation, "canView"));
        Assert.Equal(PyBool.False, Field(inputLocation, "canTake"));

        var request = Py.KeyVal(
            ("activityID", new PyInt(IndustryRules.Copying)),
            ("blueprintID", new PyLong(blueprintId)),
            ("blueprintTypeID", new PyInt(BlueprintTypeId)),
            ("facilityID", new PyLong(scienceStation.Id)),
            ("solarSystemID", new PyLong(scienceStation.SolarSystemId)),
            ("characterID", new PyLong(characterId)),
            ("corporationID", new PyLong(CorporationId)),
            ("runs", new PyInt(1)),
            ("tax", new PyReal(0)),
            ("time", new PyReal(0)),
            ("materials", new PyDict([])),
            ("inputLocation", IndustryLocation(office.OfficeId, 27, CorporationId,
                Eve.Inventory.ItemFlags.CorpSAG1, scienceStation.SolarSystemId, canTake: false)),
            ("outputLocation", IndustryLocation(scienceStation.Id, scienceStation.TypeId, CorporationId,
                Eve.Services.Core.IndustryRules.CorporationDeliveriesFlag, scienceStation.SolarSystemId)),
            ("licensedRuns", new PyInt(10)),
            ("productTypeID", PyNone.Instance),
            ("account", Py.Tuple(new PyLong(characterId), new PyInt(1000))));

        var installResponse = await SendAsync(fixture, "industryManager", "InstallJob", [request]);
        var installPacket = MachoPacket.Decode(installResponse);
        var installError = installPacket?.Type == MachoMessage.ErrorResponse
            ? new Eve.Services.MachoError(MachoErrorType.WrappedException,
                Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(
                    Assert.IsType<PyTuple>(installPacket.Payload).Items[2]).Items[0]).Decoded!).UserErrorMessage
            : "";
        Assert.True(installPacket?.Type == MachoMessage.CallRsp,
            $"InstallJob returned {installPacket?.TypeName} ({installError}).");
        var installedId = ResponseValue(installResponse) switch
        {
            PyInt integer => integer.Value,
            PyLong integer => integer.Value,
            _ => throw new Xunit.Sdk.XunitException("InstallJob must return a job ID."),
        };
        await rig.Events.PumpAsync();
        AssertIndustryJobNotification(capture, installedId, CorporationId, characterId, blueprintId, 1);
        Assert.Equal(characterId, await ScalarLongAsync(rig.Source,
            $"SELECT payment_owner_id FROM {rig.IndustrySchema}.jobs WHERE job_id = {installedId}"));
        var installedJob = await CallAsync(fixture, "industryManager", "GetJob", new PyLong(installedId));
        Assert.Equal(new PyInt(checked((int)office.OfficeId)), Field(installedJob, "blueprintLocationID"));
        Assert.True((await inventory.GetAsync(blueprintId))!.BlueprintLocked);
        Assert.Equal(1L, await ScalarLongAsync(rig.Source,
            $"SELECT count(*) FROM {rig.IndustrySchema}.jobs WHERE job_id = {installedId} AND status = 1"));

        await using (var makeReady = rig.Source.CreateCommand(
            $"UPDATE {rig.IndustrySchema}.jobs SET end_date_filetime = 0 WHERE job_id = $1"))
        {
            makeReady.Parameters.Add(new Npgsql.NpgsqlParameter { Value = installedId });
            Assert.Equal(1, await makeReady.ExecuteNonQueryAsync());
        }
        Assert.IsType<PyNone>(await CallAsync(fixture, "industryManager", "CompleteJob",
            new PyLong(installedId), new PyLong(scienceStation.SolarSystemId)));

        await rig.Events.PumpAsync();
        AssertIndustryJobNotification(capture, installedId, CorporationId, characterId, blueprintId, 101);
        Assert.False((await inventory.GetAsync(blueprintId))!.BlueprintLocked);
        Assert.Equal(office.OfficeFolderId, (await inventory.GetAsync(blueprintId))!.LocationId);
        Assert.Equal(Eve.Inventory.ItemFlags.CorpSAG1, (await inventory.GetAsync(blueprintId))!.Flag);
        var output = Assert.Single(await inventory.InContainerAsync(scienceStation.Id),
            item => item.TypeId == BlueprintTypeId && item.BlueprintCopy);
        Assert.Equal(CorporationId, output.OwnerId);
        Assert.Equal(scienceStation.Id, output.LocationId);
        Assert.Equal(Eve.Services.Core.IndustryRules.CorporationDeliveriesFlag, output.Flag);
        Assert.Equal(101L, await ScalarLongAsync(rig.Source,
            $"SELECT status FROM {rig.IndustrySchema}.jobs WHERE job_id = {installedId}"));
    }

    [PgFact]
    public Task Registered_station_industry_installs_from_the_canonical_hangar_location() =>
        RunCorporationStationIndustryInstallAsync(useLegacyFolder: false);

    [PgFact]
    public Task Registered_station_industry_reads_legacy_items_from_the_office_folder() =>
        RunCorporationStationIndustryInstallAsync(useLegacyFolder: true);

    [PgFact]
    public async Task Registered_station_industry_ignores_personal_and_foreign_corporation_materials()
    {
        var setup = await CreateCorporationStationIndustryFixtureAsync();
        await using var rig = setup.Rig;
        const long otherCorporationId = CorporationId + 100;
        long blueprintId;
        long personalMaterialId;
        long foreignMaterialId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            blueprintId = await setup.Inventory.CreateAsync(connection, transaction,
                new NewItem(32859, CorporationId, setup.Office.HangarLocationId, ItemFlags.CorpSAG1,
                    Singleton: true, BlueprintCopy: false));
            personalMaterialId = await setup.Inventory.CreateAsync(connection, transaction,
                new NewItem(34, setup.CharacterId, setup.StationId, ItemFlags.Hangar, Quantity: 222));
            foreignMaterialId = await setup.Inventory.CreateAsync(connection, transaction,
                new NewItem(35, otherCorporationId, setup.StationId, ItemFlags.CorpSAG1, Quantity: 222));
            await transaction.CommitAsync();
        }

        var locations = Assert.IsType<PyList>(await CallAsync(setup.Fixture,
            "GetFacilityLocations", new PyLong(setup.StationId), new PyLong(CorporationId)));
        var hangar = Assert.Single(locations.Items,
            location => Field(location, "flagID") == new PyInt(ItemFlags.CorpSAG1));
        var connected = Assert.IsType<PyTuple>(await CallAsync(setup.Fixture, "industryMonitor", "ConnectJob", Py.Dict(
            ("blueprintID", new PyLong(blueprintId)), ("blueprintTypeID", new PyInt(32859)),
            ("activityID", new PyInt(IndustryRules.Manufacturing)), ("facilityID", new PyLong(setup.StationId)),
            ("inputLocation", hangar))));
        Assert.Empty(Assert.IsType<PyDict>(connected.Items[1]).Entries);

        var request = CorporationStationIndustryInstallRequest(setup, blueprintId, hangar);
        var response = await SendAsync(setup.Fixture, "industryManager", "InstallJob", [request]);
        Assert.Equal(MachoMessage.ErrorResponse, MachoPacket.Decode(response)?.Type);
        Assert.False((await setup.Inventory.GetAsync(blueprintId))!.BlueprintLocked);
        Assert.Equal((setup.CharacterId, setup.StationId, ItemFlags.Hangar, 222L),
            ((await setup.Inventory.GetAsync(personalMaterialId))!.OwnerId,
                (await setup.Inventory.GetAsync(personalMaterialId))!.LocationId,
                (await setup.Inventory.GetAsync(personalMaterialId))!.Flag,
                (await setup.Inventory.GetAsync(personalMaterialId))!.Quantity));
        Assert.Equal((otherCorporationId, setup.StationId, ItemFlags.CorpSAG1, 222L),
            ((await setup.Inventory.GetAsync(foreignMaterialId))!.OwnerId,
                (await setup.Inventory.GetAsync(foreignMaterialId))!.LocationId,
                (await setup.Inventory.GetAsync(foreignMaterialId))!.Flag,
                (await setup.Inventory.GetAsync(foreignMaterialId))!.Quantity));
        Assert.Equal(0L, await ScalarLongAsync(rig.Source,
            $"SELECT count(*) FROM {rig.IndustrySchema}.jobs WHERE blueprint_item_id = {blueprintId}"));
    }

    private static async Task RunCorporationStationIndustryInstallAsync(bool useLegacyFolder)
    {
        var setup = await CreateCorporationStationIndustryFixtureAsync();
        await using var rig = setup.Rig;
        var inputLocationId = useLegacyFolder ? setup.Office.OfficeFolderId : setup.Office.HangarLocationId;
        long blueprintId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            blueprintId = await setup.Inventory.CreateAsync(connection, transaction,
                new NewItem(32859, CorporationId, inputLocationId, ItemFlags.CorpSAG1,
                    Singleton: true, BlueprintCopy: false));
            await setup.Inventory.CreateAsync(connection, transaction,
                new NewItem(34, CorporationId, inputLocationId, ItemFlags.CorpSAG1, Quantity: 222));
            await setup.Inventory.CreateAsync(connection, transaction,
                new NewItem(35, CorporationId, inputLocationId, ItemFlags.CorpSAG1, Quantity: 222));
            await transaction.CommitAsync();
        }

        var locations = Assert.IsType<PyList>(await CallAsync(setup.Fixture,
            "GetFacilityLocations", new PyLong(setup.StationId), new PyLong(CorporationId)));
        var hangar = Assert.Single(locations.Items,
            location => Field(location, "flagID") == new PyInt(ItemFlags.CorpSAG1));
        Assert.Equal(new PyLong(setup.Office.OfficeId), Field(hangar, "itemID"));
        Assert.DoesNotContain(LocationState(hangar).Entries,
            entry => JsSemantics.StringValue(entry.Key) == "inventoryLocationID");

        var connected = Assert.IsType<PyTuple>(await CallAsync(setup.Fixture, "industryMonitor", "ConnectJob", Py.Dict(
            ("blueprintID", new PyLong(blueprintId)), ("blueprintTypeID", new PyInt(32859)),
            ("activityID", new PyInt(IndustryRules.Manufacturing)), ("facilityID", new PyLong(setup.StationId)),
            ("inputLocation", hangar))));
        var available = Assert.IsType<PyDict>(connected.Items[1]);
        Assert.Equal(2, available.Entries.Count);
        Assert.Equal(new PyInt(222), available.Entries.Single(entry => entry.Key == new PyInt(34)).Value);
        Assert.Equal(new PyInt(222), available.Entries.Single(entry => entry.Key == new PyInt(35)).Value);

        var response = await SendAsync(setup.Fixture, "industryManager", "InstallJob",
            [CorporationStationIndustryInstallRequest(setup, blueprintId, hangar)]);
        var packet = MachoPacket.Decode(response);
        var installError = packet?.Type == MachoMessage.ErrorResponse
            ? new Eve.Services.MachoError(MachoErrorType.WrappedException,
                Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(
                    Assert.IsType<PyTuple>(packet.Payload).Items[2]).Items[0]).Decoded!).UserErrorMessage
            : "";
        Assert.True(packet?.Type == MachoMessage.CallRsp, $"InstallJob returned {packet?.TypeName} ({installError}).");
        var jobId = ResponseValue(response) switch
        {
            PyInt integer => integer.Value,
            PyLong integer => integer.Value,
            _ => throw new Xunit.Sdk.XunitException("InstallJob must return a job ID."),
        };
        await rig.Events.PumpAsync();
        AssertIndustryJobNotification(setup.Fixture.Capture, jobId, CorporationId,
            setup.CharacterId, blueprintId, 1);
        Assert.DoesNotContain(await setup.Inventory.InLocationAsync(inputLocationId, CorporationId, default),
            item => item.TypeId is 34 or 35);

        await using (var makeReady = rig.Source.CreateCommand(
            $"UPDATE {rig.IndustrySchema}.jobs SET end_date_filetime = 0 WHERE job_id = $1"))
        {
            makeReady.Parameters.Add(new NpgsqlParameter { Value = jobId });
            Assert.Equal(1, await makeReady.ExecuteNonQueryAsync());
        }
        Assert.IsType<PyNone>(await CallAsync(setup.Fixture, "industryManager", "CompleteJob",
            new PyLong(jobId), new PyLong(setup.SolarSystemId)));
        await rig.Events.PumpAsync();
        AssertIndustryJobNotification(setup.Fixture.Capture, jobId, CorporationId,
            setup.CharacterId, blueprintId, 101);

        var product = Assert.Single(await setup.Inventory.InLocationAsync(
            setup.Office.HangarLocationId, CorporationId, default), item => item.TypeId == 3297);
        Assert.Equal((CorporationId, setup.Office.HangarLocationId, ItemFlags.CorpSAG1),
            (product.OwnerId, product.LocationId, product.Flag));
        Assert.False((await setup.Inventory.GetAsync(blueprintId))!.BlueprintLocked);
    }

    private static PyValue CorporationStationIndustryInstallRequest(
        StationIndustryFixture setup, long blueprintId, PyValue hangar) => Py.KeyVal(
        ("activityID", new PyInt(IndustryRules.Manufacturing)),
        ("blueprintID", new PyLong(blueprintId)),
        ("blueprintTypeID", new PyInt(32859)),
        ("facilityID", new PyLong(setup.StationId)),
        ("solarSystemID", new PyLong(setup.SolarSystemId)),
        ("characterID", new PyLong(setup.CharacterId)),
        ("corporationID", new PyLong(CorporationId)),
        ("runs", new PyInt(1)),
        ("tax", new PyReal(0)),
        ("time", new PyReal(0)),
        ("materials", new PyDict([
            new(new PyInt(34), new PyInt(222)),
            new(new PyInt(35), new PyInt(222)),
        ])),
        ("inputLocation", hangar),
        ("outputLocation", IndustryLocation(setup.Office.OfficeId, 27, CorporationId,
            ItemFlags.CorpSAG1, setup.SolarSystemId)),
        ("licensedRuns", new PyInt(0)),
        ("productTypeID", new PyInt(3297)),
        ("account", Py.Tuple(new PyLong(CorporationId), new PyInt(1000))));

    private static async Task<StationIndustryFixture> CreateCorporationStationIndustryFixtureAsync()
    {
        var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        try
        {
            await rig.Scheduler.StopAsync();
            await rig.Events.StopAsync();
            var characterId = await rig.CreateCharacterAsync();
            await rig.AddCorporationMemberAsync(characterId);
            var sde = new SdeReader(rig.Source);
            var stations = await Eve.Universe.StationCatalog.LoadAsync(sde);
            var station = stations.All
                .Where(candidate => stations.ServicesOf(candidate.Id).Contains(14))
                .OrderBy(candidate => candidate.Id)
                .First();
            await rig.AddCorporationOfficeAsync(CorporationId, station.Id);
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await rig.Characters.SetStationAsync(connection, transaction, characterId, station.Id);
                await rig.Characters.SetLocationAsync(connection, transaction, characterId, station.SolarSystemId,
                    station.ConstellationId, station.RegionId);
                await using var update = new NpgsqlCommand(
                    $"UPDATE {rig.CorporationsSchema}.members SET roles = $2 WHERE character_id = $1", connection, transaction);
                update.Parameters.Add(new NpgsqlParameter { Value = characterId });
                update.Parameters.Add(new NpgsqlParameter { Value = Eve.Corporations.CorporationRoles.Director });
                Assert.Equal(1, await update.ExecuteNonQueryAsync());
                await transaction.CommitAsync();
            }
            await rig.FundAsync(CorporationId, 1_000_000m);
            var industrySkill = (await SkillCatalog.LoadAsync(sde)).Get(3380);
            Assert.NotNull(industrySkill);
            var skills = new PgSkillStore(rig.Source, rig.SkillsSchema);
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await skills.GrantAsync(connection, transaction, characterId,
                    [new CharacterSkill(industrySkill.TypeId, 1, SkillPoints.ForTraining(industrySkill.Rank, 1))]);
                await transaction.CommitAsync();
            }

            var capture = new Capture();
            var session = Session(capture, characterId, Eve.Corporations.CorporationRoles.Director);
            session.Set("regionid", new PyLong(station.RegionId));
            session.Set("solarsystemid2", new PyLong(station.SolarSystemId));
            session.Set("stationid", new PyLong(station.Id));
            session.Set("corpAccountKey", new PyInt(1000));
            rig.Sessions.Enter(characterId, session);
            var fixture = new Fixture(rig, characterId, capture, session, ownsRig: false);
            var office = Assert.Single(await new Eve.Corporations.CorporationOfficeStore(
                rig.Source, rig.CorporationsSchema).ForCorporationAsync(CorporationId));
            return new StationIndustryFixture(rig, fixture, characterId, station.Id,
                station.SolarSystemId, office, new PgItemStore(rig.Source, rig.InventorySchema));
        }
        catch
        {
            await rig.DisposeAsync();
            throw;
        }
    }

    private static void AssertClientCanReadSystemModifiers(PyValue facility)
    {
        var activities = Assert.IsType<PyDict>(Field(facility, "activities"));
        var modifiers = Assert.IsType<PyDict>(Field(facility, "globalModifiers"));
        var system = Assert.IsType<PyDict>(Assert.Single(modifiers.Entries,
            entry => JsSemantics.StringValue(entry.Key) == "system").Value);
        Assert.NotEmpty(activities.Entries);
        foreach (var activity in activities.Entries)
            Assert.Equal(Py.Number(1), Assert.Single(system.Entries, entry => entry.Key == activity.Key).Value);
    }

    [PgFact]
    public async Task Blueprint_manager_exposes_packaged_relics_with_one_invention_run_each()
    {
        await using var fixture = await CreateAsync();
        var inventory = new PgItemStore(fixture.Rig.Source, fixture.Rig.InventorySchema);
        long relic;
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            relic = await inventory.CreateAsync(connection, transaction,
                new NewItem(30187, fixture.CharacterId, fixture.Rig.Station, ItemFlags.Hangar, Quantity: 3));
            await transaction.CommitAsync();
        }

        var single = await CallAsync(fixture, "blueprintManager", "GetBlueprintData", new PyLong(relic));
        Assert.Equal(new PyInt(3), Field(single, "runs"));
        Assert.Equal(new PyInt(3), Field(single, "quantity"));
        Assert.Equal(PyBool.False, Field(single, "original"));
        await AssertBlueprintAtFacilityAsync(fixture, relic, fixture.CharacterId, fixture.Rig.Station, fixture.Rig.Station);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Industry_delivery_uses_the_authorized_container_or_its_hangar_after_repackaging(bool repackage, bool full)
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        await rig.AddStructureAsync(StructureId, FactoryServiceId);
        await rig.Scheduler.StopAsync();
        await rig.Events.StopAsync();
        var characterId = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(characterId);
        await SetFactoryManagerRoleAsync(rig, characterId);
        await AddCorporationAffiliationAsync(rig, characterId);
        await rig.FundAsync(characterId, 1_000_000m);

        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        long containerId;
        long blueprintId;
        long materialId;
        var inputId = StructureId;
        var inputFlag = 4;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            containerId = await inventory.CreateAsync(connection, transaction,
                new NewItem(IndustryContainerTypeId, characterId, StructureId, 4, Singleton: true));
            if (!repackage)
            {
                inputId = containerId;
                inputFlag = 64;
            }
            blueprintId = await inventory.CreateAsync(connection, transaction,
                new NewItem(BlueprintTypeId, characterId, inputId, inputFlag, Singleton: true));
            materialId = await inventory.CreateAsync(connection, transaction,
                new NewItem(38, characterId, inputId, inputFlag, Quantity: 86));
            await transaction.CommitAsync();
        }

        var capture = new Capture();
        var session = Session(capture, characterId, Eve.Corporations.CorporationRoles.FactoryManager);
        session.Set("solarsystemid2", new PyLong(SolarSystemId));
        session.Set("stationid", new PyLong(rig.Station));
        session.Set("corpAccountKey", new PyInt(1000));
        rig.Sessions.Enter(characterId, session);
        var fixture = new Fixture(rig, characterId, capture, session, ownsRig: false);

        var locations = Assert.IsType<PyList>(await CallAsync(fixture,
            "facilityManager", "GetFacilityLocations", new PyLong(StructureId), new PyLong(characterId)));
        var containerLocation = Assert.Single(locations.Items,
            location => Field(location, "itemID") == new PyLong(containerId));
        var inputLocation = Assert.Single(locations.Items, location => Field(location, "itemID") == new PyLong(inputId));
        await AssertBlueprintAtFacilityAsync(fixture, blueprintId, characterId, StructureId, inputId);
        Assert.DoesNotContain(LocationState(containerLocation).Entries,
            entry => JsSemantics.StringValue(entry.Key) == "inventoryLocationID");
        Assert.Equal(new PyInt(4), Field(containerLocation, "flagID"));
        Assert.Equal(PyBool.True, Field(containerLocation, "canTake"));

        var connected = Assert.IsType<PyTuple>(await CallAsync(fixture, "industryMonitor", "ConnectJob", Py.Dict(
            ("blueprintID", new PyLong(blueprintId)), ("blueprintTypeID", new PyInt(BlueprintTypeId)),
            ("activityID", new PyInt(IndustryRules.Manufacturing)), ("facilityID", new PyLong(StructureId)),
            ("inputLocation", inputLocation))));
        var available = Assert.IsType<PyDict>(connected.Items[1]).Entries.ToDictionary();
        // the assembled container beside the minerals is not a material: a job never consumes an assembled item
        Assert.Equal([new KeyValuePair<PyValue, PyValue>(new PyInt(38), new PyInt(86))], available);

        var request = Py.KeyVal(
            ("activityID", new PyInt(IndustryRules.Manufacturing)),
            ("blueprintID", new PyLong(blueprintId)),
            ("blueprintTypeID", new PyInt(BlueprintTypeId)),
            ("facilityID", new PyLong(StructureId)),
            ("solarSystemID", new PyLong(SolarSystemId)),
            ("characterID", new PyLong(characterId)),
            ("corporationID", new PyLong(CorporationId)),
            ("runs", new PyInt(1)),
            ("tax", new PyReal(0)),
            ("time", new PyReal(0)),
            ("materials", new PyDict([new(new PyInt(38), new PyInt(86))])),
            ("inputLocation", inputLocation),
            ("outputLocation", IndustryLocation(containerId, IndustryContainerTypeId, characterId,
                4, SolarSystemId)),
            ("licensedRuns", new PyInt(0)),
            ("productTypeID", new PyInt(165)),
            ("account", Py.Tuple(new PyLong(characterId), new PyInt(1000))));

        var installResponse = await SendAsync(fixture, "industryManager", "InstallJob", [request]);
        Assert.Equal(MachoMessage.CallRsp, MachoPacket.Decode(installResponse)?.Type);
        var installedId = ResponseValue(installResponse) switch
        {
            PyInt integer => integer.Value,
            PyLong integer => integer.Value,
            _ => throw new Xunit.Sdk.XunitException("InstallJob must return a job ID."),
        };
        await rig.Events.PumpAsync();
        AssertIndustryJobNotification(capture, installedId, characterId, characterId, blueprintId, 1);
        Assert.Null(await inventory.GetAsync(materialId));
        Assert.True((await inventory.GetAsync(blueprintId))!.BlueprintLocked);
        Assert.Equal(1L, await ScalarLongAsync(rig.Source,
            $"SELECT count(*) FROM {rig.IndustrySchema}.jobs WHERE job_id = {installedId} AND status = 1"));

        if (repackage)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.False((await inventory.RepackageAsync(connection, transaction, containerId, ship: false))!.Singleton);
            await transaction.CommitAsync();
        }
        await using (var makeReady = rig.Source.CreateCommand(
            $"UPDATE {rig.IndustrySchema}.jobs SET end_date_filetime = 0 WHERE job_id = $1"))
        {
            makeReady.Parameters.Add(new Npgsql.NpgsqlParameter { Value = installedId });
            Assert.Equal(1, await makeReady.ExecuteNonQueryAsync());
        }
        if (full)
        {
            var statics = await Eve.Dogma.DogmaStatic.LoadAsync(new Eve.Sde.SdeReader(rig.Source));
            var existing = await inventory.InContainerAsync(containerId);
            await statics.EnsureTypesAsync(existing.Select(item => item.TypeId).Append(IndustryContainerTypeId).Append(34));
            var capacity = statics.Type(IndustryContainerTypeId)!.Attributes[statics.AttributeId("capacity")!.Value];
            var volumeAttribute = statics.AttributeId("volume")!.Value;
            double Volume(Item item)
            {
                var type = statics.Type(item.TypeId)!;
                return ItemVolumes.Of(item, type.GroupId, type.Attributes.GetValueOrDefault(volumeAttribute), type.PackagedVolume);
            }
            var unit = Volume(new Item(0, 34, characterId, containerId, 64, 1, false, null));
            var amount = checked((long)Math.Floor((capacity - existing.Sum(Volume)) / unit));
            Assert.True(amount > 0);
            long filler;
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                filler = await inventory.CreateAsync(connection, transaction, new NewItem(34, characterId, containerId, 64, amount));
                await transaction.CommitAsync();
            }
            var failed = MachoPacket.Decode(await SendAsync(fixture, "industryManager", "CompleteJob",
                [new PyLong(installedId), new PyLong(SolarSystemId)]));
            Assert.Equal(MachoMessage.ErrorResponse, failed?.Type);
            var error = new Eve.Services.MachoError(MachoErrorType.WrappedException,
                Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(failed!.Payload).Items[2]).Items[0]).Decoded!);
            Assert.Equal("NoSpaceForThat", error.UserErrorMessage);
            Assert.Equal(1L, await ScalarLongAsync(rig.Source,
                $"SELECT status FROM {rig.IndustrySchema}.jobs WHERE job_id = {installedId}"));
            Assert.True((await inventory.GetAsync(blueprintId))!.BlueprintLocked);
            Assert.DoesNotContain(await inventory.InContainerAsync(containerId), item => item.TypeId == 165);
            await using var clearConnection = await rig.Source.OpenConnectionAsync();
            await using var clearTransaction = await clearConnection.BeginTransactionAsync();
            await inventory.DeleteAsync(clearConnection, clearTransaction, filler);
            await clearTransaction.CommitAsync();
        }
        Assert.IsType<PyNone>(await CallAsync(fixture, "industryManager", "CompleteJob",
            new PyLong(installedId), new PyLong(SolarSystemId)));

        await rig.Events.PumpAsync();
        AssertIndustryJobNotification(capture, installedId, characterId, characterId, blueprintId, 101);
        Assert.False((await inventory.GetAsync(blueprintId))!.BlueprintLocked);
        var destination = repackage ? StructureId : containerId;
        var output = Assert.Single(await inventory.InContainerAsync(destination), item => item.TypeId == 165);
        Assert.Equal(characterId, output.OwnerId);
        Assert.Equal(destination, output.LocationId);
        Assert.Equal(repackage ? 4 : 64, output.Flag);
        Assert.Equal(destination, await ScalarLongAsync(rig.Source,
            $"SELECT output_location_id FROM {rig.IndustrySchema}.jobs WHERE job_id = {installedId}"));
        if (repackage)
            Assert.Empty(await inventory.InContainerAsync(containerId));
        var inventoryNotice = Assert.Single(capture.Packets.Select(MachoPacket.Decode),
            packet => packet is { Type: MachoMessage.Notification, Dest.BroadcastId: "OnItemsChanged" })!;
        Assert.Equal("charid", inventoryNotice.Dest.IdType);
        var noticeCall = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(inventoryNotice.Payload).Items.Single());
        var noticeInner = Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(noticeCall.Items[1]).Value));
        var noticeArgs = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(noticeInner.Items[1]).Items[1]).Items;
        var delivered = Assert.IsType<PyPackedRow>(Assert.Single(Assert.IsType<PyList>(noticeArgs[0]).Items));
        Assert.Equal(new PyInt(output.Id), delivered.Values[0]);
        Assert.Equal(new PyInt(output.TypeId), delivered.Values[1]);
        Assert.Equal(new PyInt(characterId), delivered.Values[2]);
        Assert.Equal(new PyInt(destination), delivered.Values[3]);
        Assert.Equal(new PyInt(output.Flag), delivered.Values[4]);
        Assert.Equal(new PyInt(output.Quantity), delivered.Values[5]);
        Assert.Contains(new KeyValuePair<PyValue,PyValue>(new PyInt(3),new PyInt(0)),
            Assert.IsType<PyDict>(noticeArgs[1]).Entries);
        Assert.IsType<PyNone>(noticeArgs[2]);
        Assert.Equal(101L, await ScalarLongAsync(rig.Source,
            $"SELECT status FROM {rig.IndustrySchema}.jobs WHERE job_id = {installedId}"));

        Assert.IsType<PyNone>(await CallAsync(fixture, "industryManager", "CompleteJob",
            new PyLong(installedId), new PyLong(SolarSystemId)));
        await rig.Events.PumpAsync();
        Assert.DoesNotContain(capture.Packets,
            packet => MachoPacket.Decode(packet) is { Type: MachoMessage.Notification, Dest.BroadcastId: "OnItemsChanged" });
    }

    [PgFact]
    public async Task Registered_host_cancel_commits_status_unlocks_the_blueprint_keeps_materials_consumed_and_notifies()
    {
        await using var fixture = await CreateAsync();
        await fixture.Rig.FundAsync(fixture.CharacterId, 1_000_000m);
        var inventory = new PgItemStore(fixture.Rig.Source, fixture.Rig.InventorySchema);
        long blueprintId;
        long materialId;
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            blueprintId = await inventory.CreateAsync(connection, transaction,
                new NewItem(BlueprintTypeId, fixture.CharacterId, StructureId, 4, Singleton: true));
            materialId = await inventory.CreateAsync(connection, transaction,
                new NewItem(38, fixture.CharacterId, StructureId, 4, Quantity: 86));
            await transaction.CommitAsync();
        }

        var installResponse = await SendAsync(fixture, "industryManager", "InstallJob", [Py.KeyVal(
            ("blueprintID", new PyLong(blueprintId)),
            ("blueprintTypeID", new PyInt(BlueprintTypeId)),
            ("activityID", new PyInt(IndustryRules.Manufacturing)),
            ("facilityID", new PyLong(StructureId)),
            ("solarSystemID", new PyLong(SolarSystemId)),
            ("characterID", new PyLong(fixture.CharacterId)),
            ("corporationID", new PyLong(CorporationId)),
            ("account", Py.Tuple(new PyLong(fixture.CharacterId), new PyInt(1000))),
            ("runs", new PyInt(1)),
            ("tax", new PyReal(0)),
            ("time", new PyReal(0)),
            ("materials", new PyDict([new(new PyInt(38), new PyInt(86))])),
            ("inputLocation", IndustryLocation(StructureId, (int)StructureTypeId,
                fixture.CharacterId, 4, SolarSystemId)),
            ("outputLocation", IndustryLocation(StructureId, (int)StructureTypeId,
                fixture.CharacterId, 4, SolarSystemId)),
            ("licensedRuns", new PyInt(0)),
            ("productTypeID", new PyInt(165))
        )]);
        Assert.Equal(MachoMessage.CallRsp, MachoPacket.Decode(installResponse)?.Type);
        var jobId = ResponseValue(installResponse) switch
        {
            PyInt integer => integer.Value,
            PyLong integer => integer.Value,
            _ => throw new Xunit.Sdk.XunitException("InstallJob must return a job ID."),
        };
        await fixture.Rig.Events.PumpAsync();
        AssertIndustryJobNotification(fixture.Capture, jobId, fixture.CharacterId,
            fixture.CharacterId, blueprintId, 1);
        Assert.Null(await inventory.GetAsync(materialId));
        Assert.True((await inventory.GetAsync(blueprintId))!.BlueprintLocked);

        var cancelResponse = await SendAsync(fixture, "industryManager", "CancelJob",
            [new PyLong(jobId), new PyLong(SolarSystemId)]);
        Assert.IsType<PyNone>(ResponseValue(cancelResponse));
        await fixture.Rig.Events.PumpAsync();

        AssertIndustryJobNotification(fixture.Capture, jobId, fixture.CharacterId,
            fixture.CharacterId, blueprintId, 102, new PyInt(0));
        Assert.False((await inventory.GetAsync(blueprintId))!.BlueprintLocked);
        Assert.Null(await inventory.GetAsync(materialId));
        Assert.Equal(102L, await ScalarLongAsync(fixture.Rig.Source,
            $"SELECT status FROM {fixture.Rig.IndustrySchema}.jobs WHERE job_id = {jobId}"));
        Assert.DoesNotContain(await inventory.InContainerAsync(StructureId), item => item.TypeId == 165);
    }

    [PgFact]
    public async Task Reused_call_id_after_reconnect_installs_a_distinct_job_while_same_session_retry_replays()
    {
        await using var fixture = await CreateAsync();
        await fixture.Rig.FundAsync(fixture.CharacterId, 1_000_000m);
        var massProduction = (await SkillCatalog.LoadAsync(new SdeReader(fixture.Rig.Source))).Get(3387);
        Assert.NotNull(massProduction);
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await new PgSkillStore(fixture.Rig.Source, fixture.Rig.SkillsSchema).GrantAsync(connection, transaction,
                fixture.CharacterId, [new CharacterSkill(massProduction.TypeId, 1, SkillPoints.ForTraining(massProduction.Rank, 1))]);
            await transaction.CommitAsync();
        }
        var inventory = new PgItemStore(fixture.Rig.Source, fixture.Rig.InventorySchema);
        long firstBlueprintId;
        long secondBlueprintId;
        long materialId;
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            firstBlueprintId = await inventory.CreateAsync(connection, transaction,
                new NewItem(BlueprintTypeId, fixture.CharacterId, StructureId, 4, Singleton: true));
            secondBlueprintId = await inventory.CreateAsync(connection, transaction,
                new NewItem(BlueprintTypeId, fixture.CharacterId, StructureId, 4, Singleton: true));
            materialId = await inventory.CreateAsync(connection, transaction,
                new NewItem(38, fixture.CharacterId, StructureId, 4, Quantity: 172));
            await transaction.CommitAsync();
        }

        PyValue InstallRequest(long blueprintId) => Py.KeyVal(
            ("activityID", new PyInt(IndustryRules.Manufacturing)),
            ("blueprintID", new PyLong(blueprintId)),
            ("blueprintTypeID", new PyInt(BlueprintTypeId)),
            ("facilityID", new PyLong(StructureId)),
            ("solarSystemID", new PyLong(SolarSystemId)),
            ("characterID", new PyLong(fixture.CharacterId)),
            ("corporationID", new PyLong(CorporationId)),
            ("runs", new PyInt(1)),
            ("tax", new PyReal(0)),
            ("time", new PyReal(0)),
            ("materials", new PyDict([new(new PyInt(38), new PyInt(86))])),
            ("inputLocation", IndustryLocation(StructureId, (int)StructureTypeId,
                fixture.CharacterId, 4, SolarSystemId)),
            ("outputLocation", IndustryLocation(StructureId, (int)StructureTypeId,
                fixture.CharacterId, 4, SolarSystemId)),
            ("licensedRuns", new PyInt(0)),
            ("productTypeID", new PyInt(165)),
            ("account", Py.Tuple(new PyLong(fixture.CharacterId), new PyInt(1000))));

        string? dispatchProblem = null;
        Exception? dispatchException = null;
        var firstResponse = await SendAsync(fixture, "industryManager", "InstallJob", [InstallRequest(firstBlueprintId)],
            (message, error) =>
            {
                dispatchProblem = message;
                dispatchException = error;
            });
        var firstPacket = MachoPacket.Decode(firstResponse);
        var firstError = firstPacket?.Type == MachoMessage.ErrorResponse
            ? new Eve.Services.MachoError(MachoErrorType.WrappedException,
                Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(firstPacket.Payload).Items[2]).Items[0]).Decoded!).UserErrorMessage
            : "";
        Assert.True(firstPacket?.Type == MachoMessage.CallRsp,
            $"InstallJob returned {firstPacket?.TypeName} ({firstError}; {dispatchProblem}; {dispatchException}).");
        var firstJobId = Assert.IsType<PyInt>(ResponseValue(firstResponse)).Value;
        await fixture.Rig.Events.PumpAsync();
        AssertIndustryJobNotification(fixture.Capture, firstJobId, fixture.CharacterId,
            fixture.CharacterId, firstBlueprintId, 1);

        var sameSessionRetry = await SendAsync(fixture, "industryManager", "InstallJob", [InstallRequest(firstBlueprintId)]);
        Assert.Equal(MachoMessage.CallRsp, MachoPacket.Decode(sameSessionRetry)?.Type);
        Assert.Equal(new PyInt(firstJobId), ResponseValue(sameSessionRetry));
        Assert.Equal(86L, (await inventory.GetAsync(materialId))!.Quantity);

        var reconnected = await RebindAsync(fixture, fixture.Session.SessionId + 100_000);
        dispatchProblem = null;
        dispatchException = null;
        var secondResponse = await SendAsync(reconnected, "industryManager", "InstallJob", [InstallRequest(secondBlueprintId)],
            (message, error) =>
            {
                dispatchProblem = message;
                dispatchException = error;
            });
        var secondPacket = MachoPacket.Decode(secondResponse);
        var secondError = secondPacket?.Type == MachoMessage.ErrorResponse
            ? new Eve.Services.MachoError(MachoErrorType.WrappedException,
                Assert.IsType<PySubStream>(Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(secondPacket.Payload).Items[2]).Items[0]).Decoded!).UserErrorMessage
            : "";
        Assert.True(secondPacket?.Type == MachoMessage.CallRsp,
            $"Reconnected InstallJob returned {secondPacket?.TypeName} ({secondError}; {dispatchProblem}; {dispatchException}).");
        var secondJobId = Assert.IsType<PyInt>(ResponseValue(secondResponse)).Value;
        Assert.NotEqual(firstJobId, secondJobId);
        await fixture.Rig.Events.PumpAsync();
        AssertIndustryJobNotification(reconnected.Capture, secondJobId, fixture.CharacterId,
            fixture.CharacterId, secondBlueprintId, 1);
        Assert.Null(await inventory.GetAsync(materialId));
        Assert.Equal(2L, await ScalarLongAsync(fixture.Rig.Source,
            $"SELECT count(*) FROM {fixture.Rig.IndustrySchema}.jobs WHERE status = 1"));
    }

    [PgFact]
    public async Task Facility_tax_update_is_committed_notified_and_read_by_the_next_facility_request()
    {
        await using var fixture = await CreateAsync();
        var observerCapture = new Capture();
        var observerId = fixture.CharacterId + 1;
        var observer = Session(observerCapture, observerId, role: 0);
        fixture.Rig.Sessions.Enter(observerId, observer);
        Assert.Equal(PyBool.True, await CallAsync(fixture, "structureSettings", "CharacterHasService",
            new PyLong(StructureId), new PyInt(FactoryServiceId)));

        var changed = await CallAsync(fixture, "SetFacilityTaxes",
            new PyLong(StructureId), new PyLong(CorporationId), TaxValues(0.025));
        Assert.IsType<PyNone>(changed);

        AssertFacilityUpdatedNotification(observerCapture, StructureId);
        AssertFacilityUpdatedNotification(fixture.Capture, StructureId);
        Assert.Equal(MachoMessage.Notification, MachoPacket.Decode(fixture.Capture.Packets[0])?.Type);
        Assert.NotEqual(MachoMessage.Notification, MachoPacket.Decode(fixture.Capture.Packets[1])?.Type);

        var facility = await CallAsync(fixture, "GetFacility", new PyLong(StructureId));
        Assert.Equal(PyNone.Instance, Field(facility, "tax"));
        Assert.Equal(new PyReal(0.025), Assert.Single(Assert.IsType<PyDict>(Field(facility, "serviceAccess")).Entries,
            entry => entry.Key == new PyInt(FactoryServiceId)).Value);
        var taxes = await CallAsync(fixture, "GetFacilityTaxes", new PyLong(StructureId), new PyLong(CorporationId));
        Assert.Equal(new PyReal(0.025), Field(taxes, "taxCorporation"));

        await fixture.Rig.FundAsync(fixture.CharacterId, 1_000_000m);
        var inventory = new PgItemStore(fixture.Rig.Source, fixture.Rig.InventorySchema);
        long blueprintId;
        await using (var connection = await fixture.Rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            blueprintId = await inventory.CreateAsync(connection, transaction,
                new NewItem(BlueprintTypeId, fixture.CharacterId, StructureId, 4, Singleton: true));
            await inventory.CreateAsync(connection, transaction,
                new NewItem(38, fixture.CharacterId, StructureId, 4, Quantity: 86));
            await transaction.CommitAsync();
        }
        var installResponse = await SendAsync(fixture, "industryManager", "InstallJob", [Py.KeyVal(
            ("activityID", new PyInt(IndustryRules.Manufacturing)),
            ("blueprintID", new PyLong(blueprintId)),
            ("blueprintTypeID", new PyInt(BlueprintTypeId)),
            ("facilityID", new PyLong(StructureId)),
            ("solarSystemID", new PyLong(SolarSystemId)),
            ("characterID", new PyLong(fixture.CharacterId)),
            ("corporationID", new PyLong(CorporationId)),
            ("runs", new PyInt(1)),
            ("tax", new PyReal(0)),
            ("time", new PyReal(0)),
            ("materials", new PyDict([new(new PyInt(38), new PyInt(86))])),
            ("inputLocation", IndustryLocation(StructureId, (int)StructureTypeId, fixture.CharacterId,
                4, SolarSystemId)),
            ("outputLocation", IndustryLocation(StructureId, (int)StructureTypeId, fixture.CharacterId,
                4, SolarSystemId)),
            ("licensedRuns", new PyInt(0)),
            ("productTypeID", new PyInt(165)),
            ("account", Py.Tuple(new PyLong(fixture.CharacterId), new PyInt(1000)))
        )]);
        Assert.Equal(MachoMessage.CallRsp, MachoPacket.Decode(installResponse)?.Type);
        var jobId = ResponseValue(installResponse) switch
        {
            PyInt integer => integer.Value,
            PyLong integer => integer.Value,
            _ => throw new Xunit.Sdk.XunitException("InstallJob must return a job ID."),
        };
        var job = await CallAsync(fixture, "industryManager", "GetJob", new PyLong(jobId));
        Assert.Equal("0.025", await ScalarStringAsync(fixture.Rig.Source,
            $"SELECT activity_snapshot->>'facilityTaxRate' FROM {fixture.Rig.IndustrySchema}.jobs WHERE job_id = {jobId}"));

        await fixture.Rig.RestartAsync();
        var restarted = await RebindAsync(fixture);
        facility = await CallAsync(restarted, "GetFacility", new PyLong(StructureId));
        taxes = await CallAsync(restarted, "GetFacilityTaxes", new PyLong(StructureId), new PyLong(CorporationId));
        Assert.Equal(PyNone.Instance, Field(facility, "tax"));
        Assert.Equal(new PyReal(0.025), Assert.Single(Assert.IsType<PyDict>(Field(facility, "serviceAccess")).Entries,
            entry => entry.Key == new PyInt(FactoryServiceId)).Value);
        Assert.Equal(new PyReal(0.025), Field(taxes, "taxCorporation"));
    }

    [PgFact]
    public async Task Facility_tax_update_rejects_a_member_without_factory_manager_and_has_no_side_effects()
    {
        await using var fixture = await CreateAsync(factoryManager: false);

        var response = await SendAsync(fixture, "SetFacilityTaxes",
            new PyLong(StructureId), new PyLong(CorporationId), TaxValues(0.025));
        Assert.Equal(MachoMessage.ErrorResponse, MachoPacket.Decode(response)?.Type);
        Assert.DoesNotContain(fixture.Capture.Packets,
            packet => MachoPacket.Decode(packet)?.Type == MachoMessage.Notification);

        var taxes = await CallAsync(fixture, "GetFacilityTaxes", new PyLong(StructureId), new PyLong(CorporationId));
        Assert.Equal(new PyInt(0), Field(taxes, "taxCorporation"));
    }

    [PgFact]
    public Task Industry_install_rejects_materials_outside_the_facility_locations_returned_to_the_client() =>
        AssertLocationRefusedAsync("input");

    [PgFact]
    public Task Industry_install_rejects_blueprints_outside_the_facility_locations_returned_to_the_client() =>
        AssertLocationRefusedAsync("blueprint");

    [PgFact]
    public Task Industry_install_rejects_outputs_outside_the_facility_locations_returned_to_the_client() =>
        AssertLocationRefusedAsync("output");

    private static async Task AssertLocationRefusedAsync(string invalidLocation)
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        await rig.AddStructureAsync(StructureId, FactoryServiceId);
        var characterId = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(characterId);
        await SetFactoryManagerRoleAsync(rig, characterId);
        await AddCorporationAffiliationAsync(rig, characterId);
        await rig.FundAsync(characterId, 1_000_000m);

        var inventory = new PgItemStore(rig.Source, rig.InventorySchema);
        long blueprintId;
        long materialId;
        var blueprintLocationId = invalidLocation == "blueprint" ? StructureId + 1 : StructureId;
        var inputLocationId = invalidLocation == "input" ? StructureId + 1 : StructureId;
        var outputLocationId = invalidLocation == "output" ? StructureId + 1 : StructureId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            blueprintId = await inventory.CreateAsync(connection, transaction,
                new NewItem(681, characterId, blueprintLocationId, 4, Singleton: true));
            materialId = await inventory.CreateAsync(connection, transaction, new NewItem(
                38, characterId, inputLocationId, 4, Quantity: 86));
            await transaction.CommitAsync();
        }

        var capture = new Capture();
        var session = Session(capture, characterId, Eve.Corporations.CorporationRoles.FactoryManager);
        session.Set("charid", new PyLong(characterId));
        session.Set("corpid", new PyLong(CorporationId));
        session.Set("solarsystemid2", new PyLong(SolarSystemId));
        session.Set("stationid", new PyLong(rig.Station));
        session.Set("corpAccountKey", new PyInt(1000));
        rig.Sessions.Enter(characterId, session);

        var facilityManager = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("facilityManager"));
        var locations = Assert.IsType<PyList>(await facilityManager.CallAsync(new ServiceCall
        {
            Method = "GetFacilityLocations",
            Args = [new PyLong(StructureId), new PyLong(characterId)],
            Session = session,
        }));
        Assert.Collection(locations.Items, location =>
        {
            Assert.Equal(new PyLong(StructureId), Field(location, "itemID"));
            Assert.Equal(new PyInt(4), Field(location, "flagID"));
            Assert.DoesNotContain(LocationState(location).Entries,
                entry => JsSemantics.StringValue(entry.Key) == "inventoryLocationID");
            Assert.Equal(PyBool.True, Field(location, "canTake"));
        });

        var request = Py.KeyVal(
            ("activityID", new PyInt(IndustryRules.Manufacturing)),
            ("blueprintID", new PyLong(blueprintId)),
            ("blueprintTypeID", new PyInt(681)),
            ("facilityID", new PyLong(StructureId)),
            ("solarSystemID", new PyLong(SolarSystemId)),
            ("characterID", new PyLong(characterId)),
            ("corporationID", new PyLong(CorporationId)),
            ("runs", new PyInt(1)),
            ("tax", new PyReal(0)),
            ("time", new PyReal(0)),
            ("materials", new PyDict([new(new PyInt(38), new PyInt(86))])),
            ("inputLocation", IndustryLocation(inputLocationId, (int)StructureTypeId, characterId,
                4, SolarSystemId)),
            ("outputLocation", IndustryLocation(outputLocationId, (int)StructureTypeId, characterId,
                4, SolarSystemId)),
            ("licensedRuns", new PyInt(0)),
            ("productTypeID", new PyInt(165)),
            ("account", Py.Tuple(new PyLong(characterId), new PyInt(1000))));
        var dispatcher = new PacketDispatcher(rig.Registry, () => rig.NowUnixMs);
        Assert.True(await dispatcher.DispatchAsync(Request(
            "industryManager", "InstallJob", [request], session.SessionId, session.ClientId,
            session.UserId.GetValueOrDefault()), session));

        var response = Assert.Single(capture.Packets,
            packet => MachoPacket.Decode(packet)?.Type != MachoMessage.Notification);
        Assert.Equal(MachoMessage.ErrorResponse, MachoPacket.Decode(response)?.Type);
        Assert.Equal(86, (await inventory.GetAsync(materialId))?.Quantity);
        Assert.False((await inventory.GetAsync(blueprintId))!.BlueprintLocked);
        Assert.Equal(0L, await ScalarLongAsync(rig.Source,
            $"SELECT count(*) FROM {rig.IndustrySchema}.jobs"));
    }

    private static async Task<Fixture> CreateAsync(bool factoryManager = true)
    {
        var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        try
        {
            await rig.AddStructureAsync(StructureId, FactoryServiceId);
            var characterId = await rig.CreateCharacterAsync();
            await rig.AddCorporationMemberAsync(characterId);
            if (factoryManager)
                await SetFactoryManagerRoleAsync(rig, characterId);
            await AddCorporationAffiliationAsync(rig, characterId);
            var capture = new Capture();
            var session = Session(capture, characterId, role: factoryManager ? 1024 : 0);
            session.Set("regionid", new PyLong(RegionId));
            session.Set("solarsystemid2", new PyLong(SolarSystemId));
            rig.Sessions.Enter(characterId, session);
            return new Fixture(rig, characterId, capture, session);
        }
        catch
        {
            await rig.DisposeAsync();
            throw;
        }
    }

    private static async Task SetFactoryManagerRoleAsync(CharacterHostTests.CharacterHostRig rig, long characterId)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"UPDATE {rig.CorporationsSchema}.members SET roles = $2 WHERE character_id = $1";
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Eve.Corporations.CorporationRoles.FactoryManager });
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task AddCorporationAffiliationAsync(CharacterHostTests.CharacterHostRig rig, long characterId)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO {rig.RelationsSchema}.relations (kind, subject, object, value, since_ms, updated_ms)
            VALUES ('affiliation.corporation', $1, $2, 0, 0, 0)
            ON CONFLICT (kind, subject, object) DO NOTHING
            """;
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = CorporationId });
        await command.ExecuteNonQueryAsync();
    }

    private static Task<Fixture> RebindAsync(Fixture old, long? sessionId = null)
    {
        var capture = new Capture();
        var session = Session(capture, old.CharacterId, role: 1024, sessionId: sessionId);
        session.Set("regionid", new PyLong(RegionId));
        session.Set("solarsystemid2", new PyLong(SolarSystemId));
        old.Rig.Sessions.Enter(old.CharacterId, session);
        return Task.FromResult(new Fixture(old.Rig, old.CharacterId, capture, session, ownsRig: false));
    }

    private static ClientSession Session(Capture capture, long characterId, long role, long? sessionId = null)
    {
        var session = new ClientSession(capture)
        {
            UserId = 7,
            SessionId = sessionId ?? characterId,
            ClientId = characterId,
            CharacterId = characterId,
        };
        session.Set("charid", new PyLong(characterId));
        session.Set("corpid", new PyLong(CorporationId));
        session.Set("corprole", new PyLong(role));
        return session;
    }

    private static async Task AssertBlueprintAtFacilityAsync(Fixture fixture, long blueprintId, long ownerId, long facilityId, long locationId)
    {
        var result = Assert.IsType<PyTuple>(await CallAsync(fixture, "blueprintManager", "GetBlueprintDataByOwner",
            new PyLong(ownerId), new PyLong(facilityId)));
        var blueprint = Assert.Single(Assert.IsType<PyList>(result.Items[0]).Items,
            row => Field(row, "itemID") == InventoryWire.Id(blueprintId));
        Assert.Equal(InventoryWire.Id(locationId), Field(blueprint, "locationID"));
        Assert.Equal(InventoryWire.Id(facilityId), Field(blueprint, "facilityID"));
    }

    private static bool IsStructureScan(string sql) =>
        sql.Contains(".structures s", StringComparison.Ordinal) &&
        sql.Contains("ORDER BY s.structure_id", StringComparison.Ordinal) &&
        !sql.Contains("WHERE s.", StringComparison.Ordinal);

    private static Task<PyValue> CallAsync(Fixture fixture, string method, params PyValue[] args) =>
        CallAsync(fixture, "facilityManager", method, args);

    private static async Task<PyValue> CallAsync(Fixture fixture, string service, string method, params PyValue[] args)
    {
        var response = await SendAsync(fixture, service, method, args);
        return ResponseValue(response);
    }

    private static PyValue ResponseValue(PyValue response)
    {
        var responseObject = Assert.IsType<PyObject>(response);
        var packetArguments = Assert.IsType<PyTuple>(responseObject.Args);
        var payload = Assert.IsType<PyTuple>(packetArguments.Items[4]);
        return payload.Items[0] is PySubStream { Decoded: { } decoded } ? decoded : payload.Items[0];
    }

    private static async Task<PyValue> SendAsync(Fixture fixture, string method, params PyValue[] args) =>
        await SendAsync(fixture, "facilityManager", method, args);

    private static async Task<PyValue> SendAsync(Fixture fixture, string service, string method, PyValue[] args,
        Action<string, Exception?>? onProblem = null)
    {
        fixture.Capture.Packets.Clear();
        var dispatcher = new PacketDispatcher(fixture.Rig.Registry) { OnProblem = onProblem };
        Assert.True(await dispatcher.DispatchAsync(Request(
            service, method, args, fixture.Session.SessionId, fixture.Session.ClientId,
            fixture.Session.UserId.GetValueOrDefault()), fixture.Session));
        return Assert.Single(fixture.Capture.Packets,
            packet => MachoPacket.Decode(packet)?.Type != MachoMessage.Notification);
    }

    private static PyObject Request(string service, string method, PyValue[] args, long sessionId, long clientId, long userId)
    {
        var source = new PyTuple([
            new PyInt(MachoAddress.TypeClient), new PyLong(sessionId), new PyLong(clientId), PyNone.Instance,
        ]);
        var body = new PyTuple([new PyInt(1), new PyStr(method), new PyTuple(args), PyNone.Instance]);
        var payload = new PyTuple([new PyTuple([new PyInt(0), new PySubStream(body)])]);
        var head = new PyValue[]
        {
            new PyInt(6), source, MachoAddress.Any(service).Encode(), new PyLong(userId), payload, PyNone.Instance,
        };
        return new PyObject(
            new PyStr("carbon.common.script.net.machoNetPacket.CallReq"),
            new PyTuple([.. head, .. Enumerable.Repeat<PyValue>(PyNone.Instance, 14 - head.Length)]));
    }

    private static PyValue TaxValues(double corporationRate) => new PyDict([
        new(new PyStr("taxCorporation"), new PyReal(corporationRate)),
        new(new PyStr("taxAlliance"), PyNone.Instance),
        new(new PyStr("taxStandingsHorrible"), PyNone.Instance),
        new(new PyStr("taxStandingsBad"), PyNone.Instance),
        new(new PyStr("taxStandingsNeutral"), PyNone.Instance),
        new(new PyStr("taxStandingsGood"), PyNone.Instance),
        new(new PyStr("taxStandingsHigh"), PyNone.Instance),
    ]);

    private static PyValue IndustryLocation(
        long itemId,
        int typeId,
        long ownerId,
        int flagId,
        long solarSystemId,
        bool canView = true,
        bool canTake = true) => new PyObjectEx(
        ObjectExKind.Ex1,
        Py.Tuple(new PyToken("industry.Location"), Py.Tuple(), new PyDict([
            new(new PyStr("itemID"), new PyLong(itemId)),
            new(new PyStr("typeID"), new PyInt(typeId)),
            new(new PyStr("ownerID"), new PyLong(ownerId)),
            new(new PyStr("flagID"), new PyInt(flagId)),
            new(new PyStr("solarSystemID"), new PyInt(checked((int)solarSystemId))),
            new(new PyStr("canView"), PyValue.Of(canView)),
            new(new PyStr("canTake"), PyValue.Of(canTake)),
        ])), [], []);

    private static async Task<long> ScalarLongAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string> ScalarStringAsync(NpgsqlDataSource source, string sql)
    {
        await using var command = source.CreateCommand(sql);
        var value = await command.ExecuteScalarAsync();
        return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    private static PyDict LocationState(PyValue value)
    {
        var location = Assert.IsType<PyObjectEx>(value);
        Assert.Equal(ObjectExKind.Ex1, location.Kind);
        Assert.Empty(location.List);
        Assert.Empty(location.Dict);
        var header = Assert.IsType<PyTuple>(location.Header);
        Assert.Equal(3, header.Items.Count);
        Assert.Equal(new PyToken("industry.Location"), header.Items[0]);
        Assert.Empty(Assert.IsType<PyTuple>(header.Items[1]).Items);
        return Assert.IsType<PyDict>(header.Items[2]);
    }

    private static PyValue Field(PyValue value, string name)
    {
        IEnumerable<KeyValuePair<PyValue, PyValue>> entries = value switch
        {
            PyObject { Args: PyDict args } => args.Entries,
            PyObjectEx { Kind: ObjectExKind.Ex1, Header: PyTuple { Items: [PyToken, PyTuple, PyDict state] } } => state.Entries,
            PyObjectEx objectEx => objectEx.Dict,
            _ => Assert.IsType<PyDict>(Assert.IsType<PyObject>(value).Args).Entries,
        };
        return entries.Single(pair => JsSemantics.StringValue(pair.Key) == name).Value;
    }

    private static void AssertFacilityUpdatedNotification(Capture capture, long facilityId)
    {
        var notificationPacket = Assert.Single(capture.Packets,
            packet => MachoPacket.Decode(packet)?.Type == MachoMessage.Notification);
        var packet = MachoPacket.Decode(notificationPacket)!;
        Assert.Equal(MachoMessage.Notification, packet.Type);
        Assert.Equal("OnFacilitiesUpdated", packet.Dest.BroadcastId);
        Assert.Equal("clientID", packet.Dest.IdType);
        var call = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(packet.Payload).Items.Single());
        var inner = Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(call.Items[1]).Value));
        var notification = Assert.IsType<PyTuple>(inner.Items[1]);
        Assert.Equal(new PyInt(1), notification.Items[0]);
        Assert.Equal(new PyTuple([new PyList([new PyLong(facilityId)])]), notification.Items[1]);
    }

    private static void AssertIndustryJobNotification(
        Capture capture, long jobId, long ownerId, long installerId, long blueprintId, int status,
        PyValue? successfulRuns = null)
    {
        var notification = Assert.Single(capture.Packets,
            value => MachoPacket.Decode(value) is { Type: MachoMessage.Notification, Dest.BroadcastId: "OnIndustryJob" });
        var packet = MachoPacket.Decode(notification)!;
        Assert.Equal(MachoMessage.Notification, packet.Type);
        Assert.Equal("OnIndustryJob", packet.Dest.BroadcastId);
        Assert.Equal("charid", packet.Dest.IdType);
        var call = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(packet.Payload).Items.Single());
        var inner = Assert.IsType<PyTuple>(MarshalCodec.Decode(Assert.IsType<PyBuffer>(call.Items[1]).Value));
        var eventCall = Assert.IsType<PyTuple>(inner.Items[1]);
        Assert.Equal(new PyInt(1), eventCall.Items[0]);
        var eventArguments = Assert.IsType<PyTuple>(eventCall.Items[1]);
        Assert.Collection(eventArguments.Items,
            value => Assert.Equal(new PyInt(jobId), value),
            value => Assert.Equal(new PyInt(ownerId), value),
            value => Assert.Equal(new PyInt(blueprintId), value),
            value => Assert.Equal(new PyInt(installerId), value),
            value => Assert.Equal(new PyInt(status), value),
            value => Assert.Equal(successfulRuns ?? new PyInt(status == 1 ? 0 : 1), value));
    }

    private sealed class Capture : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];
        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private sealed class Fixture(
        CharacterHostTests.CharacterHostRig rig,
        long characterId,
        Capture capture,
        ClientSession session,
        bool ownsRig = true) : IAsyncDisposable
    {
        public CharacterHostTests.CharacterHostRig Rig { get; } = rig;
        public long CharacterId { get; } = characterId;
        public Capture Capture { get; } = capture;
        public ClientSession Session { get; } = session;

        public ValueTask DisposeAsync() => ownsRig ? Rig.DisposeAsync() : ValueTask.CompletedTask;
    }

    private sealed record StationIndustryFixture(
        CharacterHostTests.CharacterHostRig Rig,
        Fixture Fixture,
        long CharacterId,
        long StationId,
        long SolarSystemId,
        Eve.Corporations.CorporationOffice Office,
        PgItemStore Inventory);
}
