using System.Text.Json.Nodes;
using System.Xml.Linq;
using Eve.Host.Persistence.Killmails;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Corporations;
using Eve.Services.Space;
using Eve.Ships;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Theory]
    [InlineData(587)]
    [InlineData(670)]
    public void Self_destruct_has_a_displayable_final_blow_without_a_character_claim(int shipType)
    {
        var kill = new ShipKillmailEvent(1, 98_000_001, 0, 0, 10, shipType, 30_000_001, 1, 0, 0, [], [],
            SelfDestructed: true);
        var (final, others) = PersistenceShipKillmailRecorder.SummarizeAttackers(kill);

        Assert.NotNull(final);
        Assert.Equal(shipType, final.ShipTypeId);
        Assert.Equal(kill.CorporationId, final.CorporationId);
        Assert.Null(final.CharacterId);
        Assert.Equal(0d, final.DamageDone);
        Assert.Empty(others);
        Assert.Null(PersistenceShipKillmailRecorder.SummarizeAttackers(kill with { SelfDestructed = false }).Final);
    }

    [Fact]
    public void Damage_is_merged_by_character_and_preserves_the_last_weapons_credit()
    {
        var kill = new ShipKillmailEvent(1, 98_000_001, 0, 0, 10, 587, 30_000_001, 1, 201, 20,
            [Attacker(2, 20, 101, 60, 1), Attacker(3, 30, 102, 70, 2),
                Attacker(2, 20, 103, 40, 4), Attacker(3, 30, 104, 10, 3),
                Attacker(4, 20, 103, 21, 0)], []);
        var (final, others) = PersistenceShipKillmailRecorder.SummarizeAttackers(kill);

        Assert.NotNull(final);
        Assert.Equal((2L, 103, 100d), (final.CharacterId!.Value, final.WeaponTypeId, final.DamageDone));
        Assert.Collection(others,
            attacker => Assert.Equal((3L, 102, 80d), (attacker.CharacterId!.Value, attacker.WeaponTypeId, attacker.DamageDone)),
            attacker => Assert.Equal((4L, 103, 21d), (attacker.CharacterId!.Value, attacker.WeaponTypeId, attacker.DamageDone)));
    }

    [Fact]
    public void Kill_blob_preserves_blueprint_copies_and_separates_container_quantities_by_disposition()
    {
        var inventory = DeathOutcome.ResolveWithItems(
            [new DeathNode(20, 100, ItemFlags.Cargo, true, 1,
                [new DeathNode(21, 200, ItemFlags.Cargo, true, 1, [], BlueprintCopy: true)])],
            "blueprint", new DeathOptions(ForceAllDestroyed: true));
        var blueprint = Assert.Single(Assert.Single(inventory.Items).Contents);
        Assert.True(blueprint.BlueprintCopy);

        var container = new ShipDeathItem(100, ItemFlags.Cargo, true, 0, 1,
            [new ShipDeathItem(blueprint.TypeId, blueprint.Flag, blueprint.Singleton, 0, 1, [], blueprint.BlueprintCopy),
                new ShipDeathItem(300, ItemFlags.Cargo, false, 40, 60, [])]);
        var record = new JsonObject { ["items"] = new JsonArray(PersistenceShipKillmailRecorder.ItemRecord(container)) };
        var entries = XElement.Parse("<doc>" + PersistenceShipKillmailRecorder.BuildKillBlob(record) + "</doc>")
            .Element("items")!.Elements("i").ToArray();

        Assert.Equal(2, entries.Length);
        Assert.Equal(1L, (long?)entries[0].Attribute("x"));
        Assert.Equal(2, (int?)entries[0].Elements("i").Single(item => (int?)item.Attribute("t") == 200).Attribute("s"));
        var destroyed = entries[0].Elements("i").Single(item => (int?)item.Attribute("t") == 300);
        Assert.Equal(60L, (long?)destroyed.Attribute("x"));
        Assert.Null(destroyed.Attribute("d"));
        Assert.Equal(300, (int?)entries[1].Attribute("t"));
        Assert.Equal(40L, (long?)entries[1].Attribute("d"));
        Assert.Null(entries[1].Attribute("x"));
    }

    [Fact]
    public async Task History_and_detail_use_whole_damage_points_and_new_reports_preserve_attributed_totals()
    {
        var (total, final, others) = PersistenceShipKillmailRecorder.RoundDamage(20, 9.25, [Attacker(2, 20, 101, 10.75, 1)]);
        Assert.Equal((20, 9), (total, final));
        Assert.Equal(11, Assert.Single(others));
        var untracked = PersistenceShipKillmailRecorder.RoundDamage(25.9, 9.25, [Attacker(2, 20, 101, 10.75, 1)]);
        Assert.Equal(25, untracked.Total);
        Assert.Equal(20, untracked.Final + Assert.Single(untracked.Attackers));

        var legacy = new JsonObject { ["killID"] = 10, ["victimDamageTaken"] = 20.75, ["finalDamageDone"] = 9.25 };
        var service = new WarStatisticMgrService((_, _) => ValueTask.FromResult<JsonObject?>(legacy));
        var detail = await service.GetKillMail(new ServiceCall
        {
            Method = "GetKillMail", Args = [new PyInt(10)], Session = new ClientSession(),
        });
        var detailFields = WarKeyValFields(Assert.IsType<PyObject>(detail));
        var personal = Assert.IsType<PyPackedRow>(Assert.Single(CharacterServicesComposition.PackRecentShipKillmails([(10L, legacy)])));
        var corp = Assert.IsType<PyObjectEx>(CorporationWire.KillmailCRowset(
            [Py.JsonNodeToPyValue(legacy, JsonIntegerWireType.Compact)]));
        var corporation = Assert.IsType<PyPackedRow>(Assert.Single(corp.List));

        foreach (var (field, points) in new[] { ("victimDamageTaken", 20), ("finalDamageDone", 9) })
        {
            Assert.Equal(new PyInt(points), detailFields[field]);
            Assert.Equal(detailFields[field], personal.Fields().Single(entry => entry.Key == field).Value);
            Assert.Equal(detailFields[field], corporation.Fields().Single(entry => entry.Key == field).Value);
        }
    }

    private static ShipKillmailAttacker Attacker(long character, long ship, int weapon, double damage, long time) =>
        new(character, 98_000_001, 0, 0, ship, 587, weapon, damage, null, time);
}
