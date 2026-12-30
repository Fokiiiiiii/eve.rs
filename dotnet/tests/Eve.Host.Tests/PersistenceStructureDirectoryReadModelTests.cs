using System.Text.Json.Nodes;
using System.Text.Json;
using Eve.Marshal;
using Eve.Relations;
using Eve.Sde;
using Eve.Structures;
using Xunit;

namespace Eve.Host.Tests;

public sealed class PersistenceStructureDirectoryReadModelTests
{
    [Fact]
    public void Built_in_insurance_respects_docking_access_hull_group_and_stored_service_state()
    {
        const long corporationId = 98_000_001;
        static SdeRow Type(int group) => new(1, JsonSerializer.SerializeToElement(new { groupID = group }));
        var structure = new JsonObject { ["state"] = StructureState.ShieldVulnerable };
        var context = new PersistenceStructureDirectoryReadModel.StructureSettingsContext(
            structure, new JsonObject(), new JsonObject(), new JsonObject(), corporationId, 0, 100,
            new Affiliation(corporationId, null, null));
        PyValue Insurance(PersistenceStructureDirectoryReadModel.StructureSettingsContext access, SdeRow type) =>
            PersistenceStructureDirectoryReadModel.ServiceValue(access, StructureServiceIds.Insurance, type);

        Assert.Same(PyBool.True, Insurance(context, Type(1404)));
        Assert.Same(PyNone.Instance, Insurance(context with { Affiliation = new Affiliation(corporationId + 1, null, null) }, Type(1404)));
        Assert.Same(PyNone.Instance, Insurance(context, Type(1408)));
        structure["serviceStates"] = new JsonObject { ["9"] = ServiceState.Offline };
        Assert.Same(PyNone.Instance, Insurance(context, Type(1404)));
    }

