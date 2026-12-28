using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space.Scanning;
using Eve.Services.Space.Sites;

namespace Eve.Host.Tests;

public sealed class DeadspaceMapTests
{
    [Fact]
    public async Task Complexes_require_pilot_discovery_and_share_a_short_lived_site_snapshot()
    {
        const int system = 30_000_142;
        var position = new double[] { 1, 2, 3 };
        var now = 1_000L;
        var template = new SiteTemplate("ded", 101, "Test Complex", SiteTemplate.Signature, "combat", 3,
            ["lowsec"], null, null, null, null, [], []) { Rating = 6 };
        IReadOnlyList<SiteRecord> active =
        [
            new(1, system, SiteTemplate.Signature, 0, "ded", "ABC-123", position, 10_000),
            new(2, system, SiteTemplate.Signature, 1, "ded", "DEF-456", position, 10_000),
        ];
        var catalog = DungeonCatalog(
            (101, """{"name":{"en":"Test Complex","fr":"Site d'essai","de":" "}}"""));
        var reads = 0;
        var scans = new ProbeScanWarpAuthority();
        var model = new DeadspaceMapReadModel((_, _) =>
        {
            reads++;
            return Task.FromResult(active);
        }, new SiteTemplates([template]), scans, () => now, catalog.ReadEditorCatalogAsync);
        var pilot = new ClientSession { CharacterId = 101 };
        var visitor = new ClientSession { CharacterId = 102 };
        pilot.Set("solarsystemid2", new PyInt(system));
        visitor.Set("solarsystemid2", new PyInt(system));
        scans.Record(pilot, system,
            [new ScanResultRow(1, 3, 502, 1, 1136, 1, 1, position, 0, true, "ABC-123")]);
        Assert.Same(PyNone.Instance, await model.ComplexesAsync(visitor, "fr", CancellationToken.None));

        async Task AssertNameAsync(string language, string expected)
        {
            var rows = Assert.IsType<PyList>(await model.ComplexesAsync(pilot, language, CancellationToken.None));
            var row = Assert.IsType<PyTuple>(Assert.Single(rows.Items));
            Assert.Equal(new PyValue[] { new PyInt(system), new PyInt(101), new PyInt(6), new PyWString(expected) }, row.Items);
        }

        await AssertNameAsync("fr", "Site d'essai");
        await AssertNameAsync("de", "Test Complex");
        await AssertNameAsync("en", "Test Complex");
        Assert.Equal(1, reads);

        active = [active[0] with { Code = "XYZ-789" }];
        now += 5_001;
        Assert.Same(PyNone.Instance, await model.ComplexesAsync(pilot, "fr", CancellationToken.None));
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task Agent_map_localizes_catalogued_in_space_dungeons_and_keeps_fallbacks()
    {
        const int system = 30_000_142;
        var agent = new AgentMissionAgentData(1, 1, 1, 1, null, 1, false, true, null, false, "", "",
            null, null, null, system, 101, 1, 1);
        var catalog = await DungeonCatalog(
            (101, """{"name":{"en":"Test Agent Complex","fr":"Complexe agent"}}"""))
            .ReadEditorCatalogAsync(CancellationToken.None);
        AgentMissionAgentData[] agents =
        [
            agent,
            agent with { AgentId = 2 },
            agent with { AgentId = 3, IsInSpace = false, DungeonId = 102 },
        ];

        void AssertName(DungeonEditorCatalog source, string language, string expected)
        {
            var rows = Assert.IsType<PyList>(DeadspaceMapReadModel.Agents(agents, source, language, _ => "Agent fallback"));
            var row = Assert.IsType<PyTuple>(Assert.Single(rows.Items));
            Assert.Equal(new PyValue[] { new PyInt(system), new PyInt(101), PyNone.Instance, new PyWString(expected) }, row.Items);
        }

        AssertName(catalog, "fr", "Complexe agent");
        AssertName(catalog, "de", "Test Agent Complex");
        AssertName(DungeonEditorCatalog.Empty, "fr", "Agent fallback");
    }

    private static PersistenceDungeonReadModel DungeonCatalog(params (long Id, string Json)[] rows)
    {
        var dungeons = rows.Select(row =>
        {
            using var document = JsonDocument.Parse(row.Json);
            return new SdeRow(row.Id, document.RootElement.Clone());
        }).ToArray();
        return new PersistenceDungeonReadModel(
            (table, _) => Task.FromResult<IReadOnlyList<SdeRow>>(table == "dungeons" ? dungeons : []),
            (_, _) => Task.FromResult<IReadOnlyList<Eve.Content.ContentInstance>>([]),
            (_, _) => Task.FromResult(new JsonObject()), () => 0);
    }
}
