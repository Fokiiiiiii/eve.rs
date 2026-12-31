using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Services.Core.Tests;

public sealed class JumpCloneServiceTests
{
    [Fact]
    public async Task Renaming_a_clone_invalidates_its_location_without_reading_the_clone_snapshot()
    {
        var store = new TestJumpCloneStore(0);
        var service = new JumpCloneService(() => 0, store);
        var sink = new Sink();
        var session = new ClientSession(sink) { CharacterId = 42 };
        session.Set("stationid", new PyLong(100));

        await ((IService)service).CallAsync(new ServiceCall
        {
            Session = session, Method = "SetJumpCloneName", Args = [new PyLong(900), new PyStr(" New name ")],
        });

        Assert.Equal(0, store.SnapshotReads);
        var notification = Assert.Single(Notifications(sink), n => n.Name == "OnStationJumpCloneCacheInvalidated");
        Assert.Equal(new PyValue[] { new PyLong(200), new PyLong(42) }, notification.Args);
    }

    [Fact]
    public async Task Clone_jump_cooldown_uses_the_injected_game_clock()
    {
        const long nowUnixMs = 1_577_836_800_000;
        var store = new TestJumpCloneStore(Py.FileTimeFromUnixMs(nowUnixMs - 23 * 60 * 60 * 1000));
        var service = new JumpCloneService(() => nowUnixMs, store);
        var session = new ClientSession(new Sink()) { SessionId = 1, CharacterId = 42 };
        session.Set("stationid", new PyLong(100));

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            ((IService)service).CallAsync(new ServiceCall
            {
                Session = session,
                Method = "CloneJump",
                Args = [new PyLong(200), new PyLong(900), new PyReal(900_000), PyBool.False],
            }).AsTask());

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal(0, store.JumpCalls);
    }

    [Fact]
    public async Task Clone_jump_uses_the_quoted_origin_bay_fee_and_owner_without_a_warning_for_another_clone_there()
    {
        var store = new SettlingStore { OriginClone = new JumpCloneRecord(901, 700, "structure", "", [9941]) };
        var link = new JumpCloneSpaceLink { Space = new CloneSpace() };
        var service = new JumpCloneService(() => 1_700_000_000_000, store, link);
        var session = new ClientSession(new Sink()) { SessionId = 1, CharacterId = 42 };
        session.Set("structureid", new PyLong(700));

        var quote = await ((IService)service).CallAsync(new ServiceCall
        {
            Session = session,
            Method = "GetPriceForClone",
            Args = [],
        });
        var result = await ((IService)service).CallAsync(new ServiceCall
        {
            Session = session,
            Method = "CloneJump",
            Args = [new PyLong(200), new PyLong(900), quote, PyBool.False],
        });

        Assert.Same(PyNone.Instance, result);
        Assert.Equal(new PyReal(1250), quote);
        Assert.Equal(1250m, store.Fee);
        Assert.Equal(99, store.OwnerCorporationId);
        Assert.Equal("structure", store.OriginLocationKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_jump_requires_a_new_quote_for_an_increase_and_preserves_the_confirmed_fee_after_a_decrease(bool confirmed)
    {
        var store = new SettlingStore();
        var space = new CloneSpace();
        var service = new JumpCloneService(() => 0, store, new JumpCloneSpaceLink { Space = space });
        var session = new ClientSession(new Sink()) { CharacterId = 42 };
        session.Set("structureid", new PyLong(700));
        var quote = await service.GetPriceForClone(new ServiceCall { Session = session, Method = "GetPriceForClone", Args = [] });
        var jump = new ServiceCall { Session = session, Method = "CloneJump",
            Args = [new PyLong(200), new PyLong(900), quote, confirmed ? PyBool.True : PyBool.False] };

        space.Fee += 0.01m;
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => service.CloneJump(jump).AsTask());
        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.False(store.JumpCommitted);
        Assert.Equal(700, session.GetInt("structureid"));

        space.Fee -= 0.02m;
        await service.CloneJump(jump);
        Assert.True(store.JumpCommitted);
        Assert.Equal(1250m, store.Fee);
    }

    [Fact]
    public async Task An_upwell_install_charges_the_confirmed_fee_after_a_decrease()
    {
        var store = new SettlingStore();
        var space = new CloneSpace();
        var service = new JumpCloneService(() => 0, store, new JumpCloneSpaceLink { Space = space });
        var session = new ClientSession(new Sink()) { CharacterId = 42 };
        session.Set("structureid", new PyLong(700));
        var call = new ServiceCall { Session = session, Method = "InstallCloneInStructure", Args = [] };

        Assert.Equal(new PyReal(1250), await service.GetPriceForClone(call));
        space.Fee = 1500;
        Assert.Equal("CustomNotify", (await Assert.ThrowsAsync<MachoWrappedException>(
            () => service.InstallCloneInStructure(call).AsTask())).Error.UserErrorMessage);
        Assert.Null(store.Install);

        Assert.Equal(new PyReal(1500), await service.GetPriceForClone(call));
        session.Set("structureid", new PyLong(701));
        await Assert.ThrowsAsync<MachoWrappedException>(() => service.InstallCloneInStructure(call).AsTask());
        Assert.Null(store.Install);
        session.Set("structureid", new PyLong(700));
        space.Fee = 1400;
        Assert.Same(PyNone.Instance, await service.InstallCloneInStructure(call));
        Assert.Equal(new JumpCloneInstall(700, "structure", 1500, 99), store.Install);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_docked_location_without_a_clone_facility_refuses_before_settlement(bool structure)
    {
        var store = new SettlingStore();
        var service = new JumpCloneService(() => 0, store);
        var session = new ClientSession(new Sink()) { CharacterId = 42 };
        session.Set(structure ? "structureid" : "stationid", new PyLong(structure ? 700 : 60004723));
        var call = new ServiceCall { Session = session, Method = structure ? "InstallCloneInStructure" : "InstallCloneInStation", Args = [] };

        var problems = Assert.IsType<PyList>(await service.ValidateInstallJumpClone(call));
        Assert.Equal(new PyStr("UI/Medical/Errors/JumpCloneValidationNoCloneBay"), Assert.Single(problems.Items));
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => (structure
            ? service.InstallCloneInStructure(call)
            : service.InstallCloneInStation(call)).AsTask());
        Assert.Equal("JumpCharNoCloneBayHere", refusal.Error.UserErrorMessage);
        Assert.Null(store.Install);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clone_jump_notifies_location_observer_after_the_session_moves(bool toStructure)
    {
        var destination = toStructure ? 9_000_000_000_000L : 200L;
        var store = new SettlingStore { TargetLocation = destination, TargetKind = toStructure ? "structure" : "station" };
        (long StationId, long StructureId)? observedLocation = null;
        var link = new JumpCloneSpaceLink
        {
            Space = new CloneSpace(),
            DockedLocationChanged = (session, previousStationId, previousStructureId) =>
            {
                Assert.Equal(toStructure ? null : destination, session.GetInt("stationid"));
                Assert.Equal(toStructure ? destination : null, session.GetInt("structureid"));
                Assert.Equal(toStructure ? 300L : destination, session.GetInt("locationid"));
                observedLocation = (previousStationId, previousStructureId);
            },
        };
        var service = new JumpCloneService(() => 1_700_000_000_000, store, link);
        var session = new ClientSession(new Sink()) { SessionId = 1, CharacterId = 42 };
        session.Set("stationid", new PyLong(100));

        await ((IService)service).CallAsync(new ServiceCall
        {
            Session = session,
            Method = "CloneJump",
            Args = [new PyLong(destination), new PyLong(900), new PyReal(900_000), PyBool.True],
        });

        Assert.Equal((100L, 0L), observedLocation!.Value);
    }

    [Theory]
    [InlineData(true, false, "CloneJumpTriglavianSpace")]
    [InlineData(false, true, "StructureCloneBayDenied")]
    public async Task Clone_jump_is_refused_into_Pochven_and_from_a_structure_without_a_clone_bay(bool pochven, bool closedOrigin, string expected)
    {
        var store = new SettlingStore();
        var service = new JumpCloneService(() => 1_700_000_000_000, store,
            new JumpCloneSpaceLink { Space = new CloneSpace { Pochven = pochven, BayClosed = closedOrigin } });
        var session = new ClientSession(new Sink()) { SessionId = 1, CharacterId = 42 };
        session.Set(closedOrigin ? "structureid" : "stationid", new PyLong(100));

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => ((IService)service).CallAsync(new ServiceCall
        {
            Session = session,
            Method = "CloneJump",
            Args = [new PyLong(200), new PyLong(900), new PyReal(900_000), PyBool.True],
        }).AsTask());

        Assert.Equal(expected, error.Error.UserErrorMessage);
        Assert.False(store.JumpCommitted);
    }

    [Fact]
    public async Task Successful_ship_clone_jump_sends_one_empty_transition_notice_after_settlement()
    {
        var store = new SettlingStore { TargetKind = "ship" };
        var sink = new Sink();
        var captainSink = new Sink();
        var space = new CloneSpace
        {
            ShipDestination = new ShipCloneDestination(200, 300, [0, 0, 0], [1, 0, 0], 100),
            Captain = new ClientSession(captainSink) { CharacterId = 43 },
        };
        var service = new JumpCloneService(() => 1_700_000_000_000, store, new JumpCloneSpaceLink { Space = space });
        var session = new ClientSession(sink) { SessionId = 1, CharacterId = 42 };
        session.Set("stationid", new PyLong(100));

        var result = await ((IService)service).CallAsync(new ServiceCall
        {
            Session = session,
            Method = "CloneJump",
            Args = [new PyLong(200), new PyLong(900), new PyReal(900_000), PyBool.True],
        });

        Assert.Same(PyNone.Instance, result);
        Assert.True(store.JumpCommitted);
        var captainNotice = Assert.Single(Notifications(captainSink));
        Assert.Equal("OnShipJumpCloneCacheInvalidated", captainNotice.Name);
        Assert.Equal(new PyValue[] { new PyLong(200), new PyLong(42) }, captainNotice.Args);
        var notifications = Notifications(sink);
        var transition = Assert.Single(notifications, notification => notification.Name == "OnJumpCloneTransitionCompleted");
        Assert.Empty(transition.Args);
        Assert.Equal(new[]
        {
            "OnJumpCloneCacheInvalidated", "OnStationJumpCloneCacheInvalidated", "OnShipJumpCloneCacheInvalidated",
            "OnJumpCloneCacheInvalidated", "OnStationJumpCloneCacheInvalidated", "OnShipJumpCloneCacheInvalidated",
            "OnServerImplantsChanged", "OnJumpCloneTransitionCompleted",
        }, notifications.Select(notification => notification.Name).ToArray());
    }

    [Fact]
    public async Task Clone_jump_refuses_insufficient_funds_for_the_quoted_fee()
    {
        var store = new SettlingStore { Refusal = "INSUFFICIENT_FUNDS" };
        var service = new JumpCloneService(() => 1_700_000_000_000, store, new JumpCloneSpaceLink { Space = new CloneSpace() });
        var session = new ClientSession(new Sink()) { SessionId = 1, CharacterId = 42 };
        session.Set("stationid", new PyLong(100));

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            ((IService)service).CallAsync(new ServiceCall
            {
                Session = session,
                Method = "CloneJump",
                Args = [new PyLong(200), new PyLong(900), new PyReal(900_000), PyBool.False],
            }).AsTask());

        Assert.Equal("NotEnoughMoney", error.Error.UserErrorMessage);
        Assert.Equal(900_000m, store.Fee);
    }

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Sent { get; } = [];
        public void Send(PyValue packet) => Sent.Add(packet);
    }

    private static List<(string Name, PyValue[] Args)> Notifications(Sink sink)
    {
        var events = new List<(string Name, PyValue[] Args)>();
        foreach (var packet in sink.Sent.OfType<PyObject>())
        {
            var state = ((PyTuple)packet.Args).Items;
            if (state[0] is not PyInt { Value: MachoMessage.Notification })
                continue;
            var address = ((PyTuple)((PyObject)state[2]).Args).Items;
            var body = (PyBuffer)((PyTuple)((PyTuple)state[4]).Items[0]).Items[1];
            var inner = (PyTuple)MarshalCodec.Decode(body.Value.ToArray());
            var args = ((PyTuple)((PyTuple)inner.Items[1]).Items[1]).Items;
            events.Add((((PyStr)address[1]).Value, [.. args]));
        }
        return events;
    }

    private sealed class CloneSpace : IJumpCloneSpace
    {
        public decimal Fee { get; set; } = 1250m;
        public ShipCloneDestination? ShipDestination { get; init; }
        public ClientSession? Captain { get; init; }
        public bool Pochven { get; init; }
        public bool BayClosed { get; init; }

        public ValueTask<bool> IsInPochvenAsync(JumpCloneRecord clone, CancellationToken cancellationToken) => ValueTask.FromResult(Pochven);
        public ValueTask<ShipCloneBay?> ActiveShipAsync(ClientSession session, CancellationToken cancellationToken) => ValueTask.FromResult<ShipCloneBay?>(null);
        public ValueTask<double?> DistanceAsync(ClientSession first, long firstShipId, ClientSession second, long secondShipId, CancellationToken cancellationToken) => ValueTask.FromResult<double?>(null);
        public ClientSession? SessionOf(long characterId) => null;
        public ClientSession? PilotOf(long shipId) => ShipDestination?.ShipId == shipId ? Captain : null;
        public ValueTask<StructureCloneBay?> StructureBayAsync(long characterId, long structureId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(BayClosed ? null : new StructureCloneBay(structureId, 99, Fee));
        public ValueTask<ShipCloneDestination?> ShipDestinationAsync(long shipId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(ShipDestination?.ShipId == shipId ? ShipDestination : null);
        public async Task<string?> RelocateForCloneJumpAsync(ClientSession session, ShipCloneDestination destination,
            IReadOnlyList<double> position, IReadOnlyList<double> direction,
            Func<CancellationToken, ValueTask<string?>> settle, CancellationToken cancellationToken)
        {
            var error = await settle(cancellationToken);
            return error;
        }
    }

    private sealed class SettlingStore : IJumpCloneStore
    {
        public string? Refusal { get; init; }
        public string TargetKind { get; init; } = "station";
        public long TargetLocation { get; init; } = 200;
        public JumpCloneRecord? OriginClone { get; init; }
        public bool JumpCommitted { get; private set; }
        public decimal Fee { get; private set; }
        public long OwnerCorporationId { get; private set; }
        public string OriginLocationKind { get; private set; } = "";
        public JumpCloneInstall? Install { get; private set; }

        public Task<IReadOnlyList<(long JumpCloneId, long OwnerId)>> ReadShipClonesAsync(long shipId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<JumpCloneSnapshot> ReadAsync(long characterId, CancellationToken cancellationToken)
        {
            var target = new JumpCloneRecord(900, TargetLocation, TargetKind, "Remote", []);
            return ValueTask.FromResult(new JumpCloneSnapshot(OriginClone is { } origin ? [target, origin] : [target], 0));
        }
        public ValueTask<long?> RenameAsync(long characterId, long jumpCloneId, string name, CancellationToken cancellationToken) => ValueTask.FromResult<long?>(null);
        public ValueTask<int> CloneLimitAsync(long characterId, CancellationToken cancellationToken) => ValueTask.FromResult(3);
        public ValueTask<int> CountAtStructureAsync(long structureId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<(long OwnerId, JumpCloneRecord Clone)?> DestroyAsync(long characterId, long activeShipId, long jumpCloneId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask ResetLastJumpAsync(long characterId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask<int> SkillLevelAsync(long characterId, int typeId, CancellationToken cancellationToken) => ValueTask.FromResult(0);
        public ValueTask<JumpCloneRecord?> InstallAsync(long characterId, JumpCloneInstall install, CancellationToken cancellationToken)
        {
            Install = install;
            return ValueTask.FromResult<JumpCloneRecord?>(new(901, install.LocationId, install.LocationKind, "", []));
        }
        public ValueTask<decimal> IskBalanceAsync(long characterId, CancellationToken cancellationToken) => ValueTask.FromResult(100m);

        public ValueTask<CloneJumpResult> JumpAsync(long characterId, long targetCloneId, long originLocationId, string originLocationKind,
            decimal fee, long ownerCorporationId, int cooldownHours, long nowFileTime, CancellationToken cancellationToken)
        {
            (Fee, OwnerCorporationId, OriginLocationKind) = (fee, ownerCorporationId, originLocationKind);
            JumpCommitted = Refusal is null;
            return ValueTask.FromResult(new CloneJumpResult(Refusal, 200, 300, 400, 500,
                StructureId: TargetKind == "structure" ? TargetLocation : 0));
        }
    }

    private sealed class TestJumpCloneStore(long lastJumpFileTime) : IJumpCloneStore
    {
        public int JumpCalls { get; private set; }
        public int SnapshotReads { get; private set; }

        public Task<IReadOnlyList<(long JumpCloneId, long OwnerId)>> ReadShipClonesAsync(long shipId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<JumpCloneSnapshot> ReadAsync(long characterId, CancellationToken cancellationToken)
        {
            SnapshotReads++;
            return ValueTask.FromResult(new JumpCloneSnapshot(
                [new JumpCloneRecord(900, 200, "station", "Remote", [])],
                lastJumpFileTime));
        }

        public ValueTask<long?> RenameAsync(long characterId, long jumpCloneId, string name, CancellationToken cancellationToken) =>
            ValueTask.FromResult<long?>((characterId, jumpCloneId, name) == (42, 900, "New name") ? 200 : null);

        public ValueTask<int> CloneLimitAsync(long characterId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<int> CountAtStructureAsync(long structureId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<(long OwnerId, JumpCloneRecord Clone)?> DestroyAsync(long characterId, long activeShipId, long jumpCloneId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask ResetLastJumpAsync(long characterId, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<int> SkillLevelAsync(long characterId, int typeId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(0);

        public ValueTask<JumpCloneRecord?> InstallAsync(long characterId, JumpCloneInstall install, CancellationToken cancellationToken) =>
            ValueTask.FromResult<JumpCloneRecord?>(null);

        public ValueTask<decimal> IskBalanceAsync(long characterId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(0m);

        public ValueTask<CloneJumpResult> JumpAsync(
            long characterId,
            long targetCloneId,
            long originLocationId,
            string originLocationKind,
            decimal fee,
            long ownerCorporationId,
            int cooldownHours,
            long nowFileTime,
            CancellationToken cancellationToken)
        {
            JumpCalls++;
            return ValueTask.FromResult(new CloneJumpResult("MUST_LEAVE_SHIP"));
        }
    }
}
