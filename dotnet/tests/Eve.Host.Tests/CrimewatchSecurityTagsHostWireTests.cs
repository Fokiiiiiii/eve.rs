using Eve.Host;
using Eve.Macho;
using Eve.Inventory;
using Eve.Services;
using Eve.Wallet;
using Eve.Marshal;
using Eve.Services.Crimewatch;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [PgFact]
    public async Task A_security_office_exchanges_the_hangar_tag_and_fee_for_security_status()
    {
        const long station = 60012292;
        const int tagType = 33141;
        await using var rig = await CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        var items = new PgItemStore(rig.Source, rig.InventorySchema);
        long tag;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await new PgWalletStore(rig.Source, rig.WalletSchema).OpenAsync(connection, transaction, character, 10_000_000m, 0);
            tag = await items.CreateAsync(connection, transaction, new NewItem(tagType, character, station, ItemFlags.Hangar, 1, Singleton: false));
            await using var status = new Npgsql.NpgsqlCommand(
                $"INSERT INTO {rig.RelationsSchema}.relations (kind, subject, object, value, since_ms, updated_ms) VALUES ('security_status', $1, 0, -0.5, 1, 1)",
                connection, transaction);
            status.Parameters.Add(new Npgsql.NpgsqlParameter { Value = character });
            await status.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        var session = new ClientSession { CharacterId = character, Sink = new RecordingPacketSink() };
        session.Set("stationid", new PyLong(station));
        var service = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("crimewatch"));
        Assert.Equal(PyNone.Instance, await BoundAtAsync(service, session, station, "ApplyTagsForSecStatus", new PyReal(0), new PyReal(-0.5)));
        Assert.Null(await items.GetAsync(tag));
        Assert.Equal(4_000_000m, await BalanceAsync(rig, character));
        var stationOwnerId = (await Eve.Universe.StationCatalog.LoadAsync(new Eve.Sde.SdeReader(rig.Source)))
            .All.Single(candidate => candidate.Id == station).OwnerId;
        var fee = Assert.Single(await new WalletTransactions(rig.Source, rig.WalletSchema).JournalAsync(character), entry => entry.RefTypeId == 117);
        Assert.Equal(stationOwnerId, fee.CounterpartyId);
        Assert.Equal((long?)station, fee.ReferenceId);
        Assert.Equal(1, await ScalarAsync(rig,
            $"SELECT count(*) FROM {rig.RelationsSchema}.relations WHERE kind = 'security_status' AND subject = {character} AND object = 0 AND value = 0"));
    }
}

public partial class HostServerTests
{
    [Theory]
    [InlineData(1000125, 0.03, true)]
    [InlineData(1000137, 0.44, true)]
    [InlineData(1000125, 0.45, false)]
    [InlineData(1000137, 0, false)]
    [InlineData(1000001, 0.2, false)]
    public void Security_office_requires_a_low_security_station_of_an_eligible_owner(long owner, double security, bool eligible)
    {
        var station = new Eve.Universe.Station(1, 1, "", owner, "", null, "", 0, 0, 1, "", 1, "", 1, "", security, 0, 0);
        Assert.Equal(eligible, CharacterServicesComposition.IsSecurityOfficeStation(station));
    }

    [Fact]
    public async Task Crimewatch_bound_apply_tags_for_security_status_uses_the_registered_wire_route()
    {
        const long characterId = 90000001;
        var applied = new TaskCompletionSource<(double Requested, double Current)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new CrimewatchService(null!, null!, () => 1_800_000_000_000)
        {
            ApplySecurityTagsAsync = (call, requested, current, _) =>
            {
                Assert.Equal(characterId, call.Session.CharacterId);
                applied.TrySetResult((requested, current));
                return ValueTask.CompletedTask;
            },
        };
        Start(strictRpc: true,
            configure: registry => registry.Register(service),
            sessionOpened: session =>
            {
                session.CharacterId = characterId;
                session.Set("charid", new PyLong(characterId));
            });

        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        await front.ReceiveAsync();
        var kwargs = new PyDict([new KeyValuePair<PyValue, PyValue>(
            new PyStr("machoVersion"), new PyInt(1))]);
        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
            Packets.CallWithKwargs(open, 1, "crimewatch", "MachoBindObject",
                new PyTuple([new PyTuple([new PyInt(30000142), new PyInt(1)]), PyNone.Instance]), kwargs))));
        var bind = MarshalCodec.Decode(Assert.IsType<Send>(await front.ReceiveAsync()).Payload);
        var binding = Assert.IsType<PyTuple>(Result(bind));
        var oid = BoundObjects.ExtractName(Assert.IsType<PySubStruct>(binding.Items[0]))!;

        await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
            Packets.BoundCall(open, 2, oid, "ApplyTagsForSecStatus",
                new PyTuple([new PyReal(0), new PyReal(-1)]), kwargs))));
        var reply = MarshalCodec.Decode(Assert.IsType<Send>(await front.ReceiveAsync()).Payload);
        Assert.Equal(MachoMessage.CallRsp, Assert.IsType<MachoPacket>(MachoPacket.Decode(reply)).Type);
        Assert.Equal(PyNone.Instance, Result(reply));
        Assert.Equal((0d, -1d), await applied.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }
}
