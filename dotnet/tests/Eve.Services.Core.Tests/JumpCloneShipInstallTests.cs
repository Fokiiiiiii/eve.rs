using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Xunit;

namespace Eve.Services.Core.Tests;

/// <summary>
/// 2586-2717): the offer, the accept and the cancel, the notifications each pilot hears in the reference's order, and the refusals.
/// </summary>
public sealed class JumpCloneShipInstallTests
{
    private const long Offering = 2001, Target = 2002, Ship = 3001, TargetShip = 3002;
    private const decimal Fee = 900000m;

    [Fact]
    public async Task An_offer_is_heard_by_the_target_and_its_accept_installs_the_clone_and_tells_both_pilots_in_the_reference_order()
    {
        var rig = new Rig();
        var (offering, target) = rig.Pilots();

        Assert.Same(PyNone.Instance, await rig.Call(offering, "OfferShipCloneInstallation", new PyLong(Target)));
        var offered = Assert.Single(Notifications(rig.TargetSink));
        Assert.Equal("OnShipJumpCloneInstallationOffered", offered.Name);
        Assert.Equal(new long[] { Offering, Target, Ship, 0 }, Payload(offered.Args));
        Assert.Empty(Notifications(rig.OfferingSink));

        Assert.Same(PyNone.Instance, await rig.Call(target, "AcceptShipCloneInstallation"));
        var install = Assert.Single(rig.Store.Installs);
        Assert.Equal((Target, Ship, "ship", Fee, Offering), (install.Character, install.Install.LocationId, install.Install.LocationKind, install.Install.Fee, install.Install.OfferingCharacterId));
        Assert.Equal(0, install.Install.OwnerCorporationId);

        // the pilot hears the completion first, then the clone caches; the offering pilot hears the completion
        Assert.Equal(new[] { "OnShipJumpCloneInstallationOffered", "OnShipJumpCloneInstallationDone", "OnJumpCloneCacheInvalidated",
            "OnStationJumpCloneCacheInvalidated", "OnShipJumpCloneCacheInvalidated" }, Notifications(rig.TargetSink).Select(n => n.Name).ToArray());
        var captainEvents = Notifications(rig.OfferingSink);
        Assert.Equal(new[] { "OnShipJumpCloneInstallationDone", "OnShipJumpCloneCacheInvalidated" }, captainEvents.Select(n => n.Name).ToArray());
        Assert.Equal(new PyValue[] { new PyLong(Ship), new PyLong(Target) }, captainEvents[1].Args);
        Assert.Equal(new long[] { Offering, Target, Ship, 0 }, Payload(Notifications(rig.OfferingSink)[0].Args));

        // the offer is spent: a second accept finds none
        Assert.Equal("Clone install offer expired", Notify(await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Call(target, "AcceptShipCloneInstallation"))));
    }

    [Fact]
    public async Task A_cancel_by_either_pilot_tells_both_and_a_cancel_with_no_offer_is_not_an_error()
    {
        var rig = new Rig();
        var (offering, target) = rig.Pilots();
        Assert.Same(PyNone.Instance, await rig.Call(offering, "CancelShipCloneInstallation"));
        Assert.Empty(Notifications(rig.TargetSink));

        await rig.Call(offering, "OfferShipCloneInstallation", new PyLong(Target));
        Assert.Same(PyNone.Instance, await rig.Call(offering, "CancelShipCloneInstallation"));

        Assert.Equal(new[] { "OnShipJumpCloneInstallationCanceled" }, Notifications(rig.OfferingSink).Select(n => n.Name).ToArray());
        Assert.Equal(new[] { "OnShipJumpCloneInstallationOffered", "OnShipJumpCloneInstallationCanceled" }, Notifications(rig.TargetSink).Select(n => n.Name).ToArray());
        Assert.Equal(new long[] { Offering, Target, Ship, 0 }, Payload(Notifications(rig.OfferingSink)[0].Args));
        Assert.Equal(new long[] { Offering, Target, Ship, 0 }, Payload(Notifications(rig.TargetSink)[1].Args));
        Assert.Equal("Clone install offer expired", Notify(await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Call(target, "AcceptShipCloneInstallation"))));
        Assert.Empty(rig.Store.Installs);

        rig.OfferingSink.Packets.Clear();
        rig.TargetSink.Packets.Clear();
        await rig.Call(offering, "OfferShipCloneInstallation", new PyLong(Target));
        Assert.Same(PyNone.Instance, await rig.Call(target, "CancelShipCloneInstallation"));

        Assert.Equal(new[] { "OnShipJumpCloneInstallationCanceled" }, Notifications(rig.OfferingSink).Select(n => n.Name).ToArray());
        Assert.Equal(new[] { "OnShipJumpCloneInstallationOffered", "OnShipJumpCloneInstallationCanceled" }, Notifications(rig.TargetSink).Select(n => n.Name).ToArray());
        Assert.Equal(new long[] { Offering, Target, Ship, 0 }, Payload(Notifications(rig.OfferingSink)[0].Args));
        Assert.Equal(new long[] { Offering, Target, Ship, 0 }, Payload(Notifications(rig.TargetSink)[1].Args));
        Assert.Equal("Clone install offer expired", Notify(await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Call(target, "AcceptShipCloneInstallation"))));
        Assert.Empty(rig.Store.Installs);
    }

    [Fact]
    public async Task An_offer_is_refused_with_the_client_label_when_the_ship_has_no_clone_vat_bay_or_the_target_is_out_of_range()
    {
        var rig = new Rig { OfferingHasBay = false };
        var (offering, _) = rig.Pilots();
        Assert.Equal("InviteClone1", (await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Call(offering, "OfferShipCloneInstallation", new PyLong(Target)))).Error.UserErrorMessage);

        var far = new Rig { Distance = 20000 };
        var (farOffering, _) = far.Pilots();
        Assert.Equal("InviteClone2", (await Assert.ThrowsAsync<MachoWrappedException>(() => far.Call(farOffering, "OfferShipCloneInstallation", new PyLong(Target)))).Error.UserErrorMessage);
        Assert.Empty(Notifications(far.TargetSink));
    }

    [Fact]
    public async Task Moving_out_of_range_before_acceptance_cancels_the_captains_wait_without_installing()
    {
        var rig = new Rig();
        var (captain, target) = rig.Pilots();
        await rig.Call(captain, "OfferShipCloneInstallation", new PyLong(Target));
        rig.Distance = 20000;

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Call(target, "AcceptShipCloneInstallation"));

        Assert.Equal("InviteClone2", error.Error.UserErrorMessage);
        var canceled = Assert.Single(Notifications(rig.OfferingSink));
        Assert.Equal("OnShipJumpCloneInstallationCanceled", canceled.Name);
        Assert.Equal(new long[] { Offering, Target, Ship, 0 }, Payload(canceled.Args));
        Assert.Equal("OnShipJumpCloneInstallationOffered", Assert.Single(Notifications(rig.TargetSink)).Name);
        await rig.Call(captain, "CancelShipCloneInstallation");
        Assert.Single(Notifications(rig.OfferingSink));
        Assert.Equal("Clone install offer expired", Notify(await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Call(target, "AcceptShipCloneInstallation"))));
        Assert.Empty(rig.Store.Installs);
    }

    [Fact]
    public async Task Rejecting_a_stale_acceptance_preserves_a_replacement_offer_from_the_same_ship()
    {
        var rig = new Rig();
        var (captain, target) = rig.Pilots();
        await rig.Call(captain, "OfferShipCloneInstallation", new PyLong(Target));

        var staleDistance = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.PendingDistance = staleDistance.Task;
        var staleAccept = rig.Call(target, "AcceptShipCloneInstallation");
        Assert.False(staleAccept.IsCompleted);
        rig.PendingDistance = null;
        await rig.Call(captain, "OfferShipCloneInstallation", new PyLong(Target));
        staleDistance.SetResult(20000);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => staleAccept);
        Assert.Equal("InviteClone2", error.Error.UserErrorMessage);
        Assert.Empty(Notifications(rig.OfferingSink));
        Assert.Empty(rig.Store.Installs);
        await rig.Call(target, "AcceptShipCloneInstallation");
        Assert.Single(rig.Store.Installs);
    }

    [Fact]
    public async Task An_accept_is_refused_when_the_bay_is_full_or_the_pilot_cannot_pay_and_installs_nothing()
    {
        var full = new Rig { Capacity = 0 };
        var (offering, target) = full.Pilots();
        await full.Call(offering, "OfferShipCloneInstallation", new PyLong(Target));
        Assert.Equal("Clone bay is full", Notify(await Assert.ThrowsAsync<MachoWrappedException>(() => full.Call(target, "AcceptShipCloneInstallation"))));
        AssertCanceled(full);

        var broke = new Rig();
        broke.Store.Balance = 1000m;
        var (brokeOffering, brokeTarget) = broke.Pilots();
        await broke.Call(brokeOffering, "OfferShipCloneInstallation", new PyLong(Target));
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => broke.Call(brokeTarget, "AcceptShipCloneInstallation"));
        Assert.Equal("NotEnoughMoney", refused.Error.UserErrorMessage);
        Assert.Empty(broke.Store.Installs);
        AssertCanceled(broke);

        var limited = new Rig();
        var (limitedOffering, limitedTarget) = limited.Pilots();
        await limited.Store.InstallAsync(Target, new JumpCloneInstall(4001, "station", 0), default);
        await limited.Store.InstallAsync(Target, new JumpCloneInstall(4002, "station", 0), default);
        await limited.Call(limitedOffering, "OfferShipCloneInstallation", new PyLong(Target));
        Assert.Equal("UI/Medical/JumpCloneSkillReqNotMet",
            Notify(await Assert.ThrowsAsync<MachoWrappedException>(() => limited.Call(limitedTarget, "AcceptShipCloneInstallation"))));
        AssertCanceled(limited);

        var filledDuringAcceptance = new Rig();
        var (storeOffering, storeTarget) = filledDuringAcceptance.Pilots();
        filledDuringAcceptance.Store.InstallRefusal = "SHIP_CAPACITY";
        await filledDuringAcceptance.Call(storeOffering, "OfferShipCloneInstallation", new PyLong(Target));
        Assert.Equal("Clone bay is full", Notify(await Assert.ThrowsAsync<MachoWrappedException>(() =>
            filledDuringAcceptance.Call(storeTarget, "AcceptShipCloneInstallation"))));
        AssertCanceled(filledDuringAcceptance);

        static void AssertCanceled(Rig rig)
        {
            var canceled = Assert.Single(Notifications(rig.OfferingSink));
            Assert.Equal("OnShipJumpCloneInstallationCanceled", canceled.Name);
            Assert.Equal(new long[] { Offering, Target, Ship, 0 }, Payload(canceled.Args));
            Assert.Equal("OnShipJumpCloneInstallationOffered", Assert.Single(Notifications(rig.TargetSink)).Name);
        }
    }

    [Fact]
    public async Task Captain_sees_the_passengers_installed_clone_only_in_the_offering_ship()
    {
        var rig = new Rig();
        var (captain, passenger) = rig.Pilots();
        await rig.Call(captain, "OfferShipCloneInstallation", new PyLong(Target));
        await rig.Call(passenger, "AcceptShipCloneInstallation");
        var clone = Assert.Single(rig.Store.Installs);
        var columns = new[] { "jumpCloneID", "ownerID", "locationID" };
        Assert.Equal(Py.Rowset(columns, [new PyList([new PyLong(clone.Id), new PyLong(Target), new PyLong(Ship)])]),
            await rig.Call(captain, "GetShipCloneState"));
        Assert.Equal(Py.Rowset(columns, []), await rig.Call(passenger, "GetShipCloneState"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_a_ship_clone_updates_the_owner_and_the_current_captain(bool captainRemoves)
    {
        var rig = new Rig();
        var (captain, owner) = rig.Pilots();
        await rig.Call(captain, "OfferShipCloneInstallation", new PyLong(Target));
        await rig.Call(owner, "AcceptShipCloneInstallation");
        var id = Assert.Single(rig.Store.Installs).Id;
        rig.OfferingSink.Packets.Clear();
        rig.TargetSink.Packets.Clear();

        await rig.Call(captainRemoves ? captain : owner, "DestroyInstalledClone", new PyLong(id));

        Assert.Equal((Target, captainRemoves ? Offering : Target, id), Assert.Single(rig.Deletions));
        Assert.Empty(rig.Store.Installs);
        Assert.Contains(Notifications(rig.TargetSink), n => n.Name == "OnJumpCloneCacheInvalidated");
        var ship = Assert.Single(Notifications(rig.OfferingSink));
        Assert.Equal("OnShipJumpCloneCacheInvalidated", ship.Name);
        Assert.Equal(new PyValue[] { new PyLong(Ship), new PyLong(Target) }, ship.Args);
    }

    [Fact]
    public async Task Offlining_a_piloted_structure_counts_other_owners_only_at_that_structure()
    {
        var rig = new Rig();
        rig.OfferingSession.Set("structureid", new PyLong(Ship));
        await rig.Store.InstallAsync(Target, new JumpCloneInstall(Ship, "structure", 0), default);
        await rig.Store.InstallAsync(Target + 1, new JumpCloneInstall(Ship, "structure", 0), default);
        await rig.Store.InstallAsync(Target, new JumpCloneInstall(Ship + 1, "structure", 0), default);
        Assert.Equal(new PyInt(2), await rig.Call(rig.OfferingSession, "GetNumClonesInPilotsStructure"));
    }

    [Fact]
    public async Task An_unaffordable_structure_install_reports_the_actual_fee_and_balance()
    {
        var rig = new Rig { StructureFee = 2_000_000m };
        rig.Store.Balance = 1_000_000m;
        rig.TargetSession.Set("structureid", new PyLong(4001));
        Assert.Equal(new PyReal(2_000_000), await rig.Call(rig.TargetSession, "GetPriceForClone"));
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Call(rig.TargetSession, "InstallCloneInStructure"));
        Assert.Equal("NotEnoughMoney", error.Error.UserErrorMessage);
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header);
        var args = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(header.Items[1]).Items[1]);
        Assert.Equal(new PyReal(2_000_000), Assert.Single(args.Entries, pair => pair.Key == new PyStr("amount")).Value);
        Assert.Equal(new PyReal(1_000_000), Assert.Single(args.Entries, pair => pair.Key == new PyStr("balance")).Value);
        Assert.Empty(rig.Store.Installs);
    }

    [Fact]
    public async Task Docked_validation_reads_the_clone_limit_once_and_reports_used_capacity()
    {
        var rig = new Rig();
        rig.TargetSession.Set("stationid", new PyLong(4001));
        await rig.Store.InstallAsync(Target, new JumpCloneInstall(4002, "station", 0), default);
        await rig.Store.InstallAsync(Target, new JumpCloneInstall(4003, "station", 0), default);
        var errors = Assert.IsType<PyList>(await rig.Call(rig.TargetSession, "ValidateInstallJumpClone"));
        Assert.Equal(Py.Tuple(new PyStr("UI/Medical/JumpCloneUsageAndCapacity"),
            Py.Dict(("count", new PyInt(2)), ("limit", new PyInt(2)))), Assert.Single(errors.Items));
        Assert.Equal(Target, Assert.Single(rig.Store.LimitReads));
    }

    private static string Notify(MachoWrappedException error)
    {
        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header);
        var args = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(header.Items[1]).Items[1]);
        return Assert.IsType<PyStr>(args.Entries.Single(entry => ((PyStr)entry.Key).Value == "notify").Value).Value;
    }

    private static long[] Payload(PyValue[] args) =>
        Assert.IsType<PyList>(Assert.Single(args)).Items.Select(item => item switch
        {
            PyInt number => (long)number.Value,
            PyLong number => number.Value,
            _ => throw new InvalidOperationException("a payload id is an integer"),
        }).ToArray();

    private static List<(string Name, PyValue[] Args)> Notifications(Sink sink)
    {
        var events = new List<(string Name, PyValue[] Args)>();
        foreach (var packet in sink.Packets.OfType<PyObject>())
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

    private sealed class Sink : IPacketSink
    {
        public List<PyValue> Packets { get; } = [];

        public void Send(PyValue packet) => Packets.Add(packet);
    }

    private sealed record Settled(long Id, long Character, JumpCloneInstall Install);

    private sealed class FakeStore : IJumpCloneStore
    {
        public bool HasStationCloneFacility(long stationId) => stationId == 4001;

        public decimal Balance { get; set; } = 5_000_000m;
        public string? InstallRefusal { get; set; }
        public List<Settled> Installs { get; } = [];
        private long _nextId = 140000000001;

        public Task<IReadOnlyList<(long JumpCloneId, long OwnerId)>> ReadShipClonesAsync(long shipId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<(long, long)>>(Installs.Where(i => i.Install.LocationKind == "ship" && i.Install.LocationId == shipId)
                .Select(i => (i.Id, i.Character)).ToArray());

        public ValueTask<JumpCloneSnapshot> ReadAsync(long characterId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new JumpCloneSnapshot(Installs.Where(i => i.Character == characterId)
                .Select(i => new JumpCloneRecord(i.Id, i.Install.LocationId, i.Install.LocationKind, "", [])).ToArray(), 0));

        public ValueTask<long?> RenameAsync(long characterId, long jumpCloneId, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<(long OwnerId, JumpCloneRecord Clone)?> DestroyAsync(long characterId, long activeShipId, long jumpCloneId, CancellationToken cancellationToken)
        {
            var row = Installs.SingleOrDefault(i => i.Id == jumpCloneId && (i.Character == characterId ||
                (i.Install.LocationKind == "ship" && i.Install.LocationId == activeShipId)));
            (long, JumpCloneRecord)? removed = null;
            if (row is not null && Installs.Remove(row))
                removed = (row.Character, new(row.Id, row.Install.LocationId, row.Install.LocationKind, "", []));
            return ValueTask.FromResult(removed);
        }
        public ValueTask<int> CountAtStructureAsync(long structureId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Installs.Count(i => i.Install.LocationKind == "structure" && i.Install.LocationId == structureId));
        public ValueTask ResetLastJumpAsync(long characterId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public List<long> LimitReads { get; } = [];
        public ValueTask<int> CloneLimitAsync(long characterId, CancellationToken cancellationToken)
        {
            LimitReads.Add(characterId);
            return ValueTask.FromResult(2);
        }
        public ValueTask<int> SkillLevelAsync(long characterId, int typeId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask<JumpCloneRecord?> InstallAsync(long characterId, JumpCloneInstall install, CancellationToken cancellationToken)
        {
            if (InstallRefusal is { } reason)
                throw new JumpCloneInstallRefusedException(reason);
            if (Balance < install.Fee)
                return ValueTask.FromResult<JumpCloneRecord?>(null);
            Installs.Add(new Settled(_nextId, characterId, install));
            return ValueTask.FromResult<JumpCloneRecord?>(new JumpCloneRecord(_nextId++, install.LocationId, install.LocationKind, "", []));
        }

        public ValueTask<decimal> IskBalanceAsync(long characterId, CancellationToken cancellationToken) => ValueTask.FromResult(Balance);
        // the clone jump is not part of these installs (CloneJumpTests cover it): a jump here is refused
        public ValueTask<CloneJumpResult> JumpAsync(long characterId, long targetCloneId, long originLocationId, string originLocationKind,
            decimal fee, long ownerCorporationId, int cooldownHours, long nowFileTime, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new CloneJumpResult("CLONE_NOT_FOUND"));
    }

    private sealed class FakeSpace(Rig rig) : IJumpCloneSpace
    {
        public ValueTask<ShipCloneBay?> ActiveShipAsync(ClientSession session, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ShipCloneBay?>(session.CharacterId switch
            {
                Offering => new ShipCloneBay(Ship, true, rig.OfferingHasBay, rig.Capacity, 10000),
                Target => new ShipCloneBay(TargetShip, true, false, 0, 0),
                _ => null,
            });

        public ValueTask<double?> DistanceAsync(ClientSession first, long firstShipId, ClientSession second, long secondShipId, CancellationToken cancellationToken) =>
            rig.PendingDistance is { } pending ? new ValueTask<double?>(pending) : ValueTask.FromResult<double?>(rig.Distance);

        public ClientSession? SessionOf(long characterId) => characterId switch
        {
            Offering => rig.OfferingSession,
            Target => rig.TargetSession,
            _ => null,
        };

        public ClientSession? PilotOf(long shipId) => new[] { rig.OfferingSession, rig.TargetSession }
            .FirstOrDefault(session => session.GetInt("shipid") == shipId);

        public ValueTask<StructureCloneBay?> StructureBayAsync(long characterId, long structureId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StructureCloneBay?>(rig.StructureFee is { } fee ? new StructureCloneBay(structureId, 99, fee) : null);
    }

    private sealed class Rig
    {
        public Rig()
        {
            Store = new FakeStore();
            Space = new FakeSpace(this);
            Service = new JumpCloneService(() => 0, Store, new JumpCloneSpaceLink
            {
                Space = Space,
                CloneDeletedNotification = (owner, actor, id, _, _) =>
                {
                    Deletions.Add((owner, actor, id));
                    return Task.CompletedTask;
                },
            });
            OfferingSession = new ClientSession(OfferingSink) { CharacterId = Offering };
            TargetSession = new ClientSession(TargetSink) { CharacterId = Target };
            OfferingSession.Set("shipid", new PyLong(Ship));
            TargetSession.Set("shipid", new PyLong(TargetShip));
        }

        public bool OfferingHasBay { get; init; } = true;
        public decimal? StructureFee { get; init; }
        public List<(long Owner, long Actor, long Clone)> Deletions { get; } = [];
        public int Capacity { get; init; } = 2;
        public double Distance { get; set; } = 5000;
        public Task<double?>? PendingDistance { get; set; }
        public FakeStore Store { get; }
        public FakeSpace Space { get; }
        public JumpCloneService Service { get; }
        public Sink OfferingSink { get; } = new();
        public Sink TargetSink { get; } = new();
        public ClientSession OfferingSession { get; }
        public ClientSession TargetSession { get; }

        public (ClientSession Offering, ClientSession Target) Pilots() => (OfferingSession, TargetSession);

        public async Task<PyValue> Call(ClientSession session, string method, params PyValue[] args) =>
            await ((IService)Service).CallAsync(new ServiceCall { Method = method, Args = args, Session = session });
    }
}