    [Fact]
    public async Task Structure_bulk_read_exposes_only_persisted_structure_names()
    {
        const long structureId = 1_000_000_000_001;
        var state = new JsonObject
        {
            [structureId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
            {
                ["structureID"] = structureId,
                ["typeID"] = 35841,
                ["solarSystemID"] = 30000142,
                ["ownerCorpID"] = 1000002,
                ["itemName"] = "Stored Fortizar",
            },
        };
        var readModel = new PersistenceStructureDirectoryReadModel(
            (_, _) => Task.FromResult((JsonObject)state.DeepClone()),
            null!,
            null!,
            null!);

        var structures = await readModel.GetStructureInfosAsync([structureId, structureId + 1], CancellationToken.None);

        var structure = Assert.Single(structures);
        Assert.Equal(structureId, structure.Key);
        Assert.True(structure.Value.PersistentlyDeployed);
        Assert.Equal("Stored Fortizar", structure.Value.ItemName);
    }

    [Fact]
    public async Task Structure_directory_reads_expose_the_unanchor_deadline_until_cancelled()
    {
        const long structureId = 1_000_000_000_001;
        const long unanchorEnds = 1_700_000_000_000;
        const long corporation = 98000001;
        var structures = new JsonObject
        {
            [structureId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject
            {
                ["structureID"] = structureId,
                ["typeID"] = 35833,
                ["solarSystemID"] = 30000142,
                ["ownerCorpID"] = corporation,
            },
        };
        var directory = new PersistenceStructureDirectoryReadModel(
            (table, _) => Task.FromResult(table == "structures" ? structures : new JsonObject()),
            (characterId, _) => Task.FromResult(new Affiliation(characterId == 90000001 ? corporation : corporation + 1, null, null)),
            null!, null, corporationStructureDirectoryAccessAsync: (_, _, _) => Task.FromResult(true));
        var row = Assert.IsType<JsonObject>(Assert.Single(structures).Value);

        async Task ExpectDeadline(PyValue deadline)
        {
            var result = await directory.GetMyCorporationStructuresAsync(90000001, corporation, CancellationToken.None);
            Assert.Equal(deadline, Field(Assert.Single(result.Entries).Value, "unanchoring"));
            foreach (var characterId in new long[] { 90000001, 90000002 })
            {
                var structure = await directory.GetStructureInfoForCharacterAsync(characterId, structureId, CancellationToken.None);
                Assert.NotNull(structure);
                Assert.Equal(deadline, Field(structure.Info, "unanchoring"));
            }
        }

        await ExpectDeadline(PyNone.Instance);
        row["unanchoring"] = unanchorEnds;
        await ExpectDeadline(new PyLong(Eve.Services.Py.FileTimeFromUnixMs(unanchorEnds)));
        row["unanchoring"] = null;
        await ExpectDeadline(PyNone.Instance);
    }

    [Fact]
    public async Task Corporation_directory_displays_the_live_fuel_deadline_and_ozone_count()
    {
        const long structureId = 1_000_000_000_001;
        const long corporation = 98000001;
        const long fuelExpires = 1_700_000_000_000;
        var structures = new JsonObject
        {
            [$"{structureId}"] = new JsonObject
            {
                ["typeID"] = StructureStore.AnsiblexJumpBridgeTypeId,
                ["solarSystemID"] = 30000142,
                ["ownerCorpID"] = corporation,
                ["liquidOzoneQty"] = 500,
            },
        };
        var directory = new PersistenceStructureDirectoryReadModel(
            (_, _) => Task.FromResult(structures),
            (_, _) => Task.FromResult(new Eve.Relations.Affiliation(corporation, null, null)), null!, null,
            corporationStructureDirectoryAccessAsync: (_, _, _) => Task.FromResult(true),
            readFuelStatus: (requested, _) =>
            {
                Assert.Equal(StructureStore.AnsiblexJumpBridgeTypeId, Assert.Single(requested).Value);
                return Task.FromResult<IReadOnlyDictionary<long, PersistenceStructureDirectoryReadModel.StructureFuelStatus>>(
                    new Dictionary<long, PersistenceStructureDirectoryReadModel.StructureFuelStatus>
                    {
                        [structureId] = new(fuelExpires, 50),
                    });
            });

        var result = await directory.GetMyCorporationStructuresAsync(90000001, corporation, CancellationToken.None);
        var record = Assert.Single(result.Entries).Value;

        Assert.Equal(new PyLong(Eve.Services.Py.FileTimeFromUnixMs(fuelExpires)), Field(record, "fuelExpires"));
        Assert.Equal(new PyInt(50), Field(record, "liquidOzoneQty"));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(128)]
    public async Task Market_visibility_reads_only_requested_structures_with_one_snapshot_per_table(int count)
    {
        const long corporation = 98000001;
        var ids = Enumerable.Range(1, count).Select(n => 1_000_000_000_000L + n).ToArray();
        var structures = new JsonObject();
        foreach (var id in ids)
            structures[id.ToString()] = new JsonObject
            {
                ["typeID"] = 35832,
                ["solarSystemID"] = 30000142,
                ["ownerCorpID"] = corporation,
                ["state"] = StructureState.ShieldVulnerable,
                ["serviceStates"] = new JsonObject
                {
                    [StructureServiceIds.Market.ToString()] = id % 2 == 0 ? ServiceState.Online : ServiceState.Offline,
                },
            };
        var reads = new List<string>();
        var affiliations = 0;
        var requested = Array.Empty<long>();
        var directory = new PersistenceStructureDirectoryReadModel(
            (table, _) =>
            {
                reads.Add(table);
                return Task.FromResult(table == "structures" ? structures : new JsonObject());
            },
            (_, _) =>
            {
                affiliations++;
                return Task.FromResult(new Eve.Relations.Affiliation(corporation, null, null));
            }, null!, null,
            readStructuresByIds: (structureIds, _) =>
            {
                reads.Add("structuresByIds");
                requested = structureIds;
                return Task.FromResult(new JsonObject(structureIds.Select(id =>
                    KeyValuePair.Create(id.ToString(), structures[id.ToString()]?.DeepClone()))));
            });

        var actual = await directory.AccessibleMarketsAsync(90000001, ids, default);
        Assert.Equal(ids.Where(id => id % 2 == 0), actual.Order());
        Assert.Equal(ids, requested);
        Assert.Equal(new[] { "structuresByIds", "structureProfiles", "accessGroups" }, reads);
        Assert.Equal(1, affiliations);
    }

    [Fact]
    public async Task System_listing_and_docking_access_read_only_the_requested_structures()
    {
        const long structureId = 1_000_000_000_001;
        const long corporation = 98000001;
        const int system = 30000142;
        var row = new JsonObject
        {
            ["typeID"] = 35832, ["solarSystemID"] = system, ["ownerCorpID"] = corporation,
            ["state"] = StructureState.ShieldVulnerable,
            ["serviceStates"] = new JsonObject { ["1"] = ServiceState.Online },
        };
        var legacyReads = 0;
        var legacy = new PersistenceStructureDirectoryReadModel(
            (table, _) =>
            {
                if (table != "structures") return Task.FromResult(new JsonObject());
                legacyReads++;
                return Task.FromResult(new JsonObject { [$"{structureId}"] = row.DeepClone() });
            },
            (_, _) => Task.FromResult(new Eve.Relations.Affiliation(corporation, null, null)), null!, null);
        var expectedIds = await legacy.GetStructureIdsInSolarSystemAsync(system, CancellationToken.None);
        var expectedAccess = await legacy.GetDockingAccessSnapshotsAsync(1, corporation, 0, [structureId], CancellationToken.None);
        var globalReads = 0;
        var systemReads = 0;
        var idReads = 0;
        var directory = new PersistenceStructureDirectoryReadModel(
            (table, _) => { if (table == "structures") globalReads++; return Task.FromResult(new JsonObject()); },
            (_, _) => Task.FromResult(new Eve.Relations.Affiliation(corporation, null, null)), null!, null,
            readStructuresInSystem: (id, _) =>
            {
                Assert.Equal(system, id);
                systemReads++;
                return Task.FromResult(new JsonObject { [$"{structureId}"] = row.DeepClone() });
            },
            readStructuresByIds: (ids, _) =>
            {
                Assert.Equal(new[] { structureId }, ids);
                idReads++;
                return Task.FromResult(new JsonObject { [$"{structureId}"] = row.DeepClone() });
            });

        var actualIds = await directory.GetStructureIdsInSolarSystemAsync(system, CancellationToken.None);
        var actualAccess = await directory.GetDockingAccessSnapshotsAsync(1, corporation, 0, [structureId], CancellationToken.None);
        Assert.Equal(new[] { structureId }, actualIds);
        Assert.Equal(expectedIds, actualIds);
        Assert.Equal(Assert.Single(expectedAccess).StructureId, Assert.Single(actualAccess).StructureId);
        var reusedAccess = await directory.GetDockingAccessSnapshotsForRowsAsync(1, corporation, 0, [structureId],
            new JsonObject { [$"{structureId}"] = row.DeepClone() }, CancellationToken.None);
        Assert.Equal(Assert.Single(expectedAccess).StructureId, Assert.Single(reusedAccess).StructureId);
        Assert.Equal((2, 0, 1, 1), (legacyReads, globalReads, systemReads, idReads));
    }

    [Fact]
    public async Task Docking_existence_reads_one_structure_without_display_metadata()
    {
        const long structureId = 1_000_000_000_001;
        var requested = new List<long>();
        var directory = new PersistenceStructureDirectoryReadModel(
            (_, _) => throw new InvalidOperationException("no full-table read is needed"),
            (_, _) => throw new InvalidOperationException("no affiliation is needed"),
            null!, null,
            readHeadquartersWars: (_, _) => throw new InvalidOperationException("no war metadata is needed"),
            readStructuresByIds: (ids, _) =>
            {
                var id = Assert.Single(ids);
                requested.Add(id);
                return Task.FromResult(id == structureId
                    ? new JsonObject { [$"{id}"] = new JsonObject
                        { ["typeID"] = 35832, ["solarSystemID"] = 30000142, ["ownerCorpID"] = 98000001 } }
                    : new JsonObject());
            });

        Assert.True(await directory.IsDeployedAsync(structureId, CancellationToken.None));
        Assert.False(await directory.IsDeployedAsync(structureId + 1, CancellationToken.None));
        Assert.Equal(new[] { structureId, structureId + 1 }, requested);
        Assert.Equal(30000142, await directory.DeployedSystemAsync(structureId, CancellationToken.None));
        Assert.Null(await directory.DeployedSystemAsync(structureId + 1, CancellationToken.None));
    }

    [Fact]
    public async Task Normal_upwell_hulls_supply_docking_and_standard_services_without_module_rows()
    {
        const long structureId = 1_000_000_000_001;
        const long corporation = 98000001;
        const int system = 30000142;
        const int citadel = 35832;
        var structure = new JsonObject
        {
            ["typeID"] = citadel,
            ["solarSystemID"] = system,
            ["ownerCorpID"] = corporation,
            ["state"] = StructureState.ShieldVulnerable,
            ["serviceStates"] = new JsonObject { ["3"] = ServiceState.Online },
        };
        var directory = new PersistenceStructureDirectoryReadModel(
            (table, _) => Task.FromResult(table == "structures" ? new JsonObject { [$"{structureId}"] = structure.DeepClone() } : new JsonObject()),
            (_, _) => Task.FromResult(new Eve.Relations.Affiliation(corporation, null, null)), null!, null,
            hasStandardHullServices: typeId => typeId == citadel);

        Assert.Equal(new[] { structureId }, await directory.GetStructureIdsInSolarSystemAsync(system, CancellationToken.None));
        var services = await directory.CharacterGetServicesAsync(90000001, structureId, CancellationToken.None);
        Assert.Contains(services.Entries, entry => entry.Key == new PyInt(StructureServiceIds.Repair));
        Assert.True(await directory.CharacterHasServiceAsync(90000001, structureId, StructureServiceIds.Insurance, CancellationToken.None));

        structure["state"] = StructureState.HullReinforce;
        Assert.False(await directory.CharacterHasServiceAsync(90000001, structureId, StructureServiceIds.Repair, CancellationToken.None));
        structure["serviceStates"]!["1"] = ServiceState.Offline;
        Assert.Empty(await directory.GetStructureIdsInSolarSystemAsync(system, CancellationToken.None));
        structure["typeID"] = 35841;
        structure["state"] = StructureState.ShieldVulnerable;
        Assert.False(await directory.CharacterHasServiceAsync(90000001, structureId, StructureServiceIds.Insurance, CancellationToken.None));
    }

    [Fact]
    public async Task Character_structure_rows_use_one_snapshot_and_return_the_applicable_tax()
    {
        const long structureId = 1_000_000_000_001;
        const long corporation = 98000001;
        var structures = new JsonObject
        {
            [$"{structureId}"] = new JsonObject
            {
                ["typeID"] = 35832,
                ["solarSystemID"] = 30000142,
                ["ownerCorpID"] = corporation,
                ["profileID"] = 7,
                ["serviceStates"] = new JsonObject { ["4"] = ServiceState.Online },
            },
        };
        var profile = new JsonObject
        {
            ["7"] = new JsonObject
            {
                ["corporationID"] = corporation,
                ["settingsBySettingID"] = new JsonObject
                {
                    ["19"] = new JsonArray(new JsonObject { ["groupID"] = 0, ["value"] = true }),
                    ["3"] = new JsonArray(new JsonObject { ["groupID"] = 0, ["value"] = 7.5 }),
                },
            },
        };
        var calls = new List<string>();
        var directory = new PersistenceStructureDirectoryReadModel(
            (table, _) =>
            {
                calls.Add(table);
                return Task.FromResult(table == "structureProfiles" ? profile : new JsonObject());
            },
            (_, _) => Task.FromResult(new Eve.Relations.Affiliation(corporation, null, null)), null!, null,
            readActiveStructures: _ =>
            {
                calls.Add("activeStructures");
                return Task.FromResult(structures);
            });

        var result = await directory.GetMyCharacterStructuresAsync(90000001, 10000002, CancellationToken.None);

        Assert.Equal(new[] { "activeStructures", "structureProfiles", "accessGroups" }, calls);
        var services = Assert.IsType<PyDict>(Field(Assert.Single(result.Entries).Value, "services"));
        Assert.Equal(new PyReal(7.5), Assert.Single(services.Entries).Value);
    }

    [PgFact]
    public async Task A_low_power_raitaru_has_its_sde_category_and_browser_services_in_the_directory()
    {
        await using var source = Npgsql.NpgsqlDataSource.Create(
            Eve.Data.PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        const long corporation = 98000001;
        var structures = new JsonObject
        {
            ["1000000000001"] = new JsonObject
            {
                ["typeID"] = 35825, ["solarSystemID"] = 30000142, ["ownerCorpID"] = corporation,
                ["profileID"] = 6, ["upkeepState"] = 2, ["state"] = StructureState.ShieldVulnerable,
                ["serviceStates"] = new JsonObject { ["3"] = 1, ["1"] = 1, ["2"] = 1, ["8"] = 1, ["9"] = 1 },
            },
        };
        var directory = new PersistenceStructureDirectoryReadModel(
            (table, _) => Task.FromResult(table == "structures" ? structures : new JsonObject()),
            (_, _) => Task.FromResult(new Affiliation(corporation, null, null)), new SdeReader(source), null,
            corporationStructureDirectoryAccessAsync: (_, _, _) => Task.FromResult(true));

        var rows = await directory.GetMyCorporationStructuresAsync(90000001, corporation, default);
        var row = Assert.Single(rows.Entries).Value;
        Assert.Equal(new PyInt(35825), Field(row, "typeID"));
        Assert.Equal(new PyInt(65), Field(row, "categoryID"));
        Assert.Equal(new PyInt(6), Field(row, "profileID"));
        Assert.Equal(new PyInt(2), Field(row, "upkeepState"));
        Assert.Same(PyNone.Instance, Field(row, "fuelExpires"));
        var services = Assert.IsType<PyDict>(Field(row, "services"));
        foreach (var id in new[] { 1, 2, 3, 8, 9 })
            Assert.Contains(services.Entries, entry => entry.Key == new PyInt(id) && entry.Value == new PyInt(1));
    }

    [Fact]
    public async Task Both_browser_lists_use_live_manufacturing_state_even_without_an_owner_tax_rate()
    {
        const long corporation = 98000001;
        var states = new JsonObject { ["22"] = ServiceState.Online };
        var row = new JsonObject
        {
            ["typeID"] = 35825,
            ["solarSystemID"] = 30000142,
            ["ownerCorpID"] = corporation,
            ["profileID"] = 7,
            ["state"] = StructureState.ShieldVulnerable,
            ["serviceStates"] = states,
            ["services"] = new JsonObject { ["22"] = ServiceState.Offline },
        };
        var structures = new JsonObject { ["1000000000001"] = row };
        var settings = new JsonObject
        {
            ["19"] = new JsonArray(new JsonObject { ["groupID"] = 0, ["value"] = 0 }),
        };
        var profiles = new JsonObject
        {
            ["7"] = new JsonObject { ["corporationID"] = corporation, ["settingsBySettingID"] = settings },
        };
        var directory = new PersistenceStructureDirectoryReadModel(
            (table, _) => Task.FromResult(table switch
            {
                "structures" => structures,
                "structureProfiles" => profiles,
                _ => new JsonObject(),
            }),
            (_, _) => Task.FromResult(new Affiliation(corporation, null, null)), null!, null,
            corporationStructureDirectoryAccessAsync: (_, _, _) => Task.FromResult(true),
            readActiveStructures: _ => Task.FromResult(structures), hasStandardHullServices: id => id == 35825);

        static PyValue? Manufacturing(PyDict rows) =>
            Assert.IsType<PyDict>(Field(Assert.Single(rows.Entries).Value, "services")).Entries
                .SingleOrDefault(entry => entry.Key == new PyInt(StructureServiceIds.ManufacturingBasic)).Value;

        async Task<PyValue?> CharacterValue() =>
            Manufacturing(await directory.GetMyCharacterStructuresAsync(90000001, 10000002, default));
        async Task<PyValue?> CorporationValue() =>
            Manufacturing(await directory.GetMyCorporationStructuresAsync(90000001, corporation, default));

        Assert.Equal(new PyInt(ServiceState.Online), await CorporationValue());
        Assert.Same(PyNone.Instance, await CharacterValue());
        settings["29"] = new JsonArray(new JsonObject { ["groupID"] = 0, ["value"] = 2.5 });
        Assert.Equal(new PyReal(2.5), await CharacterValue());
        settings["29"] = new JsonArray(new JsonObject { ["groupID"] = 42, ["value"] = 3 });
        Assert.Null(await CharacterValue());
        settings.Remove("29");
        row.Remove("services");
        Assert.Same(PyNone.Instance, await CharacterValue());
        states["22"] = ServiceState.Offline;
        Assert.Null(await CharacterValue());
        Assert.Equal(new PyInt(ServiceState.Offline), await CorporationValue());
    }

    private static PyValue Field(PyValue record, string name) =>
        Assert.Single(Assert.IsType<PyDict>(Assert.IsType<PyObject>(record).Args).Entries,
            entry => entry.Key == new PyStr(name)).Value;
}
