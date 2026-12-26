using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Space;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [PgFact]
    public async Task The_recorded_final_blow_awards_one_mark_to_its_hull_until_repackaged()
    {
        await using var rig = await CharacterHostRig.CreateAsync();
        var victimId = await rig.CreateCharacterAsync();
        var killerId = await rig.CreateCharacterAsync();
        var assistantId = await rig.CreateCharacterAsync();
        var victim = (await rig.Characters.GetAsync(victimId))!;
        var victimShip = await GiveItemAsync(rig, victimId, 587, rig.Station, ItemFlags.Hangar, singleton: true);
        var killerShip = await GiveItemAsync(rig, killerId, 587, rig.Station, ItemFlags.Hangar, singleton: true);
        var assistantShip = await GiveItemAsync(rig, assistantId, 587, rig.Station, ItemFlags.Hangar, singleton: true);
        var kill = new ShipKillmailEvent(victimId, victim.CorporationId, 0, 0, victimShip, 587,
            victim.SolarSystemId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 100, killerShip,
            [
                new ShipKillmailAttacker(assistantId, 0, 0, 0, assistantShip, 587, 216, 90, null, 1),
                new ShipKillmailAttacker(killerId, 0, 0, 0, killerShip, 587, 216, 10, null, 2),
            ], [], BountyClaimed: 0);

        for (var duplicate = 0; duplicate < 2; duplicate++)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Events.PublishOnceInTransactionAsync(connection, transaction, ShipKillmailEvent.Topic, kill,
                $"ship:{victimShip}");
            await transaction.CommitAsync();
        }

        var session = new ClientSession { SessionId = 92_004, CharacterId = killerId, Sink = new RecordingPacketSink() };
        session.Set("stationid", new PyLong(rig.Station));
        var counter = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("shipKillCounter"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!(await NoticesAsync(rig, killerId)).Any(notice => (int?)notice["typeID"] == 141))
            await Task.Delay(50, deadline.Token);

        await using var store = new Eve.GameStore.PersistenceStore(rig.Source, rig.GameStoreSchema);
        Task<int> ReadMarks() => Eve.Host.Persistence.Killmails.PersistenceShipKillMarks.ReadCountAsync(store, killerShip, deadline.Token);
        Assert.Equal(1, await ReadMarks());
        Assert.Equal(new PyInt(1), await CallAsync(counter, "GetItemKillCountPlayer", session, new PyLong(killerShip)));
        Assert.Equal(new PyInt(0), await CallAsync(counter, "GetItemKillCountPlayer", session, new PyLong(assistantShip)));
        var items = new PgItemStore(rig.Source, rig.InventorySchema);
        await SetShipAsync(rig, assistantId, assistantShip);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await items.MoveToOwnerAsync(connection, transaction, killerShip, assistantId, rig.Station, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }
        var recipient = new ClientSession { SessionId = 92_005, CharacterId = assistantId, Sink = new RecordingPacketSink() };
        recipient.Set("stationid", new PyLong(rig.Station));
        Assert.Equal(new PyInt(1), await CallAsync(counter, "GetItemKillCountPlayer", recipient, new PyLong(killerShip)));

        var repackaging = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("repackagingSvc"));
        var request = new PyDict([new(new PyLong(rig.Station), Py.List(Py.Tuple(new PyLong(killerShip), new PyLong(rig.Station))))]);
        await CallAsync(repackaging, "RepackageItems", recipient, request);
        Assert.Equal(0, await ReadMarks());
        Assert.False((await items.GetAsync(killerShip))!.Singleton);
        Assert.Equal(new PyInt(0), await CallAsync(counter, "GetItemKillCountPlayer", session, new PyLong(killerShip)));
    }
}
