using Eve.Marshal;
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
        var reads = 0;
        var scans = new ProbeScanWarpAuthority();
        var model = new DeadspaceMapReadModel((_, _) =>
        {
            reads++;
            return Task.FromResult(active);
        }, new SiteTemplates([template]), scans, () => now);
        var pilot = new ClientSession { CharacterId = 101 };
        var visitor = new ClientSession { CharacterId = 102 };
        pilot.Set("solarsystemid2", new PyInt(system));
        visitor.Set("solarsystemid2", new PyInt(system));
        scans.Record(pilot, system,
            [new ScanResultRow(1, 3, 502, 1, 1136, 1, 1, position, 0, true, "ABC-123")]);
        Assert.Same(PyNone.Instance, await model.ComplexesAsync(visitor, CancellationToken.None));

        var rows = Assert.IsType<PyList>(await model.ComplexesAsync(pilot, CancellationToken.None));
        var row = Assert.IsType<PyTuple>(Assert.Single(rows.Items));
        Assert.Equal(new PyValue[] { new PyInt(system), new PyInt(101), new PyInt(6), new PyWString("Test Complex") }, row.Items);
        Assert.Equal(1, reads);

        active = [active[0] with { Code = "XYZ-789" }];
        now += 5_001;
        Assert.Same(PyNone.Instance, await model.ComplexesAsync(pilot, CancellationToken.None));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Agent_map_lists_catalogued_in_space_dungeons_once()
    {
        const int system = 30_000_142;
        var agent = new AgentMissionAgentData(1, 1, 1, 1, null, 1, false, true, null, false, "", "",
            null, null, null, system, 101, 1, 1);
        var catalog = DungeonEditorCatalog.Empty with
        {
            Dungeons = [new DungeonEditorDungeon(101, null, "Test Agent Complex", null, null)],
        };
        var result = DeadspaceMapReadModel.Agents(
            [agent, agent with { AgentId = 2 }, agent with { AgentId = 3, IsInSpace = false, DungeonId = 102 }], catalog);
        var rows = Assert.IsType<PyList>(result);
        var row = Assert.IsType<PyTuple>(Assert.Single(rows.Items));
        Assert.Equal(new PyValue[] { new PyInt(system), new PyInt(101), PyNone.Instance, new PyWString("Test Agent Complex") }, row.Items);

        var translated = Assert.IsType<PyList>(DeadspaceMapReadModel.Agents(
            [agent], DungeonEditorCatalog.Empty, _ => "Complexe"));
        var translatedRow = Assert.IsType<PyTuple>(Assert.Single(translated.Items));
        Assert.Equal(new PyWString("Complexe"), translatedRow.Items[3]);
    }
}
