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
}
