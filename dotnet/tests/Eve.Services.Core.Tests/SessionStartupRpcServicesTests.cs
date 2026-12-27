using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Ships;

namespace Eve.Services.Core.Tests;

public sealed class SessionStartupRpcServicesTests
{
    [Fact]
    public async Task Chat_authentication_refuses_client_arguments_before_provider_or_token_creation()
    {
        var providerCalls = 0;
        IService service = new ChatAuthenticationService(tokenProvider: (_, _, _) =>
        {
            providerCalls++;
            return ValueTask.FromResult<string?>("token");
        });
        var session = new ClientSession { CharacterId = 20 };
        foreach (var call in new[]
        {
            new ServiceCall { Method = "GetAuthenticationToken", Args = [new PyInt(20)], Session = session },
            new ServiceCall { Method = "GetAuthenticationToken", Args = [], Kwargs = Py.Dict(("characterID", new PyInt(20))), Session = session },
        })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal("CHAT_AUTHENTICATION_ARGUMENTS_INVALID", error.Error.UserErrorMessage);
        }

        Assert.Equal(0, providerCalls);
        Assert.Null(session.Get("chatAuthenticationToken"));
    }

    [Fact]
    public async Task Chat_authentication_reads_session_tokens_then_uses_the_typed_provider()
    {
        var session = new ClientSession();
        session.Set("charid", new PyInt(20));
        session.Set("chatAuthenticationToken", new PyStr(""));
        session.Set("xmppAuthenticationToken", PyNone.Instance);
        session.Set("chatAuthenticationTokensByCharacterID", Py.Dict(("20", new PyStr("session-token"))));
        IService wiredFromSession = new ChatAuthenticationService();

        Assert.True(wiredFromSession.HasMethod("GetAuthenticationToken"));
        Assert.Equal(new PyStr("session-token"), await wiredFromSession.CallAsync(Call(
            wiredFromSession, "GetAuthenticationToken", session)));

        var providerSession = new ClientSession();
        providerSession.Set("charid", new PyInt(20));
        var providerCalls = 0;
        IService futureWired = new ChatAuthenticationService(tokenProvider: (caller, characterId, _) =>
        {
            Assert.Same(providerSession, caller);
            Assert.Equal(20, characterId);
            providerCalls++;
            return ValueTask.FromResult<string?>("provider-token");
        });
        Assert.Equal(new PyStr("provider-token"), await futureWired.CallAsync(Call(
            futureWired, "GetAuthenticationToken", providerSession)));
        Assert.Equal(1, providerCalls);
        IService empty = new ChatAuthenticationService();
        var activeSession = new ClientSession();
        activeSession.CharacterId = 21;
        var issued = Assert.IsType<PyStr>(await empty.CallAsync(Call(empty, "GetAuthenticationToken", activeSession)));
        Assert.Equal(64, issued.Value.Length);
        Assert.Matches("^[0-9a-f]{64}$", issued.Value);
        Assert.Equal(issued, activeSession.Get("chatAuthenticationToken"));
        Assert.Equal(issued, await empty.CallAsync(Call(empty, "GetAuthenticationToken", activeSession)));
        Assert.Same(PyNone.Instance, await empty.CallAsync(
            Call(empty, "GetAuthenticationToken", new ClientSession())));
    }

    [Fact]
    public async Task Jump_timers_return_the_three_filetime_slots_and_only_read_the_active_character()
    {
        var session = new ClientSession();
        session.Set("charid", new PyInt(20));
        long observedCharacter = 0;
        IService service = new JumpTimersService((characterId, _) =>
        {
            observedCharacter = characterId;
            return ValueTask.FromResult<JumpTimerState?>(new(101, 202, 303));
        });

        var result = Assert.IsType<PyTuple>(await service.CallAsync(Call(
            service, "GetTimers", session, [new PyInt(20)])));
        Assert.Equal(20, observedCharacter);
        Assert.Equal(new PyTuple([new PyLong(101), new PyLong(202), new PyLong(303)]), result);

        IService emptyTimers = new JumpTimersService();
        var empty = Assert.IsType<PyTuple>(await emptyTimers.CallAsync(
            Call(emptyTimers, "GetTimers", session, [new PyInt(20)])));
        Assert.Equal(new PyTuple([PyNone.Instance, PyNone.Instance, PyNone.Instance]), empty);
    }

    [Fact]
    public async Task Jump_timers_refuse_malformed_or_foreign_character_ids_before_reading()
    {
        var readCalls = 0;
        IService service = new JumpTimersService((_, _) =>
        {
            readCalls++;
            return ValueTask.FromResult<JumpTimerState?>(new(1, 2, 3));
        });
        var session = new ClientSession { CharacterId = 20 };
        foreach (var call in new[]
        {
            new ServiceCall { Method = "GetTimers", Args = [], Session = session },
            new ServiceCall { Method = "GetTimers", Args = [new PyInt(20), new PyInt(21)], Session = session },
            new ServiceCall { Method = "GetTimers", Args = [new PyInt(20)], Kwargs = Py.Dict(("characterID", new PyInt(20))), Session = session },
        })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal("JUMP_TIMER_ARGUMENTS_INVALID", error.Error.UserErrorMessage);
        }

        var foreign = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(new ServiceCall
        {
            Method = "GetTimers",
            Args = [new PyInt(21)],
            Session = session,
        }).AsTask());
        Assert.Equal("JUMP_TIMER_CHARACTER_INVALID", foreign.Error.UserErrorMessage);

        var wrongType = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(new ServiceCall
        {
            Method = "GetTimers",
            Args = [new PyReal(20)],
            Session = session,
        }).AsTask());
        Assert.Equal("JUMP_TIMER_CHARACTER_INVALID", wrongType.Error.UserErrorMessage);
        Assert.Equal(0, readCalls);
    }

    [Fact]
    public async Task Dynamic_bounty_returns_the_reference_disabled_pair_or_the_wired_state()
    {
        var session = new ClientSession();
        session.Set("solarsystemid", new PyInt(30000142));
        session.Set("solarsystemid2", new PyInt(30000144));
        IService empty = new DynamicBountyMgrService();
        Assert.Equal(new PyTuple([new PyReal(1), PyBool.False]), await empty.CallAsync(
            Call(empty, "GetOutputForClientSolarSystem", session)));

        long? observedSystem = null;
        IService wired = new DynamicBountyMgrService((systemId, _) =>
        {
            observedSystem = systemId;
            return ValueTask.FromResult<DynamicBountyState?>(new(1.5, true));
        });
        Assert.Equal(new PyTuple([new PyReal(1.5), PyBool.True]), await wired.CallAsync(
            Call(wired, "GetOutputForClientSolarSystem", session)));
        Assert.Equal(30000144, observedSystem);
    }

    [Fact]
    public async Task Dynamic_bounty_read_refuses_client_arguments_before_callback()
    {
        var callbackCalls = 0;
        IService service = new DynamicBountyMgrService((_, _) =>
        {
            callbackCalls++;
            return ValueTask.FromResult<DynamicBountyState?>(new(1, true));
        });
        var session = new ClientSession();
        session.Set("solarsystemid", new PyInt(30000142));
        foreach (var call in new[]
        {
            new ServiceCall { Method = "GetOutputForClientSolarSystem", Args = [new PyInt(30000142)], Session = session },
            new ServiceCall { Method = "GetOutputForClientSolarSystem", Args = [], Kwargs = Py.Dict(("solarSystemID", new PyInt(30000142))), Session = session },
        })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CallAsync(call).AsTask());
            Assert.Equal("DYNAMIC_BOUNTY_ARGUMENTS_INVALID", error.Error.UserErrorMessage);
        }

        Assert.Equal(0, callbackCalls);
    }

    [Fact]
    public async Task Season_client_events_are_forwarded_and_return_none()
    {
        var session = new ClientSession();
        SeasonClientEvent? observed = null;
        IService service = new SeasonManagerService((clientEvent, caller, _) =>
        {
            Assert.Same(session, caller);
            observed = clientEvent;
            return ValueTask.CompletedTask;
        });
        var extra = Py.KeyVal(("typeID", new PyInt(34)));
        var result = await service.CallAsync(new ServiceCall
        {
            Method = "process_client_event",
            Args = [new PyStr("mission_completed")],
            Kwargs = Py.Dict(("extra_data", extra), ("amount", new PyReal(3.5))),
            Session = session,
        });

        Assert.Same(PyNone.Instance, result);
        Assert.Equal(new PyStr("mission_completed"), observed!.EventType);
        Assert.Equal(extra, observed.ExtraData);
        Assert.Equal(new PyReal(3.5), observed.Amount);
        Assert.True(service.HasMethod("process_client_event"));
        IService emptySeason = new SeasonManagerService();
        var unavailable = await Assert.ThrowsAsync<InvalidOperationException>(() => emptySeason.CallAsync(new ServiceCall
        {
            Method = "process_client_event",
            Args = [new PyStr("mission_completed")],
            Kwargs = Py.Dict(("extra_data", extra)),
            Session = session,
        }).AsTask());
        Assert.Equal("The season progression provider is missing.", unavailable.Message);
    }

    [Fact]
    public void Jump_timers_keep_their_original_start_after_reconnecting()
    {
        const long nowMs = 1_790_646_377_000;
        var state = new JumpFatigueState(nowMs + 900_000, nowMs - 1, nowMs - 2_700_000);
        var timers = Assert.IsType<JumpTimerState>(JumpTimerReads.FromFatigue(state, nowMs));
        Assert.Null(timers.JumpActivation);
        Assert.Equal(Py.FileTimeFromUnixMs(nowMs + 900_000), timers.JumpFatigue);
        Assert.Equal(Py.FileTimeFromUnixMs(nowMs - 2_700_000), timers.LastUpdated);
        Assert.Equal(Py.FileTimeFromUnixMs(nowMs), JumpTimerReads.FromFatigue(state with { UpdatedAtMs = 0 }, nowMs)!.LastUpdated);
    }

    [PgFact]
    public async Task Jump_timers_read_the_fatigue_the_jumps_wrote_to_postgres_and_fall_back_only_without_a_row()
    {
        const long nowMs = 1_790_646_377_000;
        const int jumper = 2_001_001, expired = 2_001_002, idle = 2_001_003;
        var source = Npgsql.NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "jt_" + Guid.NewGuid().ToString("N")[..12];
        await PgSpaceItemStore.MigrateAsync(source, schema);
        var store = new PgJumpFatigueStore(source, schema);
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await store.SaveAsync(connection, transaction, jumper, new JumpFatigueState(nowMs + 600_000, nowMs + 120_000, nowMs - 90_000));
            await store.SaveAsync(connection, transaction, expired, new JumpFatigueState(nowMs - 1, nowMs - 1));
            await transaction.CommitAsync();
        }
        ReadJumpTimersCallback legacy = (_, _) => ValueTask.FromResult<JumpTimerState?>(new(101, 202, 303));
        IService service = new JumpTimersService(JumpTimerReads.Create(store, () => nowMs, legacy));

        var fresh = Assert.IsType<PyTuple>(await service.CallAsync(Call(service, "GetTimers", SessionOf(jumper), [new PyInt(jumper)])));
        Assert.Equal(new PyTuple([
            new PyLong(Py.FileTimeFromUnixMs(nowMs + 120_000)),
            new PyLong(Py.FileTimeFromUnixMs(nowMs + 600_000)),
            new PyLong(Py.FileTimeFromUnixMs(nowMs - 90_000)),
        ]), fresh);

        var ended = Assert.IsType<PyTuple>(await service.CallAsync(Call(service, "GetTimers", SessionOf(expired), [new PyInt(expired)])));
        Assert.Equal(new PyTuple([PyNone.Instance, PyNone.Instance, PyNone.Instance]), ended);

        var fallback = Assert.IsType<PyTuple>(await service.CallAsync(Call(service, "GetTimers", SessionOf(idle), [new PyInt(idle)])));
        Assert.Equal(new PyTuple([new PyLong(101), new PyLong(202), new PyLong(303)]), fallback);
    }

    private static ClientSession SessionOf(int characterId)
    {
        var session = new ClientSession();
        session.Set("charid", new PyInt(characterId));
        return session;
    }

    private static ServiceCall Call(
        IService service,
        string method,
        ClientSession session,
        IReadOnlyList<PyValue>? args = null) => new()
    {
        Method = method,
        Args = args ?? [],
        Session = session,
    };
}
