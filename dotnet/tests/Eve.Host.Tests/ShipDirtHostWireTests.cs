using Eve.Data;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Space;
using Eve.Ships;
using Npgsql;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [PgFact]
    public async Task Reset_dirt_timestamp_persists_and_get_dirt_timestamp_reads_it_through_the_registered_host_wire()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ToConnectionString(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = $"ship_dirt_host_{Guid.NewGuid():N}";
        await PgShipConfigurationStore.MigrateAsync(source, schema);
        var store = new PgShipDirtStore(source, schema);
        var inventorySchema = $"{schema}_items";
        await PgItemStore.MigrateAsync(source, inventorySchema);
        var items = new PgItemStore(source, inventorySchema);
        const long owner = 90_081;
        const int shipType = 587;
        var statics = new DogmaStatic([], [], [new TypeDef(shipType, 25, 6, new Dictionary<int, double>(), [], "Frigate")]);
        var ships = new CharacterShips(source, statics, null!, items, null!, null!);
        long shipId;
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            shipId = await items.CreateAsync(connection, transaction, new NewItem(shipType, owner, 600, ItemFlags.Hangar, 1, true));
            await transaction.CommitAsync();
        }
        Start(
            configure: registry => registry.Register(new ShipService(null!, () => FixedNowMs, ships: ships, shipDirts: store)),
            sessionOpened: opened =>
            {
                opened.CharacterId = owner;
                opened.Set("stationid", new PyInt(600));
                opened.Set("shipid", new PyLong(shipId + 1));
            });

        try
        {
            var front = await Handshaken(await ConnectAsync());
            var open = Open();
            await front.SendAsync(open);
            await front.ReceiveAsync();

            var nestedReset = new PyTuple(
            [
                new PyTuple([new PyInt(600), new PyInt(15)]),
                new PyTuple([new PyStr("ResetDirtTimestamp"), new PyTuple([new PyLong(shipId)]), PyNone.Instance]),
            ]);
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.CallWithKwargs(open, 1, "ship", "MachoBindObject", nestedReset, PyNone.Instance))));
            var reset = Assert.IsType<PyTuple>(Result(MarshalCodec.Decode(
                Assert.IsType<Send>(await front.ReceiveAsync()).Payload)));
            var filetime = Py.FileTimeFromUnixMs(FixedNowMs);
            Assert.Equal(new PyLong(filetime), reset.Items[1]);
            Assert.Equal((long?)filetime, await store.GetAsync(shipId));

            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.Call(open, 2, "ship", "GetDirtTimestamp", new PyLong(shipId)))));
            var read = Result(MarshalCodec.Decode(Assert.IsType<Send>(await front.ReceiveAsync()).Payload));
            Assert.Equal(new PyLong(filetime), read);
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA {schema}, {inventorySchema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }
}
