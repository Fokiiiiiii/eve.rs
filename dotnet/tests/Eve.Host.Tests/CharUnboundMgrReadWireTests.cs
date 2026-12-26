using Eve.Characters;
using Eve.Host;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.CharacterSelect;

namespace Eve.Host.Tests;

public partial class HostServerTests
{
    [Fact]
    public async Task Char_unbound_mgr_stateless_reads_and_validation_toggle_are_registered_on_the_host()
    {
        var catalog = new CreationCatalog(
            [new Race(1, 601, "Ibis")],
            [new Bloodline(1, 1)],
            [
                new StarterLocation(1000045, null, 60000610, 30002775, 20000406, 10000033),
                new StarterLocation(1000044, null, 60000611, 30002775, 20000406, 10000033),
            ]);
        var service = new CharUnboundMgrService(
            null!, null!, null!, null!, null!, null!, catalog, null!, [],
            new Random(1), readTakenNameKeys: (_, _) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));

        var machoVersion = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("machoVersion"), new PyInt(1)),
        ]);
        Start(
            configure: registry => registry.Register(service),
            sessionOpened: session => session.Set("accountRole", new PyLong(GameMasterRoles.Programmer | GameMasterRoles.Qa)));
        var front = await Handshaken(await ConnectAsync());
        var open = Open();
        await front.SendAsync(open);
        _ = await front.ReceiveAsync();

        async Task<PyValue> CallAsync(long callId, string method, PyValue? args = null)
        {
            await front.SendAsync(new Packet(open.SessionId, MarshalCodec.Encode(
                Packets.CallWithKwargs(open, callId, "charUnboundMgr", method, args ?? new PyTuple([]), machoVersion))));
            var send = Assert.IsType<Send>(await front.ReceiveAsync());
            var decoded = MarshalCodec.Decode(send.Payload);
            var packet = Assert.IsType<MachoPacket>(MachoPacket.Decode(decoded));
            Assert.Equal(MachoMessage.CallRsp, packet.Type);
            return Result(decoded)!;
        }

        Assert.Equal(new PyList([]), await CallAsync(1, "GetCohortsForUser"));
        Assert.Equal(new PyList([new PyInt(30002775)]), await CallAsync(2, "GetQAStarterSystemIDs"));
        Assert.Equal(PyBool.False, await CallAsync(3, "ToggleValidation"));
        Assert.Equal(PyBool.True, await CallAsync(4, "ToggleValidation"));
        var name = Assert.IsType<PyBytes>(await CallAsync(5, "GetValidRandomName", Py.Tuple(new PyInt(1))));
        Assert.NotEmpty(System.Text.Encoding.UTF8.GetString(name.Value.Span));
    }

    [Fact]
    public async Task Random_name_rpc_returns_a_checked_candidate_after_the_race_pool_is_taken()
    {
        var checkedNames = new HashSet<string>(StringComparer.Ordinal);
        var batchCount = 0;
        string? availableKey = null;
        var service = new CharUnboundMgrService(
            null!, null!, null!, null!, null!, null!, null!, null!, [],
            new Random(7), readTakenNameKeys: (keys, _) =>
            {
                batchCount++;
                Assert.All(keys, key => Assert.True(checkedNames.Add(key)));
                if (batchCount == 1)
                    return Task.FromResult<IReadOnlySet<string>>(keys.ToHashSet(StringComparer.Ordinal));

                availableKey = keys[^1];
                return Task.FromResult<IReadOnlySet<string>>(keys.SkipLast(1).ToHashSet(StringComparer.Ordinal));
            });
        var call = new ServiceCall { Method = "GetValidRandomName", Args = [new PyInt(4)], Session = new ClientSession() };

        var name = Assert.IsType<PyStr>(await service.GetValidRandomName(call)).Value;

        Assert.Equal(2, batchCount);
        Assert.Equal(availableKey, CharacterNames.Key(name));
        Assert.Equal(NameCheck.Valid, CharacterNames.Validate(name));
        Assert.True(char.IsAsciiDigit(name[^1]));
    }
}
