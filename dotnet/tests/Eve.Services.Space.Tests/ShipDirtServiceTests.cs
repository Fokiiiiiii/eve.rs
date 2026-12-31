using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Space;
using Eve.Ships;
using Xunit;

namespace Eve.Services.Space.Tests;

public sealed class ShipDirtServiceTests
{
    [PgFact]
    public async Task Reset_stores_the_bound_own_ship_dirt_timestamp_and_get_reads_the_stored_value_back()
    {
        await using var rig = await Rig.CreateAsync();
        var source = rig.Source;
        var schema = $"ship_dirt_{Guid.NewGuid():N}";
        await PgShipConfigurationStore.MigrateAsync(source, schema);
        try
        {
            const long nowUnixMs = 1_700_000_000_000;
            var store = new PgShipDirtStore(source, schema);
            var service = new ShipService(null!, () => nowUnixMs, ships: rig.Ships, shipDirts: store);
            var character = await rig.NewCharacterAsync();
            var session = await rig.SessionAsync(character);
            var ownShipId = character.ShipId;

            var answer = Assert.IsType<PyTuple>(await CallAsync(service, session, "MachoBindObject", Bind("ResetDirtTimestamp", ownShipId)));
            var filetime = 116444736000000000L + nowUnixMs * 10_000L;
            Assert.Equal(new PyLong(filetime), answer.Items[1]);
            Assert.Equal(filetime, await store.GetAsync(ownShipId));

            // A later clock proves GetDirtTimestamp answers the stored value, not the current time.
            var later = new ShipService(null!, () => nowUnixMs + 5_000, shipDirts: store);
            Assert.Equal(new PyLong(filetime), await CallAsync(later, session, "GetDirtTimestamp", new PyLong(ownShipId)));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Reset_rejects_a_ship_the_caller_does_not_own_and_leaves_its_timestamp_alone()
    {
        await using var rig = await Rig.CreateAsync();
        var source = rig.Source;
        var schema = $"ship_dirt_{Guid.NewGuid():N}";
        await PgShipConfigurationStore.MigrateAsync(source, schema);
        try
        {
            var store = new PgShipDirtStore(source, schema);
            var service = new ShipService(null!, () => 1_700_000_000_000, ships: rig.Ships, shipDirts: store);
            var character = await rig.NewCharacterAsync();
            var session = await rig.SessionAsync(character);
            long foreignShipId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                foreignShipId = await rig.Items.CreateAsync(connection, transaction,
                    new NewItem(Rig.Cockroach, character.CharacterId + 1, Rig.Station, ItemFlags.Hangar, 1, true));
                await transaction.CommitAsync();
            }

            var answer = Assert.IsType<PyTuple>(await CallAsync(service, session, "MachoBindObject", Bind("ResetDirtTimestamp", foreignShipId)));
            Assert.Equal(new PyLong(0), answer.Items[1]);
            Assert.Null(await store.GetAsync(foreignShipId));
        }
        finally
        {
            await using var command = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>The client's <c>MachoBindObject((stationID, groupID), (method, args, kwargs))</c> for a nested call on the ship.</summary>
    private static PyValue[] Bind(string method, long shipId) =>
    [
        Py.Tuple(new PyInt(600), new PyInt(15)),
        Py.Tuple(new PyStr(method), Py.Tuple(new PyLong(shipId)), PyNone.Instance),
    ];

    private static async Task<PyValue> CallAsync(ShipService service, ClientSession session, string method, params PyValue[] args) =>
        await ((IService)service).CallAsync(new ServiceCall { Method = method, Args = [.. args], Session = session, CallId = new PyInt(1) });
}
