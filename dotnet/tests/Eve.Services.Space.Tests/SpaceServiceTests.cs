using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Planets;
using Eve.Marshal;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class FleetLoginHookTests
{
    [Fact]
    public async Task Login_removes_stale_membership_before_clearing_fleet_session_attributes()
    {
        var removed = new List<long>();
        var hook = new Eve.Services.Space.FleetLoginHook((_, characterId, _) =>
        {
            removed.Add(characterId);
            return Task.CompletedTask;
        });
        var attributes = await hook.GetSessionAttributesAsync(
            new Eve.Services.ClientSession(), 2001, CancellationToken.None);
        var values = attributes.ToDictionary(attribute => attribute.Name, attribute => attribute.Value, StringComparer.Ordinal);
        Assert.Equal([2001L], removed);
        Assert.Equal(4, values.Count);
        Assert.All(values.Values, value => Assert.Equal(Eve.Marshal.PyNone.Instance, value));
        await hook.OnCharacterLeavingAsync(new Eve.Services.ClientSession(), 2001, CancellationToken.None);
        Assert.Equal([2001L, 2001L], removed);
    }
}

internal static class WarpArrivalAssertions
{
    public static void TellOwnShipWarpExited(Rig rig, ClientSession session)
    {
        rig.Sim.Say(new SimWarpExited((ulong)session.SessionId));
    }

    public static async Task AssertArrivalAllowsAnotherWarpAndDockAsync(
        Rig rig,
        ClientSession session,
        string beyonceObjectId)
    {
        Assert.True(rig.Space.IsWarping(session), "the accepted warp is still tracked before its own Stop arrives");
        TellOwnShipWarpExited(rig, session);
        Assert.False(rig.Space.IsWarping(session), "the simulation's drop event ends the Host warp state");

        var shipId = session.GetInt("shipid")!.Value;
        var warp = await rig.BeyonceCallAsync(
            session, "CmdWarpToStuff", beyonceObjectId, new PyStr("item"), new PyLong(Rig.Station));
        Assert.Equal(PyNone.Instance, warp);
        Assert.True(rig.Space.IsWarping(session), "the second warp is accepted after arrival");
        var warpCommand = Assert.IsType<SimCommand>(rig.Sim.Heard.Last());
        Assert.Equal(((ulong)session.SessionId, SimCommands.WarpTo), (warpCommand.SessionId, warpCommand.Code));
        Assert.Equal([(double)Rig.Station, 0d], warpCommand.Args);
        TellOwnShipWarpExited(rig, session);
        Assert.False(rig.Space.IsWarping(session), "the second warp's drop event ends the Host warp state");

        await Rig.UntilAsync(() => !rig.Space.Transitions.SessionChangeActive((ulong)session.SessionId));
        var dock = await rig.BeyonceCallAsync(
            session, "CmdDock", beyonceObjectId, new PyLong(Rig.Station), new PyLong(shipId));
        Assert.Equal(PyNone.Instance, dock);
        var dockCommand = Assert.IsType<SimCommand>(rig.Sim.Heard.Last());
        Assert.Equal(((ulong)session.SessionId, SimCommands.Dock), (dockCommand.SessionId, dockCommand.Code));
        Assert.Equal([(double)Rig.Station], dockCommand.Args);
    }
}

public sealed class SimulationServiceNotificationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public void A_lock_failure_forwards_the_target_without_decoding_its_arguments_twice()
    {
        const int notices = 4096;
        const long target = 4_000_000_001;
        const string service = "target";
        const string method = "FailLockTarget";
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var sink = new Sink();
        var session = new ClientSession { SessionId = 1, Sink = sink };
        space.EnterPilotForTest(session, 10, 100, 587, 30_000_001);
        PyValue[] args = [new PyLong(target)];
        var encoded = MarshalCodec.Encode(new PyTuple(args));
        byte[] buffer = [255, .. encoded, 255];
        var notification = new SimServiceNotify(1, service, method, buffer.AsMemory(1, encoded.Length));

        sim.Say(notification);
        var packet = Assert.Single(sink.Sent.ToArray());
        var expected = ClientNotification.BuildService(0, session.NodeId, service, method, args, sequence: 0);
        Assert.Equal(MarshalCodec.Encode(expected), MarshalCodec.Encode(packet));

        session.Sink = null;
        for (var i = 0; i < notices; i++) sim.Say(notification);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < notices; i++) sim.Say(notification);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"Managed allocation for {notices:N0} lock failures: {allocated:N0} bytes ({allocated / notices:N0} per notice).");
        Assert.True(allocated < notices * 3_400L, $"Allocated {allocated / notices:N0} bytes per lock failure.");
    }
}

public class SpaceServiceTests
{
    private static long Id(PyValue value) => Events.Number(value);

    [PgFact]
    public async Task A_tengu_rig_can_be_removed_to_the_hangar_without_being_destroyed()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        const int tenguTypeId = 29984;
        const int mediumRigTypeId = 31790;
        await rig.Statics.EnsureTypesAsync([tenguTypeId, mediumRigTypeId]);
        Assert.Equal(963, rig.Statics.Type(tenguTypeId)!.GroupId);
        var tengu = (await rig.Ships.GrantAsync(character.CharacterId, tenguTypeId, 1, singleton: true))!.Single().After;
        var rigItem = (await rig.Ships.GrantAsync(character.CharacterId, mediumRigTypeId, 1, singleton: true))!.Single().After;

        var fitted = await rig.Ships.MoveAsync(character.CharacterId, rigItem.Id, Rig.Station, tengu.Id, 92, null);
        Assert.IsType<Eve.Ships.ShipChanged>(fitted);
        var removed = await rig.Ships.MoveAsync(character.CharacterId, rigItem.Id, tengu.Id, Rig.Station, null, null);

        Assert.IsType<Eve.Ships.ShipChanged>(removed);
        var saved = await rig.Items.GetAsync(rigItem.Id);
        Assert.NotNull(saved);
        Assert.Equal((Rig.Station, Eve.Inventory.ItemFlags.Hangar), (saved.LocationId, saved.Flag));
    }

    [PgFact]
    public async Task A_saved_tengu_fitting_keeps_the_rig_that_is_already_fitted()
    {
        const int tenguType = 29_984;
        const int originalType = 31_790;
        const int replacementType = 4_395;
        const int wrongSizeType = 26_929;
        const int rigFlag = 92;
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var tengu = (await rig.Ships.GrantAsync(character.CharacterId, tenguType, 1, singleton: true))!.Single().After;
        var original = (await rig.Ships.GrantAsync(character.CharacterId, originalType, 1, singleton: true))!.Single().After;
        var replacement = (await rig.Ships.GrantAsync(character.CharacterId, replacementType, 1, singleton: true))!.Single().After;
        var wrongSize = (await rig.Ships.GrantAsync(character.CharacterId, wrongSizeType, 1, singleton: true))!.Single().After;
        Assert.IsType<Eve.Ships.ShipChanged>(await rig.Ships.MoveAsync(character.CharacterId,
            original.Id, Rig.Station, tengu.Id, rigFlag, null));
        var bound = Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [new PyLong(tengu.Id)]));
        ValueTask<PyValue> FitAsync(Eve.Inventory.Item item) => rig.InventoryCallAsync(session, "FitFitting", bound,
            [new PyLong(tengu.Id), new PyInt(tenguType),
                new PyDict([new(new PyInt(item.TypeId), new PyList([new PyLong(item.Id)]))]), new PyLong(Rig.Station),
                Py.KeyVal(("modulesByFlag", new PyDict([new(new PyInt(rigFlag), new PyInt(item.TypeId))]))),
                new PyDict([]), PyBool.True]);

        foreach (var candidate in new[] { wrongSize, replacement })
        {
            Assert.Empty(Assert.IsType<PyList>(await FitAsync(candidate)).Items);
            var kept = (await rig.Items.GetAsync(original.Id))!;
            Assert.Equal((tengu.Id, rigFlag), (kept.LocationId, kept.Flag));
            Assert.Equal(Rig.Station, (await rig.Items.GetAsync(candidate.Id))!.LocationId);
        }
    }

    [PgFact]
    public async Task A_saved_tengu_fitting_swaps_the_requested_subsystem_and_keeps_the_old_one_on_failure()
    {
        const int tenguType = 29_984;
        const int defensiveFlag = 126;
        int[] subsystemTypes = [45_625, 45_589, 45_601, 45_613];
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var hull = (await rig.Ships.GrantAsync(character.CharacterId, tenguType, 1, singleton: false))!.Single().After;
        var subsystems = new List<long>();
        foreach (var type in subsystemTypes)
            subsystems.Add((await rig.Ships.GrantAsync(character.CharacterId, type, 1, singleton: false))!.Single().After.Id);
        Assert.Single(await rig.Ships.AssembleAsync(character.CharacterId, Rig.Station, [hull.Id], subsystems, null));
        var replacement = (await rig.Ships.GrantAsync(character.CharacterId, 45_590, 1, singleton: false))!.Single().After;
        var wrongHull = (await rig.Ships.GrantAsync(character.CharacterId, 45_586, 1, singleton: false))!.Single().After;
        var bound = Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null, [new PyLong(hull.Id)]));
        ValueTask<PyValue> FitAsync(Eve.Inventory.Item item) => rig.InventoryCallAsync(session, "FitFitting", bound,
            [new PyLong(hull.Id), new PyInt(tenguType),
                new PyDict([new(new PyInt(item.TypeId), new PyList([new PyLong(item.Id)]))]), new PyLong(Rig.Station),
                Py.KeyVal(("modulesByFlag", new PyDict([new(new PyInt(defensiveFlag), new PyInt(item.TypeId))]))),
                new PyDict([]), PyBool.True]);

        Assert.Single(Assert.IsType<PyList>(await FitAsync(wrongHull)).Items);
        Assert.Equal(hull.Id, (await rig.Items.GetAsync(subsystems[1]))!.LocationId);
        Assert.Equal(Rig.Station, (await rig.Items.GetAsync(wrongHull.Id))!.LocationId);

        Assert.Empty(Assert.IsType<PyList>(await FitAsync(replacement)).Items);
        Assert.Equal(Rig.Station, (await rig.Items.GetAsync(subsystems[1]))!.LocationId);
        var fitted = Assert.Single(await rig.Items.InLocationAsync(hull.Id, character.CharacterId), row => row.Flag == defensiveFlag);
        Assert.Equal(replacement.Id, fitted.Id);
        Assert.True(fitted.Singleton);
    }

    [Fact]
    public async Task Admin_get_bubble_id_requires_server_staff_role_and_uses_available_bubble_sources()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);

        session.Set("accountRole", new PyLong(0));
        session.Set("role", new PyLong(Eve.Services.GameMasterRoles.Gml));
        session.Set("rolesAtAll", new PyLong(Eve.Services.GameMasterRoles.Staff));
        var denied = await rig.BeyonceCallAsync(session, "AdminGetBubbleID", null, new PyLong(character.ShipId));
        Assert.Same(PyNone.Instance, denied);

        session.Set("role", new PyLong(1));
        Assert.Same(PyNone.Instance, await rig.BeyonceCallAsync(
            session, "AdminGetBubbleID", null, new PyLong(character.ShipId)));

        session.Set("accountRole", new PyLong(Eve.Services.GameMasterRoles.Gml));
        session.Set("role", new PyLong(0));
        session.Set("shipid", new PyLong(character.ShipId));
        session.Set("ballparkid", new PyLong(987653));
        var ownShipBubble = await rig.BeyonceCallAsync(
            session, "AdminGetBubbleID", null, new PyLong(character.ShipId));
        Assert.Equal(new PyLong(987653), ownShipBubble);

        const long otherItemId = 987654321;
        long requestedItem = 0;
        rig.Beyonce.BubbleIdForItem = (_, itemId, _) =>
        {
            requestedItem = itemId;
            return ValueTask.FromResult<long?>(987654);
        };

        var bubble = await rig.BeyonceCallAsync(session, "AdminGetBubbleID", null, new PyLong(otherItemId));
        Assert.Equal(new PyLong(987654), bubble);
        Assert.Equal(otherItemId, requestedItem);

        rig.Beyonce.BubbleIdForItem = (_, _, _) => ValueTask.FromResult<long?>(null);
        Assert.Same(PyNone.Instance, await rig.BeyonceCallAsync(
            session, "AdminGetBubbleID", null, new PyLong(otherItemId)));
        Assert.True(((Eve.Services.IService)rig.Beyonce).HasMethod("AdminGetBubbleID"));
    }

    [Fact]
    public async Task Get_cyno_jammer_state_uses_the_session_system_and_returns_filetime_or_none()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        session.Set("solarsystemid2", new PyInt(0));
        session.Set("solarsystemid", new PyInt(30000142));

        Assert.Same(PyNone.Instance, await rig.BeyonceCallAsync(session, "GetCynoJammerState"));

        const long activationFileTime = 133900000000000000L;
        long requestedSystem = 0;
        rig.Beyonce.CynoJammerOnlineSimTimeForSystem = (systemId, _) =>
        {
            requestedSystem = systemId;
            return ValueTask.FromResult<long?>(activationFileTime);
        };
        var state = await rig.BeyonceCallAsync(session, "GetCynoJammerState");

        Assert.Equal(new PyLong(activationFileTime), state);
        Assert.Equal(30000142, requestedSystem);

        rig.Beyonce.CynoJammerOnlineSimTimeForSystem = (_, _) => ValueTask.FromResult<long?>(0);
        Assert.Equal(new PyLong(0), await rig.BeyonceCallAsync(session, "GetCynoJammerState"));
        Assert.True(((Eve.Services.IService)rig.Beyonce).HasMethod("GetCynoJammerState"));
    }

    [Fact]
    public async Task Ship_dirt_timestamp_is_a_current_EVE_filetime_without_a_stored_record()
    {
        const long nowUnixMs = 1_000;
        var service = new ShipService(null!, () => nowUnixMs);

        Assert.Equal(new PyLong(116444736000000000L + nowUnixMs * 10_000L), await service.GetDirtTimestamp(null!));
    }

      [PgFact]
      public async Task A_high_security_undock_checks_for_an_active_criminal_timer_after_success()
      {
          var (rig, character, session) = await DockedAsync();
          await using var _ = rig;
          var criminalEntries = new List<(long Character, long System, double Security)>();
          rig.Space.PilotEnteredSystem = (characterId, systemId, security, _) =>
          {
              criminalEntries.Add((characterId, systemId, security));
              return Task.CompletedTask;
          };
            rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
                new Eve.Crimewatch.CombatState(0, 0, 0, long.MaxValue, Eve.Crimewatch.Flag.Criminal, 0, 0));

          await UndockAsync(rig, session);

          var entry = Assert.Single(criminalEntries);
          Assert.Equal(character.CharacterId, entry.Character);
          Assert.Equal(session.GetInt("solarsystemid"), entry.System);
          Assert.True(entry.Security >= 0.5);
            Assert.Contains(rig.Sim.Heard, message =>
                message is Eve.Space.SimCrimewatchFlagActive active && active.SessionId == (ulong)session.SessionId &&
                active.IsCriminal && active.ExpiresAtUnixMs == long.MaxValue);
      }

      [PgFact]
      public async Task An_active_suspect_flag_is_sent_with_its_authoritative_expiry()
      {
          var (rig, _, session) = await DockedAsync();
          await using var _ = rig;
          const long expiresAtUnixMs = long.MaxValue;
          rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
              new Eve.Crimewatch.CombatState(0, 0, 0, expiresAtUnixMs, Eve.Crimewatch.Flag.Suspect, 0, 0));

          await UndockAsync(rig, session);

          var flag = Assert.Single(rig.Sim.Heard.OfType<Eve.Space.SimCrimewatchFlagActive>());
          Assert.False(flag.IsCriminal);
          Assert.Equal(expiresAtUnixMs, flag.ExpiresAtUnixMs);
      }

      private static async Task<(Rig Rig, Eve.Characters.Created Character, ClientSession Session)> DockedAsync(
        TimeSpan? protection = null, Eve.Scheduler.LocalTimers? localTimers = null)
    {
        var rig = await Rig.CreateAsync(protection, localTimers: localTimers);
        var character = await rig.NewCharacterAsync();
        return (rig, character, await rig.SessionAsync(character));
    }

    private static SimNotify TargetNotification(ClientSession session, string action, long? targetId = null)
    {
        var args = targetId is { } id
            ? Py.Tuple(new PyStr(action), new PyLong(id))
            : Py.Tuple(new PyStr(action));
        return new SimNotify((ulong)session.SessionId, "OnTarget", "shipid",
            MarshalCodec.Encode(args));
    }

    private static Eve.Scheduler.LocalTimers CooldownElapsedTimers() => new(delay: (duration, token) =>
        duration == TimeSpan.FromSeconds(10)
            ? Task.CompletedTask
            : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token));

    [PgFact]
    public async Task Npc_combat_from_both_sides_persists_renews_and_blocks_safe_logoff_until_expiry()
    {
        var logoffStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishLogoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var spaceTimers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
        {
            if (duration != TimeSpan.FromSeconds(30)) return Task.CompletedTask;
            logoffStarted.TrySetResult();
            return finishLogoff.Task.WaitAsync(token);
        });
        var (rig, character, session) = await DockedAsync(localTimers: spaceTimers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);

        var schema = $"cwt_{Guid.NewGuid():N}"[..16];
        rig.KeepSchemas(schema);
        await Eve.Crimewatch.PgCrimewatchStore.MigrateAsync(rig.Source, schema);
        var store = new Eve.Crimewatch.PgCrimewatchStore(rig.Source, schema);
        var characterSessions = new Eve.Services.CharacterSessions();
        characterSessions.Enter(character.CharacterId, session);
        using var crimewatchTimers = new Eve.Scheduler.LocalTimers(delay: (_, token) =>
            Task.Delay(Timeout.InfiniteTimeSpan, token));
        using var crimewatch = new Eve.Services.Crimewatch.CrimewatchRuntime(
            store, characterSessions, () => rig.Now, new NpcTimerPersistence(), localTimers: crimewatchTimers);
        rig.Space.RecordNpcTimerAsync = crimewatch.RecordNpcTimerAsync;
        rig.Space.CrimewatchStateOf = crimewatch.StateOfAsync;
        rig.Space.LifecycleBlockers = async (action, pilotSession, _, token) =>
        {
            if (action != Eve.Services.Space.ShipLifecycleAction.SafeLogoff || pilotSession.CharacterId is not { } characterId)
                return Array.Empty<string>();
            return (await crimewatch.StateOfAsync(characterId, token)).NpcUntilMs > rig.Now
                ? ["combat_timer"]
                : Array.Empty<string>();
        };

        var report = await rig.Space.SpawnNpcsAsync(session, "Blood Visionary", 1, CancellationToken.None);
        Assert.Null(report.Error);
        var npc = rig.Sim.Heard.OfType<SimSpawn>().Last();
        var npcShipId = npc.Ship.ShipId;
        var npcDeadline = Rig.ClockMs + Eve.Crimewatch.CombatState.NpcDurationMs;

        KeyValuePair<PyValue, PyValue> Field(string name, PyValue value) => new(new PyStr(name), value);
        PyDict Damage(string attackType, long source, long target) => new PyDict([
            Field("attackType", new PyStr(attackType)),
            Field("source", new PyLong(source)),
            Field("target", new PyLong(target)),
        ]);

        void ReportDamage(string attackType, long source, long target) => rig.Sim.Say(new SimNotify(
            (ulong)session.SessionId,
            "OnDamageMessage",
            "clientID",
            MarshalCodec.Encode(Py.Tuple(Damage(attackType, source, target)))));

        Events.Of(session);
        ReportDamage("me", character.ShipId, npcShipId);
        Assert.Contains(Events.Of(session, clear: false), note => note.Name == "OnDamageMessage");
        await rig.Space.QuiesceAsync();
        var firstNotes = Events.Of(session);
        var afterPlayerHit = await store.StateOfAsync(character.CharacterId);
        Assert.True(firstNotes.Any(note => note.Name == "OnNpcTimerUpdate"),
            $"NPC {npcShipId}, ship {character.ShipId}, timer {afterPlayerHit.NpcUntilMs}; {string.Join(Environment.NewLine, rig.Log)}");
        var firstTimer = Assert.Single(firstNotes, note => note.Name == "OnNpcTimerUpdate");
        Assert.Equal("charid", firstTimer.IdType);
        Assert.Equal([new PyInt(402), new PyLong(Py.FileTimeFromUnixMs(npcDeadline))], firstTimer.Args);
        Assert.Contains(firstNotes, note => note.Name == "OnDamageMessage");
        Assert.Equal(npcDeadline, (await new Eve.Crimewatch.PgCrimewatchStore(rig.Source, schema)
            .StateOfAsync(character.CharacterId)).NpcUntilMs);

        var reconnect = new ClientSession(new Sink())
        {
            SessionId = session.SessionId + 1,
            ClientId = session.ClientId + 1,
            UserId = session.UserId,
        };
        reconnect.CharacterId = character.CharacterId;
        reconnect.Set("solarsystemid", new PyInt(session.GetInt("solarsystemid")!.Value));
        characterSessions.Enter(character.CharacterId, reconnect);
        var crimewatchService = new Eve.Services.Crimewatch.CrimewatchService(store, crimewatch, () => rig.Now);
        var clientStates = (PyTuple)await ((Eve.Services.IService)crimewatchService).CallAsync(new ServiceCall
        {
            Method = "GetClientStates",
            Args = [],
            Session = reconnect,
        });
        var reconnectNpcTimer = (PyTuple)((PyTuple)clientStates.Items[0]).Items[2];
        Assert.Equal([new PyInt(402), new PyLong(Py.FileTimeFromUnixMs(npcDeadline))], reconnectNpcTimer.Items);

        rig.Now += 10_000;
        var renewedDeadline = npcDeadline + 10_000;
        Events.Of(reconnect);
        ReportDamage("otherPlayerWeapons", npcShipId, character.ShipId);
        await rig.Space.QuiesceAsync();
        var renewedNotes = Events.Of(reconnect);
        Assert.True(renewedNotes.Any(note => note.Name == "OnNpcTimerUpdate"), string.Join(Environment.NewLine, rig.Log));
        var renewedTimer = Assert.Single(renewedNotes, note => note.Name == "OnNpcTimerUpdate");
        Assert.Equal([new PyInt(402), new PyLong(Py.FileTimeFromUnixMs(renewedDeadline))], renewedTimer.Args);
        Assert.Equal(renewedDeadline, (await new Eve.Crimewatch.PgCrimewatchStore(rig.Source, schema)
            .StateOfAsync(character.CharacterId)).NpcUntilMs);

        var shipOid = await rig.BindShipInSpaceAsync(session);
        Events.Of(session);
        var blocked = Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", shipOid));
        Assert.Equal([new PyStr("combat_timer")], blocked.Items);
        Assert.True(rig.Space.IsInSpace(session));

        rig.Now = renewedDeadline;
        var allowed = Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", shipOid));
        Assert.Empty(allowed.Items);
        session.RunAfterResponse();
        Assert.Contains(Events.Of(session), note => note.Name == "OnSafeLogoffTimerStarted");
        await logoffStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        finishLogoff.TrySetResult();
        await Rig.UntilAsync(() => !rig.Space.IsInSpace(session));
        await rig.Space.QuiesceAsync();
        Assert.Contains(Events.Of(session), note => note.Name == "OnSafeLogoffActivated");
    }

    private sealed class NpcTimerPersistence : Eve.Services.Crimewatch.ICrimewatchPersistenceCallbacks
    {
        public Task<IReadOnlyList<Eve.Services.Crimewatch.SecurityStatusTransaction>> SecurityStatusTransactionsOfAsync(long characterId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<long?> StartDuelChallengeAsync(long challengerCharacterId, long targetCharacterId, long challengerCorporationId, long challengerAllianceId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<Eve.Services.Crimewatch.LimitedEngagement>> LimitedEngagementsAsync(long nowUnixMs, long? characterId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Eve.Services.Crimewatch.LimitedEngagement>>([]);

        public Task UpsertLimitedEngagementAsync(long firstCharacterId, long secondCharacterId, long expiresAtUnixMs, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ExpireLimitedEngagementAsync(long firstCharacterId, long secondCharacterId, long expectedExpiresAtUnixMs, long nowUnixMs, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> RespondToDuelChallengeAsync(long responderCharacterId, long challengerCharacterId, long challengeExpiresAtFileTime, bool accept, long? engagementExpiresAtUnixMs, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [PgFact]
    public async Task Safe_logoff_closes_the_space_session_after_its_timer()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
        {
            if (duration != TimeSpan.FromSeconds(30)) return Task.CompletedTask;
            started.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var oid = await rig.BindShipInSpaceAsync(session);

        var result = await rig.ShipCallAsync(session, "SafeLogoff", oid);

        Assert.Empty(Assert.IsType<PyList>(result).Items);
        Assert.DoesNotContain(Events.Of(session), message => message.Name == "OnSafeLogoffTimerStarted");
        session.RunAfterResponse();
        var startedEvent = Assert.Single(Events.Of(session));
        Assert.Equal(("OnSafeLogoffTimerStarted", "clientID"), (startedEvent.Name, startedEvent.IdType));
        Assert.IsType<PyLong>(Assert.Single(startedEvent.Args));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        await Rig.UntilAsync(() => !rig.Space.IsInSpace(session));

        await rig.Space.QuiesceAsync();
        var activatedEvent = Assert.Single(Events.Of(session));
        Assert.Equal(("OnSafeLogoffActivated", "clientID"), (activatedEvent.Name, activatedEvent.IdType));
        Assert.Empty(activatedEvent.Args);
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        var spaceItem = await rig.SpaceItems.GetAsync(character.ShipId);
        var system = session.GetInt("solarsystemid")!.Value;
        Assert.Equal(system, ship.LocationId);
        Assert.Equal(Eve.Ships.CharacterShips.InSpaceFlag, ship.Flag);
        Assert.Equal((int)system, spaceItem?.SolarSystemId);
    }

    [PgFact]
    public async Task Aborting_safe_logoff_keeps_the_session_and_ship_in_space()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
        {
            if (duration != TimeSpan.FromSeconds(30)) return Task.CompletedTask;
            started.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var oid = await rig.BindShipInSpaceAsync(session);
        var closed = false;
        session.Closed += () => closed = true;

        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", oid)).Items);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.ShipCallAsync(session, "AbortSafeLogoff", oid);
        release.TrySetResult();
        await Task.Delay(25);

        Assert.False(closed);
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Equal(character.ShipId, session.GetInt("shipid"));
    }

    [PgFact]
    public async Task A_movement_command_aborts_a_running_safe_logoff()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
        {
            if (duration != TimeSpan.FromSeconds(30)) return Task.CompletedTask;
            started.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var (rig, _, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var oid = await rig.BindShipInSpaceAsync(session);
        var closed = false;
        session.Closed += () => closed = true;

        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", oid)).Items);
        session.RunAfterResponse();
        Assert.Equal("clientID", Assert.Single(Events.Of(session), message => message.Name == "OnSafeLogoffTimerStarted").IdType);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Space.Command(session, SimCommands.Stop);
        release.TrySetResult();
        await Task.Delay(25);

        Assert.False(closed);
        Assert.True(rig.Space.IsInSpace(session));
        var abortedEvent = Assert.Single(Events.Of(session), message => message.Name == "OnSafeLogoffAborted");
        Assert.Equal("clientID", abortedEvent.IdType);
        Assert.Equal("UI/Inflight/SafeLogoff/SafeLogoffCantOrbitOrKeepAtRangeBody", JsSemantics.StringValue(Assert.Single(abortedEvent.Args)));
    }

    [PgFact]
    public async Task Asking_for_targets_does_not_abort_a_running_safe_logoff()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
        {
            if (duration != TimeSpan.FromSeconds(30)) return Task.CompletedTask;
            started.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var (rig, _, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var oid = await rig.BindShipInSpaceAsync(session);
        var closed = false;
        session.Closed += () => closed = true;

        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", oid)).Items);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rig.Space.OrderAsync(session, TargetingOrder.Targets, [], CancellationToken.None);
        release.TrySetResult();
        await Rig.UntilAsync(() => closed && !rig.Space.IsInSpace(session));

        Assert.True(closed);
        Assert.False(rig.Space.IsInSpace(session));
    }

    [PgFact]
    public async Task A_refused_target_lock_does_not_abort_safe_logoff()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
        {
            if (duration != TimeSpan.FromSeconds(30)) return Task.CompletedTask;
            started.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var (rig, _, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var oid = await rig.BindShipInSpaceAsync(session);
        var closed = false;
        session.Closed += () => closed = true;

        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", oid)).Items);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        rig.Sim.TargetAnswer = new CommandReply(false, 0, "TARGET_OUT_OF_RANGE");
        var refusal = await rig.Space.OrderAsync(session, TargetingOrder.Lock, [60015249], CancellationToken.None);
        Assert.False(refusal!.Ok);
        Assert.DoesNotContain(Events.Of(session), message => message.Name is "OnSafeLogoffFailed" or "OnSafeLogoffAborted");
        release.TrySetResult();
        await Rig.UntilAsync(() => closed && !rig.Space.IsInSpace(session));
        Assert.True(closed);
    }

    [PgFact]
    public async Task Target_lock_notifications_update_safe_logoff_state_until_loss_or_clear()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var oid = await rig.BindShipInSpaceAsync(session);
        const long target = 60015249;

        rig.Sim.Say(TargetNotification(session, "add", target));
        var added = Assert.Single(Events.Of(session));
        Assert.Equal(("OnMultiEvent", "clientID"), (added.Name, added.IdType));
        AssertTargetDogmaEvent(added, "add", target);
        Assert.NotEmpty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", oid)).Items);

        rig.Sim.Say(TargetNotification(session, "lost", target));
        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", oid)).Items);
        await rig.ShipCallAsync(session, "AbortSafeLogoff", oid);

        rig.Sim.Say(TargetNotification(session, "add", target));
        Assert.NotEmpty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", oid)).Items);
        rig.Sim.Say(TargetNotification(session, "clear"));
        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", oid)).Items);
        await rig.ShipCallAsync(session, "AbortSafeLogoff", oid);

        const long jammer = 9988400002187;
        rig.Sim.Say(TargetNotification(session, "add", target));
        rig.Sim.Say(TargetNotification(session, "add", jammer));
        var clear = Py.Tuple(new PyStr("OnTargetClear"), PyValue.PythonSet([new PyLong(jammer)]));
        var batch = Py.Tuple(new PyList([Py.Tuple(clear, new PyLong(Py.FileTimeFromUnixMs(rig.Now)))]));
        rig.Sim.Say(new SimNotify((ulong)session.SessionId, "OnMultiEvent", "clientID", MarshalCodec.Encode(batch)));
        Assert.NotEmpty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", oid)).Items);
        rig.Sim.Say(TargetNotification(session, "lost", jammer));
        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(session, "SafeLogoff", oid)).Items);
        await rig.ShipCallAsync(session, "AbortSafeLogoff", oid);
    }

    [PgFact]
    public async Task An_accepted_pending_lock_cancels_safe_logoff_and_blocks_both_pilots()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timerCount = 0;
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
        {
            if (duration != TimeSpan.FromSeconds(30)) return Task.CompletedTask;
            if (Interlocked.Increment(ref timerCount) == 2) started.TrySetResult();
            return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token);
        });
        var (rig, _, source) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, source);
        var targetCharacter = await rig.NewCharacterAsync("Targeted Pilot");
        var target = await rig.SessionAsync(targetCharacter, id: 2);
        await InSpaceAsync(rig, target);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var sourceOid = await rig.BindShipInSpaceAsync(source);
        var targetOid = await rig.BindShipInSpaceAsync(target);

        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(source, "SafeLogoff", sourceOid)).Items);
        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(target, "SafeLogoff", targetOid)).Items);
        source.RunAfterResponse();
        target.RunAfterResponse();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var accepted = await rig.Space.OrderAsync(source, TargetingOrder.Lock, [targetCharacter.ShipId], CancellationToken.None);

        Assert.True(accepted!.Ok);
        Assert.True(accepted.Pending);
        var sourceFailure = Assert.Single(Events.Of(source), message => message.Name == "OnSafeLogoffFailed");
        var targetFailure = Assert.Single(Events.Of(target), message => message.Name == "OnSafeLogoffFailed");
        Assert.Equal("UI/Inflight/SafeLogoff/SafeLogoffCantTargetLockBody",
            JsSemantics.StringValue(Assert.Single(Assert.IsType<PyList>(Assert.Single(sourceFailure.Args)).Items)));
        Assert.Equal("UI/Inflight/SafeLogoff/SafeLogoffCantBeTargetLockedBody",
            JsSemantics.StringValue(Assert.Single(Assert.IsType<PyList>(Assert.Single(targetFailure.Args)).Items)));
        Assert.NotEmpty(Assert.IsType<PyList>(await rig.ShipCallAsync(source, "SafeLogoff", sourceOid)).Items);
        Assert.NotEmpty(Assert.IsType<PyList>(await rig.ShipCallAsync(target, "SafeLogoff", targetOid)).Items);

        rig.Sim.Say(TargetNotification(source, "add", targetCharacter.ShipId));
        rig.Sim.Say(TargetNotification(target, "otheradd", source.GetInt("shipid")!.Value));
        rig.Sim.Say(TargetNotification(source, "lost", targetCharacter.ShipId));
        rig.Sim.Say(TargetNotification(target, "otherlost", source.GetInt("shipid")!.Value));

        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(target, "SafeLogoff", targetOid)).Items);
        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(source, "SafeLogoff", sourceOid)).Items);
        await rig.ShipCallAsync(target, "AbortSafeLogoff", targetOid);
        await rig.ShipCallAsync(source, "AbortSafeLogoff", sourceOid);
    }

    [PgFact]
    public async Task A_pending_lock_the_simulation_gives_up_stops_blocking_safe_logoff_for_both_pilots()
    {
        var (rig, _, source) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, source);
        var targetCharacter = await rig.NewCharacterAsync("Targeted Pilot");
        var target = await rig.SessionAsync(targetCharacter, id: 2);
        await InSpaceAsync(rig, target);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var sourceOid = await rig.BindShipInSpaceAsync(source);
        var targetOid = await rig.BindShipInSpaceAsync(target);

        var accepted = await rig.Space.OrderAsync(source, TargetingOrder.Lock, [targetCharacter.ShipId], CancellationToken.None);
        Assert.True(accepted!.Ok);
        Assert.True(accepted.Pending);
        Assert.NotEmpty(Assert.IsType<PyList>(await rig.ShipCallAsync(source, "SafeLogoff", sourceOid)).Items);
        Assert.NotEmpty(Assert.IsType<PyList>(await rig.ShipCallAsync(target, "SafeLogoff", targetOid)).Items);

        // the pending lock is dropped (the ship warped, the lock window broke): the simulation says it by this service notification alone, with no OnTarget
        rig.Sim.Say(new SimServiceNotify((ulong)source.SessionId, "target", "FailLockTarget",
            MarshalCodec.Encode(Py.Tuple(new PyLong(targetCharacter.ShipId)))));

        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(source, "SafeLogoff", sourceOid)).Items);
        Assert.Empty(Assert.IsType<PyList>(await rig.ShipCallAsync(target, "SafeLogoff", targetOid)).Items);
        await rig.ShipCallAsync(source, "AbortSafeLogoff", sourceOid);
        await rig.ShipCallAsync(target, "AbortSafeLogoff", targetOid);
    }

    [PgFact]
    public async Task Ejecting_in_space_leaves_the_hull_and_boards_it_back()
    {
        var sessionChangeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSessionChange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionChangeTimerCount = 0;
        using var timers = new Eve.Scheduler.LocalTimers(delay: async (after, token) =>
        {
            if (after == TimeSpan.FromSeconds(10) && Interlocked.Increment(ref sessionChangeTimerCount) > 1)
            {
                sessionChangeStarted.TrySetResult();
                await releaseSessionChange.Task.WaitAsync(token);
            }
        });
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await TrainBoardingSkillsAsync(rig, character.CharacterId, Rig.Cockroach);
        await InSpaceAsync(rig, session);
        await Rig.UntilAsync(() => timers.Count == 0);
        IReadOnlyList<string> blockers = ["weapon_timer"];
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult(blockers);
        var shipId = character.ShipId;
        var systemId = (int)session.GetInt("solarsystemid")!.Value;
        var oid = await rig.BindShipInSpaceAsync(session);

        var blockedEject = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.ShipCallAsync(session, "Eject", oid));
        Assert.Equal("CannotEjectActiveWeaponsTimer", blockedEject.Error.UserErrorMessage);
        Assert.Equal(shipId, session.GetInt("shipid"));
        blockers = [];

        var ejected = await rig.ShipCallAsync(session, "Eject", oid);

        Assert.IsType<PyNone>(ejected);
        var capsuleId = (await rig.Characters.GetAsync(character.CharacterId))!.ShipId!.Value;
        Assert.NotEqual(shipId, capsuleId);
        Assert.Equal(capsuleId, session.GetInt("shipid"));
        Assert.Equal((systemId, 0),
            ((await rig.Items.GetAsync(shipId))!.LocationId, (await rig.Items.GetAsync(shipId))!.Flag));
        Assert.Equal((systemId, 0, Eve.Ships.CharacterShips.CapsuleTypeId),
            ((await rig.Items.GetAsync(capsuleId))!.LocationId, (await rig.Items.GetAsync(capsuleId))!.Flag, (await rig.Items.GetAsync(capsuleId))!.TypeId));

        await sessionChangeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var earlyBoard = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.ShipCallAsync(session, "Board", oid, new PyLong(shipId), new PyLong(capsuleId)));
        Assert.Equal("PerformSessionChangeInProgress", earlyBoard.Error.UserErrorMessage);
        releaseSessionChange.TrySetResult();
        await Rig.UntilAsync(() => !rig.Space.Transitions.SessionChangeActive((ulong)session.SessionId));

        blockers = ["concord_pursuit"];
        var pursuit = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.ShipCallAsync(session, "Board", oid, new PyLong(shipId), new PyLong(capsuleId)));
        Assert.Equal("CustomNotify", pursuit.Error.UserErrorMessage);
        Assert.Equal(capsuleId, session.GetInt("shipid"));
        blockers = ["weapon_timer"];

        await rig.Space.SpawnNpcsAsync(session, "Amarr Surveillance Officer", 1, CancellationToken.None);
        var officer = rig.Sim.Heard.OfType<SimSpawn>().Last().Ship.ShipId;
        rig.Sim.TargetAnswer = new CommandReply(true, 0, null) { Targets = [officer] };
        var police = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.ShipCallAsync(session, "Board", oid, new PyLong(shipId), new PyLong(capsuleId)));
        Assert.Contains("faction police", System.Text.Encoding.UTF8.GetString(MarshalCodec.Encode(police.Error.Payload)));
        rig.Sim.TargetAnswer = new CommandReply(true, 0, null);

        var board = await rig.ShipCallAsync(session, "Board", oid, new PyLong(shipId), new PyLong(shipId));

        Assert.IsType<PyTuple>(board);
        Assert.Equal(shipId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        Assert.Equal(shipId, session.GetInt("shipid"));
        Assert.Equal((systemId, 0),
            ((await rig.Items.GetAsync(shipId))!.LocationId, (await rig.Items.GetAsync(shipId))!.Flag));
        Assert.Null(await rig.Items.GetAsync(capsuleId));
        // Docked would end the session's view, and the simulation would refuse the boarded hull.
        Assert.Equal(LeaveWhy.Stored, rig.Sim.Heard.OfType<SimLeave>().Last().Why);
    }

    [PgFact]
    public async Task An_ejected_hull_and_its_contents_can_be_boarded_after_host_and_simulation_restart()
    {
        using var timers = new Eve.Scheduler.LocalTimers(delay: (_, _) => Task.CompletedTask);
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await TrainBoardingSkillsAsync(rig, character.CharacterId, Rig.Cockroach);
        await InSpaceAsync(rig, session);
        var shipId = character.ShipId;
        var system = checked((int)session.GetInt("solarsystemid")!.Value);
        var contents = await rig.Items.InContainerAsync(shipId);
        Assert.NotEmpty(contents);
        double[] position = [120d, 240d, 360d];
        double[] direction = [0d, 0d, 1d];
        rig.Sim.PositionAnswers[shipId] = position;
        rig.Sim.PositionDirectionAnswers[shipId] = direction;
        await Rig.UntilAsync(() => !rig.Space.Transitions.SessionChangeActive((ulong)session.SessionId));
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var oid = await rig.BindShipInSpaceAsync(session);
        await rig.ShipCallAsync(session, "Eject", oid);
        var capsule = session.GetInt("shipid")!.Value;
        Assert.NotEqual(shipId, capsule);
        session.Close();
        await rig.Space.QuiesceAsync();
        var pose = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(shipId));
        Assert.Equal(long.MaxValue, pose.ExpiresAtMs);
        rig.Containers.Dispose();
        rig.Space.Dispose();

        var sim = new FakeSim();
        using var restarted = new SpaceSessions(sim, rig.Ships, rig.Statics, rig.Stations, rig.Systems,
            () => rig.Now, localTimers: timers, spaceItems: rig.SpaceItems) { LifecycleBlockers = rig.Space.LifecycleBlockers };
        using var containers = new SpaceContainers(sim, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, restarted, () => rig.Now);
        await containers.RestoreAsync(system);
        var restored = Assert.Single(sim.Heard.OfType<SimEnter>(), enter => enter.Ship.ShipId == shipId);
        Assert.Equal(position, restored.Position);
        Assert.Equal(direction, restored.Direction);
        Assert.Contains(sim.Heard.OfType<SimLeave>(), leave =>
            leave.SessionId == restored.SessionId && leave.Why == LeaveWhy.Ejected);

        var returned = await rig.SessionAsync(character, 2);
        returned.Change([.. await restarted.GetSessionAttributesAsync(returned, character.CharacterId, CancellationToken.None)]);
        await restarted.OnCharacterEnteredAsync(returned, character.CharacterId, CancellationToken.None);
        await restarted.QuiesceAsync();
        Assert.Equal(capsule, returned.GetInt("shipid"));
        Assert.IsType<PyTuple>(await restarted.BoardAsync(returned, shipId, capsule, CancellationToken.None));
        Assert.Equal(shipId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        Assert.Null(await rig.SpaceItems.GetAsync(shipId));
        Assert.Equal(contents.OrderBy(item => item.Id), (await rig.Items.InContainerAsync(shipId)).OrderBy(item => item.Id));
    }

    [PgFact]
    public async Task A_failed_board_acknowledgement_does_not_leave_the_previous_hull_controllable()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await TrainBoardingSkillsAsync(rig, character.CharacterId, Rig.Cockroach);
        await InSpaceAsync(rig, session);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var oid = await rig.BindShipInSpaceAsync(session);
        var sessionId = (ulong)session.SessionId;
        await Rig.UntilAsync(() => !rig.Space.Transitions.SessionChangeActive(sessionId));
        await rig.ShipCallAsync(session, "Eject", oid);
        var capsuleId = session.GetInt("shipid")!.Value;
        await Rig.UntilAsync(() => !rig.Space.Transitions.SessionChangeActive(sessionId));

        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reply.SetException(new SimUnavailableException("Board acknowledgement lost."));
        rig.Sim.RespawnGate = reply;

        await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.ShipCallAsync(session, "Board", oid, new PyLong(character.ShipId), new PyLong(capsuleId)));
        Assert.True(session.IsClosed);
        Assert.Equal(character.ShipId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
    }

    [PgFact]
    public async Task Ejecting_from_a_battleship_with_a_usable_frigate_escape_bay_respawns_in_the_frigate()
    {
        var rig = await Rig.CreateAsync();
        await using var _ = rig;
        var escapeCapacityId = rig.Statics.AttributeId("frigateEscapeBayCapacity");
        Assert.NotNull(escapeCapacityId);
        var battleship = (await rig.Statics.TypesInGroupsAsync(["Battleship"]))
            .First(type => type.Attributes.GetValueOrDefault(escapeCapacityId.Value) > 0);
        var frigate = (await rig.Statics.TypesInGroupsAsync(["Frigate", "Assault Frigate", "Electronic Attack Ship", "Logistics Frigate"]))
            .First(type => type.CategoryId == 6);
        var character = await rig.NewCharacterAsync(shipTypeId: battleship.TypeId);
        foreach (var skillId in frigate.RequiredSkills)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId, [new Eve.Skills.CharacterSkill(skillId, 5, 0)]);
            await transaction.CommitAsync();
        }
        var session = await rig.SessionAsync(character);
        await InSpaceAsync(rig, session);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var systemId = session.GetInt("solarsystemid")!.Value;
        long frigateId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            frigateId = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(frigate.TypeId, character.CharacterId, character.ShipId,
                    Eve.Ships.CharacterShips.FrigateEscapeBayFlag, 1, true));
            await transaction.CommitAsync();
        }

        var ejected = await rig.Space.EjectAsync(session, CancellationToken.None);

        Assert.True(ejected is PyTuple, string.Join(Environment.NewLine, rig.Log));
        Assert.Equal(frigateId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        Assert.Equal(frigateId, session.GetInt("shipid"));
        var escaped = (await rig.Items.GetAsync(frigateId))!;
        Assert.Equal((systemId, Eve.Ships.CharacterShips.InSpaceFlag, frigate.TypeId), (escaped.LocationId, escaped.Flag, escaped.TypeId));
        Assert.Contains(rig.Sim.Heard.OfType<SimShipChanged>(), changed => changed.Ship.ShipId == character.ShipId && changed.Ship.Vitals is not null);
        Assert.Contains(rig.Sim.Heard.OfType<SimRespawn>(), respawn => respawn.Ship.ShipId == escaped.Id);
    }

    [PgFact]
    public async Task Destroying_an_abandoned_ejected_ship_persists_loss_without_replacing_the_pilots_capsule()
    {
        using var timers = new Eve.Scheduler.LocalTimers(delay: (_, _) => Task.CompletedTask);
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var shipId = character.ShipId;
        var lost = new TaskCompletionSource<ShipLoss>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Space.ShipLost += loss => lost.TrySetResult(loss);

        Assert.IsType<PyTuple>(await rig.Space.EjectAsync(session, CancellationToken.None));
        var capsuleId = (await rig.Characters.GetAsync(character.CharacterId))!.ShipId!.Value;
        ShipLoss? settlement = null;
        rig.Space.QueueInsuranceSettlementAsync = (_, _, loss, _) =>
        {
            settlement = loss;
            return Task.CompletedTask;
        };

        rig.Sim.Report(new SimDestroyed(
            (ulong)session.SessionId,
            shipId,
            0,
            [0, 0, 0],
            [1, 0, 0],
            1,
            0));

        var loss = await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(loss, settlement);
        Assert.Equal(character.CharacterId, loss.CharacterId);
        Assert.Equal(shipId, loss.ShipId);
        Assert.Equal((await rig.Characters.GetAsync(character.CharacterId))!.ShipId, capsuleId);
        Assert.Null(await rig.Items.GetAsync(shipId));
    }

    [PgFact]
    public async Task Ejecting_that_loses_the_mechanics_hull_bonus_destroys_the_abandoned_ship_through_the_loss_path()
    {
        var rig = await Rig.CreateAsync();
        await using var _ = rig;
        var character = await rig.NewCharacterAsync(shipTypeId: 582); // Bantam has ordinary SDE hitpoints, without the Cockroach QA hull modifier.
        var session = await rig.SessionAsync(character);
        await InSpaceAsync(rig, session);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        await rig.Statics.EnsureTypesAsync([3392]);
        var mechanics = rig.Statics.Type(3392);
        Assert.Equal("Mechanics", mechanics?.Name);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                [new Eve.Skills.CharacterSkill(mechanics!.TypeId, 5, 0)]);
            await transaction.CommitAsync();
        }
        var shipId = character.ShipId;
        var hullAttribute = rig.Statics.AttributeId("hp");
        Assert.NotNull(hullAttribute);
        var beforeFit = (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!;
        var oldHull = beforeFit.World.Get(shipId, hullAttribute.Value);
        var baseHull = rig.Statics.Type(beforeFit.Ship.TypeId)!.Attributes[hullAttribute.Value];
        Assert.Equal(baseHull * 1.25, oldHull, 2);
        await rig.Modules.SetShipConditionAsync(shipId, new Eve.Fitting.ShipCondition(0.9, 1, 1, 0, false));

        var lost = new TaskCompletionSource<ShipLoss>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Space.ShipLost += loss => lost.TrySetResult(loss);
        var respawnGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sim.RespawnGate = respawnGate;
        var ejecting = rig.Space.EjectAsync(session, CancellationToken.None).AsTask();
        ShipLoss loss;
        try
        {
            await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimRespawn>().Any());
            var destroyed = new SimDestroyed((1UL << 61) + 1, shipId, 0, [0, 0, 0], [1, 0, 0], 1, 0);
            rig.Sim.Report(destroyed);
            rig.Sim.Report(destroyed);
            loss = await lost.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            respawnGate.TrySetResult();
        }
        Assert.IsType<PyTuple>(await ejecting);
        await rig.Space.QuiesceAsync();
        var capsuleId = (await rig.Characters.GetAsync(character.CharacterId))!.ShipId!.Value;

        var heard = rig.Sim.Heard.ToArray();
        var changedIndex = Array.FindIndex(heard, message => message is SimShipChanged changed && changed.Ship.ShipId == shipId);
        var leaveIndex = Array.FindIndex(heard, message => message is SimLeave leave && leave.Why == LeaveWhy.Ejected);
        var destroyIndex = Array.FindIndex(heard, message => message is SimDestroy destroy && destroy.ShipId == shipId);
        Assert.True(changedIndex >= 0 && changedIndex < leaveIndex && leaveIndex < destroyIndex);
        var changed = rig.Sim.Heard.OfType<SimShipChanged>().Single(message => message.Ship.ShipId == shipId);
        Assert.Equal(baseHull, changed.Ship.Vitals!.StructureHp);
        Assert.True(changed.Ship.Condition!.Damage * changed.Ship.Vitals.StructureHp >= changed.Ship.Vitals.StructureHp);

        Assert.Equal(shipId, loss.ShipId);
        Assert.Equal(capsuleId, session.GetInt("shipid"));
        Assert.Null(await rig.Items.GetAsync(shipId));
        Assert.Null(await rig.SpaceItems.GetAsync(shipId));
    }

    [PgFact]
    public async Task An_outsider_cannot_board_a_targeted_ship_but_boarding_after_unlock_invalidates_insurance()
    {
        using var timers = new Eve.Scheduler.LocalTimers(delay: (_, _) => Task.CompletedTask);
        var (rig, owner, ownerSession) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        var outsider = await rig.NewCharacterAsync("Boarding Outsider", account: 2);
        await TrainBoardingSkillsAsync(rig, owner.CharacterId, Rig.Cockroach);
        await TrainBoardingSkillsAsync(rig, outsider.CharacterId, Rig.Cockroach);
        var outsiderSession = await rig.SessionAsync(outsider, id: 2);
        var observer = await rig.NewCharacterAsync("Targeting Observer", account: 3);
        var observerSession = await rig.SessionAsync(observer, id: 3);

        await InSpaceAsync(rig, ownerSession);
        await InSpaceAsync(rig, outsiderSession);
        await InSpaceAsync(rig, observerSession);
        var ownerSystemId = ownerSession.GetInt("solarsystemid")!.Value;
        var systemEntries = new List<(long CharacterId, long SolarSystemId, long ShipId)>();
        rig.Space.PilotEnteredSystem = (characterId, solarSystemId, _, _) =>
        {
            systemEntries.Add((characterId, solarSystemId, ownerSession.GetInt("shipid") ?? 0));
            return Task.CompletedTask;
        };
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);

        var ownerShipId = owner.ShipId;
        var outsiderShipId = outsider.ShipId;
        rig.Sim.PositionAnswers[ownerShipId] = [0, 0, 0];
        rig.Sim.PositionAnswers[outsiderShipId] = [6_500, 0, 0];

        Assert.IsType<PyTuple>(await rig.Space.EjectAsync(ownerSession, CancellationToken.None));
        await Task.Delay(25);
        var ownerCapsuleId = (await rig.Characters.GetAsync(owner.CharacterId))!.ShipId!.Value;
        rig.Sim.PositionAnswers[ownerCapsuleId] = [0, 0, 0];
        Assert.IsType<PyTuple>(await rig.Space.EjectAsync(outsiderSession, CancellationToken.None));
        await Task.Delay(25);
        var outsiderCapsuleId = (await rig.Characters.GetAsync(outsider.CharacterId))!.ShipId!.Value;
        rig.Sim.PositionAnswers[outsiderCapsuleId] = [6_650, 0, 0];
        rig.Sim.PositionRadiusAnswers[ownerShipId] = 60;
        rig.Sim.PositionRadiusAnswers[outsiderCapsuleId] = 40;

        rig.Sim.TargetAnswer = new CommandReply(true, 0, null) { Pending = false, Targets = [ownerShipId] };
        Assert.True((await rig.Space.OrderAsync(
            observerSession, TargetingOrder.Lock, [ownerShipId], CancellationToken.None))!.Ok);

        ShipBoarded? insuranceBoarding = null;
        rig.Space.InvalidateInsuranceForBoarding = (boarding, _) =>
        {
            insuranceBoarding = boarding;
            return ValueTask.CompletedTask;
        };

        var ownerBoard = await rig.Space.BoardAsync(
            ownerSession, ownerShipId, ownerCapsuleId, CancellationToken.None);
        Assert.IsType<PyTuple>(ownerBoard);
        Assert.Null(insuranceBoarding);
        Assert.Equal([(owner.CharacterId, ownerSystemId, ownerShipId)], systemEntries);
        await Task.Delay(25);

        Assert.IsType<PyTuple>(await rig.Space.EjectAsync(ownerSession, CancellationToken.None));
        await Task.Delay(25);
        ownerCapsuleId = (await rig.Characters.GetAsync(owner.CharacterId))!.ShipId!.Value;
        rig.Sim.PositionAnswers[ownerCapsuleId] = [0, 0, 0];

        var lockedBoard = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.BoardAsync(
            outsiderSession, ownerShipId, outsiderCapsuleId, CancellationToken.None).AsTask());
        Assert.Equal("CustomNotify", lockedBoard.Error.UserErrorMessage);

        rig.Sim.TargetAnswer = new CommandReply(true, 0, null) { Pending = false, Targets = [] };
        await rig.Space.OrderAsync(observerSession, TargetingOrder.Remove, [ownerShipId], CancellationToken.None);

        rig.Sim.PositionAnswers[outsiderCapsuleId] = [6_651, 0, 0];
        var tooFar = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.BoardAsync(
            outsiderSession, ownerShipId, outsiderCapsuleId, CancellationToken.None).AsTask());
        Assert.Equal("GenericTooFarAway", tooFar.Error.UserErrorMessage);

        rig.Sim.PositionAnswers[outsiderCapsuleId] = [6_650, 0, 0];
        var outsiderBoard = await rig.Space.BoardAsync(
            outsiderSession, ownerShipId, outsiderCapsuleId, CancellationToken.None);

        Assert.IsType<PyTuple>(outsiderBoard);
        Assert.Equal(owner.CharacterId, insuranceBoarding!.PreviousOwnerCharacterId);
        Assert.Equal(outsider.CharacterId, insuranceBoarding.ActorCharacterId);
        Assert.Equal((await rig.Characters.GetAsync(outsider.CharacterId))!.CorporationId, insuranceBoarding.ActorCorporationId);
        Assert.True(insuranceBoarding.BoardedAtFileTime > 0);
        Assert.Equal(ownerShipId, (await rig.Characters.GetAsync(outsider.CharacterId))!.ShipId);
    }

    [PgFact]
    public async Task Boarding_switches_the_active_ship_once_and_keeps_both_hulls_in_the_hangar()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await TrainBoardingSkillsAsync(rig, character.CharacterId, Rig.Cockroach);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var ships = (await rig.Ships.GrantAsync(character.CharacterId, Rig.Cockroach, 2, singleton: true))!;
        var first = ships[0].After;
        var second = ships[1].After;
        var oid = await rig.BindShipAsync(session);
        var beforeSimulation = rig.Sim.Heard.Count;

        async Task<PyValue> TryBoard(long shipId)
        {
            try
            {
                return await rig.ShipCallAsync(session, "Board", oid, new PyLong(shipId), new PyLong(character.ShipId));
            }
            catch (MachoWrappedException error)
            {
                Assert.Contains(error.Error.UserErrorMessage, new[] { "DeniedShipChanged", "ShipNotInHangar" });
                return error.Error.Payload;
            }
        }

        var results = await Task.WhenAll(TryBoard(first.Id), TryBoard(second.Id));

        var reply = Assert.IsType<PyTuple>(Assert.Single(results, result => result is PyTuple));
        Assert.Single(results, result => result is PyObjectEx);
        Assert.Equal(4, reply.Items.Count);
        Assert.All(reply.Items, item => Assert.IsType<PyDict>(item));

        var activeShipId = (await rig.Characters.GetAsync(character.CharacterId))!.ShipId;
        Assert.Contains(activeShipId, new long?[] { first.Id, second.Id });
        Assert.Equal(activeShipId, session.GetInt("shipid"));
        var hulls = new[]
        {
            (await rig.Items.GetAsync(character.ShipId))!,
            (await rig.Items.GetAsync(first.Id))!,
            (await rig.Items.GetAsync(second.Id))!,
        };
        Assert.All(hulls, hull => Assert.Equal((Rig.Station, Eve.Inventory.ItemFlags.Hangar), (hull.LocationId, hull.Flag)));
        Assert.Equal(beforeSimulation, rig.Sim.Heard.Count);
    }

    [PgFact]
    public async Task Boarding_a_strategic_cruiser_needs_one_subsystem_of_each_class()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        const int tengu = 29984;
        (int Type, int Flag)[] subsystems = [(45625, 125), (45589, 126), (45601, 127), (45613, 128)];
        await rig.Statics.EnsureTypesAsync([tengu, .. subsystems.Select(subsystem => subsystem.Type)]);
        await TrainBoardingSkillsAsync(rig, character.CharacterId, tengu);
        var ship = (await rig.Ships.GrantAsync(character.CharacterId, tengu, 1, singleton: true))!.Single().After;
        var oid = await rig.BindShipAsync(session);

        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.ShipCallAsync(
            session, "Board", oid, new PyLong(ship.Id), new PyLong(character.ShipId)));
        Assert.Equal("CustomNotify", denied.Error.UserErrorMessage);
        Assert.Equal(character.ShipId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            foreach (var (type, flag) in subsystems)
                await rig.Items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(type, character.CharacterId, ship.Id, flag, 1, true));
            await transaction.CommitAsync();
        }
        await rig.ShipCallAsync(session, "Board", oid, new PyLong(ship.Id), new PyLong(character.ShipId));
        Assert.Equal(ship.Id, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
    }

    [PgFact]
    public async Task Boarding_a_ship_is_refused_until_its_published_skill_requirements_are_trained()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        const int cruiserTypeId = 621;
        await rig.Statics.EnsureTypesAsync([cruiserTypeId], CancellationToken.None);
        var shipType = rig.Statics.Type(cruiserTypeId)!;
        var required = Eve.Fitting.FittingRules.RequiredSkills(shipType).ToArray();
        Assert.NotEmpty(required);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.ClearCharacterAsync(connection, transaction, character.CharacterId);
            await transaction.CommitAsync();
        }

        var ship = (await rig.Ships.GrantAsync(character.CharacterId, cruiserTypeId, 1, singleton: true))!.Single().After;
        var oid = await rig.BindShipAsync(session);
        var denied = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.ShipCallAsync(
            session, "Board", oid, new PyLong(ship.Id), new PyLong(character.ShipId)));
        Assert.Equal("ShipHasSkillPrerequisites", denied.Error.UserErrorMessage);
        var args = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(denied.Error.Payload).Header).Items[1]);
        var parameters = Assert.IsType<PyDict>(args.Items[1]).Entries.ToDictionary(
            pair => Assert.IsType<PyStr>(pair.Key).Value, pair => pair.Value);
        Assert.Equal(new PyInt(cruiserTypeId), parameters["item"]);
        Assert.Equal(new PyInt(required.Length), parameters["skillCount"]);
        Assert.Contains($" : Level {required[0].Level}", Assert.IsType<PyStr>(parameters["requiredSkills"]).Value);
        Assert.Equal(character.ShipId, session.GetInt("shipid"));
        Assert.Equal(character.ShipId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        Assert.Equal((Rig.Station, Eve.Inventory.ItemFlags.Hangar),
            ((await rig.Items.GetAsync(ship.Id))!.LocationId, (await rig.Items.GetAsync(ship.Id))!.Flag));

        await TrainBoardingSkillsAsync(rig, character.CharacterId, cruiserTypeId);

        var boarded = Assert.IsType<PyTuple>(await rig.ShipCallAsync(
            session, "Board", oid, new PyLong(ship.Id), new PyLong(character.ShipId)));
        Assert.Equal(4, boarded.Items.Count);
        Assert.Equal(ship.Id, session.GetInt("shipid"));
        Assert.Equal(ship.Id, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
    }

    [PgTheory]
    [InlineData("ActivateShip")]
    [InlineData("Board")]
    public async Task Docked_ship_activation_uses_the_session_hull_when_the_old_ship_argument_is_stale(string operation)
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await TrainBoardingSkillsAsync(rig, character.CharacterId, Rig.Cockroach);
        var next = Assert.Single((await rig.Ships.GrantAsync(character.CharacterId, Rig.Cockroach, 1, singleton: true))!).After;
        var oid = await rig.BindShipAsync(session);

        var result = Assert.IsType<PyTuple>(await rig.ShipCallAsync(session, operation, oid,
            InventoryWire.Id(next.Id), InventoryWire.Id(character.ShipId + 1)));

        Assert.Equal(4, result.Items.Count);
        Assert.Equal(next.Id, session.GetInt("shipid"));
        Assert.Equal(next.Id, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
    }

    [PgTheory]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    public async Task Docked_capsule_can_board_a_local_ship_with_combat_timers_or_a_stale_location(
        bool staleLocation, bool weaponsTimer, bool concordPursuit)
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await TrainBoardingSkillsAsync(rig, character.CharacterId, Rig.Cockroach);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "LeaveShip", oid, new PyLong(character.ShipId));
        var capsuleId = session.GetInt("shipid")!.Value;
        Assert.NotEqual(character.ShipId, capsuleId);

        var capsuleLocation = staleLocation ? Rig.Station + 1 : Rig.Station;
        if (staleLocation)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Items.MoveAsync(connection, transaction, capsuleId, capsuleLocation, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }

        var blockers = new List<string>();
        if (weaponsTimer) blockers.Add("weapon_timer");
        if (concordPursuit) blockers.Add("concord_pursuit");
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>(blockers);

        var response = Assert.IsType<PyTuple>(await rig.WireCallAsync(session, "ship", "MachoBindObject",
            [Py.Tuple(new PyLong(Rig.Station), new PyInt(15)),
             Py.Tuple(new PyStr("Board"), Py.Tuple(new PyLong(character.ShipId), new PyLong(capsuleId)), PyNone.Instance)]));
        var state = Assert.IsType<PyTuple>(response.Items[1]);
        Assert.Equal(4, state.Items.Count);
        Assert.All(state.Items, field => Assert.IsType<PyDict>(field));
        Assert.Contains(Assert.IsType<PyDict>(state.Items[0]).Entries,
            entry => entry.Key.Equals(InventoryWire.Id(character.ShipId)));
        Assert.Equal(character.ShipId, session.GetInt("shipid"));
        Assert.Equal(character.ShipId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        Assert.Null(await rig.Items.GetAsync(capsuleId));
        Assert.Contains(Events.Of(session), notification => notification.Name == "OnItemChange"
            && notification.Args[0] is PyPackedRow row
            && Events.Number(row.Values[0]) == capsuleId
            && Events.Number(row.Values[5]) == 0);
    }

    [PgFact]
    public async Task Docked_ship_switch_refusals_keep_their_client_reply_shapes()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var oid = await rig.BindShipAsync(session);
        var target = (await rig.Ships.GrantAsync(character.CharacterId, Rig.Cockroach, 1, singleton: true))!.Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.ClearCharacterAsync(connection, transaction, character.CharacterId);
            await rig.Items.MoveAsync(connection, transaction, target.Id, Rig.Station + 1, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }

        foreach (var method in new[] { "Board", "ActivateShip" })
        {
            var packet = await rig.WireReplyAsync(session, "ship", "MachoBindObject",
                [Py.Tuple(new PyLong(Rig.Station), new PyInt(15)),
                 Py.Tuple(new PyStr(method), Py.Tuple(new PyLong(target.Id), new PyLong(character.ShipId)), PyNone.Instance)]);
            Assert.Equal(MachoMessage.ErrorResponse, packet.Type);
            var payload = Assert.IsType<PyTuple>(packet.Payload);
            var wrapped = Assert.IsType<PySubStream>(Assert.Single(Assert.IsType<PyTuple>(payload.Items[2]).Items));
            var error = new MachoError((int)Assert.IsType<PyInt>(payload.Items[1]).Value, wrapped.Decoded!);
            Assert.Equal("ShipNotInHangar", error.UserErrorMessage);
        }
        Assert.Same(PyNone.Instance, await rig.ShipCallAsync(session, "LeaveShip", oid, new PyLong(target.Id)));
        var eject = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.ShipCallAsync(session, "Eject", oid));
        Assert.Equal("NoEjectingToSpaceInStation", eject.Error.UserErrorMessage);
        Assert.Equal(character.ShipId, session.GetInt("shipid"));
        Assert.Equal(character.ShipId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
    }

    [PgFact]
    public async Task Leaving_a_ship_prepares_a_capsule_then_board_switches_while_storing_the_hull()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await TrainBoardingSkillsAsync(rig, character.CharacterId, Rig.Cockroach);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var oid = await rig.BindShipAsync(session);

        var leave = await rig.ShipCallAsync(session, "LeaveShip", oid, new PyLong(character.ShipId));
        var capsuleId = leave switch
        {
            PyInt value => value.Value,
            PyLong value => value.Value,
            _ => 0,
        };

        Assert.True(capsuleId > 0);
        Assert.Equal(capsuleId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        Assert.Equal(capsuleId, session.GetInt("shipid"));
        var capsule = (await rig.Items.GetAsync(capsuleId))!;
        Assert.Equal((Rig.Station, Eve.Inventory.ItemFlags.Hangar), (capsule.LocationId, capsule.Flag));

        var board = await rig.ShipCallAsync(session, "Board", oid, new PyLong(character.ShipId), new PyLong(capsuleId));

        Assert.IsType<PyTuple>(board);
        Assert.Equal(character.ShipId, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        Assert.Equal(character.ShipId, session.GetInt("shipid"));
        var hull = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Rig.Station, Eve.Inventory.ItemFlags.Hangar), (hull.LocationId, hull.Flag));
        Assert.Null(await rig.Items.GetAsync(capsuleId));
    }

    internal static async Task TrainBoardingSkillsAsync(Rig rig, long characterId, int shipTypeId)
    {
        await rig.Statics.EnsureTypesAsync([shipTypeId], CancellationToken.None);
        var type = Assert.IsType<Eve.Dogma.TypeDef>(rig.Statics.Type(shipTypeId));
        var levels = (await rig.Skills.ForCharacterAsync(characterId)).ToDictionary(skill => skill.TypeId, skill => skill.Level);
        var needed = FittingRules.RequiredSkills(type).Where(skill => levels.GetValueOrDefault(skill.Skill) < skill.Level);
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Skills.GrantAsync(connection, transaction, characterId,
            needed.Select(skill => new Eve.Skills.CharacterSkill(skill.Skill, skill.Level, 0)));
        await transaction.CommitAsync();
    }

    /// <summary>Binds the ship service and undocks.</summary>
    private static async Task<(string Oid, PyValue Answer)> UndockAsync(Rig rig, ClientSession session)
    {
        var oid = await rig.BindShipAsync(session);
        var answer = await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        return (oid, answer);
    }

    private static SimEnter AssertUndockSimulationMessages(Rig rig)
    {
        var enter = Assert.Single(rig.Sim.Heard.OfType<SimEnter>());
        var heat = Assert.Single(rig.Sim.Heard.OfType<SimSetHeatProfile>());
        Assert.Equal(2, rig.Sim.Heard.Count);
        Assert.Equal(enter.SessionId, heat.SessionId);

        var profile = heat.Profile;
        Assert.Equal(3, profile.Capacity.Count);
        Assert.Equal(3, profile.InitialRackHeat.Count);
        Assert.Equal(3, profile.DissipationRate.Count);
        Assert.Equal(3, profile.Attenuation.Count);
        Assert.InRange(profile.ThermodynamicsLevel, 0, 5);
        Assert.True(double.IsFinite(profile.GenerationMultiplier) && profile.GenerationMultiplier > 0);
        Assert.Equal(1.0, profile.DamageMultiplier);
        Assert.All(profile.Capacity, value => Assert.True(double.IsFinite(value) && value > 0));
        Assert.All(profile.InitialRackHeat, value => Assert.True(double.IsFinite(value) && value >= 0));
        Assert.All(profile.DissipationRate, value => Assert.True(double.IsFinite(value) && value > 0));
        Assert.All(profile.Attenuation, value => Assert.True(double.IsFinite(value) && value > 0));
        Assert.Equal(enter.Ship.Modules.Count, profile.Modules.Count);
        Assert.Equal(
            enter.Ship.Modules.Select(module => (module.ItemId, module.Flag)).OrderBy(module => module.ItemId).ToArray(),
            profile.Modules.Select(module => (module.ModuleId, module.Flag)).OrderBy(module => module.ModuleId).ToArray());
        Assert.All(profile.Modules, module =>
        {
            Assert.True(double.IsFinite(module.StructureHp) && module.StructureHp > 0);
            Assert.True(double.IsFinite(module.DamageHp) && module.DamageHp >= 0);
            Assert.True(double.IsFinite(module.HeatDamageHp) && module.HeatDamageHp >= 0);
            Assert.True(double.IsFinite(module.HeatAbsorptionRate) && module.HeatAbsorptionRate >= 0);
        });
        return enter;
    }

    private static async Task<(string Oid, PyValue Answer)> InSpaceAsync(Rig rig, ClientSession session)
    {
        var undocked = await UndockAsync(rig, session);
        Sequence.Of(session);
        return undocked;
    }

    /// <summary>In space with the session change timer over. <see cref="CooldownElapsedTimers"/> ends it on another thread, and a dock or jump asked before that is refused.</summary>
    private static async Task<(string Oid, PyValue Answer)> InSpaceSettledAsync(Rig rig, ClientSession session)
    {
        var undocked = await InSpaceAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.Transitions.SessionChangeActive((ulong)session.SessionId));
        return undocked;
    }

    [PgFact]
    public async Task Undock_with_a_stale_ship_id_leaves_the_active_ship_docked()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var oid = await rig.BindShipAsync(session);
        var stale = (await rig.Ships.GrantAsync(character.CharacterId, 601, 1, singleton: true))!.Single().After.Id;
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.ShipCallAsync(session, "Undock", oid, new PyLong(stale), PyBool.False));

        Assert.Equal("ShipNotInHangar", error.Error.UserErrorMessage);
        Assert.Empty(rig.Sim.Heard.OfType<SimEnter>());
        // A ship change after the RPC's preflight must also be caught by the inventory transaction.
        Assert.Null((await rig.Ships.UndockAsync(character.CharacterId, expectedShipId: stale)).Moved);
        Assert.Equal(Rig.Station, (await rig.Items.GetAsync(character.ShipId))!.LocationId);
        Assert.Equal(Rig.Station, session.GetInt("stationid"));
        Assert.Equal(PyNone.Instance, await rig.ShipCallAsync(session, "Undock", oid, new PyLong(character.ShipId), PyBool.False));
        Assert.True(rig.Space.IsInSpace(session));
    }

    [PgFact]
    public async Task Assembling_in_space_splits_one_owned_cargo_hull_and_leaves_the_station_hangar_alone()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var character = await rig.NewCharacterAsync(shipTypeId: 20185); // Charon
        var session = await rig.SessionAsync(character);
        var hangar = (await rig.Ships.GrantAsync(character.CharacterId, 672, 3, singleton: false))!.Single().After;
        Item cargo;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            cargo = await rig.Items.MoveStackAsync(connection, transaction, hangar, 2, character.CharacterId, character.ShipId, CharacterShips.CargoFlag);
            await transaction.CommitAsync();
        }
        await InSpaceAsync(rig, session);
        var oid = await rig.BindShipInSpaceAsync(session);
        var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.ShipCallAsync(session, "AssembleShip", oid, new PyList([new PyLong(hangar.Id)])));
        Assert.True(refusal.Error.IsUserError);
        var result = await rig.ShipCallAsync(session, "AssembleShip", oid, new PyList([new PyLong(cargo.Id)]));
        var assembled = (await rig.Items.GetAsync(Id(result)))!;
        Assert.True(assembled.Singleton);
        Assert.Equal((character.ShipId, CharacterShips.CargoFlag), (assembled.LocationId, assembled.Flag));
        Assert.NotEqual(cargo.Id, assembled.Id);
        Assert.Equal(1, (await rig.Items.GetAsync(cargo.Id))!.Quantity);
        Assert.False((await rig.Items.GetAsync(hangar.Id))!.Singleton);
    }

    [PgFact]
    public async Task The_ship_service_binds_to_the_station_the_character_is_at_and_to_no_other_place()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;

        var oid = await rig.BindShipAsync(session);
        Assert.StartsWith("N=65450:", oid);
        Assert.Equal(PyNone.Instance, await rig.ShipCallAsync(session, "MachoBindObject", null, Py.Tuple(new PyInt(60000001), new PyInt(15)), PyNone.Instance));
        Assert.Equal(new PyInt(MachoMessage.ProxyNodeId), await rig.ShipCallAsync(session, "MachoResolveObject"));
    }

    [PgFact]
    public async Task An_undock_that_is_not_addressed_to_an_object_the_session_was_given_does_nothing()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        Assert.Equal(PyNone.Instance, await rig.ShipCallAsync(session, "Undock", null, new PyLong(session.GetInt("shipid")!.Value), PyBool.False));
        Assert.Equal(PyNone.Instance, await rig.ShipCallAsync(session, "Undock", "N=65450:999", new PyLong(1), PyBool.False));
        Assert.Empty(rig.Sim.Heard);
    }

    [PgFact]
    public async Task Undocking_tells_the_client_in_the_reference_order_and_answers_none()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        // the client holds another object bound to the station too (dogma, an inventory)
        session.RememberBoundObject("N=65450:900");

        var (_, answer) = await UndockAsync(rig, session);

        Assert.Equal(["OnItemsChanged", "OnMachoObjectDisconnect", "OnMachoObjectDisconnect", "$sessionchange", "OnInvulunOnUndockingUpdated"], Sequence.Of(session, clear: false));
        var disconnects = Events.Of(session, clear: false).Where(message => message.Name == "OnMachoObjectDisconnect").ToArray();
        Assert.Equal(2, disconnects.Length);
        Assert.All(disconnects, message =>
        {
            Assert.IsType<PyLong>(message.Args[1]);
            Assert.Equal(session.ClientId, Events.Number(message.Args[1]));
        });
        Assert.Equal(["stationid", "locationid", "solarsystemid"], Sequence.LastChange(session).Select(change => change.Name));
        Assert.Equal(PyNone.Instance, answer);
        Assert.Empty(session.BoundOids); // every object of the station was let go
    }

    [PgFact]
    public async Task Undock_sends_the_effective_warp_cost_and_hull_interdiction_attributes_to_the_simulation()
    {
        const int caldariShuttle = 672;
        const int bustard = 12731;
        foreach (var (typeId, immune, scrambleStatus) in new[] { (caldariShuttle, true, 0d), (bustard, false, -2d) })
        {
            await using var rig = await Rig.CreateAsync();
            var character = await rig.NewCharacterAsync(shipTypeId: typeId);
            var session = await rig.SessionAsync(character);
            var snapshot = await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None);
            Assert.NotNull(snapshot);
            var warpNeed = snapshot.World.Get(character.ShipId, 153);

            await UndockAsync(rig, session);

            var ship = Assert.Single(rig.Sim.Heard.OfType<SimEnter>()).Ship;
            Assert.True(warpNeed > 0);
            Assert.Equal(warpNeed, ship.WarpCapacitorNeed);
            Assert.Equal(immune, ship.WarpBubbleImmune);
            Assert.Equal(scrambleStatus, ship.HullWarpScrambleStatus);
        }
    }

    [PgFact]
    public async Task Undocking_moves_the_ship_item_and_the_session_and_tells_the_simulation()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var system = (await rig.Characters.GetAsync(character.CharacterId))!.SolarSystemId;
        session.Set("shipid", new PyLong(character.ShipId + 1));

        await UndockAsync(rig, session);

        // the item
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((system, 0), (ship.LocationId, ship.Flag));
        // the session: the corrected active ship, then the three location attributes
        Assert.Equal(
            [("shipid", new PyLong(character.ShipId + 1), InventoryWire.Id(character.ShipId)), ("stationid", new PyInt(Rig.Station), PyNone.Instance), ("locationid", new PyInt(Rig.Station), new PyInt(system)), ("solarsystemid", PyNone.Instance, new PyInt(system))],
            Sequence.LastChange(session));
        Assert.Equal(character.ShipId, session.GetInt("shipid"));
        Assert.Null(session.GetInt("stationid"));
        Assert.Null(session.GetInt("stationid2")); // the reference clears the server value on undock (characterState: session.stationid2 = null)
        Assert.Equal(system, session.GetInt("solarsystemid"));
        // the simulation
        var enter = AssertUndockSimulationMessages(rig);
        Assert.Equal(((ulong)session.SessionId, system, EnterHow.Undock, Rig.Station), (enter.SessionId, enter.Scene.LocationId, enter.How, enter.StationId));
        Assert.Equal((character.ShipId, character.CharacterId, "Cockroach"), (enter.Ship.ShipId, enter.Ship.CharacterId, enter.Ship.Name));
        Assert.True(enter.Ship.Mass > 0 && enter.Ship.MaxVelocity > 0 && enter.Ship.Agility > 0 && enter.Ship.Radius > 0 && enter.Ship.ShieldRechargeMs > 0);
        Assert.Equal(3, enter.Ship.Modules.Count);
        Assert.True(enter.Ship.WarpSpeedAu > 0);
        Assert.Equal(3.0, SimShips.WarpSpeedAu(1.0, 3.0));
        Assert.Equal(1.5, SimShips.WarpSpeedAu(0.5, 3.0)); // a base speed that something changed counts
        Assert.Equal(3.0, SimShips.WarpSpeedAu(0.0, 3.0)); // no base speed is the base of one
        Assert.Equal(1.0, SimShips.WarpSpeedAu(1.0, 0.0)); // no multiplier is a multiplier of one
        // what the ship may lock: the lower of the ship's and the pilot's limit when both allow some, else the higher
        Assert.Equal([3, 3, 4, 4, 0], new[] { SimShips.LockLimit(3, 4), SimShips.LockLimit(4, 3), SimShips.LockLimit(0, 4), SimShips.LockLimit(4, 0), SimShips.LockLimit(-1, 0) });
        // the Cockroach snapshot carries its SDE-derived lock range, scan resolution, signature and lock count.
        // (`TargetNotWithinRangeGeneric`, 29700), and a lock of 52 m at 522.5 mm takes 3.55 s (the recorded one was had 3.8 s after it was asked for: the reference's tick and the call)
        Assert.True(enter.Ship.MaxTargetRange > 0 && enter.Ship.ScanResolution > 0 && enter.Ship.SignatureRadius > 0 && enter.Ship.MaxLockedTargets > 0);
        // the Cockroach capacitor values are populated from its SDE attributes.
        Assert.True(enter.Ship.CapacitorCapacity > 0 && enter.Ship.CapacitorRechargeSeconds > 0);
        Assert.True(rig.Space.IsInSpace(session));
    }

    [PgFact]
    public async Task A_ship_leaves_its_station_with_full_shield_and_capacitor_and_the_armor_and_hull_it_had_and_what_it_can_take()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var hurt = new ShipCondition(0.35, 0.18, 0.22, 0.6, false);
        await rig.Modules.SetShipConditionAsync(character.ShipId, hurt);

        await UndockAsync(rig, session);

        var enter = AssertUndockSimulationMessages(rig);
        Assert.Equal(new SimCondition(0.35, 0.6, 1.0, 1.0), enter.Ship.Condition);
        // Cockroach durability from the SDE: 5.5M shield, 1.1M armor, 33,810 structure, and 99.9% resistances.
        var vitals = enter.Ship.Vitals!;
        Assert.Equal((5_500_000.0, 1_100_000.0, 33_810.0), (vitals.ShieldCapacity, vitals.ArmorHp, vitals.StructureHp));
        Assert.All(new[] { vitals.Resonances.Shield, vitals.Resonances.Armor, vitals.Resonances.Structure }, layer => Assert.Equal(4, layer.Count));
        Assert.All(vitals.Resonances.Shield.Concat(vitals.Resonances.Armor).Concat(vitals.Resonances.Structure), r => Assert.InRange(r, 0.0, 1.0));
        // the Cockroach's shield, armor, and structure resistances are nearly complete.
        AssertResonances([0.001, 0.001, 0.001, 0.001], vitals.Resonances.Shield);
        AssertResonances([0.001, 0.001, 0.001, 0.001], vitals.Resonances.Armor);
        AssertResonances([0.001, 0.001, 0.001, 0.001], vitals.Resonances.Structure);
    }

    private static void AssertResonances(double[] expected, IReadOnlyList<double> actual) =>
        Assert.Equal(expected, actual.Select(r => Math.Round(r, 6)));

    [PgFact]
    public async Task A_ship_that_docks_keeps_what_the_simulation_says_it_has_taken()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);

        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station, new SimCondition(0.1, 0.4, 0.75, 0.5)));
        await Rig.UntilAsync(() => session.GetInt("stationid") == Rig.Station);

        Assert.Equal(new ShipCondition(0.1, 0.5, 0.75, 0.4, false), await rig.Modules.ShipConditionAsync(character.ShipId));
        // a ship that docks whole leaves no trace
        await InSpaceAsync(rig, session);
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station, SimCondition.Full));
        await Rig.UntilAsync(() => session.GetInt("stationid") == Rig.Station && rig.Modules.ShipConditionAsync(character.ShipId).GetAwaiter().GetResult() == ShipCondition.Full);
    }

    [PgFact]
    public async Task Docking_finishes_before_retrying_an_unavailable_self_destruct_store()
    {
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
            duration == TimeSpan.FromSeconds(1) ? retry.Task.WaitAsync(token) : Task.Delay(duration, token));
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        await rig.Space.StartSelfDestructAsync(session, character.ShipId, CancellationToken.None);
        await using var unavailable = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: rig.SchedulerSchema + "_missing");
        rig.Space.TimedActions = unavailable;
        rig.Space.PilotDocked = (_, _, _) => throw new InvalidOperationException("Dock observer unavailable");
        Events.Of(session);

        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station));
        await rig.Space.QuiesceAsync();

        Assert.Equal(Rig.Station, session.GetInt("stationid"));
        Assert.Equal(Rig.Station, (await rig.Items.GetAsync(character.ShipId))!.LocationId);
        Assert.Single(Events.Of(session), e => e.Name == "OnDockingFinished");
        rig.Space.TimedActions = rig.Scheduler;
        Assert.True(await rig.Space.IsSelfDestructingAsync(character.ShipId, CancellationToken.None));
        rig.Sim.Heard.Clear();
        retry.SetResult();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimSetSlimField>().Any(field =>
            field == new SimSetSlimField(character.ShipId, "selfDestructTime", new SimSlimNone())));
        Assert.False(await rig.Space.IsSelfDestructingAsync(character.ShipId, CancellationToken.None));
    }

    [PgFact]
    public async Task Disconnect_after_repeated_station_visits_checks_structure_control_once()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, _, session) = await DockedAsync(localTimers: timers);
        await using var cleanup = rig;
        for (var visit = 0; visit < 3; visit++)
        {
            await InSpaceAsync(rig, session);
            rig.Space.Transitions.EndSessionChange((ulong)session.SessionId);
            await rig.Space.DockAsync(session, Rig.Station, CancellationToken.None);
            rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station, SimCondition.Full));
            await rig.Space.QuiesceAsync();
            Assert.Equal(Rig.Station, session.GetInt("stationid"));
            rig.Space.Transitions.EndSessionChange((ulong)session.SessionId);
        }

        var checks = 0;
        rig.Space.StructureControlLeavingAsync = (_, disconnected, _) =>
        {
            if (disconnected) Interlocked.Increment(ref checks);
            return ValueTask.CompletedTask;
        };
        session.Close();
        await rig.Space.QuiesceAsync();
        Assert.Equal(1, checks);
    }

    [PgFact]
    public async Task A_pilot_that_docks_is_reported_to_the_mission_runtime_with_the_station_it_docked_at()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Space.Transitions.EndSessionChange((ulong)session.SessionId);
        var docked = new List<(long Character, long Station)>();
        rig.Space.PilotDocked = (characterId, stationId, _) =>
        {
            docked.Add((characterId, stationId));
            return Task.CompletedTask;
        };

        // the simulation accepts the dock command; the ship is docked when it reports the dock, and then the hook is told
        await rig.Space.DockAsync(session, Rig.Station, CancellationToken.None);
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station, SimCondition.Full));
        await Rig.UntilAsync(() => docked.Count > 0);

        Assert.Equal((character.CharacterId, Rig.Station), Assert.Single(docked));
    }

    [PgFact]
    public async Task A_dock_that_the_simulation_starts_on_its_own_reports_the_pilot_too()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var docked = new List<(long Character, long Station)>();
        rig.Space.PilotDocked = (characterId, stationId, _) =>
        {
            docked.Add((characterId, stationId));
            return Task.CompletedTask;
        };

        // no client dock command: the simulation docks the ship after an approach and reports it
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station, SimCondition.Full));
        await Rig.UntilAsync(() => docked.Count > 0);

        Assert.Equal((character.CharacterId, Rig.Station), Assert.Single(docked));
    }

    [PgFact]
    public async Task The_condition_of_a_ship_in_space_is_asked_of_the_simulation_and_a_heal_is_ordered_of_it()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        Assert.Null(await rig.Space.ConditionAsync(session, CancellationToken.None));
        Assert.False(await rig.Space.HealAsync(session, CancellationToken.None));
        Assert.Empty(rig.Sim.Heard);

        await InSpaceAsync(rig, session);
        rig.Sim.Heard.Clear();
        rig.Sim.ConditionAnswer = new SimCondition(0.35, 0.6, 0.9, 0.7);

        Assert.Equal(new SpaceCondition(0.35, 0.7, 0.9, 0.6), await rig.Space.ConditionAsync(session, CancellationToken.None));
        Assert.True(await rig.Space.HealAsync(session, CancellationToken.None));
        rig.Sim.HealAnswer = new CommandReply(false, 0, "NO_SHIP_IN_SPACE");
        Assert.False(await rig.Space.HealAsync(session, CancellationToken.None));
        Assert.Equal([SimCommands.GetCondition, SimCommands.Heal, SimCommands.Heal], rig.Sim.Heard.OfType<SimCommand>().Select(c => c.Code));
        // a heal does not end the undocking protection: the pilot has not flown
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnInvulnCancelled");
    }

    [PgFact]
    public async Task What_the_client_is_told_of_the_ship_and_the_protection_is_what_the_reference_sent()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var system = (await rig.Characters.GetAsync(character.CharacterId))!.SolarSystemId;
        var oid = await rig.BindShipAsync(session);
        Events.Of(session);

        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(character.ShipId), PyBool.False);
        var events = Events.Of(session);

        var items = events[0];
        Assert.Equal(("OnItemsChanged", "charid"), (items.Name, items.IdType));
        var row = (PyPackedRow)((PyList)items.Args[0]).Items.Single();
        Assert.Equal($"Undocking:{Rig.Station}", JsSemantics.StringValue(row.Values[8]));
        Assert.Equal((character.ShipId, (long)system, 0L), (Id(row.Values[0]), Id(row.Values[3]), Id(row.Values[4])));
        var change = (PyDict)items.Args[1];
        Assert.Equal([(3L, (long)Rig.Station), (4L, (long)ItemFlags.Hangar)], change.Entries.Select(e => (Id(e.Key), Id(e.Value))));
        Assert.Equal(PyNone.Instance, items.Args[2]);

        var disconnect = events[1];
        Assert.Equal(("OnMachoObjectDisconnect", "+clientID"), (disconnect.Name, disconnect.IdType));
        Assert.Equal((oid, session.ClientId), (JsSemantics.StringValue(disconnect.Args[0]), Id(disconnect.Args[1])));
        Assert.Equal(PyNone.Instance, disconnect.Args[2]);

        var invulnerable = events[2];
        Assert.Equal(("OnInvulunOnUndockingUpdated", "shipid"), (invulnerable.Name, invulnerable.IdType));
        Assert.Equal((character.ShipId, Py.FileTimeFromUnixMs(Rig.ClockMs) + 300_000_000, 300_000_000L), (Id(invulnerable.Args[0]), Id(invulnerable.Args[1]), Id(invulnerable.Args[2])));
    }

    [PgFact]
    public async Task Without_the_simulation_an_undock_fails_internally_and_nothing_moves()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        rig.Sim.IsConnected = false;
        var oid = await rig.BindShipAsync(session);
        Events.Of(session);

        var error = await Assert.ThrowsAsync<SimUnavailableException>(() => rig.ShipCallAsync(session, "Undock", oid, new PyLong(character.ShipId), PyBool.False));
        Assert.Equal("The simulation link is unavailable.", error.Message);
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Rig.Station, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
        Assert.Empty(Events.Of(session));
        Assert.Equal(Rig.Station, session.GetInt("stationid"));
        Assert.False(rig.Space.IsInSpace(session));
    }

    [PgFact]
    public async Task When_the_simulation_will_not_take_the_ship_it_is_put_back_and_the_client_is_told_nothing()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        rig.Sim.EnterAnswer = "UNKNOWN_STATION 60015249";
        var oid = await rig.BindShipAsync(session);
        Events.Of(session);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.ShipCallAsync(session, "Undock", oid, new PyLong(character.ShipId), PyBool.False));
        Assert.Equal("The simulation refused the undock after the ship move was committed.", error.Message);

        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Rig.Station, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
        Assert.Empty(Events.Of(session));
        Assert.False(rig.Space.IsInSpace(session));
        Assert.Contains(rig.Log, line => line.Contains("UNKNOWN_STATION"));
    }

    [PgFact]
    public async Task A_refused_structure_undock_restores_the_structure_and_can_be_retried()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        const long structureId = 1_000_000_000_004;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetStructureAsync(connection, transaction, character.CharacterId, structureId);
            await rig.Items.MoveAsync(connection, transaction, character.ShipId, structureId, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }
        session.Set("stationid", PyNone.Instance);
        session.Set("structureid", new PyLong(structureId));
        rig.Sim.EnterAnswer = "UNKNOWN_STRUCTURE";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Space.UndockStructureAsync(session, structureId, character.ShipId, CancellationToken.None));

        var restoredShip = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((structureId, ItemFlags.Hangar), (restoredShip.LocationId, restoredShip.Flag));
        Assert.Equal(structureId, (await rig.Characters.GetAsync(character.CharacterId))!.StructureId);
        Assert.Equal(structureId, session.GetInt("structureid"));
        Assert.False(rig.Space.IsInSpace(session));

        rig.Sim.EnterAnswer = null;
        await rig.Space.UndockStructureAsync(session, structureId, character.ShipId, CancellationToken.None);

        Assert.Null((await rig.Characters.GetAsync(character.CharacterId))!.StructureId);
        Assert.Null(session.GetInt("structureid"));
        Assert.True(rig.Space.IsInSpace(session));
    }

    [PgFact]
    public async Task A_ship_in_space_does_not_undock_again()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        var (oid, _) = await InSpaceAsync(rig, session);
        var again = await rig.ShipCallAsync(session, "Undock", oid, new PyLong(1), PyBool.False);
        Assert.Equal(PyNone.Instance, again);
        AssertUndockSimulationMessages(rig);
    }

    [PgFact]
    public async Task An_undock_for_a_ship_outside_the_station_hangar_is_a_client_error()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var oid = await rig.BindShipAsync(session);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, character.ShipId, 60000001, Eve.Inventory.ItemFlags.Hangar);
            await transaction.CommitAsync();
        }

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.ShipCallAsync(session, "Undock", oid, new PyLong(character.ShipId), PyBool.False));

        Assert.Equal("ShipNotInHangar", error.Error.UserErrorMessage);
        Assert.Equal(Rig.Station, session.GetInt("stationid"));
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((60000001, Eve.Inventory.ItemFlags.Hangar), (ship.LocationId, ship.Flag));
        Assert.Empty(rig.Sim.Heard.OfType<SimEnter>());
    }

    [PgFact]
    public async Task Station_undock_carries_the_contraband_confirmation_before_any_ship_moves()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var stationId = session.GetInt("stationid");
        var binding = await rig.BindShipAsync(session);
        var inspections = 0;
        rig.Space.InspectUndockContrabandAsync = (_, _, _, _) =>
        {
            inspections++;
            return Task.FromResult<IReadOnlyList<int>>([3721]);
        };
        var enters = rig.Sim.Heard.OfType<SimEnter>().Count();
        var warning = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.ShipCallAsync(session, "Undock", binding, new PyLong(character.ShipId), PyBool.False));
        Assert.Equal("ShipContrabandWarningUndock", warning.Error.UserErrorMessage);
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(warning.Error.Payload).Header);
        var arguments = Assert.IsType<PyTuple>(header.Items[1]);
        var values = Assert.IsType<PyDict>(arguments.Items[1]);
        var item = Assert.IsType<PyTuple>(Assert.Single(values.Entries).Value);
        Assert.Equal(new PyStr("item"), Assert.Single(values.Entries).Key);
        Assert.Equal(new PyInt(4), item.Items[0]);
        Assert.Equal(new PyInt(3721), item.Items[1]);
        Assert.Equal(stationId, session.GetInt("stationid"));
        Assert.Equal(enters, rig.Sim.Heard.OfType<SimEnter>().Count());

        await rig.ShipCallAsync(session, "Undock", binding, new PyLong(character.ShipId), PyBool.True);
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Null(session.GetInt("stationid"));
        Assert.Equal(1, inspections);
    }

    [PgFact]
    public async Task A_refused_undock_does_not_settle_contraband()
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var binding = await rig.BindShipAsync(session);
        long cargo;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            cargo = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(3721, character.CharacterId, character.ShipId, Eve.Inventory.ItemFlags.Cargo));
            await transaction.CommitAsync();
        }
        var penalties = 0;
        rig.Space.ApplyContrabandPenaltyAsync = (_, _, _, _) =>
        {
            penalties++;
            return Task.FromResult<Eve.Services.Space.ContrabandPenalty?>(null);
        };
        rig.Sim.EnterAnswer = "test refusal";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.ShipCallAsync(session, "Undock", binding, new PyLong(character.ShipId), PyBool.True));

        Assert.Equal(0, penalties);
        Assert.Equal(Rig.Station, session.GetInt("stationid"));
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Rig.Station, Eve.Inventory.ItemFlags.Hangar), (ship.LocationId, ship.Flag));
        Assert.NotNull(await rig.Items.GetAsync(cargo));
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Contraband_penalty_failure_does_not_fail_a_committed_undock(bool cancelled)
    {
        await using var rig = await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var binding = await rig.BindShipAsync(session);
        Exception failure = cancelled
            ? new OperationCanceledException("settlement cancelled")
            : new InvalidOperationException("settlement failed");
        rig.Space.ApplyContrabandPenaltyAsync = (_, _, _, _) =>
            Task.FromException<Eve.Services.Space.ContrabandPenalty?>(failure);

        var answer = await rig.ShipCallAsync(session, "Undock", binding, new PyLong(character.ShipId), PyBool.True);

        Assert.Equal(PyNone.Instance, answer);
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Null(session.GetInt("stationid"));
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((session.GetInt("solarsystemid"), Eve.Inventory.ItemFlags.InSpace), (ship.LocationId, ship.Flag));
    }

    [PgFact]
    public async Task An_incomplete_tengu_does_not_pay_an_undock_contraband_penalty()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.Statics.EnsureTypesAsync([29984]);
        var character = await rig.NewCharacterAsync(shipTypeId: 29984);
        var session = await rig.SessionAsync(character);
        var binding = await rig.BindShipAsync(session);
        var penalties = 0;
        rig.Space.ApplyContrabandPenaltyAsync = (_, _, _, _) =>
        {
            penalties++;
            return Task.FromResult<Eve.Services.Space.ContrabandPenalty?>(null);
        };

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.ShipCallAsync(session, "Undock", binding, new PyLong(character.ShipId), PyBool.True));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal(0, penalties);
        Assert.Equal(Rig.Station, session.GetInt("stationid"));
        Assert.Empty(rig.Sim.Heard.OfType<SimEnter>());
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Rig.Station, Eve.Inventory.ItemFlags.Hangar), (ship.LocationId, ship.Flag));
    }

    [PgFact]
    public async Task Homefront_gate_arrival_is_announced_before_the_warp_ends_and_never_for_a_refusal()
    {
        var (rig, _, session) = await DockedAsync();
        await using var cleanup = rig;
        await UndockAsync(rig, session);
        await rig.BindBeyonceAsync(session);
        var sessionId = (ulong)session.SessionId;
        var arrivals = 0;

        rig.Space.PrepareHomefrontGateArrival(session, () => arrivals++);
        Assert.True((await rig.Space.AccelerationGateTransitAsync(session, 42, [1, 2, 3], default)).Accepted);
        Assert.True(rig.Space.IsWarping(session));
        Assert.Equal(1, arrivals);
        rig.Sim.Say(new SimWarpExited(sessionId));
        Assert.Equal(1, arrivals);
        Assert.False(rig.Space.IsWarping(session));

        rig.Sim.WarpAnswer = new CommandReply(false, 0, "TOO_FAR_FROM_GATE");
        rig.Space.PrepareHomefrontGateArrival(session, () => arrivals++);
        Assert.False((await rig.Space.AccelerationGateTransitAsync(session, 42, [1, 2, 3], default)).Accepted);
        rig.Sim.Say(new SimWarpExited(sessionId));
        Assert.Equal(1, arrivals);
    }

    [PgFact]
    public async Task An_undock_announces_location_before_the_first_bind_and_bound_approach()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var preparations = 0;
        rig.Space.PrepareBeltsForBindAsync = (_, _) =>
        {
            Assert.Equal(Rig.Station, session.GetInt("stationid"));
            Assert.Single(rig.Sim.Heard.OfType<SimEnter>());
            preparations++;
            return Task.CompletedTask;
        };

        await UndockAsync(rig, session);
        Assert.Equal(1, preparations);
        Assert.Equal(character.ShipId, session.GetInt("shipid"));
        Assert.Equal(session.GetInt("solarsystemid2"), session.GetInt("solarsystemid"));
        Assert.Null(session.GetInt("stationid"));
        Assert.Empty(rig.Sim.Heard.OfType<SimBind>());
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.FollowBall);

        var oid = await rig.BindBeyonceAsync(session);
        Assert.Equal(1, preparations);
        await rig.BeyonceCallAsync(session, "CmdFollowBall", oid, new PyInt((int)Rig.Station), new PyInt(50));

        var relevant = rig.Sim.Heard.Where(message => message is SimEnter or SimBind or SimCommand { Code: SimCommands.FollowBall }).ToArray();
        Assert.Collection(relevant,
            enter => Assert.Equal(character.ShipId, Assert.IsType<SimEnter>(enter).Ship.ShipId),
            bind => Assert.Equal(new SimBind((ulong)session.SessionId), bind),
            follow => Assert.Equal(
                Describe(new SimCommand((ulong)session.SessionId, SimCommands.FollowBall, [Rig.Station, 50])),
                Describe(follow)));
    }

    [PgFact]
    public async Task The_ballpark_bind_waits_for_the_simulation_scene_before_answering()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        var system = session.GetInt("solarsystemid2")!.Value;

        var dockedBind = Assert.IsType<PyTuple>(await rig.BeyonceCallAsync(session, "MachoBindObject", null, Py.Tuple(new PyInt(system), new PyInt(5)), PyNone.Instance));
        Assert.StartsWith("N=65450:", Rig.OidOf(dockedBind.Items[0]));
        Assert.Equal(PyNone.Instance, dockedBind.Items[1]);

        await InSpaceAsync(rig, session);
        var answer = (PyTuple)await rig.BeyonceCallAsync(session, "MachoBindObject", null, Py.Tuple(new PyInt(system), new PyInt(5)), PyNone.Instance);
        Assert.StartsWith("N=65450:", Rig.OidOf(answer.Items[0]));
        Assert.Equal(PyNone.Instance, answer.Items[1]);
        Assert.Equal(new SimBind((ulong)session.SessionId), rig.Sim.Heard.Last());
        // not the ballpark of another system
        var wrongSystemBind = Assert.IsType<PyTuple>(await rig.BeyonceCallAsync(session, "MachoBindObject", null, Py.Tuple(new PyInt(30000142), new PyInt(5)), PyNone.Instance));
        Assert.StartsWith("N=65450:", Rig.OidOf(wrongSystemBind.Items[0]));
        Assert.Equal(PyNone.Instance, wrongSystemBind.Items[1]);
    }

    [PgFact]
    public async Task Concurrent_ballpark_binds_wait_for_each_simulation_reply_and_a_refusal_is_not_success()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);

        var firstBindStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstBind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bindCalls = 0;
        rig.Sim.BindHandler = async (sessionId, cancellationToken) =>
        {
            Assert.Equal((ulong)session.SessionId, sessionId);
            if (Interlocked.Increment(ref bindCalls) == 1)
            {
                firstBindStarted.TrySetResult();
                await releaseFirstBind.Task.WaitAsync(cancellationToken);
            }
            return new CommandReply(true, 123, null);
        };

        var first = rig.Space.BindAsync(session, CancellationToken.None).AsTask();
        await firstBindStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = rig.Space.BindAsync(session, CancellationToken.None).AsTask();
        Assert.Equal(1, bindCalls);
        Assert.False(second.IsCompleted);
        releaseFirstBind.TrySetResult();
        Assert.True(await first);
        Assert.True(await second);
        Assert.Equal(2, bindCalls);
        Assert.Equal(2, rig.Sim.Heard.OfType<SimBind>().Count());

        rig.Sim.BindHandler = (_, _) => Task.FromResult(new CommandReply(false, 0, "NO_SCENE"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.BeyonceCallAsync(session, "MachoBindObject", null,
            Py.Tuple(new PyInt(session.GetInt("solarsystemid")!.Value), new PyInt(5)), PyNone.Instance));
    }

    [PgFact]
    public async Task Commands_reach_the_simulation_from_a_bound_object_the_session_was_given_and_from_no_other()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        var before = rig.Sim.Heard.Count;

        await rig.BeyonceCallAsync(session, "CmdSetSpeedFraction", oid, new PyReal(0.5));
        await rig.BeyonceCallAsync(session, "CmdGotoDirection", oid, new PyReal(1), new PyInt(0), new PyReal(0));
        Assert.Same(PyNone.Instance, await rig.BeyonceCallAsync(session, "CmdGotoPoint", oid,
            new PyReal(12.5), new PyInt(-100), new PyLong(9_000_000_000)));
        await rig.BeyonceCallAsync(session, "CmdStop", oid);
        await rig.BeyonceCallAsync(session, "CmdFollowBall", oid, new PyInt((int)Rig.Station), new PyInt(2500));
        await rig.BeyonceCallAsync(session, "CmdOrbit", oid, new PyInt((int)Rig.Station), new PyReal(5000.5));
        await rig.BeyonceCallAsync(session, "CmdAlignTo", oid, new PyInt((int)Rig.Station));
        await rig.BeyonceCallWithAsync(session, "CmdAlignTo", oid, [], ("dstID", new PyInt((int)Rig.Station))); // named, as the client may call it
        await rig.BeyonceCallAsync(session, "UpdateStateRequest", oid);

        Assert.Equal(
            new SimMessage[]
            {
                new SimCommand((ulong)session.SessionId, SimCommands.SetSpeedFraction, [0.5]),
                new SimCommand((ulong)session.SessionId, SimCommands.GotoDirection, [1, 0, 0]),
                new SimCommand((ulong)session.SessionId, SimCommands.ApproachBookmark, [12.5, -100, 9_000_000_000]),
                new SimCommand((ulong)session.SessionId, SimCommands.Stop, []),
                new SimCommand((ulong)session.SessionId, SimCommands.FollowBall, [Rig.Station, 2500]),
                new SimCommand((ulong)session.SessionId, SimCommands.Orbit, [Rig.Station, 5000.5]),
                new SimCommand((ulong)session.SessionId, SimCommands.AlignTo, [Rig.Station]),
                new SimCommand((ulong)session.SessionId, SimCommands.AlignTo, [Rig.Station]),
                new SimUpdateState((ulong)session.SessionId),
            }.Select(Describe),
            rig.Sim.Heard.Skip(before).Select(Describe));

        // calls that were not made on an object of this session, or that carry nonsense, are not passed on
        await rig.BeyonceCallAsync(session, "CmdStop", null);
        await rig.BeyonceCallAsync(session, "CmdStop", "N=65450:999");
        await rig.BeyonceCallAsync(session, "CmdSetSpeedFraction", oid, new PyStr("fast"));
        await rig.BeyonceCallAsync(session, "CmdGotoDirection", oid, new PyReal(1));
        await rig.BeyonceCallAsync(session, "CmdGotoPoint", oid, new PyReal(1), new PyReal(double.NaN), new PyInt(0));
        await rig.BeyonceCallAsync(session, "CmdGotoPoint", "N=65450:999", new PyInt(0), new PyInt(0), new PyInt(0));
        await rig.BeyonceCallAsync(session, "CmdFollowBall", oid, new PyStr("station"), new PyInt(500));
        await rig.BeyonceCallAsync(session, "CmdOrbit", "N=65450:999", new PyInt((int)Rig.Station), new PyInt(500));
        await rig.BeyonceCallAsync(session, "CmdAlignTo", oid, new PyInt(0));
        Assert.Equal(before + 9, rig.Sim.Heard.Count);
    }

    [PgFact]
    public async Task Siphon_bracket_reads_type_capacity_and_the_total_volume_of_stored_material()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        var owner = session.CharacterId!.Value;
        var system = session.GetInt("solarsystemid")!.Value;
        const int smallSiphon = 33477, tritanium = 34;
        long siphonId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            siphonId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(smallSiphon, owner, system, CharacterShips.InSpaceFlag, 1, true));
            await rig.Items.CreateAsync(connection, transaction,
                new NewItem(tritanium, owner, siphonId, CharacterShips.ContainerFlag, 200, false));
            await transaction.CommitAsync();
        }
        rig.Sim.PositionAnswers[siphonId] = [100, 0, 0];

        Assert.Equal(Py.KeyVal(("capacity", new PyReal(900)), ("used", new PyReal(2))),
            await rig.BeyonceCallAsync(session, "GetCapacityOfSiphon", oid, new PyLong(siphonId)));
    }

    private static string Describe(SimMessage message) => message switch
    {
        SimCommand c => $"command {c.Code} {string.Join(",", c.Args)}",
        var other => other.ToString()!,
    };

    private static SimNotify Update(ClientSession session) => new(
        (ulong)session.SessionId, "DoDestinyUpdate", "clientID",
        MarshalCodec.Encode(Py.Tuple(new PyList([Py.Tuple(new PyInt(1790679102), Py.Tuple(new PyStr("Stop"), Py.Tuple(new PyLong(9988400001939))))]), PyBool.False)));

    [PgFact]
    public async Task A_warp_ending_away_from_a_belt_clears_only_the_pilots_own_warp_state()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        await rig.Space.WarpAsync(session, 40491233, 0, CancellationToken.None);
        Assert.True(rig.Space.IsWarping(session));

        void Stop(long shipId)
        {
            var position = Py.Tuple(new PyInt(1), Py.Tuple(new PyStr("SetBallPosition"), Py.Tuple(new PyLong(shipId), new PyReal(0), new PyReal(0), new PyReal(0))));
            var action = Py.Tuple(new PyInt(1), Py.Tuple(new PyStr("Stop"), Py.Tuple(new PyLong(shipId))));
            rig.Sim.Say(new SimNotify((ulong)session.SessionId, "DoDestinyUpdate", "clientID",
                MarshalCodec.Encode(Py.Tuple(new PyList([position, action]), PyBool.False))));
        }

        var shipId = session.GetInt("shipid")!.Value;
        Stop(shipId + 1);
        Assert.True(rig.Space.IsWarping(session));
        rig.Sim.Say(new SimWarpExited((ulong)session.SessionId + 1));
        Assert.True(rig.Space.IsWarping(session), "another session's warp exit cannot clear this pilot's state");
        rig.Sim.Say(new SimWarpExited((ulong)session.SessionId));
        Assert.False(rig.Space.IsWarping(session), "the simulation's warp-drop event ends this pilot's warp state");
        Stop(shipId);
        Assert.False(rig.Space.IsWarping(session));

        var oid = await rig.BindBeyonceAsync(session);
        Assert.Equal(PyNone.Instance,
            await rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr("item"), new PyLong(Gate)));
        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);
    }

    [PgFact]
    public async Task Stop_and_align_requests_in_warp_leave_arrival_stop_to_clear_the_state_before_the_next_order()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        var shipId = session.GetInt("shipid")!.Value;
        await rig.Space.WarpAsync(session, 40491233, 0, CancellationToken.None);
        Assert.True(rig.Space.IsWarping(session));
        var before = rig.Sim.Heard.Count;

        Assert.Equal(PyNone.Instance, await rig.BeyonceCallAsync(session, "CmdStop", oid));
        Assert.Equal(PyNone.Instance, await rig.BeyonceCallAsync(session, "CmdAlignTo", oid, new PyLong(40491233)));
        Assert.Equal(
            [SimCommands.Stop, SimCommands.AlignTo],
            rig.Sim.Heard.Skip(before).OfType<SimCommand>().Select(command => command.Code));
        rig.Sim.Say(new SimRefused((ulong)session.SessionId, SimCommands.Stop, "IN_WARP"));
        rig.Sim.Say(new SimRefused((ulong)session.SessionId, SimCommands.AlignTo, "IN_WARP"));
        Assert.True(rig.Space.IsWarping(session), "a refused Stop or AlignTo does not stand in for arrival");

        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);
    }

    [PgFact]
    public async Task The_first_movement_the_simulation_accepts_while_the_protection_lasts_ends_it_and_the_client_is_told_once_after_the_update()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session);
        var id = (ulong)session.SessionId;

        // a command the simulation refuses costs the pilot nothing, and neither does a docking that is accepted
        await rig.BeyonceCallAsync(session, "CmdAlignTo", oid, new PyInt(42));
        rig.Sim.Say(new SimRefused(id, SimCommands.AlignTo, "UNKNOWN_TARGET"));
        rig.Sim.Say(new SimAccepted(id, SimCommands.Dock, 134351527136350000));
        rig.Sim.Say(Update(session));
        Assert.Equal(["DoDestinyUpdate"], Events.Of(session).Select(e => e.Name));

        // a movement it accepts does, whatever it is (stopping included), and the client hears of it after the update the command made
        await rig.BeyonceCallAsync(session, "CmdStop", oid);
        rig.Sim.Say(Update(session));
        Assert.Equal(["DoDestinyUpdate"], Events.Of(session).Select(e => e.Name));
        rig.Sim.Say(new SimAccepted(id, SimCommands.Stop, 134351527136350000));
        var events = Events.Of(session);
        Assert.Equal(["OnInvulnCancelled"], events.Select(e => e.Name));
        Assert.Equal(("OnInvulnCancelled", "shipid"), (events[0].Name, events[0].IdType));
        Assert.Equal(session.GetInt("shipid"), Id(events[0].Args[0]));

        // once
        await rig.BeyonceCallAsync(session, "CmdSetSpeedFraction", oid, new PyReal(1));
        rig.Sim.Say(Update(session));
        rig.Sim.Say(new SimAccepted(id, SimCommands.SetSpeedFraction, 134351527136350000));
        Assert.Equal(["DoDestinyUpdate"], Events.Of(session).Select(e => e.Name));
    }

    private static string Describe(TargetingResult? result) =>
        result is null ? "none" : $"{result.Ok} {result.Pending} [{string.Join(",", result.Targets)}] {result.Reason} {result.TargetType} {result.DesiredRange} {result.ActualDistance}";

    [PgFact]
    public async Task An_order_about_targets_is_given_to_the_simulation_and_is_answered_with_what_it_says_only_for_a_ship_in_space()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        Assert.Null(await rig.Space.OrderAsync(session, TargetingOrder.Lock, [42], CancellationToken.None));
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimCommand);
        await InSpaceAsync(rig, session);
        rig.Sim.TargetAnswer = new CommandReply(true, 0, null) { Pending = false, Targets = [60015249, 9988400002151] };
        var answer = await rig.Space.OrderAsync(session, TargetingOrder.Remove, [42, 43], CancellationToken.None);
        Assert.Equal("True False [60015249,9988400002151]  0 0 0", Describe(answer));
        Assert.Equal(Describe(new SimCommand((ulong)session.SessionId, SimCommands.RemoveTargets, [42, 43])), Describe(rig.Sim.Heard.Last()));
        foreach (var (order, code) in new[] { (TargetingOrder.Lock, SimCommands.AddTarget), (TargetingOrder.Cancel, SimCommands.CancelAddTarget), (TargetingOrder.Clear, SimCommands.ClearTargets), (TargetingOrder.Targets, SimCommands.GetTargets), (TargetingOrder.Targeters, SimCommands.GetTargeters) })
        {
            await rig.Space.OrderAsync(session, order, [], CancellationToken.None);
            Assert.Equal(code, ((SimCommand)rig.Sim.Heard.Last()).Code);
        }
    }

    [PgFact]
    public async Task An_accepted_lock_sends_exactly_one_invulnerability_cancellation()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        Events.Of(session);
        var answer = await rig.Space.OrderAsync(session, TargetingOrder.Lock, [9988400002151], CancellationToken.None);
        Assert.Equal("True True []  0 0 0", Describe(answer));
        var notice = Assert.Single(Events.Of(session));
        Assert.Equal(("OnInvulnCancelled", "shipid", session.GetInt("shipid")),
            (notice.Name, notice.IdType, Id(Assert.Single(notice.Args))));
        // The next accepted lock sends its one notice. A later movement has no protection left to cancel.
        await rig.Space.OrderAsync(session, TargetingOrder.Lock, [9988400002152], CancellationToken.None);
        Assert.Equal(["OnInvulnCancelled"], Events.Of(session).Select(e => e.Name));
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.Stop, 134351527136350000));
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task A_lock_that_is_refused_costs_the_pilot_its_protection_nothing_and_says_why()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        Events.Of(session);
        rig.Sim.TargetAnswer = new CommandReply(false, 0, "TARGET_OUT_OF_RANGE") { TargetType = 92885, DesiredRange = 29700, ActualDistance = 306288156879.55023 };
        var answer = await rig.Space.OrderAsync(session, TargetingOrder.Lock, [60015249], CancellationToken.None);
        Assert.Equal("False False [] TARGET_OUT_OF_RANGE 92885 29700 306288156879.55023", Describe(answer));
        Assert.Empty(Events.Of(session));
        // the protection is still there to be ended by a movement
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.Stop, 134351527136350000));
        Assert.Equal(["OnInvulnCancelled"], Events.Of(session).Select(e => e.Name));
    }

    [PgFact]
    public async Task Questions_about_targets_do_not_end_the_protection()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        Events.Of(session);
        rig.Sim.TargetAnswer = new CommandReply(true, 0, null) { Targets = [1] };
        foreach (var order in new[] { TargetingOrder.Targets, TargetingOrder.Targeters, TargetingOrder.Clear, TargetingOrder.Cancel, TargetingOrder.Remove })
        {
            await rig.Space.OrderAsync(session, order, [], CancellationToken.None);
        }
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task Without_the_simulation_a_targeting_order_propagates_the_link_failure()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Sim.TargetsUnavailable = true;
        await Assert.ThrowsAsync<SimUnavailableException>(async () => await rig.Space.OrderAsync(session, TargetingOrder.Lock, [1], CancellationToken.None));
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task The_orders_of_a_pilot_are_asked_one_at_a_time_and_each_is_answered_to_the_one_that_asked()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Sim.TargetGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = rig.Space.OrderAsync(session, TargetingOrder.Lock, [1], CancellationToken.None);
        var second = rig.Space.OrderAsync(session, TargetingOrder.Lock, [2], CancellationToken.None);
        await Task.Delay(50);
        Assert.Equal([1.0], rig.Sim.Heard.OfType<SimCommand>().Where(c => c.Code == SimCommands.AddTarget).SelectMany(c => c.Args).ToArray());
        rig.Sim.TargetGate.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal([1.0, 2.0], rig.Sim.Heard.OfType<SimCommand>().Where(c => c.Code == SimCommands.AddTarget).SelectMany(c => c.Args).ToArray());
    }

    /// <summary>The ship a new character has, as dogma sees it, and the id of one of its modules by type.</summary>
    private static async Task<(Eve.Ships.ShipSnapshot Snapshot, long Afterburner, long Gun, long Miner)> ShipAsync(Rig rig, Eve.Characters.Created character)
    {
        var snapshot = (await rig.Ships.LoadAsync(character.CharacterId, CancellationToken.None))!;
        long Of(int type) => snapshot.Fitted.Single(m => m.TypeId == type).Id;
        return (snapshot, Of(21857), Of(3638), Of(3651));
    }

    [PgFact]
    public async Task What_the_simulation_is_asked_to_run_for_an_afterburner_is_what_the_reference_told_the_client()
    {
        var (rig, character, _) = await DockedAsync();
        await using var _ = rig;
        var (snapshot, afterburner, _, _) = await ShipAsync(rig, character);
        var made = ModulePackages.Of(snapshot, rig.Statics, afterburner, "moduleBonusAfterburner", 0, 1000);
        var package = made.Effect!;
        Assert.Equal((afterburner, 21857, 6731, "effects.Afterburner", 10_000.0, 5.0, 1000, 0L), (package.ModuleId, package.ModuleType, package.EffectId, package.Fx, package.DurationMs, package.CapacitorNeed, package.Repeat, package.TargetId));
        Assert.Equal((1_670_000d, 1_769.760479, 30d), (package.On!.Mass, package.On.MaxVelocity, package.On.SignatureRadius));
        Assert.Equal((1_170_000d, 1_150d, 30d), (package.Off!.Mass, package.Off.MaxVelocity, package.Off.SignatureRadius));
        // the module's speed factor, the capacitor it needs and the length of its cycle, then the ship's mass, top speed and signature, as recorded
        var ship = snapshot.Ship.Id;
        Assert.Equal(
            [(afterburner, 20, 60.0), (afterburner, 6, 5.0), (afterburner, 73, 10_000.0), (ship, 4, 1_670_000.0), (ship, 37, 1_769.760479), (ship, 552, 30.0)],
            package.OnChanges.Select(c => (c.ItemId, c.AttributeId, c.Value)));
        Assert.Equal(
            [(afterburner, 20, 60.0), (afterburner, 6, 5.0), (afterburner, 73, 10_000.0), (ship, 4, 1_170_000.0), (ship, 37, 1_150.0), (ship, 552, 30.0)],
            package.OffChanges.Select(c => (c.ItemId, c.AttributeId, c.Value)));
        // the name of the effect does not have to be in the case the client wrote it
        Assert.NotNull(ModulePackages.Of(snapshot, rig.Statics, afterburner, "MODULEBONUSAFTERBURNER", 0, 1).Effect);
        // and at least one cycle is asked for
        Assert.Equal(1, ModulePackages.Of(snapshot, rig.Statics, afterburner, "moduleBonusAfterburner", 0, 0).Effect!.Repeat);
    }

    [PgFact]
    public async Task A_mining_laser_is_built_as_an_ore_cycle_from_the_module_own_numbers_by_attribute_name()
    {
        var (rig, character, _) = await DockedAsync();
        await using var _ = rig;
        var (snapshot, _, _, miner) = await ShipAsync(rig, character);

        var package = ModulePackages.Of(snapshot, rig.Statics, miner, "miningLaser", 9988400002215, 1);

        Assert.Null(package.Reason);
        // Miner I (SDE): no waste, a 1 % crit chance of twice the yield; its amount is the module's own after the pilot's skills (the world's value)
        var mining = Assert.IsType<SimAction.Mining>(package.Effect!.Action);
        var amountId = rig.Statics.AttributeId("miningAmount")!.Value;
        Assert.Equal((SimMiningFamilies.Ore, snapshot.World.Get(miner, amountId), 0d, 0d, 2d), (mining.Family, mining.MiningAmountM3, mining.WasteVolumeMultiplier, mining.WasteProbability, mining.CritQuantityMultiplier));
        Assert.Equal(0.01, mining.CritProbability, 6);
    }

    [PgFact]
    public async Task A_passive_targeter_asks_the_simulation_for_a_passive_lock_on_its_target_and_needs_a_target_for_it()
    {
        var (rig, character, _) = await DockedAsync();
        await using var _ = rig;
        const int passiveTargeterI = 581;
        await rig.Statics.EnsureTypesAsync([passiveTargeterI]);
        long targeter;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            targeter = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(passiveTargeterI, character.CharacterId, character.ShipId, Eve.Inventory.ItemFlags.LowSlot0, 1, true));
            await rig.Modules.SetAsync(connection, transaction, targeter, Eve.Dogma.ItemState.Online);
            await transaction.CommitAsync();
        }
        var (snapshot, _, _, _) = await ShipAsync(rig, character);

        var refused = ModulePackages.Of(snapshot, rig.Statics, targeter, "targetPassively", 0, 1);
        var package = ModulePackages.Of(snapshot, rig.Statics, targeter, "targetPassively", 9988400002215, 1);

        Assert.Equal("TARGET_REQUIRED", refused.Reason);
        Assert.Null(package.Reason);
        Assert.IsType<SimAction.PassiveLock>(package.Effect!.Action);
        Assert.Equal(9988400002215, package.Effect.TargetId);
    }

    [PgFact]
    public async Task A_frequency_mining_laser_without_a_crystal_has_nothing_to_mine_with()
    {
        var (rig, character, _) = await DockedAsync();
        await using var _ = rig;
        const int modulatedStripMinerII = 17912;
        await rig.Statics.EnsureTypesAsync([modulatedStripMinerII]);
        long laser;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            laser = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(modulatedStripMinerII, character.CharacterId, character.ShipId, Eve.Inventory.ItemFlags.HiSlot0, 1, true));
            await rig.Modules.SetAsync(connection, transaction, laser, Eve.Dogma.ItemState.Online);
            await transaction.CommitAsync();
        }
        var (snapshot, _, _, _) = await ShipAsync(rig, character);

        var refused = ModulePackages.Of(snapshot, rig.Statics, laser, "miningLaser", 9988400002215, 1);

        Assert.Equal("NO_AMMO", refused.Reason);
    }

    [PgFact]
    public async Task An_auto_targeting_system_sweeps_for_the_ships_that_target_its_pilot_within_its_sweep_range_and_needs_no_target()
    {
        var (rig, character, _) = await DockedAsync();
        await using var _ = rig;
        const int autoTargetingSystemI = 1182;
        await rig.Statics.EnsureTypesAsync([autoTargetingSystemI]);
        long system;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            system = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(autoTargetingSystemI, character.CharacterId, character.ShipId, Eve.Inventory.ItemFlags.LowSlot0 + 1, 1, true));
            await rig.Modules.SetAsync(connection, transaction, system, Eve.Dogma.ItemState.Online);
            await transaction.CommitAsync();
        }
        var (snapshot, _, _, _) = await ShipAsync(rig, character);

        var package = ModulePackages.Of(snapshot, rig.Statics, system, "targetHostiles", 0, 1);

        Assert.Null(package.Reason);
        // the sweep range is the module's own targetHostileRange (50 km for the six modules of the group)
        Assert.Equal(50_000d, Assert.IsType<SimAction.AutoTarget>(package.Effect!.Action).RangeMeters);
    }

    [PgFact]
    public async Task A_module_at_full_hull_damage_is_refused_before_the_simulation_starts_it()
    {
        var (rig, character, _) = await DockedAsync();
        await using var _ = rig;
        var (snapshot, afterburner, _, _) = await ShipAsync(rig, character);
        var damaged = new Eve.Ships.ShipSnapshot
        {
            Character = snapshot.Character,
            Ship = snapshot.Ship,
            Fitted = snapshot.Fitted,
            Charges = snapshot.Charges,
            Stance = snapshot.Stance,
            Skills = snapshot.Skills,
            World = snapshot.World,
            Condition = snapshot.Condition,
            Neighbours = snapshot.Neighbours,
            ModuleConditions = new Dictionary<long, Eve.Fitting.ModuleCondition>
            {
                [afterburner] = new(1, 0, 1, false),
            },
        };

        var result = ModulePackages.Of(damaged, rig.Statics, afterburner, "moduleBonusAfterburner", 0, 1);

        Assert.Equal("MODULE_INCAPACITATED", result.Reason);
        Assert.Null(result.Effect);
    }

    [PgFact]
    public async Task What_cannot_be_run_is_refused_with_the_reason_and_the_module_that_the_message_names()
    {
        var (rig, character, _) = await DockedAsync();
        await using var _ = rig;
        var (snapshot, afterburner, gun, miner) = await ShipAsync(rig, character);
        string Why(long module, string effect, long target = 0) => ModulePackages.Of(snapshot, rig.Statics, module, effect, target, 1).Reason!;
        Assert.Equal("MODULE_NOT_FOUND", Why(42, "moduleBonusAfterburner"));
        Assert.Equal("UNSUPPORTED_EFFECT", Why(afterburner, "targetAttack"));
        Assert.Equal("UNSUPPORTED_EFFECT", Why(afterburner, "online")); // an effect that is not the module's to start
        // a weapon and a miner need a target; with one, a mining laser is accepted here (its lock and range are the simulation's to check)
        Assert.Equal("TARGET_REQUIRED", Why(gun, "targetAttack"));
        Assert.Equal("TARGET_REQUIRED", Why(miner, "miningLaser"));
        Assert.Null(Why(miner, "miningLaser", 9988400002215));
        // a gun that takes a charge, with none loaded (nothing loads one yet), has nothing to shoot, and says so before it asks for a target
        snapshot.World.SetValue(gun, 604, 86);
        Assert.Equal("NO_AMMO", Why(gun, "targetAttack"));
        Assert.Equal("NO_AMMO", Why(gun, "targetAttack", 9988400002215));
        snapshot.World.SetValue(gun, 604, 0);
        var named = ModulePackages.Of(snapshot, rig.Statics, gun, "targetAttack", 0, 1);
        Assert.Equal((3638, "Civilian Gatling Railgun"), (named.ModuleType, named.ModuleName));
        // a module that is switched off cannot run anything
        snapshot.World.SetState(afterburner, Eve.Dogma.ItemState.Offline);
        Assert.Equal("MODULE_NOT_ONLINE", Why(afterburner, "moduleBonusAfterburner"));
    }

    [Fact]
    public void A_cloaking_device_packages_a_non_targeted_cloak_action()
    {
        var loaded = ModulePackageFixture(11370, "Prototype Cloaking Device I", "cloakingPrototype",
            new Dictionary<int, double> { [6] = 0, [56] = 1, [73] = 1000 }, groupId: 330);
        var result = ModulePackages.Of(loaded.Snapshot, loaded.Statics, loaded.ModuleId, "cloakingPrototype", 0, 100);
        var package = Assert.IsType<SimEffect>(result.Effect);
        Assert.IsType<SimAction.Cloak>(package.Action);
        Assert.Equal(0, package.TargetId);
    }

    [Fact]
    public void Ancillary_repairers_map_the_fueled_effects_and_apply_the_armor_charge_multiplier()
    {
        var armor = ModulePackageFixture(
            33076,
            "Small Ancillary Armor Repairer",
            "fueledArmorRepair",
            new Dictionary<int, double> { [6] = 5, [56] = 1, [73] = 6000, [84] = 52, [1886] = 3 },
            chargeTypeId: 91001,
            chargeQuantity: 1);
        var armorPackage = ModulePackages.Of(armor.Snapshot, armor.Statics, armor.ModuleId, "fueledArmorRepair", 0, 5).Effect;
        var armorCharge = Assert.IsType<SimAction.Charged>(Assert.IsType<SimEffect>(armorPackage).Action);
        Assert.Equal(5, armorPackage!.FallbackCapacitorNeed);
        Assert.Equal(new SimAction.Repair(SimLayer.Armor, 156, true), armorCharge.Action);
        Assert.Equal(new SimAction.Repair(SimLayer.Armor, 52, true), armorCharge.Fallback);
        Assert.Equal((91001, 1L), (armorCharge.ChargeTypeId, (long)armorCharge.Charges));

        var shield = ModulePackageFixture(
            32774,
            "Small Ancillary Shield Booster",
            "fueledShieldBoosting",
            new Dictionary<int, double> { [6] = 35, [56] = 1, [73] = 3000, [68] = 200 });
        var shieldPackage = ModulePackages.Of(shield.Snapshot, shield.Statics, shield.ModuleId, "fueledShieldBoosting", 0, 5).Effect;
        var shieldRepair = Assert.IsType<SimAction.Repair>(Assert.IsType<SimEffect>(shieldPackage).Action);
        Assert.Equal(new SimAction.Repair(SimLayer.Shield, 200, false), shieldRepair);
        Assert.Equal(35, shieldPackage!.CapacitorNeed);

        var loaded = ModulePackageFixture(
            32774, "Small Ancillary Shield Booster", "fueledShieldBoosting",
            new Dictionary<int, double> { [6] = 35, [56] = 1, [73] = 3000, [68] = 200 },
            chargeTypeId: 91002, chargeQuantity: 4);
        var boosted = Assert.IsType<SimEffect>(ModulePackages.Of(
            loaded.Snapshot, loaded.Statics, loaded.ModuleId, "fueledShieldBoosting", 0, 5).Effect);
        var shieldCharge = Assert.IsType<SimAction.Charged>(boosted.Action);
        Assert.Equal((91002, 1, 4L), (shieldCharge.ChargeTypeId, shieldCharge.ChargePerCycle, shieldCharge.Charges));
        Assert.Equal(shieldRepair, shieldCharge.Action);
        Assert.Equal(shieldRepair, shieldCharge.Fallback);
        Assert.Equal(0, boosted.CapacitorNeed);
        Assert.Equal(35, boosted.FallbackCapacitorNeed);
    }

    [Fact]
    public void Power_booster_maps_the_loaded_charge_to_a_self_capacitor_transfer()
    {
        var loaded = ModulePackageFixture(
            3566,
            "Small Capacitor Booster I",
            "powerBooster",
            new Dictionary<int, double> { [6] = 0, [56] = 1, [73] = 15000 },
            chargeTypeId: 91002,
            chargeAttributes: new Dictionary<int, double> { [67] = 25 },
            chargeQuantity: 3);
        var made = ModulePackages.Of(loaded.Snapshot, loaded.Statics, loaded.ModuleId, "powerBooster", 0, 100);
        var package = Assert.IsType<SimEffect>(made.Effect);
        var charged = Assert.IsType<SimAction.Charged>(package.Action);
        var transfer = Assert.IsType<SimAction.Remote>(charged.Action);
        Assert.Null(charged.Fallback);
        Assert.Equal((91002, 3L), (charged.ChargeTypeId, (long)charged.Charges));

        Assert.Equal(loaded.ShipId, package.TargetId);
        Assert.Equal(3, package.Repeat);
        Assert.Equal(new SimRemote.Transfer(25), transfer.What);
        Assert.Equal((0d, 0d, false, "energyTransfer"), (transfer.Optimal, transfer.Falloff, transfer.AtCycleEnd, transfer.Jam));

        var unloaded = ModulePackageFixture(
            3566,
            "Small Capacitor Booster I",
            "powerBooster",
            new Dictionary<int, double> { [6] = 0, [56] = 1, [73] = 15000 });
        var refused = ModulePackages.Of(unloaded.Snapshot, unloaded.Statics, unloaded.ModuleId, "powerBooster", 0, 1);
        Assert.Equal("NO_AMMO", refused.Reason);
        Assert.Null(refused.Effect);
    }

    [Fact]
    public void Ancillary_armor_repairer_without_paste_mends_its_plain_points_as_an_unloaded_repair()
    {
        var unloaded = ModulePackageFixture(
            33076,
            "Small Ancillary Armor Repairer",
            "fueledArmorRepair",
            new Dictionary<int, double> { [6] = 5, [56] = 1, [73] = 6000, [84] = 52, [1886] = 3 });
        var made = ModulePackages.Of(unloaded.Snapshot, unloaded.Statics, unloaded.ModuleId, "fueledArmorRepair", 0, 5);
        var package = Assert.IsType<SimEffect>(made.Effect);
        Assert.Equal(new SimAction.Repair(SimLayer.Armor, 52, true), package.Action);
        Assert.Equal(5, package.Repeat);
        Assert.Null(made.Reason);
    }

    [Fact]
    public void A_micro_jump_drive_package_uses_dogma_range_and_cooldown_and_spools_once()
    {
        var standard = ModulePackageFixture(4383, "Large Micro Jump Drive", "microJumpDrive",
            new Dictionary<int, double> { [6] = 0, [73] = 12_000, [669] = 180_000 },
            effectId: 4921, effectGuid: "effects.MicroJumpDriveEngage");
        var standardResult = ModulePackages.Of(standard.Snapshot, standard.Statics, standard.ModuleId, "microJumpDrive", 0, 20);
        var standardPackage = Assert.IsType<SimEffect>(standardResult.Effect);
        Assert.Equal(4921, standardPackage.EffectId);
        Assert.Equal("effects.MicroJumpDriveEngage", standardPackage.Fx);
        Assert.Equal(12_000, standardPackage.DurationMs);
        Assert.Equal(1, standardPackage.Repeat);
        Assert.Equal(new SimAction.MicroJumpDrive(100_000, 180_000), standardPackage.Action);

        var capital = ModulePackageFixture(88712, "Xarasier Capital Micro Jump Drive", "microJumpDrive",
            new Dictionary<int, double> { [6] = 0, [73] = 12_000, [669] = 150_000, [2066] = 250_000 },
            effectId: 4921, effectGuid: "effects.MicroJumpDriveEngage");
        var capitalResult = ModulePackages.Of(capital.Snapshot, capital.Statics, capital.ModuleId, "microJumpDrive", 0, 100);
        var capitalPackage = Assert.IsType<SimEffect>(capitalResult.Effect);
        Assert.Equal(1, capitalPackage.Repeat);
        Assert.Equal(new SimAction.MicroJumpDrive(250_000, 150_000), capitalPackage.Action);
    }

    [Fact]
    public void A_local_sensor_booster_applies_and_removes_its_ship_bonuses()
    {
        var loaded = ModulePackageFixture(
            90005,
            "Sensor Booster I",
            "sensorBoosterActivePercentage",
            new Dictionary<int, double> { [6] = 12, [73] = 5_000, [309] = 30, [566] = 40 },
            effectId: 70006,
            effectGuid: "effects.ElectronicAttributeModifyActivate");

        var result = ModulePackages.Of(loaded.Snapshot, loaded.Statics, loaded.ModuleId, "sensorBoosterActivePercentage", 0, 20);
        var package = Assert.IsType<SimEffect>(result.Effect);

        Assert.Equal(70006, package.EffectId);
        Assert.Equal(5_000, package.DurationMs);
        Assert.Equal(12, package.CapacitorNeed);
        Assert.Equal(20, package.Repeat);
        Assert.Equal(loaded.ShipId, package.TargetId);

        var remote = Assert.IsType<SimAction.Remote>(package.Action);
        Assert.Equal(new SimRemote.Damp(30, 40), remote.What);
        Assert.Equal((0d, 0d, false, "remoteSensorBoost"), (remote.Optimal, remote.Falloff, remote.AtCycleEnd, remote.Jam));
        Assert.Equal(package.OnChanges, package.OffChanges);
        Assert.All(package.OnChanges, change => Assert.Equal(loaded.ModuleId, change.ItemId));
    }

    private static (Eve.Ships.ShipSnapshot Snapshot, Eve.Dogma.DogmaStatic Statics, long ModuleId, long ShipId) ModulePackageFixture(
        int moduleTypeId,
        string moduleName,
        string effectName,
        IReadOnlyDictionary<int, double> moduleAttributes,
        int? chargeTypeId = null,
        IReadOnlyDictionary<int, double>? chargeAttributes = null,
        long chargeQuantity = 0,
        int groupId = 1,
        int effectId = 70005,
        string? effectGuid = null)
    {
        const long characterId = 70001;
        const long shipId = 70002;
        const long moduleId = 70003;
        const long chargeId = 70004;
        const int flag = 11;

        var effect = new Eve.Dogma.EffectDef(effectId, effectName, Eve.Dogma.EffectDef.Activation, [])
        {
            Guid = effectGuid ?? $"effects.{char.ToUpperInvariant(effectName[0])}{effectName[1..]}",
            DurationAttributeId = 73,
            DischargeAttributeId = 6,
        };
        var moduleType = new Eve.Dogma.TypeDef(moduleTypeId, groupId, 7, moduleAttributes, [effectId], moduleName);
        var types = new List<Eve.Dogma.TypeDef> { moduleType };
        var charges = new List<Eve.Inventory.Item>();
        if (chargeTypeId is { } typeId && chargeQuantity > 0)
        {
            types.Add(new Eve.Dogma.TypeDef(typeId, 2, 8, chargeAttributes ?? new Dictionary<int, double>(), [], "Test charge"));
            charges.Add(new Eve.Inventory.Item(chargeId, typeId, characterId, shipId, flag, chargeQuantity, false, null));
        }

        var statics = new Eve.Dogma.DogmaStatic([], [effect], types);
        var character = new Eve.Characters.Character(
            characterId, 1, "Module test", 1, 1, 1, 1, 1, 1, 1000001,
            null, null, 60003760, 60003760, 30000142, 20000020, 10000001, shipId,
            DateTimeOffset.UnixEpoch, null, null);
        var ship = new Eve.Inventory.Item(shipId, 587, characterId, 60003760, 0, 1, true, null);
        var module = new Eve.Inventory.Item(moduleId, moduleTypeId, characterId, shipId, flag, 1, true, null);
        var world = new Eve.Dogma.DogmaWorld(statics, characterId, shipId);
        world.Add(new Eve.Dogma.DogmaItem(characterId, character.TypeId, characterId, shipId, Eve.Ships.ShipSnapshot.PilotFlag, Eve.Dogma.ItemState.Online));
        world.Add(new Eve.Dogma.DogmaItem(shipId, ship.TypeId, characterId, ship.LocationId, ship.Flag, Eve.Dogma.ItemState.Online));
        world.Add(new Eve.Dogma.DogmaItem(moduleId, moduleTypeId, characterId, shipId, flag, Eve.Dogma.ItemState.Online));
        if (charges.Count > 0)
        {
            world.Add(new Eve.Dogma.DogmaItem(chargeId, chargeTypeId!.Value, characterId, shipId, flag, Eve.Dogma.ItemState.Online));
        }

        return (
            new Eve.Ships.ShipSnapshot { Character = character, Ship = ship, Fitted = [module], Charges = charges, Skills = [], World = world },
            statics,
            moduleId,
            shipId);
    }

    [PgFact]
    public async Task A_target_that_disallows_offensive_modifiers_refuses_a_gun_before_the_simulation()
    {
        // The pinned SDE has no ship type with attribute 872; add it to the real starter hull so this host gate is exercised.
        var rig = await Rig.CreateAsync(staticsOverride: async statics =>
        {
            await statics.EnsureTypesAsync([Rig.Cockroach]);
            var targetHull = statics.Type(Rig.Cockroach)
                ?? throw new InvalidOperationException("The starter hull must be in the pinned SDE.");
            var attribute = statics.AttributeId("disallowOffensiveModifiers")
                ?? throw new InvalidOperationException("The SDE must define disallowOffensiveModifiers.");
            Assert.Equal(872, attribute);
            var attributes = new Dictionary<int, double>(targetHull.Attributes) { [attribute] = 1 };
            return statics.WithFixtures([targetHull with { Attributes = attributes }]);
        });
        await using var _ = rig;

        var attacker = await rig.NewCharacterAsync("Module Attacker", account: 1);
        var target = await rig.NewCharacterAsync("Immune Target", account: 2);
        var attackerSession = await rig.SessionAsync(attacker, id: 1);
        var targetSession = await rig.SessionAsync(target, id: 2);
        var (_, _, gun, _) = await ShipAsync(rig, attacker);
        await InSpaceAsync(rig, attackerSession);
        await InSpaceAsync(rig, targetSession);
        var activationsBefore = rig.Sim.Heard.OfType<SimActivate>().Count();

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Space.ActivateAsync(attackerSession, gun, "targetAttack", target.ShipId, 1, CancellationToken.None));

        Assert.Equal("DeniedActivateTargetModuleDisallowed", error.Error.UserErrorMessage);
        Assert.Equal(activationsBefore, rig.Sim.Heard.OfType<SimActivate>().Count());
    }

    [PgFact]
    public async Task A_target_that_disallows_ew_immune_effects_refuses_remote_sensor_boost()
    {
        const int RemoteSensorBoosterI = 1963;
        var rig = await Rig.CreateAsync(staticsOverride: async statics =>
        {
            await statics.EnsureTypesAsync([Rig.Cockroach, RemoteSensorBoosterI]);
            var targetHull = statics.Type(Rig.Cockroach)
                ?? throw new InvalidOperationException("The starter hull must be in the pinned SDE.");
            var boosterType = statics.Type(RemoteSensorBoosterI)
                ?? throw new InvalidOperationException("Remote Sensor Booster I must be in the pinned SDE.");
            var offensiveAttribute = statics.AttributeId("disallowOffensiveModifiers")
                ?? throw new InvalidOperationException("The SDE must define disallowOffensiveModifiers.");
            var immuneTargetAttribute = statics.AttributeId("disallowAgainstEwImmuneTarget")
                ?? throw new InvalidOperationException("The SDE must define disallowAgainstEwImmuneTarget.");
            Assert.Equal(872, offensiveAttribute);
            Assert.Equal(1798, immuneTargetAttribute);
            Assert.Equal(1d, boosterType.Attributes[immuneTargetAttribute]);
            var targetAttributes = new Dictionary<int, double>(targetHull.Attributes) { [offensiveAttribute] = 1 };
            return statics.WithFixtures([targetHull with { Attributes = targetAttributes }]);
        });
        await using var _ = rig;

        var (supportSession, _, module) = await RepairHostTests.InSpaceWithAsync(rig, RemoteSensorBoosterI, 19);
        var targetCharacter = await rig.NewCharacterAsync("EW Immune Target", account: 2);
        var targetSession = await WeaponHostTests.InSpaceAsync(rig, targetCharacter, 2);
        var targetId = targetSession.GetInt("shipid")!.Value;
        var activationsBefore = rig.Sim.Heard.OfType<SimActivate>().Count();

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Space.ActivateAsync(supportSession, module, "remoteSensorBoostFalloff", targetId, 1000, CancellationToken.None));

        Assert.Equal("DeniedActivateTargetModuleDisallowed", error.Error.UserErrorMessage);
        Assert.Equal(activationsBefore, rig.Sim.Heard.OfType<SimActivate>().Count());
    }

    [PgFact]
    public async Task A_module_that_can_activate_in_gate_cloak_keeps_a_jump_cloak()
    {
        var rig = await Rig.CreateAsync(
            jumpCloak: TimeSpan.FromMinutes(1),
            staticsOverride: async statics =>
            {
                await statics.EnsureTypesAsync([3638]);
                var gunType = statics.Type(3638)
                    ?? throw new InvalidOperationException("The starter gun must be in the pinned SDE.");
                var attribute = statics.AttributeId("canActivateInGateCloak")
                    ?? throw new InvalidOperationException("The SDE must define canActivateInGateCloak.");
                Assert.Equal(3123, attribute);
                var attributes = new Dictionary<int, double>(gunType.Attributes) { [attribute] = 1 };
                return statics.WithFixtures([gunType with { Attributes = attributes }]);
            });
        await using var _ = rig;

        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        await InSpaceAsync(rig, session);
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == NextSystem);
        Events.Of(session);

        var (_, _, gun, _) = await ShipAsync(rig, character);
        var activationCount = rig.Sim.Heard.OfType<SimActivate>().Count();

        await rig.Space.ActivateAsync(session, gun, "targetAttack", 1, 1, CancellationToken.None);

        Assert.Equal(activationCount + 1, rig.Sim.Heard.OfType<SimActivate>().Count());
        Assert.DoesNotContain(Events.Of(session), e => e.Name is "OnJumpCloakCancelled" or "OnInvulnCancelled");
        Assert.True(rig.Space.IsCloaked(session));
    }

    [PgFact]
    public async Task A_module_without_gate_cloak_permission_ends_a_jump_cloak_when_accepted()
    {
        var rig = await Rig.CreateAsync(jumpCloak: TimeSpan.FromMinutes(1));
        await using var _ = rig;

        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        await InSpaceAsync(rig, session);
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == NextSystem);
        Events.Of(session);

        var (_, _, gun, _) = await ShipAsync(rig, character);

        await rig.Space.ActivateAsync(session, gun, "targetAttack", 1, 1, CancellationToken.None);

        Assert.Equal(["OnJumpCloakCancelled", "OnInvulnCancelled"], Events.Of(session).Select(e => e.Name));
        Assert.False(rig.Space.IsCloaked(session));
    }

    [PgFact]
    public async Task A_refused_module_activation_keeps_a_jump_cloak()
    {
        var rig = await Rig.CreateAsync(jumpCloak: TimeSpan.FromMinutes(1));
        await using var _ = rig;
        rig.Sim.ActivateAnswer = new(false, 134351527136350000, "REFUSED");

        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        await InSpaceAsync(rig, session);
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == NextSystem);
        Events.Of(session);

        var (_, _, gun, _) = await ShipAsync(rig, character);

        await rig.Space.ActivateAsync(session, gun, "targetAttack", 1, 1, CancellationToken.None);

        Assert.Empty(Events.Of(session));
        Assert.True(rig.Space.IsCloaked(session));
    }

    [PgFact]
    public async Task A_gun_that_needs_no_charge_shoots_with_its_own_damage_after_the_skills_of_the_pilot()
    {
        var (rig, character, _) = await DockedAsync();
        await using var _ = rig;
        var (snapshot, _, gun, _) = await ShipAsync(rig, character);
        var made = ModulePackages.Of(snapshot, rig.Statics, gun, "targetAttack", 980050000105, 1000);
        var package = Assert.IsType<SimEffect>(made.Effect);
        var world = snapshot.World;
        // the cycle, the cost and the range are the module's after dogma, kept to six places
        double Six(int attribute) => Math.Round(world.Get(gun, attribute), 6, MidpointRounding.AwayFromZero);
        Assert.Equal((gun, 3638, 10, "effects.Laser", 980050000105, 1000), (package.ModuleId, package.ModuleType, package.EffectId, package.Fx, package.TargetId, package.Repeat));
        Assert.Equal((Six(51), Six(6)), (package.DurationMs, package.CapacitorNeed));
        var turret = Assert.IsType<SimTurret>(package.Turret);
        Assert.Equal((3638, "effects.Laser", Six(54), Six(158), Six(160)), (turret.WeaponTypeId, turret.Fx, turret.OptimalRange, turret.Falloff, turret.TrackingSpeed));
        // a shot is the damage of the gun times its multiplier: the civilian railgun hurts with heat and motion only
        var multiplier = world.Get(gun, 64);
        Assert.Equal(
            [0.0, Math.Round(world.Get(gun, 118) * multiplier, 6), Math.Round(world.Get(gun, 117) * multiplier, 6), 0.0],
            turret.RawDamage);
        Assert.True(turret.RawDamage[1] > 0 && turret.RawDamage[2] > 0);
        // the client is told the cost, cycle, range and damage multiplier as it starts and stops
        var told = new[] { (gun, 6, package.CapacitorNeed), (gun, 51, Math.Round(package.DurationMs, 3)), (gun, 54, turret.OptimalRange), (gun, 64, multiplier) };
        Assert.Equal(told, package.OnChanges.Select(c => (c.ItemId, c.AttributeId, c.Value)));
        Assert.Equal(told, package.OffChanges.Select(c => (c.ItemId, c.AttributeId, c.Value)));
        Assert.Null(package.On);
        Assert.Null(package.Off);
    }

    [Theory]
    // (class, safety level, a capsule is the target) -> whether the safety stops the weapon: high security needs none; low security needs partial, and none for a capsule; null security no crime
    [InlineData(Eve.Universe.SecurityClass.HighSec, 2, false, true)]
    [InlineData(Eve.Universe.SecurityClass.HighSec, 1, false, true)]
    [InlineData(Eve.Universe.SecurityClass.HighSec, 0, false, false)]
    [InlineData(Eve.Universe.SecurityClass.SafeSec, 1, false, true)]
    [InlineData(Eve.Universe.SecurityClass.SafeSec, 0, false, false)]
    [InlineData(Eve.Universe.SecurityClass.LowSec, 2, false, true)]
    [InlineData(Eve.Universe.SecurityClass.LowSec, 1, false, false)]
    [InlineData(Eve.Universe.SecurityClass.LowSec, 1, true, true)]
    [InlineData(Eve.Universe.SecurityClass.LowSec, 0, true, false)]
    [InlineData(Eve.Universe.SecurityClass.ZeroSec, 2, false, false)]
    [InlineData(Eve.Universe.SecurityClass.ZeroSec, 2, true, false)]
    public void The_safety_a_pilot_has_set_decides_what_it_may_attack(Eve.Universe.SecurityClass where, int level, bool capsule, bool stops) =>
        Assert.Equal(stops, WeaponSafety.StopsFire(where, level, capsule));

    [Theory]
    [InlineData(Eve.Universe.SecurityClass.SafeSec, true)]
    [InlineData(Eve.Universe.SecurityClass.HighSec, true)]
    [InlineData(Eve.Universe.SecurityClass.LowSec, true)]
    [InlineData(Eve.Universe.SecurityClass.ZeroSec, false)]
    public void The_safety_stops_a_weapon_aimed_at_another_pilot_only_in_empire_space(Eve.Universe.SecurityClass where, bool stops) =>
        Assert.Equal(stops, WeaponSafety.StopsFire(where));

    [PgFact]
    public async Task An_effect_the_simulation_accepts_ends_the_protection_and_the_client_is_told_once_and_only_for_a_ship_in_space()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var (_, afterburner, _, _) = await ShipAsync(rig, character);
        Assert.Null(await rig.Space.ActivateAsync(session, afterburner, "moduleBonusAfterburner", 0, 1000, CancellationToken.None));
        await InSpaceAsync(rig, session);
        Events.Of(session);
        var answer = await rig.Space.ActivateAsync(session, afterburner, "moduleBonusAfterburner", 0, 1000, CancellationToken.None);
        Assert.Equal(ModuleResult.Done, answer);
        var told = Events.Of(session);
        Assert.Equal(["OnInvulnCancelled"], told.Select(e => e.Name));
        // the propulsion mass is a dogma modifier, so the ship's new spec may follow the activation
        var heard = rig.Sim.Heard.OfType<SimActivate>().Last();
        Assert.Equal(((ulong)session.SessionId, afterburner, "effects.Afterburner"), (heard.SessionId, heard.Effect.ModuleId, heard.Effect.Fx));
        // the protection has ended: a second effect tells nothing more
        rig.Sim.ActivateAnswer = new CommandReply(true, 0, null);
        await rig.Space.ActivateAsync(session, afterburner, "moduleBonusAfterburner", 0, 1000, CancellationToken.None);
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task An_effect_the_simulation_refuses_costs_the_protection_nothing_and_says_why()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var (_, afterburner, gun, _) = await ShipAsync(rig, character);
        await InSpaceAsync(rig, session);
        Events.Of(session);
        rig.Sim.ActivateAnswer = new CommandReply(false, 0, "ALREADY_ACTIVE");
        var running = await rig.Space.ActivateAsync(session, afterburner, "moduleBonusAfterburner", 0, 1000, CancellationToken.None);
        Assert.Equal(new ModuleResult(false, "MODULE_ALREADY_ACTIVE", 21857, "1MN Civilian Afterburner"), running);
        rig.Sim.ActivateAnswer = new CommandReply(false, 0, "NOT_ENOUGH_CAPACITOR");
        Assert.Equal("NOT_ENOUGH_CAPACITOR", (await rig.Space.ActivateAsync(session, afterburner, "moduleBonusAfterburner", 0, 1, CancellationToken.None))!.Reason);
        // a package that cannot be made is never asked of the simulation
        var before = rig.Sim.Heard.Count;
        Assert.Equal("TARGET_REQUIRED", (await rig.Space.ActivateAsync(session, gun, "targetAttack", 0, 1, CancellationToken.None))!.Reason);
        Assert.Equal(before, rig.Sim.Heard.Count);
        Assert.Empty(Events.Of(session));
        // the protection is still there to be ended by a movement
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.Stop, 134351527136350000));
        Assert.Equal(["OnInvulnCancelled"], Events.Of(session).Select(e => e.Name));
    }

    [PgFact]
    public async Task Stopping_an_inactive_fitted_module_is_a_no_op()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var (_, afterburner, _, _) = await ShipAsync(rig, character);
        Assert.Null(await rig.Space.DeactivateAsync(session, afterburner, "moduleBonusAfterburner", CancellationToken.None));
        await InSpaceAsync(rig, session);
        Assert.Equal(ModuleResult.Done, await rig.Space.DeactivateAsync(session, afterburner, "moduleBonusAfterburner", CancellationToken.None));
        Assert.Equal(new SimCommand((ulong)session.SessionId, SimCommands.Deactivate, [afterburner]).Code, ((SimCommand)rig.Sim.Heard.Last()).Code);
        Assert.Equal([(double)afterburner], ((SimCommand)rig.Sim.Heard.Last()).Args);
        rig.Sim.DockAnswer = new CommandReply(false, 0, "NOT_ACTIVE");
        Events.Of(session);
        Assert.Equal(ModuleResult.Done, await rig.Space.DeactivateAsync(session, afterburner, "moduleBonusAfterburner", CancellationToken.None));
        Assert.Equal("MODULE_NOT_FOUND", (await rig.Space.DeactivateAsync(session, afterburner + 100_000, "moduleBonusAfterburner", CancellationToken.None))!.Reason);
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task A_dock_that_a_running_module_prevents_is_said_in_the_reference_words()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await ShipAsync(rig, character);
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !timers.IsSet($"space.transition.session-change:{session.SessionId}"));
        rig.Sim.DockAnswer = new CommandReply(false, 0, "DOCKING_DISALLOWED_BY_MODULE");
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.DockAsync(session, Rig.Station, CancellationToken.None));
        Assert.Equal("DockingRequestDenied", error.Error.UserErrorMessage);
        var values = (PyDict)((PyTuple)((PyTuple)((PyObjectEx)error.Error.Payload).Header).Items[1]).Items[1];
        var reason = Assert.Single(values.Entries);
        Assert.Equal("reason", JsSemantics.StringValue(reason.Key));
        Assert.Equal("You cannot dock while a module that prevents docking is active.", JsSemantics.StringValue(reason.Value));
    }

    [PgFact]
    public async Task A_weapons_timer_started_during_station_docking_delay_prevents_completion()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, _, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Space.Transitions.EndSessionChange((ulong)session.SessionId);
        await rig.Space.DockAsync(session, Rig.Station, CancellationToken.None);

        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(Eve.Crimewatch.CombatState.Idle with
        {
            WeaponsUntilMs = rig.Now + Eve.Crimewatch.CombatState.WeaponsDurationMs,
        });
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.DockingReady, Rig.Station));
        await rig.Space.QuiesceAsync();

        var decision = Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.DockingDecision);
        Assert.Equal([(double)Rig.Station, 0d], decision.Args);
        Assert.True(rig.Space.IsInSpace(session));
        Assert.Contains(Events.Of(session), e => e.Name == "OnDockingFinished");
    }

    [PgFact]
    public async Task The_module_orders_of_a_pilot_are_asked_one_at_a_time()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var (_, afterburner, _, _) = await ShipAsync(rig, character);
        await InSpaceAsync(rig, session);
        rig.Sim.ActivateGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = rig.Space.ActivateAsync(session, afterburner, "moduleBonusAfterburner", 0, 1000, CancellationToken.None);
        var second = rig.Space.ActivateAsync(session, afterburner, "moduleBonusAfterburner", 0, 1, CancellationToken.None);
        // the first order reaches the simulation after awaits of its own, which a loaded machine can stretch past any fixed delay: wait for it
        for (var attempt = 0; attempt < 400 && !rig.Sim.Heard.OfType<SimActivate>().Any(); attempt++)
        {
            await Task.Delay(25);
        }
        // a second send would show within this window (the negative check has no completion signal to wait for)
        await Task.Delay(100);
        Assert.Single(rig.Sim.Heard.OfType<SimActivate>());
        rig.Sim.ActivateGate.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(2, rig.Sim.Heard.OfType<SimActivate>().Count());
    }

    [PgFact]
    public async Task Without_the_simulation_a_module_order_propagates_the_link_failure()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var (_, afterburner, _, _) = await ShipAsync(rig, character);
        await InSpaceAsync(rig, session);
        rig.Sim.IsConnected = false;
        rig.Sim.ActivateUnavailable = true;
        Events.Of(session);
        var error = await Assert.ThrowsAsync<SimUnavailableException>(async () => await rig.Space.ActivateAsync(session, afterburner, "moduleBonusAfterburner", 0, 1000, CancellationToken.None));
        Assert.Equal("the link to the simulation broke", error.Message);
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task Autopilot_warp_uses_the_reference_arrival_range_and_keeps_the_warp_refusal_contract()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session);

        var answer = await rig.BeyonceCallAsync(session, "CmdWarpToStuffAutopilot", oid, new PyLong(40491233));

        Assert.Equal(PyNone.Instance, answer);
        Assert.Equal(
            Describe(new SimCommand((ulong)session.SessionId, SimCommands.WarpTo, [40491233, 10_000])),
            Describe(rig.Sim.Heard.Last()));

        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);

        rig.Sim.WarpAnswer = new CommandReply(false, 0, "WARP_SCRAMBLED");
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuffAutopilot", oid, new PyLong(40491233)));
        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);

        var otherCharacter = await rig.NewCharacterAsync("Other Pilot", account: 2);
        var otherSession = await rig.SessionAsync(otherCharacter, id: 2);
        var heard = rig.Sim.Heard.Count;
        Assert.Equal(
            PyNone.Instance,
            await rig.BeyonceCallAsync(otherSession, "CmdWarpToStuffAutopilot", oid, new PyLong(40491233)));
        Assert.Equal(heard, rig.Sim.Heard.Count);
        Assert.Equal(
            PyNone.Instance,
            await rig.BeyonceCallAsync(session, "CmdWarpToStuffAutopilot", null, new PyLong(40491233)));
        Assert.Equal(heard, rig.Sim.Heard.Count);

        Assert.Single(Events.Of(session), e => e.Name == "OnInvulnCancelled");
    }

    [PgTheory]
    [InlineData(Rig.Station, "WARP_DISTANCE_TOO_CLOSE", true, true)]
    [InlineData(50016630L, "WARP_DISTANCE_TOO_CLOSE", true, true)]
    [InlineData(Rig.Station, "WARP_DISTANCE_TOO_CLOSE", false, false)]
    [InlineData(Rig.Station, "WARP_SCRAMBLED", true, false)]
    public async Task Autopilot_approaches_only_when_the_planned_warp_is_too_short(
        long destination, string warpRefusal, bool plannedWarpTooShort, bool expectApproach)
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        var sessionId = (ulong)session.SessionId;
        rig.Sim.WarpAnswer = new CommandReply(false, 0, warpRefusal);
        if (plannedWarpTooShort)
            rig.Sim.WarpTargetAnswer = new CommandReply(false, 0, "WARP_DISTANCE_TOO_CLOSE");
        var before = rig.Sim.Heard.Count;

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuffAutopilot", oid, new PyLong(destination)));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.False(rig.Space.IsWarping(session));
        var expected = new List<SimCommand> { new(sessionId, SimCommands.WarpTo, [destination, 10_000]) };
        if (warpRefusal == "WARP_DISTANCE_TOO_CLOSE")
            expected.Add(new(sessionId, SimCommands.ResolveWarpTarget, [destination, 10_000]));
        if (expectApproach)
        {
            expected.Add(new(sessionId, SimCommands.SetSpeedFraction, [1]));
            expected.Add(new(sessionId, SimCommands.FollowBall, [destination, 0]));
        }
        Assert.Equal(expected.Select(Describe), rig.Sim.Heard.Skip(before).OfType<SimCommand>().Select(Describe));
    }

    [PgFact]
    public async Task A_warp_refused_by_a_bubble_names_the_source_and_the_range_to_leave()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        rig.Sim.WarpAnswer = new CommandReply(false, 0, "WARP_DISRUPTED_BY_BUBBLE") { TargetType = 12198, DesiredRange = 4999.2, ActualDistance = 100 };

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuffAutopilot", oid, new PyLong(40491233)));

        Assert.Equal(
            MachoErrors.UserError("WarpDisrupted", ("range", new PyInt(5000)), ("object", Py.Tuple(new PyInt(4), new PyInt(12198)))).Payload,
            error.Error.Payload);

        // a ship's own field generator names its pilot
        rig.Sim.WarpAnswer = new CommandReply(false, 0, "WARP_DISRUPTED_BY_BUBBLE") { TargetType = 12013, DesiredRange = 16_000, SourceShip = character.ShipId };
        error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuffAutopilot", oid, new PyLong(40491233)));
        Assert.Equal(
            MachoErrors.UserError("WarpScrambledByWarpDisruptionFieldGenerator", ("range", new PyInt(16_000)),
                ("pilot", new PyLong(character.CharacterId)), ("ship", new PyInt(12013))).Payload,
            error.Error.Payload);

        // a refusal that does not say what holds the ship is told as a plain notice, for the client's text cannot be filled in
        rig.Sim.WarpAnswer = new CommandReply(false, 0, "WARP_DISRUPTED_BY_BUBBLE");
        error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuffAutopilot", oid, new PyLong(40491233)));
        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
    }

    [PgFact]
    public async Task A_warp_is_given_to_the_simulation_with_the_range_the_client_asked_for_and_ends_the_protection()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session);
        var before = rig.Sim.Heard.Count;
        var warpedCharacters = new List<long>();
        var persistenceAttempts = 0;
        rig.Space.WarpAcceptedAsync = (characterId, _) =>
        {
            warpedCharacters.Add(characterId);
            if (persistenceAttempts++ == 0)
                throw new InvalidOperationException("store unavailable");
            return Task.CompletedTask;
        };

        var answer = await rig.BeyonceCallWithAsync(session, "CmdWarpToStuff", oid, [new PyStr("item"), new PyInt(40491233)], ("minRange", new PyInt(30000)));
        Assert.Equal(PyNone.Instance, answer);
        Assert.Equal(session.CharacterId.GetValueOrDefault(), warpedCharacters.Single());
        Assert.Equal(
            [Describe(new SimCommand((ulong)session.SessionId, SimCommands.WarpTo, [40491233, 30000]))],
            rig.Sim.Heard.Skip(before).Select(Describe));
        // no range asked for is none
        await rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr("item"), new PyInt(40491233));
        Assert.Equal(Describe(new SimCommand((ulong)session.SessionId, SimCommands.WarpTo, [40491233, 0])), Describe(rig.Sim.Heard.Last()));
        Assert.Equal([session.CharacterId.GetValueOrDefault(), session.CharacterId.GetValueOrDefault()], warpedCharacters);

        // the ship has left its protection: the client is told once, whatever the simulation said before
        var told = Events.Of(session).Where(e => e.Name == "OnInvulnCancelled").ToArray();
        Assert.Single(told);
        Assert.Equal(("OnInvulnCancelled", "shipid"), (told[0].Name, told[0].IdType));
        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);
    }

    [PgFact]
    public async Task A_warp_that_cannot_be_done_is_a_message_the_client_shows_and_one_of_another_kind_of_place_is_not_passed_on()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session);
        var before = rig.Sim.Heard.Count;
        var recordedWarps = new List<long>();
        rig.Space.WarpAcceptedAsync = (characterId, _) =>
        {
            recordedWarps.Add(characterId);
            return Task.CompletedTask;
        };

        foreach (var (reason, text) in new[]
        {
            ("WARP_DISTANCE_TOO_CLOSE", "You are already close enough. Approach instead of warping."),
            ("WARP_BLOCKED", "You cannot warp there right now."),
        })
        {
            rig.Sim.WarpAnswer = new CommandReply(false, 0, reason);
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr("item"), new PyInt(99999999)));
            Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
            var values = (PyDict)((PyTuple)((PyTuple)((PyObjectEx)error.Error.Payload).Header).Items[1]).Items[1];
            Assert.Equal(text, JsSemantics.StringValue(values.Entries.Single().Value));
        }
        rig.Sim.WarpAnswer = new CommandReply(false, 0, "TARGET_NOT_FOUND");
        var gone = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr("item"), new PyInt(99999999)));
        Assert.Equal("WarpDestinationGone", gone.Error.UserErrorMessage);
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnInvulnCancelled"); // a warp that was refused costs the pilot nothing

        var beforeNegativeRange = rig.Sim.Heard.Count;
        var negativeRange = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.BeyonceCallWithAsync(
            session, "CmdWarpToStuff", oid, [new PyStr("item"), new PyInt(40491233)], ("minRange", new PyInt(-1))));
        Assert.Equal("CustomNotify", negativeRange.Error.UserErrorMessage);
        Assert.Equal(beforeNegativeRange, rig.Sim.Heard.Count);

        foreach (var unresolvedSubject in new[] { "operationDungeon", "epinstance", "externalDungeon", "moonMiningPoint" })
        {
            var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
                rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr(unresolvedSubject), new PyLong(5)));
            Assert.Equal("CustomNotify", refused.Error.UserErrorMessage);
        }
        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr("item"), new PyStr("planet")));
        Assert.Equal(before + 3, rig.Sim.Heard.Count);
        Assert.Empty(recordedWarps);

        // not from an object of this session
        Assert.Equal(PyNone.Instance, await rig.BeyonceCallAsync(session, "CmdWarpToStuff", null, new PyStr("item"), new PyInt(40491233)));
        Assert.Equal(before + 3, rig.Sim.Heard.Count);
    }

[Fact]
    public void Launch_warp_target_requires_an_owned_unexpired_finite_record_in_the_current_system()
    {
        var launch = new LaunchRecord(7123, 42, 40000011, 30000001, 90001, true, 100, 1000, 1, 2, 3, "{}");

        Assert.Equal(
            new PlanetLaunchWarpTarget(30000001, 1, 2, 3),
            PlanetLaunchWarpTarget.Resolve(launch, 42, 7123, 30000001, 999));
        Assert.Null(PlanetLaunchWarpTarget.Resolve(launch, 43, 7123, 30000001, 999));
        Assert.Null(PlanetLaunchWarpTarget.Resolve(launch, 42, 7123, 30000001, 1000));
        Assert.Null(PlanetLaunchWarpTarget.Resolve(launch, 42, 7123, 30000002, 999));
        Assert.Null(PlanetLaunchWarpTarget.Resolve(launch, 42, 7124, 30000001, 999));
        Assert.Null(PlanetLaunchWarpTarget.Resolve(launch with { X = double.NaN }, 42, 7123, 30000001, 999));
        Assert.Null(PlanetLaunchWarpTarget.Resolve(null, 42, 7123, 30000001, 999));
    }

    [Fact]
    public void MoonMiningPointCatalog_resolves_the_pinned_v24_point_only_in_its_solar_system()
    {
        var point = MoonMiningPointCatalog.Resolve(40_491_234, 30_100_032);

        Assert.Equal(new WarpCoordinates(30_100_032, 68_676_650_749.63577, -2_877_423_857.406843, -29_252_593_194.82492), point);
        Assert.True(MoonMiningPointCatalog.IsAtMoonMiningPoint(40_491_234, 30_100_032, 68_677_891_580d, -2_877_475_844d, -29_251_235_536d));
        Assert.False(MoonMiningPointCatalog.IsAtMoonMiningPoint(40_491_234, 30_100_032, 68_677_891_584d, -2_877_475_844d, -29_251_235_536d));
        Assert.Null(MoonMiningPointCatalog.Resolve(40_491_234, 30_100_031));
        Assert.Null(MoonMiningPointCatalog.Resolve(1, 30_100_032));
    }

    [Fact]
    public void Moon_mining_placement_uses_the_nearby_beacon_in_the_same_system()
    {
        const long moonId = 40_089_181;
        const int systemId = 30_001_400;
        var point = Assert.IsType<WarpCoordinates>(MoonMiningPointCatalog.Resolve(moonId, systemId));

        Assert.Equal(moonId, MoonMiningPointCatalog.FindNearest(systemId, point.X + 35_000, point.Y, point.Z));
        Assert.Null(MoonMiningPointCatalog.FindNearest(systemId + 1, point.X, point.Y, point.Z));
        Assert.Null(MoonMiningPointCatalog.FindNearest(systemId, point.X + 250_001, point.Y, point.Z));
        Assert.Null(MoonMiningPointCatalog.FindNearest(systemId, double.NaN, point.Y, point.Z));
    }

    [PgFact]
    public async Task A_scan_warp_does_not_reuse_a_destination_after_the_active_hull_changes()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        rig.Beyonce.AnomalyEntranceForSystem = (system, _, _, _) =>
        {
            session.Set("shipid", new PyLong(character.ShipId + 1));
            return Task.FromResult<AnomalyWarpTarget?>(new(null, new WarpCoordinates(system, 101, 202, 303)));
        };

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr("scan"), new PyStr("ABC-123")));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code is SimCommands.WarpTo or SimCommands.WarpToPoint);
    }

    [PgTheory]
    [InlineData("moonMiningPoint", 40_491_234L)]
    [InlineData("epinstance", 40_491_234L)]
    public async Task CmdWarpToStuff_resolves_current_system_site_subjects_and_arrival_accepts_a_following_order(string subject, long targetId)
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        var systemId = (int)session.GetInt("solarsystemid")!.Value;
        var calls = new List<string>();
        Task<WarpCoordinates?> Resolve(string kind, long requestedId, int requestedSystem)
        {
            Assert.Equal(systemId, requestedSystem);
            calls.Add(kind);
            return Task.FromResult<WarpCoordinates?>(requestedId switch
            {
                _ when requestedId == targetId => new WarpCoordinates(systemId, 101, 202, 303),
                _ when requestedId == targetId + 1 => new WarpCoordinates(systemId + 1, 404, 505, 606),
                _ => null,
            });
        }
        rig.Beyonce.MoonMiningPointForSystem = (requestedId, requestedSystem, _) => Resolve("moonMiningPoint", requestedId, requestedSystem);
        rig.Beyonce.EpicInstanceForSystem = (requestedId, requestedSystem, _) => Resolve("epinstance", requestedId, requestedSystem);
        var before = rig.Sim.Heard.Count;

        var missing = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr(subject), new PyLong(targetId + 2)));
        Assert.Equal("CustomNotify", missing.Error.UserErrorMessage);
        var crossSystem = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr(subject), new PyLong(targetId + 1)));
        Assert.Equal("CustomNotify", crossSystem.Error.UserErrorMessage);
        Assert.Equal(before, rig.Sim.Heard.Count);

        var accepted = await rig.BeyonceCallWithAsync(
            session, "CmdWarpToStuff", oid, [new PyStr(subject), new PyLong(targetId)],
            ("minRange", new PyInt(35_000)));
        Assert.Equal(PyNone.Instance, accepted);
        Assert.Equal(new[] { subject, subject, subject }, calls);
        Assert.Equal(
            Describe(new SimCommand((ulong)session.SessionId, SimCommands.WarpToPoint, [101, 202, 303, 35_000])),
            Describe(rig.Sim.Heard.Last()));
        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);
    }

[PgFact]
    public async Task Launch_warp_resolves_the_owned_current_system_point_and_refuses_stale_targets_without_moving()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        var systemId = (int)session.GetInt("solarsystemid")!.Value;
        var characterId = session.CharacterId!.Value;
        rig.Beyonce.LaunchTargetForCharacter = (owner, launchId, _, _) =>
            Task.FromResult<Eve.Services.Space.WarpCoordinates?>(owner != characterId ? null : launchId switch
            {
                7123 => new Eve.Services.Space.WarpCoordinates(systemId, 101, 202, 303),
                7124 => new Eve.Services.Space.WarpCoordinates(systemId + 1, 404, 505, 606),
                _ => null,
            });
        Events.Of(session);
        var before = rig.Sim.Heard.Count;

        var missing = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr("launch"), new PyLong(7999)));
        Assert.Equal("CustomNotify", missing.Error.UserErrorMessage);
        Assert.Equal(before, rig.Sim.Heard.Count);
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnInvulnCancelled");

        var crossSystem = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr("launch"), new PyLong(7124)));
        Assert.Equal("CustomNotify", crossSystem.Error.UserErrorMessage);
        Assert.Equal(before, rig.Sim.Heard.Count);

        var accepted = await rig.BeyonceCallWithAsync(
            session, "CmdWarpToStuff", oid, [new PyStr("launch"), new PyLong(7123)],
            ("minRange", new PyInt(35_000)));
        Assert.Equal(PyNone.Instance, accepted);
        Assert.Equal(
            Describe(new SimCommand((ulong)session.SessionId, SimCommands.WarpToPoint, [101, 202, 303, 35_000])),
            Describe(rig.Sim.Heard.Last()));
        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);
        Assert.Single(Events.Of(session), e => e.Name == "OnInvulnCancelled");
    }

    [PgFact]
    public async Task Fleet_warp_scopes_to_commander_role_skips_opt_outs_and_keeps_solo_warp_single()
    {
        await using var rig = await Rig.CreateAsync();
        var leader = await rig.NewCharacterAsync("Warp Fleet Leader", 101);
        var wingCommander = await rig.NewCharacterAsync("Warp Fleet Wing", 102);
        var squadCommander = await rig.NewCharacterAsync("Warp Fleet Squad", 103);
        var squadMember = await rig.NewCharacterAsync("Warp Fleet Member", 104);
        var optOutMember = await rig.NewCharacterAsync("Warp Opt Out", 105);
        var otherWingMember = await rig.NewCharacterAsync("Warp OtherWing", 106);
        var dockedMember = await rig.NewCharacterAsync("Warp Fleet Docked", 107);

        var leaderSession = await rig.SessionAsync(leader, 101);
        var wingSession = await rig.SessionAsync(wingCommander, 102);
        var squadSession = await rig.SessionAsync(squadCommander, 103);
        var memberSession = await rig.SessionAsync(squadMember, 104);
        var optOutSession = await rig.SessionAsync(optOutMember, 105);
        var otherWingSession = await rig.SessionAsync(otherWingMember, 106);
        var dockedSession = await rig.SessionAsync(dockedMember, 107);
        await InSpaceAsync(rig, leaderSession);
        await InSpaceAsync(rig, wingSession);
        await InSpaceAsync(rig, squadSession);
        await InSpaceAsync(rig, memberSession);
        await InSpaceAsync(rig, optOutSession);
        await InSpaceAsync(rig, otherWingSession);

        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leader.CharacterId);
        try
        {
            var wingOne = await store.CreateWingAsync(fleetId, leader.CharacterId);
            var wingTwo = await store.CreateWingAsync(fleetId, leader.CharacterId);
            var squadOne = await store.CreateSquadAsync(fleetId, leader.CharacterId, wingOne);
            var squadTwo = await store.CreateSquadAsync(fleetId, leader.CharacterId, wingOne);
            var squadThree = await store.CreateSquadAsync(fleetId, leader.CharacterId, wingTwo);

            async Task Join(Eve.Characters.Created character, long wingId, long squadId, int role)
            {
                Assert.True(await store.InviteAsync(fleetId, leader.CharacterId, character.CharacterId,
                    wingId, squadId, role));
                Assert.NotNull(await store.JoinAsync(fleetId, character.CharacterId));
            }

            await Join(wingCommander, wingOne, Eve.Services.Space.FleetStore.NoUnit,
                Eve.Services.Space.FleetStore.WingCommander);
            await Join(squadCommander, wingOne, squadOne, Eve.Services.Space.FleetStore.SquadCommander);
            await Join(squadMember, wingOne, squadOne, Eve.Services.Space.FleetStore.Member);
            await Join(optOutMember, wingOne, squadTwo, Eve.Services.Space.FleetStore.Member);
            await Join(otherWingMember, wingTwo, squadThree, Eve.Services.Space.FleetStore.Member);
            await Join(dockedMember, wingOne, squadOne, Eve.Services.Space.FleetStore.Member);
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
                Assert.Equal(new Dictionary<long, long> { [squadMember.CharacterId] = fleetId },
                    await store.FleetIdsAsync(connection, transaction, [squadMember.CharacterId, long.MaxValue], CancellationToken.None));
            Assert.NotNull(await store.SetMemberOptionsAsync(fleetId, optOutMember.CharacterId, acceptsFleetWarp: false));
            Assert.False((await store.SnapshotAsync(fleetId))!.Members
                .Single(member => member.CharacterId == optOutMember.CharacterId).AcceptsFleetWarp);

            var bounds = new Dictionary<long, string>
            {
                [leader.CharacterId] = await rig.BindBeyonceAsync(leaderSession),
                [wingCommander.CharacterId] = await rig.BindBeyonceAsync(wingSession),
                [squadCommander.CharacterId] = await rig.BindBeyonceAsync(squadSession),
                [squadMember.CharacterId] = await rig.BindBeyonceAsync(memberSession),
                [optOutMember.CharacterId] = await rig.BindBeyonceAsync(optOutSession),
                [otherWingMember.CharacterId] = await rig.BindBeyonceAsync(otherWingSession)
            };

            async Task<PyValue> Warp(ClientSession caller, PyValue target, bool? fleet, string targetType = "item") =>
                fleet is { } enabled
                    ? await rig.BeyonceCallWithAsync(caller, "CmdWarpToStuff", bounds[caller.CharacterId!.Value],
                        [new PyStr(targetType), target], ("fleet", enabled ? PyBool.True : PyBool.False))
                    : await rig.BeyonceCallAsync(caller, "CmdWarpToStuff", bounds[caller.CharacterId!.Value],
                        new PyStr(targetType), target);

            SimCommand[] WarpCommandsSince(int index) =>
                rig.Sim.Heard.Skip(index).OfType<SimCommand>()
                    .Where(command => command.Code is SimCommands.WarpTo or SimCommands.WarpToPoint).ToArray();
            void AssertWarpSessions(int index, params ClientSession[] expected)
            {
                Assert.Equal(expected.Select(session => (ulong)session.SessionId).OrderBy(id => id),
                    WarpCommandsSince(index).Select(command => command.SessionId).OrderBy(id => id));
            }

            Assert.NotNull(await store.SetMemberOptionsAsync(fleetId, optOutMember.CharacterId, acceptsFleetRegroups: false));
            var commanderShip = rig.Space.ShipIdOf(wingSession)!.Value;
            rig.Sim.VisibleShipIds =
            [
                rig.Space.ShipIdOf(memberSession)!.Value,
                rig.Space.ShipIdOf(optOutSession)!.Value, rig.Space.ShipIdOf(otherWingSession)!.Value
            ];
            var beforeRegroup = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await rig.BeyonceCallAsync(memberSession, "CmdFleetRegroup", bounds[squadMember.CharacterId]));
            Assert.Equal(PyNone.Instance, await rig.BeyonceCallAsync(wingSession, "CmdFleetRegroup", bounds[wingCommander.CharacterId]));
            Assert.Single(rig.Sim.Heard.Skip(beforeRegroup).OfType<SimGetVisibleShips>(), request => request.SameGrid);
            var regroupCommands = rig.Sim.Heard.Skip(beforeRegroup).OfType<SimCommand>()
                .Where(command => command.Code is SimCommands.FollowBall or SimCommands.SetSpeedFraction).ToArray();
            Assert.Collection(regroupCommands,
                command => Assert.Equal(Describe(new SimCommand((ulong)memberSession.SessionId, SimCommands.FollowBall, [commanderShip, 50])), Describe(command)),
                command => Assert.Equal(Describe(new SimCommand((ulong)memberSession.SessionId, SimCommands.SetSpeedFraction, [1])), Describe(command)));

            var beforeSolo = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await Warp(leaderSession, new PyLong(90_001), null));
            AssertWarpSessions(beforeSolo, leaderSession);

            var beforeFleet = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await Warp(leaderSession, new PyLong(90_002), true));
            AssertWarpSessions(beforeFleet, leaderSession, wingSession, squadSession, memberSession, otherWingSession);
            var fleetWarpMessage = Assert.Single(Events.Of(memberSession), item => item.Name == "OnRemoteMessage");
            Assert.Equal("FleetWarp", JsSemantics.StringValue(fleetWarpMessage.Args[0]));
            Assert.Contains(Assert.IsType<PyDict>(fleetWarpMessage.Args[1]).Entries,
                entry => JsSemantics.StringValue(entry.Key) == "celestialID" && entry.Value == new PyLong(90_002));

            var leaderArgument = Assert.Single(Assert.IsType<PyDict>(fleetWarpMessage.Args[1]).Entries,
                entry => JsSemantics.StringValue(entry.Key) == "leader").Value;
            Assert.Equal(new PyValue[] { new PyInt(2), new PyLong(leader.CharacterId) }, Assert.IsType<PyTuple>(leaderArgument).Items);

            await FinishWarps(wingSession, squadSession, memberSession, otherWingSession);
            var beforeWing = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await Warp(wingSession, new PyLong(90_003), true));
            AssertWarpSessions(beforeWing, wingSession, squadSession, memberSession);

            await FinishWarps(squadSession, memberSession);
            var beforeSquad = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await Warp(squadSession, new PyLong(90_004), true));
            AssertWarpSessions(beforeSquad, squadSession, memberSession);

            await FinishWarps(wingSession, squadSession);
            Assert.NotNull(await store.SetMemberOptionsAsync(fleetId, optOutMember.CharacterId, acceptsFleetWarp: true));
            rig.Sim.WarpReplyForSession = id => id == (ulong)squadSession.SessionId
                ? new CommandReply(false, 0, "WARP_BLOCKED_BY_CLOAK")
                : id == (ulong)optOutSession.SessionId ? new CommandReply(false, 0, "WARP_SCRAMBLED") : null;
            Events.Of(squadSession);
            Events.Of(optOutSession);
            var beforeMixedWing = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await Warp(wingSession, new PyLong(90_006), true));
            AssertWarpSessions(beforeMixedWing, wingSession, squadSession, optOutSession);
            Assert.True(rig.Space.IsWarping(memberSession));
            Assert.False(rig.Space.IsWarping(squadSession));
            Assert.False(rig.Space.IsWarping(optOutSession));
            Assert.DoesNotContain(Events.Of(squadSession), item =>
                item.Name == "OnRemoteMessage" && JsSemantics.StringValue(item.Args[0]) == "FleetWarp");
            Assert.DoesNotContain(Events.Of(optOutSession), item =>
                item.Name == "OnRemoteMessage" && JsSemantics.StringValue(item.Args[0]) == "FleetWarp");
            rig.Sim.WarpReplyForSession = null;
            Assert.NotNull(await store.SetMemberOptionsAsync(fleetId, optOutMember.CharacterId, acceptsFleetWarp: false));
            await FinishWarps(wingSession);

            var beforeMixedSquad = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await Warp(squadSession, new PyLong(90_007), true));
            AssertWarpSessions(beforeMixedSquad, squadSession);
            await FinishWarps(squadSession);

            const long moonId = 40_491_234;
            const int pointWarpRange = 35_000;
            var fleetWarpSystem = (int)leaderSession.GetInt("solarsystemid2")!.Value;
            rig.Beyonce.MoonMiningPointForSystem = (requestedMoonId, requestedSystemId, _) =>
                Task.FromResult<WarpCoordinates?>(requestedMoonId == moonId && requestedSystemId == fleetWarpSystem
                    ? new WarpCoordinates(fleetWarpSystem, 101, 202, 303)
                    : null);
            await FinishWarps(memberSession);
            var beforeMission = rig.Sim.Heard.Count;
            await rig.Beyonce.WarpFleetToLocationAsync(squadSession, fleetWarpSystem, 0,
                new WarpCoordinates(fleetWarpSystem, 301, 202, 103), pointWarpRange, PyNone.Instance, CancellationToken.None);
            var missionCommands = rig.Sim.Heard.Skip(beforeMission).OfType<SimCommand>()
                .Where(command => command.Code == SimCommands.WarpToPoint).ToArray();
            Assert.Equal(new[] { squadSession, memberSession }.Select(session => (ulong)session.SessionId).Order(),
                missionCommands.Select(command => command.SessionId).Order());
            Assert.Equal(new double[] { 301, 202, 103, pointWarpRange },
                Assert.Single(missionCommands, command => command.SessionId == (ulong)squadSession.SessionId).Args);
            Assert.Equal(new double[] { 0 },
                Assert.Single(missionCommands, command => command.SessionId == (ulong)memberSession.SessionId).Args.Skip(3));

            await FinishWarps(wingSession, squadSession, memberSession);
            var beforeMoonPointFleet = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await rig.BeyonceCallWithAsync(
                leaderSession, "CmdWarpToStuff", bounds[leader.CharacterId],
                [new PyStr("moonMiningPoint"), new PyLong(moonId)],
                ("minRange", new PyInt(pointWarpRange)), ("fleet", PyBool.True)));
            var moonPointFleetCommands = rig.Sim.Heard.Skip(beforeMoonPointFleet).OfType<SimCommand>()
                .Where(command => command.Code == SimCommands.WarpToPoint).ToArray();
            Assert.Equal(new[] { leaderSession, wingSession, squadSession, memberSession, otherWingSession }
                .Select(session => (ulong)session.SessionId).OrderBy(id => id),
                moonPointFleetCommands.Select(command => command.SessionId).OrderBy(id => id));
            Assert.Equal(new double[] { 101, 202, 303, pointWarpRange },
                Assert.Single(moonPointFleetCommands, command => command.SessionId == (ulong)leaderSession.SessionId).Args);
            Assert.All(moonPointFleetCommands.Where(command => command.SessionId != (ulong)leaderSession.SessionId),
                command => Assert.Equal(new double[] { 0 }, command.Args.Skip(3)));

            const string signature = "SIG-147";
            double[] scanPoint = [1e9, 2e9, 3e9];
            rig.Space.WarpAuthority.Record(squadSession, fleetWarpSystem,
                [new Scanning.ScanResultRow(101, 3, 502, 19_728, 0, 101, 1, scanPoint, 0, true, Code: signature)]);
            await FinishWarps(memberSession);
            var beforeScan = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await Warp(squadSession, new PyStr(signature), true, "scan"));
            var scanWarps = rig.Sim.Heard.Skip(beforeScan).OfType<SimCommand>()
                .Where(command => command.Code == SimCommands.WarpToPoint).ToArray();
            Assert.Equal(new[] { squadSession, memberSession }.Select(session => (ulong)session.SessionId).Order(),
                scanWarps.Select(command => command.SessionId).Order());
            Assert.Equal(new double[] { 1e9, 2e9, 3e9, 0 },
                Assert.Single(scanWarps, command => command.SessionId == (ulong)squadSession.SessionId).Args);
            Assert.Equal(new double[] { 0 },
                Assert.Single(scanWarps, command => command.SessionId == (ulong)memberSession.SessionId).Args.Skip(3));

            Events.Of(memberSession);
            var savedWarpAnswer = rig.Sim.WarpAnswer;
            rig.Sim.WarpAnswer = new CommandReply(false, 0, "IN_WARP");
            Assert.Equal(PyNone.Instance, await Warp(squadSession, new PyLong(90_004), true));
            Assert.DoesNotContain(Events.Of(memberSession), item =>
                item.Name == "OnRemoteMessage" && JsSemantics.StringValue(item.Args[0]) == "FleetWarp");
            rig.Sim.WarpAnswer = savedWarpAnswer;

            leaderSession.Set("fleetid", new PyLong(fleetId));
            memberSession.Set("fleetid", new PyLong(fleetId));
            const long tagged = 90004, nextTagged = 90005;
            await rig.BeyonceCallAsync(leaderSession, "CmdFleetTagTarget", bounds[leader.CharacterId], new PyLong(tagged), new PyStr("1"));
            await rig.BeyonceCallAsync(memberSession, "CmdFleetTagTarget", bounds[squadMember.CharacterId], new PyLong(tagged), PyNone.Instance);
            await rig.BeyonceCallAsync(leaderSession, "CmdFleetTagTarget", bounds[leader.CharacterId], new PyLong(nextTagged), new PyStr("1"));
            var tagChanges = Events.Of(memberSession).Where(item => item.Name == "OnFleetStateChange").ToArray();
            Assert.Equal(2, tagChanges.Length);
            PyDict Tags(PyValue value) => Assert.IsType<PyDict>(
                Assert.Single(Assert.IsType<PyDict>(Assert.IsType<PyObject>(value).Args).Entries).Value);
            Assert.Equal(new PyLong(tagged), Assert.Single(Tags(tagChanges[0].Args[0]).Entries).Key);
            store.PublishTargetTags(fleetId, state => Assert.Equal(
                new PyLong(nextTagged), Assert.Single(Tags(state).Entries).Key));
            await rig.BeyonceCallAsync(leaderSession, "CmdFleetTagTarget", bounds[leader.CharacterId], new PyLong(nextTagged), PyNone.Instance);
            Assert.Empty(Tags(Assert.Single(Events.Of(memberSession), item => item.Name == "OnFleetStateChange").Args[0]).Entries);

            var otherWingFrom = (int)otherWingSession.GetInt("solarsystemid2")!.Value;
            rig.Sim.Say(new SimJumped((ulong)otherWingSession.SessionId, otherWingFrom, Gate, NextSystem, NextGate));
            await Rig.UntilAsync(() => otherWingSession.GetInt("solarsystemid") == NextSystem);
            await FinishWarps(wingSession, squadSession, memberSession);
            var beforeOtherSystem = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await Warp(leaderSession, new PyLong(90_005), true));
            AssertWarpSessions(beforeOtherSystem, leaderSession, wingSession, squadSession, memberSession);

            var beforeMemberRefusal = rig.Sim.Heard.Count;
            await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(
                () => Warp(memberSession, new PyLong(90_005), true));
            Assert.Empty(WarpCommandsSince(beforeMemberRefusal));

            var beforeDockedTarget = rig.Sim.Heard.Count;
            await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() =>
                Warp(leaderSession, new PyLong(dockedMember.CharacterId), true, "char"));
            Assert.Empty(WarpCommandsSince(beforeDockedTarget));

            async Task FinishWarps(params ClientSession[] completed)
            {
                foreach (var pilot in completed)
                    rig.Sim.Say(new SimWarpExited((ulong)pilot.SessionId));
                foreach (var pilot in completed)
                    await Rig.UntilAsync(() => !rig.Space.IsWarping(pilot));
            }
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

    [PgFact]
    public async Task Fleet_warp_to_character_resolves_ship_and_preserves_issuer_refusal()
    {
        await using var rig = await Rig.CreateAsync();
        var leader = await rig.NewCharacterAsync("Warp Character Leader", 201);
        var member = await rig.NewCharacterAsync("Warp Character Member", 202);
        var leaderSession = await rig.SessionAsync(leader, 201);
        var memberSession = await rig.SessionAsync(member, 202);
        await InSpaceAsync(rig, leaderSession);
        await InSpaceAsync(rig, memberSession);

        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leader.CharacterId);
        try
        {
            Assert.True(await store.InviteAsync(fleetId, leader.CharacterId, member.CharacterId,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit,
                Eve.Services.Space.FleetStore.Member));
            Assert.NotNull(await store.JoinAsync(fleetId, member.CharacterId));
            var leaderBound = await rig.BindBeyonceAsync(leaderSession);

            async Task<PyValue> WarpCharacter(bool fleet) =>
                await rig.BeyonceCallWithAsync(leaderSession, "CmdWarpToStuff", leaderBound,
                    [new PyStr("char"), new PyLong(member.CharacterId)],
                    ("fleet", fleet ? PyBool.True : PyBool.False));
            SimCommand[] WarpCommandsSince(int index) =>
                rig.Sim.Heard.Skip(index).OfType<SimCommand>()
                    .Where(command => command.Code is SimCommands.WarpTo or SimCommands.WarpToPoint).ToArray();

            var soloStart = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await WarpCharacter(false));
            var solo = Assert.Single(WarpCommandsSince(soloStart));
            Assert.Equal((ulong)leaderSession.SessionId, solo.SessionId);
            Assert.Equal((double)member.ShipId, solo.Args[0]);
            await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, leaderSession, leaderBound);

            var fleetStart = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await WarpCharacter(true));
            var fleetCommands = WarpCommandsSince(fleetStart);
            Assert.Collection(fleetCommands,
                leaderWarp =>
                {
                    Assert.Equal(SimCommands.WarpTo, leaderWarp.Code);
                    Assert.Equal((double)member.ShipId, leaderWarp.Args[0]);
                },
                followerWarp =>
                {
                    Assert.Equal(SimCommands.WarpToPoint, followerWarp.Code);
                    Assert.Equal(new double[] { 0 }, followerWarp.Args.Skip(3));
                });

            rig.Sim.WarpAnswer = new CommandReply(false, 0, "WARP_SCRAMBLED");
            var refusalStart = rig.Sim.Heard.Count;
            var refusal = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() => WarpCharacter(true));
            Assert.Equal("CustomNotify", refusal.Error.UserErrorMessage);
            var notify = (PyDict)((PyTuple)((PyTuple)((PyObjectEx)refusal.Error.Payload).Header).Items[1]).Items[1];
            Assert.Equal("You cannot warp because you are warp scrambled.",
                JsSemantics.StringValue(notify.Entries.Single().Value));
            Assert.Single(WarpCommandsSince(refusalStart));

            var memberFrom = (int)memberSession.GetInt("solarsystemid2")!.Value;
            rig.Sim.Say(new SimJumped((ulong)memberSession.SessionId, memberFrom, Gate, NextSystem, NextGate));
            await Rig.UntilAsync(() => memberSession.GetInt("solarsystemid") == NextSystem);
            var beforeCrossSystemTarget = rig.Sim.Heard.Count;
            await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() => WarpCharacter(false));
            Assert.Empty(WarpCommandsSince(beforeCrossSystemTarget));
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

    [PgFact]
    public async Task A_bookmark_warp_uses_the_bookmark_id_and_requested_range()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        var before = rig.Sim.Heard.Count;

        const long bookmarkId = 50_123_456;
        const long range = 20_000;
        const double x = 1_250_000;
        const double y = -4_500_000;
        const double z = 7_750_000;
        var systemId = (int)session.GetInt("solarsystemid")!.Value;
        rig.Beyonce.BookmarkTargetForCharacter = (characterId, requestedId, _) =>
            Task.FromResult<BookmarkWarpTarget?>(requestedId == bookmarkId
                ? new BookmarkWarpTarget(systemId, null, x, y, z)
                : null);

        var answer = await rig.BeyonceCallWithAsync(
            session,
            "CmdWarpToStuff",
            oid,
            [new PyStr("bookmark"), new PyLong(bookmarkId)],
            ("minRange", new PyLong(range)));

        Assert.Equal(PyNone.Instance, answer);
        Assert.Equal(
            [Describe(new SimCommand((ulong)session.SessionId, SimCommands.WarpToPoint, [x, y, z, range]))],
            rig.Sim.Heard.Skip(before).Select(Describe));
        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);
    }

    [PgFact]
    public async Task A_bookmark_to_an_item_uses_the_entity_warp_path_and_reaches_arrival()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        var before = rig.Sim.Heard.Count;
        const long bookmarkId = 50_123_457;
        const long range = 20_000;
        var systemId = (int)session.GetInt("solarsystemid")!.Value;
        rig.Beyonce.BookmarkTargetForCharacter = (_, requestedId, _) =>
            Task.FromResult<BookmarkWarpTarget?>(requestedId == bookmarkId
                ? new BookmarkWarpTarget(systemId, Gate, null, null, null)
                : null);

        var answer = await rig.BeyonceCallWithAsync(
            session,
            "CmdWarpToStuff",
            oid,
            [new PyStr("bookmark"), new PyLong(bookmarkId)],
            ("minRange", new PyLong(range)));

        Assert.Equal(PyNone.Instance, answer);
        Assert.Equal(
            [Describe(new SimCommand((ulong)session.SessionId, SimCommands.WarpTo, [Gate, range]))],
            rig.Sim.Heard.Skip(before).Select(Describe));
        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);
    }

    [PgFact]
    public async Task A_coordinate_warp_uses_the_supplied_position_and_range()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        var before = rig.Sim.Heard.Count;

        const double x = 21_500_000;
        const double y = -3_250_000;
        const double z = 800_000;
        const double range = 5_000;
        var target = new PyDict([
            new(new PyStr("x"), new PyReal(x)),
            new(new PyStr("y"), new PyReal(y)),
            new(new PyStr("z"), new PyReal(z)),
        ]);

        var answer = await rig.BeyonceCallWithAsync(
            session,
            "CmdWarpToStuff",
            oid,
            [new PyStr("position"), target],
            ("minRange", new PyReal(range)));

        Assert.Equal(PyNone.Instance, answer);
        Assert.Equal(
            [Describe(new SimCommand((ulong)session.SessionId, SimCommands.WarpToPoint, [x, y, z, range]))],
            rig.Sim.Heard.Skip(before).Select(Describe));
        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);
    }

    [PgFact]
    public async Task A_coordinates_subject_uses_the_client_subject_name_and_reaches_arrival()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        var before = rig.Sim.Heard.Count;

        const double x = 21_500_000;
        const double y = -3_250_000;
        const double z = 800_000;
        const double range = 5_000;
        var target = new PyDict([
            new(new PyStr("x"), new PyReal(x)),
            new(new PyStr("y"), new PyReal(y)),
            new(new PyStr("z"), new PyReal(z)),
        ]);

        var answer = await rig.BeyonceCallWithAsync(
            session,
            "CmdWarpToStuff",
            oid,
            [new PyStr("coords"), target],
            ("minRange", new PyReal(range)));

        Assert.Equal(PyNone.Instance, answer);
        Assert.Equal(
            [Describe(new SimCommand((ulong)session.SessionId, SimCommands.WarpToPoint, [x, y, z, range]))],
            rig.Sim.Heard.Skip(before).Select(Describe));
        await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, session, oid);
    }

    [PgFact]
    public async Task Active_criminal_timer_blocks_warp_and_gate_jump_in_high_security_space()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var systemId = (int)session.GetInt("solarsystemid")!.Value;
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(new Eve.Crimewatch.CombatState(
            0, 0, 0, Rig.ClockMs + 60_000, Eve.Crimewatch.Flag.Criminal, 0, systemId));
        var oid = await rig.BindBeyonceAsync(session);
        var before = rig.Sim.Heard.Count;

        await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr("item"), new PyLong(40491233)));
        await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Space.JumpAsync(session, Gate, NextGate, character.ShipId, oid, CancellationToken.None));

        Assert.Equal(before, rig.Sim.Heard.Count);
    }

    [PgFact]
    public async Task Docking_is_refused_during_session_change_timer()
    {
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
            duration == TimeSpan.FromSeconds(10)
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token)
                : Task.CompletedTask);
        var (rig, _, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var before = rig.Sim.Heard.Count;

        await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Space.DockAsync(session, Rig.Station, CancellationToken.None));

        Assert.Equal(before, rig.Sim.Heard.Count);
    }

    [PgFact]
    public async Task Gate_jump_is_refused_during_session_change_timer()
    {
        using var timers = new Eve.Scheduler.LocalTimers(delay: (duration, token) =>
            duration == TimeSpan.FromSeconds(10)
                ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task.WaitAsync(token)
                : Task.CompletedTask);
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var before = rig.Sim.Heard.Count;

        await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Space.JumpAsync(session, Gate, NextGate, character.ShipId, null, CancellationToken.None));

        Assert.Equal(before, rig.Sim.Heard.Count);
    }

    [PgFact]
    public async Task Concord_response_uses_concord_hulls_and_enforces_ship_loss_after_timer()
    {
        var waits = new List<(TimeSpan After, TaskCompletionSource Done)>();
        using var timers = new Eve.Scheduler.LocalTimers(delay: (after, token) =>
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (waits) waits.Add((after, done));
            return done.Task.WaitAsync(token);
        });
        var authority = Eve.Npc.NpcAuthority.Load();
        var cruiserLookup = authority.ResolveProfile("concord_police_cruiser");
        var battleshipLookup = authority.ResolveProfile("concord_police_battleship");
        Assert.True(cruiserLookup.Found);
        Assert.True(battleshipLookup.Found);
        Assert.Equal("concord", cruiserLookup.Match!.Row.EntityType);
        Assert.Equal("concord", battleshipLookup.Match!.Row.EntityType);
        var rig = await Rig.CreateAsync(localTimers: timers, npcAuthority: authority);
        await using var _ = rig;
        Assert.Same(authority, rig.Space.Npcs!.Authority);
        Assert.True(rig.Space.Npcs.Select("concord_police_cruiser").Selection is not null);
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        await InSpaceAsync(rig, session);
        var victim = await rig.NewCharacterAsync("Sentry Test Victim", account: 2);
        var victimSession = await rig.SessionAsync(victim, id: 2);
        await InSpaceAsync(rig, victimSession);
        var losses = new List<ShipLoss>();
        rig.Space.ShipLost += losses.Add;
        var systemId = session.GetInt("solarsystemid")!.Value;
        rig.Sim.PositionAnswers[character.ShipId] = [0, 0, 0];

        Assert.True(
              await rig.Space.RespondToCriminalAsync(character.CharacterId, systemId, character.ShipId + 1),
            string.Join(Environment.NewLine, rig.Log));

        var responders = rig.Sim.Heard.OfType<SimSpawn>().ToArray();
        Assert.Equal(2, responders.Length);
        Assert.All(responders, spawn => Assert.Equal(1904, spawn.Ship.TypeId));
        Assert.All(responders, spawn =>
        {
            Assert.Equal(1000125, spawn.Ship.OwnerId);
            Assert.Equal(500006, spawn.Ship.WarFactionId);
            Assert.Equal(0, spawn.Identity.HostileResponseThreshold);
            Assert.True(spawn.Identity.AggressionRange >= 50_000);
            Assert.Equal("concord response", spawn.Behavior);
            Assert.Equal(character.ShipId, spawn.AnchorShipId);
        });

        rig.Sim.Say(new SimDestroyed(
            (ulong)victimSession.SessionId,
            victim.ShipId,
            0,
            [0, 0, 0],
            [1, 0, 0],
            47,
            responders[0].Ship.ShipId,
            null));
        await Rig.UntilAsync(() => losses.Count == 1);
        Assert.Equal(ShipLossCause.Concord, Assert.Single(losses).Cause);

        (TimeSpan After, TaskCompletionSource Done) punishment;
        lock (waits)
        {
            punishment = Assert.Single(waits, wait => wait.After == TimeSpan.FromSeconds(15));
        }
        punishment.Done.TrySetResult();
        await Rig.UntilAsync(() =>
            rig.Sim.Heard.OfType<SimSpawn>().Any(spawn => spawn.Ship.TypeId == 1912)
            && rig.Sim.Heard.OfType<SimDestroy>().Any(destroy => destroy.ShipId == character.ShipId));
        Assert.Equal(3, rig.Sim.Heard.OfType<SimSpawn>().Count());
        Assert.Single(rig.Sim.Heard.OfType<SimSpawn>(), spawn => spawn.Ship.TypeId == 1912);
        ShipLoss? queued = null;
        rig.Space.QueueInsuranceSettlementAsync = (_, _, loss, _) =>
        {
            queued = loss;
            return Task.CompletedTask;
        };
        rig.Sim.Say(new SimDestroyed((ulong)session.SessionId, character.ShipId, 0, [0, 0, 0], [1, 0, 0], 47, 0, null));
        await rig.Space.QuiesceAsync();
        var enforced = Assert.Single(losses, loss => loss.ShipId == character.ShipId);
        Assert.Equal(ShipLossCause.Concord, enforced.Cause);
        Assert.Same(enforced, queued);
    }

    [PgFact]
    public async Task A_player_final_blow_during_a_concord_response_keeps_the_player_loss_cause_for_insurance()
    {
        using var timers = new Eve.Scheduler.LocalTimers(delay: (_, token) =>
            Task.Delay(Timeout.InfiniteTimeSpan, token));
        var rig = await Rig.CreateAsync(localTimers: timers, npcAuthority: Eve.Npc.NpcAuthority.Load());
        await using var _ = rig;
        var offender = await rig.NewCharacterAsync();
        var offenderSession = await rig.SessionAsync(offender);
        await InSpaceAsync(rig, offenderSession);
        var attacker = await rig.NewCharacterAsync(nameof(FakeSim), account: 2);
        var attackerSession = await rig.SessionAsync(attacker, id: 2);
        await InSpaceAsync(rig, attackerSession);
        var systemId = offenderSession.GetInt("solarsystemid")!.Value;
        rig.Sim.PositionAnswers[offender.ShipId] = [0, 0, 0];
        ShipLoss? settlement = null;
        rig.Space.QueueInsuranceSettlementAsync = (_, _, loss, _) =>
        {
            settlement = loss;
            return Task.CompletedTask;
        };

        Assert.True(await rig.Space.RespondToCriminalAsync(offender.CharacterId, systemId, offender.ShipId));
        Assert.Equal(2, rig.Sim.Heard.OfType<SimSpawn>().Count());
        rig.Sim.Say(new SimDestroyed((ulong)offenderSession.SessionId, offender.ShipId, 0,
            [0, 0, 0], [1, 0, 0], 47, attacker.ShipId));
        await rig.Space.QuiesceAsync();

        Assert.NotNull(settlement);
        Assert.Equal(ShipLossCause.Player, settlement.Cause);
        Assert.Equal(attacker.CharacterId, settlement.KillerCharacterId);
    }

    [PgFact]
    public async Task Concord_punishment_retries_after_a_temporary_spawn_refusal()
    {
        var waits = new List<(TimeSpan After, TaskCompletionSource Done)>();
        using var timers = new Eve.Scheduler.LocalTimers(delay: (after, token) =>
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (waits) waits.Add((after, done));
            return done.Task.WaitAsync(token);
        });
        var authority = Eve.Npc.NpcAuthority.Load();
        var rig = await Rig.CreateAsync(localTimers: timers, npcAuthority: authority);
        await using var _ = rig;
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        await InSpaceAsync(rig, session);
        var witness = await rig.NewCharacterAsync("CONCORD Retry Witness", account: 2);
        var witnessSession = await rig.SessionAsync(witness, id: 2);
        await InSpaceAsync(rig, witnessSession);
        var systemId = session.GetInt("solarsystemid")!.Value;
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
            new Eve.Crimewatch.CombatState(0, 0, 0, long.MaxValue, Eve.Crimewatch.Flag.Criminal, 0, systemId));
        rig.Sim.PositionAnswers[character.ShipId] = [0, 0, 0];

        Assert.True(await rig.Space.RespondToCriminalAsync(character.CharacterId, systemId, character.ShipId));
        rig.Sim.SpawnAnswer = new SimSpawnReply(0, null, "TEMPORARY_REFUSAL");
        (TimeSpan After, TaskCompletionSource Done) punishment;
        lock (waits)
        {
            punishment = Assert.Single(waits, wait => wait.After == TimeSpan.FromSeconds(15));
        }
        punishment.Done.TrySetResult();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimSpawn>().Count() == 3);

        (TimeSpan After, TaskCompletionSource Done) retry;
        await Rig.UntilAsync(() =>
        {
            lock (waits)
                return waits.Any(wait => wait.After == TimeSpan.FromSeconds(1));
        });
        lock (waits)
        {
            retry = Assert.Single(waits, wait => wait.After == TimeSpan.FromSeconds(1));
        }
        rig.Sim.SpawnAnswer = null;
        rig.Now += 1_000;
        retry.Done.TrySetResult();
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDestroy>().Any(destroy => destroy.ShipId == character.ShipId));
        Assert.Equal(2, rig.Sim.Heard.OfType<SimSpawn>().Count(spawn => spawn.Ship.TypeId == 1912));
    }

    [PgFact]
    public async Task A_ship_that_is_in_warp_is_told_so_when_it_is_asked_to_warp_or_to_stop_and_is_not_otherwise_answered()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session);

        rig.Sim.WarpAnswer = new CommandReply(false, 0, "IN_WARP");
        Assert.Equal(PyNone.Instance, await rig.BeyonceCallAsync(session, "CmdWarpToStuff", oid, new PyStr("item"), new PyInt(40491233)));
        var told = Assert.Single(Events.Of(session));
        Assert.Equal(("OnRemoteMessage", "clientID"), (told.Name, told.IdType));
        Assert.Equal("ShipInWarp", JsSemantics.StringValue(told.Args[0]));
        Assert.Equal(PyNone.Instance, told.Args[1]);

        // a stop in warp is refused by the simulation and the client is told the same
        await rig.BeyonceCallAsync(session, "CmdStop", oid);
        rig.Sim.Say(new SimRefused((ulong)session.SessionId, SimCommands.Stop, "IN_WARP"));
        Assert.Equal(["OnRemoteMessage"], Events.Of(session).Select(e => e.Name));
        // other orders that are refused in warp say nothing
        rig.Sim.Say(new SimRefused((ulong)session.SessionId, SimCommands.GotoDirection, "IN_WARP"));
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task When_the_time_is_up_and_the_pilot_has_not_flown_the_client_is_told_the_protection_ended_once()
    {
        var (rig, _, session) = await DockedAsync(TimeSpan.FromMilliseconds(150));
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        Events.Of(session);

        await Rig.UntilAsync(() => Events.Of(session, clear: false).Any(e => e.Name == "OnInvulnCancelled"));
        var events = Events.Of(session);
        var told = events.Single(e => e.Name == "OnInvulnCancelled");
        Assert.Equal(("OnInvulnCancelled", "shipid"), (told.Name, told.IdType));
        Assert.Equal(session.GetInt("shipid"), Id(told.Args[0]));

        // a movement after that has nothing left to end
        var oid = await rig.BindBeyonceAsync(session);
        await rig.BeyonceCallAsync(session, "CmdStop", oid);
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.Stop, 134351527136350000));
        await Task.Delay(300);
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnInvulnCancelled");
    }

    [PgFact]
    public async Task Space_sessions_leave_a_shared_local_timer_owned_by_the_foundations()
    {
        using var shared = new Eve.Scheduler.LocalTimers(delay: (_, token) =>
            Task.Delay(Timeout.InfiniteTimeSpan, token));
        var (rig, _, session) = await DockedAsync(Timeout.InfiniteTimeSpan, shared);
        try
        {
            await InSpaceAsync(rig, session);
            Assert.True(shared.Count > 0);
        }
        finally
        {
            await rig.DisposeAsync();
        }

        Assert.True(shared.Count > 0);
    }

    [PgFact]
    public async Task A_pilot_who_flew_before_the_time_was_up_is_not_told_again_when_it_is()
    {
        var (rig, _, session) = await DockedAsync(TimeSpan.FromMilliseconds(400));
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session);

        await rig.BeyonceCallAsync(session, "CmdStop", oid);
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.Stop, 134351527136350000));
        Assert.Equal(["OnInvulnCancelled"], Events.Of(session).Select(e => e.Name));
        await Task.Delay(800);
        Assert.Empty(Events.Of(session));
    }

    private const long Gate = 50016630;
    private const long NextGate = 50016839;
    private const int NextSystem = 30100034;

    private static Task<PyValue> JumpAsync(Rig rig, ClientSession session, string oid, long ship, long gate = Gate, long destinationGate = NextGate) =>
        rig.BeyonceCallAsync(session, "CmdStargateJump", oid, new PyInt((int)gate), new PyInt((int)destinationGate), new PyLong(ship));

    private static void AssertJumpReturnsNone(PyValue value) => Assert.Equal(PyNone.Instance, value);

    [PgFact]
    public async Task A_jump_is_given_to_the_simulation_the_client_is_told_the_queue_and_returns_none()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session);
        var before = rig.Sim.Heard.Count;

        var result = await JumpAsync(rig, session, oid, character.ShipId);
        AssertJumpReturnsNone(result);
        Assert.Equal(
            [Describe(new SimCommand((ulong)session.SessionId, SimCommands.Jump, [Gate, NextGate]))],
            rig.Sim.Heard.Skip(before).OfType<SimCommand>().Select(Describe));

        var told = Events.Of(session);
        var queue = Assert.Single(told, e => e.Name == "OnJumpQueueUpdate");
        Assert.Equal("clientID", queue.IdType);
        Assert.Equal(NextSystem, Id(queue.Args[0]));
        Assert.Equal(1000, Id(queue.Args[1]));
        Assert.Equal([character.CharacterId], ((PyTuple)queue.Args[2]).Items.Select(Id));
        var stamps = ((PyDict)queue.Args[3]).Entries.Select(e => (Id(e.Key), Id(e.Value))).ToArray();
        Assert.Equal([(character.CharacterId, Py.FileTimeFromUnixMs(Rig.ClockMs))], stamps);
        Assert.Equal(180, Id(queue.Args[4]));
        Assert.True(rig.Space.IsInSpace(session), "the ship has not left yet");

        var pending = await Assert.ThrowsAsync<MachoWrappedException>(() => JumpAsync(rig, session, oid, character.ShipId));
        Assert.Equal("CustomInfo", pending.Error.UserErrorMessage);
        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.Jump);
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnJumpQueueUpdate");

        var from = (int)session.GetInt("solarsystemid2")!.Value;
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
        await rig.Space.QuiesceAsync();
        Assert.Equal(NextSystem, session.GetInt("solarsystemid2"));
        Events.Of(session);

        oid = await rig.BindBeyonceAsync(session);
        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, from, Gate);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        AssertJumpReturnsNone(await JumpAsync(rig, session, oid, character.ShipId, NextGate, Gate));
        var again = Assert.Single(Events.Of(session), e => e.Name == "OnJumpQueueUpdate");
        Assert.Equal(from, Id(again.Args[0]));
        Assert.Equal([character.CharacterId], ((PyTuple)again.Args[2]).Items.Select(Id));
        Assert.Equal(2, rig.Sim.Heard.OfType<SimCommand>().Count(command => command.Code == SimCommands.Jump));
    }

    [PgFact]
    public async Task A_gate_whose_client_list_leaves_out_the_pilot_ship_group_refuses_the_jump_before_the_simulation_hears_it()
    {
        // the pilot flies a frigate (group 25, the Cockroach); the gate's list names only group 1022 (the Zarzakh rule, subcapitals only)
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session);
        rig.Space.GateRules = new Eve.Services.Space.Gates.GateRules(
            new Dictionary<long, int> { [Gate] = 579 }, new Dictionary<int, IReadOnlySet<int>> { [579] = new HashSet<int> { 1022 } },
            new Dictionary<long, long>(), new Dictionary<long, int>(), new Dictionary<int, Eve.Universe.AlignmentToll>());

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => JumpAsync(rig, session, oid, character.ShipId));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimCommand { Code: SimCommands.Jump });

        // a list that names the pilot's group admits the jump
        rig.Space.GateRules = new Eve.Services.Space.Gates.GateRules(
            new Dictionary<long, int> { [Gate] = 579 }, new Dictionary<int, IReadOnlySet<int>> { [579] = new HashSet<int> { 25 } },
            new Dictionary<long, long>(), new Dictionary<long, int>(), new Dictionary<int, Eve.Universe.AlignmentToll>());
        AssertJumpReturnsNone(await JumpAsync(rig, session, oid, character.ShipId));
        Assert.Contains(rig.Sim.Heard, m => m is SimCommand { Code: SimCommands.Jump });
    }

    [PgFact]
    public async Task A_capital_ship_cannot_take_a_gate_into_high_security()
    {
        const int rorqual = 28352, jita = 30000142;
        using var timers = CooldownElapsedTimers();
        await using var rig = await Rig.CreateAsync(localTimers: timers);
        var character = await rig.NewCharacterAsync(shipTypeId: rorqual);
        var session = await rig.SessionAsync(character);
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);
        rig.Space.GateRules = new Eve.Services.Space.Gates.GateRules(
            new Dictionary<long, int>(), new Dictionary<int, IReadOnlySet<int>>(), new Dictionary<long, long> { [Gate] = NextGate },
            new Dictionary<long, int>(), new Dictionary<int, Eve.Universe.AlignmentToll>(),
            systemOfGate: new Dictionary<long, int> { [NextGate] = jita });

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => JumpAsync(rig, session, oid, character.ShipId));

        Assert.Equal("CantEnterHighSec", error.Error.UserErrorMessage);
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimCommand { Code: SimCommands.Jump });
    }

    [PgFact]
    public async Task A_conduit_to_a_Pochven_home_system_needs_Triglavian_standing()
    {
        const int kino = 30_001_372;
        using var timers = CooldownElapsedTimers();
        await using var rig = await Rig.CreateAsync(localTimers: timers);
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var pochven = rig.Systems.Systems.First(row => row.RegionId == Eve.Services.Space.Pochven.PochvenRules.RegionId && row.Id != kino);
        Assert.Null(await rig.Space.RelocateAsync(session, pochven.Id, null, null, CancellationToken.None));
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);
        rig.Space.GateRules = new Eve.Services.Space.Gates.GateRules(
            new Dictionary<long, int>(), new Dictionary<int, IReadOnlySet<int>>(), new Dictionary<long, long> { [Gate] = NextGate },
            new Dictionary<long, int>(), new Dictionary<int, Eve.Universe.AlignmentToll>(),
            systemOfGate: new Dictionary<long, int> { [NextGate] = kino });
        var standing = 5.9;
        rig.Space.TriglavianStandingOf = (_, _) => Task.FromResult(standing);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => JumpAsync(rig, session, oid, character.ShipId));
        Assert.Equal("SystemCheck_JumpFailed_StandingsTooLow", error.Error.UserErrorMessage);
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimCommand { Code: SimCommands.Jump });

        standing = 6;
        await JumpAsync(rig, session, oid, character.ShipId);
        Assert.Contains(rig.Sim.Heard, m => m is SimCommand { Code: SimCommands.Jump });
    }

    [PgFact]
    public async Task An_emanation_lock_is_published_on_arrival_and_refuses_a_different_exit_with_the_client_error()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        const int restrictedSystem = 30_100_000;
        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, restrictedSystem, 0);
        var notice = new TaskCompletionSource<(long Character, Eve.Services.Space.Gates.EmanationLocks.Lock Lock, bool Activated)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Space.EmanationLockChanged += (id, gateLock, activated) => notice.TrySetResult((id, gateLock, activated));

        AssertJumpReturnsNone(await JumpAsync(rig, session, oid, character.ShipId));
        Assert.Null(rig.Space.ActiveEmanationLock(session));
        Assert.False(notice.Task.IsCompleted);
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, restrictedSystem, NextGate));
        var arrival = await notice.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(character.CharacterId, arrival.Character);
        Assert.True(arrival.Activated);
        Assert.Equal(NextGate, arrival.Lock.GateId);
        Assert.Equal(arrival.Lock, rig.Space.ActiveEmanationLock(session));

        var restored = new Gates.EmanationLocks();
        await restored.RestoreAsync(rig.Scheduler, character.CharacterId, restrictedSystem, CancellationToken.None);
        Assert.Equal(arrival.Lock, restored.Active(character.CharacterId, restrictedSystem, rig.Now));
        Assert.False(restored.MayLeave(character.CharacterId, restrictedSystem, Gate, arrival.Lock.ExpiresMs - 1));
        Assert.True(restored.MayLeave(character.CharacterId, restrictedSystem, Gate, arrival.Lock.ExpiresMs));

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Space.JumpAsync(session, Gate, NextGate, character.ShipId, null, CancellationToken.None));
        Assert.Equal("CantJumpEmanationLockedToAnotherGate", error.Error.UserErrorMessage);
        Assert.Single(rig.Sim.Heard.OfType<SimCommand>(), command => command.Code == SimCommands.Jump);
    }

    [PgFact]
    public async Task An_unreadable_emanation_expiry_does_not_block_character_selection()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        const int restrictedSystem = 30_100_000;
        await rig.Scheduler.ScheduleAsync(new Eve.Scheduler.JobSpec("space.emanation.expire", rig.Now + 60_000)
        {
            Key = $"emanation:{pilot.CharacterId}",
            Payload = new { CharacterId = pilot.CharacterId, GateLock = "invalid" },
        });

        var locks = new Gates.EmanationLocks();
        var diagnostics = new List<string>();
        await locks.RestoreAsync(rig.Scheduler, pilot.CharacterId, restrictedSystem, CancellationToken.None, diagnostics.Add);
        Assert.Null(locks.Active(pilot.CharacterId, restrictedSystem, rig.Now));
        Assert.Contains("could not be read", Assert.Single(diagnostics));
    }

    [PgFact]
    public async Task A_gate_toll_is_charged_once_when_the_jump_is_taken_and_refused_when_the_wallet_cannot_pay_or_the_simulation_refuses()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session);

        var toll = new Eve.Universe.AlignmentToll(0.015, 1.1, -100_000, 10_000, 0.0, [500011, 500010]);
        rig.Space.GateRules = new Eve.Services.Space.Gates.GateRules(
            new Dictionary<long, int>(), new Dictionary<int, IReadOnlySet<int>>(), new Dictionary<long, long>(),
            new Dictionary<long, int> { [Gate] = 77918, [NextGate] = 77918 }, new Dictionary<int, Eve.Universe.AlignmentToll> { [77918] = toll });
        var charges = new List<(long Character, decimal Amount, string Key)>();
        var refunds = new List<(long Character, decimal Amount, string Key)>();
        var payable = true;
        rig.Space.ChargeGateToll = (characterId, amount, key, _) => { charges.Add((characterId, amount, key)); return Task.FromResult(payable); };
        rig.Space.RefundGateToll = (characterId, amount, key, _) => { refunds.Add((characterId, amount, key)); return Task.CompletedTask; };

        // a jump the wallet cannot pay is refused, and the simulation hears nothing
        payable = false;
        var unpaid = await Assert.ThrowsAsync<MachoWrappedException>(() => JumpAsync(rig, session, oid, character.ShipId));
        Assert.Equal("CustomNotify", unpaid.Error.UserErrorMessage);
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimCommand { Code: SimCommands.Jump });
        Assert.Empty(refunds);
        charges.Clear();

        // a paid jump is charged once and taken
        payable = true;
        AssertJumpReturnsNone(await JumpAsync(rig, session, oid, character.ShipId));
        Assert.Single(charges);
        Assert.Equal((character.CharacterId, 10_000m), (charges[0].Character, charges[0].Amount));
        Assert.StartsWith("gate-toll:", charges[0].Key);
        Assert.Contains(rig.Sim.Heard, m => m is SimCommand { Code: SimCommands.Jump });

        var from = (int)session.GetInt("solarsystemid2")!.Value;
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
        await rig.Space.QuiesceAsync();
        Assert.Equal(NextSystem, session.GetInt("solarsystemid2"));
        Assert.Empty(refunds);
        oid = await rig.BindBeyonceAsync(session);

        // A jump the simulation refuses gets the toll back under its refund key.
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        charges.Clear();
        rig.Sim.JumpAnswer = new CommandReply(false, 0, "TOO_FAR_FROM_STARGATE");
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() => JumpAsync(rig, session, oid, character.ShipId, NextGate, Gate));
        Assert.Equal("NotCloseEnoughToJump", refused.Error.UserErrorMessage);
        Assert.Equal(2, rig.Sim.Heard.OfType<SimCommand>().Count(command => command.Code == SimCommands.Jump));
        Assert.Single(charges);
        Assert.Single(refunds);
        Assert.Equal((character.CharacterId, 10_000m, charges[0].Key + ":refund"), refunds[0]);
    }

    [PgTheory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task Restart_refunds_a_gate_toll_once_only_when_arrival_did_not_commit(bool arrived, bool refused, bool simulationLost)
    {
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var lifetime = rig;
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        var toll = new Eve.Universe.AlignmentToll(0.015, 1.1, -100_000, 10_000, 0.0, [500011, 500010]);
        rig.Space.GateRules = new Gates.GateRules(
            new Dictionary<long, int>(), new Dictionary<int, IReadOnlySet<int>>(), new Dictionary<long, long>(),
            new Dictionary<long, int> { [Gate] = 77918 }, new Dictionary<int, Eve.Universe.AlignmentToll> { [77918] = toll });
        Eve.Host.CharacterServicesComposition.WireGateTolls(rig.Space, rig.Source, rig.WalletTransactions, rig.Scheduler);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.WalletTransactions.AdjustAsync(connection, transaction, character.CharacterId, 20_000m, 0, 10, "", rig.Now, "seed-toll");
            await transaction.CommitAsync();
        }
        var before = (await rig.Wallets.GetAsync(character.CharacterId))!.Isk;
        await JumpAsync(rig, session, oid, character.ShipId);
        Assert.Equal(before - 10_000m, (await rig.Wallets.GetAsync(character.CharacterId))!.Isk);
        if (arrived)
        {
            rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
            await rig.Space.QuiesceAsync();
            Assert.Equal(NextSystem, (await rig.Items.GetAsync(character.ShipId))!.LocationId);
        }

        if (refused)
        {
            var failure = new SimRefused((ulong)session.SessionId, SimCommands.Jump, "DESTINATION_UNAVAILABLE");
            rig.Sim.Say(failure);
            rig.Sim.Say(failure);
            await rig.Space.QuiesceAsync();
            Assert.Equal(before, (await rig.Wallets.GetAsync(character.CharacterId))!.Isk);
            Assert.False(session.IsClosed);
            Assert.Equal(from, session.GetInt("solarsystemid2"));

            AssertJumpReturnsNone(await JumpAsync(rig, session, oid, character.ShipId));
            rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
            await rig.Space.QuiesceAsync();
            Assert.Equal(NextSystem, session.GetInt("solarsystemid2"));
        }

        if (simulationLost)
        {
            rig.Sim.Lose();
            await rig.Space.QuiesceAsync();
            Assert.Equal(Rig.Station, session.GetInt("stationid"));
            Assert.False(rig.Space.IsInSpace(session));
        }

        await using var restarted = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: rig.SchedulerSchema);
        Eve.Host.CharacterServicesComposition.WireGateTolls(rig.Space, rig.Source, rig.WalletTransactions, restarted);
        rig.Now += 120_000;
        await restarted.RunDueAsync();
        await restarted.RunDueAsync();
        Assert.Equal(arrived || refused ? before - 10_000m : before, (await rig.Wallets.GetAsync(character.CharacterId))!.Isk);
        if (!arrived && !refused)
        {
            rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
            await rig.Space.QuiesceAsync();
            Assert.Equal(from, (await rig.Characters.GetAsync(character.CharacterId))!.SolarSystemId);
        }
    }

    [PgFact]
    public async Task A_gate_arrival_inspects_the_ship_in_the_destination_system_only_after_the_jump_succeeds()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        var corpRegistry = new DockingBinding("corpRegistry");
        var corporationOid = $"N={session.NodeId}:{BoundObjectIds.Next()}";
        rig.Registry.RegisterBoundObjectForSession(corporationOid, corpRegistry, session);
        var inspections = new List<(long Character, long Ship, int System)>();
        var criminalEntries = new List<(long Character, long System, double Security)>();
        var stargateTraversals = new List<(long Character, int From, int To)>();
        rig.Space.StargateTraversed += (id, origin, destination) => stargateTraversals.Add((id, origin, destination));
        rig.Space.ApplyContrabandPenaltyAsync = (characterId, shipId, systemId, _) =>
        {
            inspections.Add((characterId, shipId, systemId));
            return Task.FromResult<Eve.Services.Space.ContrabandPenalty?>(null);
        };
          rig.Space.PilotEnteredSystem = (characterId, systemId, security, _) =>
        {
            criminalEntries.Add((characterId, systemId, security));
            return Task.CompletedTask;
        };

        rig.Sim.JumpAnswer = new CommandReply(false, 0, "TOO_FAR_FROM_STARGATE");
        await Assert.ThrowsAsync<MachoWrappedException>(() => JumpAsync(rig, session, oid, character.ShipId));
        Assert.Empty(inspections);

        rig.Sim.JumpAnswer = new CommandReply(true, 0, null, null, NextSystem, 0);
        AssertJumpReturnsNone(await JumpAsync(rig, session, oid, character.ShipId));
        Assert.Empty(inspections);
        Assert.Empty(stargateTraversals);
        Assert.Equal(from, session.GetInt("solarsystemid2"));

        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
          await Rig.UntilAsync(() => session.GetInt("solarsystemid2") == NextSystem && inspections.Count == 1 && criminalEntries.Count == 1);

        Assert.Equal([(character.CharacterId, character.ShipId, NextSystem)], inspections);
        Assert.Equal([(character.CharacterId, from, NextSystem)], stargateTraversals);
          Assert.Equal([(character.CharacterId, (long)NextSystem, 1.0)], criminalEntries);
        Assert.Same(corpRegistry, rig.Registry.Lookup(corporationOid, session));
    }

    [PgFact]
    public async Task A_jump_that_cannot_be_done_is_the_message_the_reference_tells()
    {
        using var timers = new Eve.Scheduler.LocalTimers(delay: (_, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        Assert.True(rig.Space.Transitions.SessionChangeActive((ulong)session.SessionId));
        rig.Space.Transitions.EndSessionChange((ulong)session.SessionId);
        Assert.False(rig.Space.Transitions.SessionChangeActive((ulong)session.SessionId));
        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session);

        async Task<MachoWrappedException> Asked(string reason, long? ship = null)
        {
            rig.Sim.JumpAnswer = new CommandReply(false, 0, reason);
            return await Assert.ThrowsAsync<MachoWrappedException>(() => JumpAsync(rig, session, oid, ship ?? character.ShipId));
        }

        static string Info(MachoWrappedException error)
        {
            var values = (PyDict)((PyTuple)((PyTuple)((PyObjectEx)error.Error.Payload).Header).Items[1]).Items[1];
            var info = Assert.Single(values.Entries, e => JsSemantics.StringValue(e.Key) == "info").Value;
            return info is PyTuple label ? $"{Id(label.Items[0])}:{JsSemantics.StringValue(label.Items[1])}" : JsSemantics.StringValue(info)!;
        }

        Assert.Equal("TargetingAttemptCancelled", (await Asked("STARGATE_NOT_FOUND")).Error.UserErrorMessage);
        Assert.Equal("TargetingAttemptCancelled", (await Asked("STARGATE_DESTINATION_MISMATCH")).Error.UserErrorMessage);
        Assert.Equal("DeniedShipChanged", (await Asked("NO_SHIP_IN_SPACE")).Error.UserErrorMessage);
        Assert.Equal("DeniedShipChanged", (await Asked("WRONG_SOLAR_SYSTEM")).Error.UserErrorMessage);
        Assert.Equal("NotCloseEnoughToJump", (await Asked("TOO_FAR_FROM_STARGATE")).Error.UserErrorMessage);
        Assert.Equal("101:UI/GateIcons/GateClosed", Info(await Asked("STARGATE_NOT_ACTIVE")));
        Assert.Equal("Stargate jump already in progress.", Info(await Asked("STARGATE_JUMP_IN_PROGRESS")));
        Assert.Equal("ShipInWarp", (await Asked("IN_WARP")).Error.UserErrorMessage);
        // a ship that is not the one flown is refused before the simulation hears of it
        var before = rig.Sim.Heard.Count;
        Assert.Equal("DeniedShipChanged", (await Asked("STARGATE_NOT_FOUND", character.ShipId + 1)).Error.UserErrorMessage);
        Assert.Equal(before, rig.Sim.Heard.Count);
        Assert.DoesNotContain(Events.Of(session), e => e.Name == "OnJumpQueueUpdate");
        Assert.True(rig.Space.IsInSpace(session));
    }

    [PgFact]
    public async Task A_jump_asked_of_a_ship_that_is_not_in_space_or_on_an_object_the_session_was_not_given_does_nothing_or_is_denied()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        // docked: the call is to nothing the session was given
        Assert.Equal(PyNone.Instance, await JumpAsync(rig, session, "N=1:1", character.ShipId));
        await InSpaceAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);
        Assert.Equal(PyNone.Instance, await JumpAsync(rig, session, "N=1:999", character.ShipId));
        Assert.DoesNotContain(rig.Sim.Heard, m => m is SimCommand { Code: SimCommands.Jump });
        Assert.NotEmpty(oid);
    }

    [PgFact]
    public async Task When_the_simulation_says_the_ship_has_jumped_the_client_is_told_in_the_reference_order_and_the_ship_and_the_character_are_in_the_other_system()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);
        await JumpAsync(rig, session, oid, character.ShipId);
        Events.Of(session, clear: false);
        ((Sink)session.Sink!).Sent.Clear();

        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == NextSystem);

        Assert.Equal(["OnMachoObjectDisconnect", "OnItemChange", "OnJumpCloakUpdated", "$sessionchange"], Sequence.Of(session, clear: false));
        Assert.Equal(
            [
                ("solarsystemid", new PyInt(from), new PyInt(NextSystem)),
                ("solarsystemid2", new PyInt(from), new PyInt(NextSystem)),
                ("constellationid", new PyInt(20010001), new PyInt(20010002)),
                ("locationid", new PyInt(from), new PyInt(NextSystem)),
            ],
            Sequence.LastChange(session));

        var events = Events.Of(session);
        Assert.Equal(("OnMachoObjectDisconnect", "+clientID"), (events[0].Name, events[0].IdType));
        Assert.Equal(oid, JsSemantics.StringValue(events[0].Args[0]));
        var item = events[1];
        Assert.Equal(("OnItemChange", "clientID"), (item.Name, item.IdType));
        var row = (PyPackedRow)item.Args[0];
        Assert.Equal((character.ShipId, (long)NextSystem, 0L), (Id(row.Values[0]), Id(row.Values[3]), Id(row.Values[4])));
        Assert.Equal($"Undocking:{Rig.Station}", JsSemantics.StringValue(row.Values[8]));
        Assert.Equal([(3L, (long)from)], ((PyDict)item.Args[1]).Entries.Select(e => (Id(e.Key), Id(e.Value))));
        Assert.Equal(PyNone.Instance, item.Args[2]);
        var cloak = events[2];
        Assert.Equal(("OnJumpCloakUpdated", "shipid"), (cloak.Name, cloak.IdType));
        Assert.Equal((character.ShipId, Py.FileTimeFromUnixMs(Rig.ClockMs) + Eve.Services.Space.SpaceSessions.JumpCloakTicks, Eve.Services.Space.SpaceSessions.JumpCloakTicks), (Id(cloak.Args[0]), Id(cloak.Args[1]), Id(cloak.Args[2])));

        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((NextSystem, 0), (ship.LocationId, ship.Flag));
        var record = (await rig.Characters.GetAsync(character.CharacterId))!;
        Assert.Equal((NextSystem, 20010002), (record.SolarSystemId, record.ConstellationId));
        Assert.Equal(NextSystem, rig.Space.SolarSystemOf(session));

        // the client binds the ballpark of the new system, and the simulation is asked to send the scene
        var before = rig.Sim.Heard.Count;
        await rig.BindBeyonceAsync(session);
        session.RunAfterResponse();
        Assert.Contains(rig.Sim.Heard.Skip(before), m => m is SimBind);
    }

    [PgFact]
    public async Task A_jump_that_is_reported_twice_is_finished_once()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        await InSpaceAsync(rig, session);
        ((Sink)session.Sink!).Sent.Clear();

        var jumped = new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate);
        rig.Sim.Say(jumped);
        rig.Sim.Say(jumped);
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == NextSystem);
        await Task.Delay(200);

        Assert.Single(Sequence.Of(session), "$sessionchange");
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal(NextSystem, ship.LocationId);
    }

    [PgFact]
    public async Task The_cloak_of_a_ship_that_has_jumped_ends_with_the_first_movement_and_the_client_is_told_once_in_the_reference_order()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        await InSpaceAsync(rig, session);
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == NextSystem);
        Events.Of(session);

        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.SetSpeedFraction, 0));
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.Stop, 0));
        var told = Events.Of(session);
        Assert.Equal(["OnJumpCloakCancelled", "OnInvulnCancelled"], told.Select(e => e.Name));
        Assert.All(told, e => Assert.Equal(("shipid", character.ShipId), (e.IdType, Id(e.Args[0]))));
    }

    [PgFact]
    public async Task The_cloak_of_a_ship_that_has_jumped_ends_when_its_time_is_up_if_the_pilot_has_not_flown()
    {
        var rig = await Rig.CreateAsync(jumpCloak: TimeSpan.FromMilliseconds(150));
        await using var _ = rig;
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        await InSpaceAsync(rig, session);
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == NextSystem);
        Events.Of(session);

        await Rig.UntilAsync(() => ((Sink)session.Sink!).Sent.Count >= 2);
        Assert.Equal(["OnJumpCloakCancelled", "OnInvulnCancelled"], Events.Of(session).Select(e => e.Name));
        // and it is not told again by a movement
        rig.Sim.Say(new SimAccepted((ulong)session.SessionId, SimCommands.Stop, 0));
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task A_ship_that_docks_in_the_other_system_is_in_the_hangar_of_a_station_there()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        await InSpaceAsync(rig, session);
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == NextSystem);
        Events.Of(session);

        var station = rig.Stations.All.First(s => s.SolarSystemId == NextSystem);
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, station.Id));
        await Rig.UntilAsync(() => session.GetInt("stationid") == station.Id);

        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((station.Id, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
        var record = (await rig.Characters.GetAsync(character.CharacterId))!;
        Assert.Equal((station.Id, NextSystem), (record.StationId, record.SolarSystemId));
    }

    [PgFact]
    public async Task When_a_session_ends_after_a_jump_the_ship_is_put_back_in_the_hangar_of_the_station_it_left_and_the_character_is_in_its_system()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        await InSpaceAsync(rig, session);
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, NextSystem, NextGate));
        await Rig.UntilAsync(() => session.GetInt("solarsystemid") == NextSystem);

        session.Close();
        await rig.Space.QuiesceAsync();

        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((long)NextSystem, ship.LocationId);
        Assert.Equal(Eve.Ships.CharacterShips.InSpaceFlag, ship.Flag);
        Assert.Equal(NextSystem, (await rig.SpaceItems.GetAsync(character.ShipId))?.SolarSystemId);
        var record = (await rig.Characters.GetAsync(character.CharacterId))!;
        Assert.Equal((NextSystem, Rig.Station), (record.SolarSystemId, record.StationId));
        Assert.Contains(rig.Sim.Heard, m => m is SimLeave { Why: LeaveWhy.LoggedOff });
    }

    [PgFact]
    public async Task The_formations_are_kept_by_the_client_for_the_length_of_the_session()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        var answer = Assert.IsType<PyObject>(await rig.BeyonceCallAsync(session, "GetFormations"));
        Assert.Equal(ObjectCaching.ResultClass, JsSemantics.StringValue(answer.Name));
        var formations = Assert.IsType<PyTuple>(((PySubStream)((PyTuple)answer.Args).Items[1]).Decoded);
        Assert.All(formations.Items, formation =>
        {
            var points = Assert.IsType<PyTuple>(Assert.IsType<PyTuple>(formation).Items[1]);
            Assert.Equal(4, points.Items.Count);
            Assert.All(points.Items, point => Assert.All(Assert.IsType<PyTuple>(point).Items,
                coordinate => Assert.IsType<PyInt>(coordinate)));
        });
        Assert.Equal(["Diamond", "Arrow"], formations.Items.Select(f => JsSemantics.StringValue(((PyTuple)f).Items[0])));
    }

    [PgFact]
    public async Task What_the_simulation_says_for_a_session_reaches_that_client_as_the_notification_it_named()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var args = MarshalCodec.Encode(Py.Tuple(new PyList([Py.Tuple(new PyInt(1790679102), Py.Tuple(new PyStr("Stop"), Py.Tuple(new PyLong(9988400001939))))]), PyBool.False));

        rig.Sim.Say(new SimNotify((ulong)session.SessionId, "DoDestinyUpdate", "clientID", args));
        rig.Sim.Say(new SimNotify(999, "DoDestinyUpdate", "clientID", args)); // a session that is not in space: nobody's

        var events = Events.Of(session);
        var update = Assert.Single(events);
        Assert.Equal(("DoDestinyUpdate", "clientID"), (update.Name, update.IdType));
        var actions = ((PyList)update.Args[0]).Items;
        Assert.Equal(1790679102, Id(((PyTuple)actions.Single()).Items[0]));
        Assert.Equal(PyBool.False, update.Args[1]);
    }

    [PgFact]
    public async Task The_target_lock_notices_and_the_damage_state_action_reach_the_pilot_as_the_simulation_sent_them()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        const long other = 9988400002187;
        PyValue Targeted(params PyValue[] arguments) => Py.Tuple(arguments);
        var targets = new[]
        {
            Targeted(new PyStr("lost"), new PyLong(other)),
            Targeted(new PyStr("otherlost"), new PyLong(other)),
            Targeted(new PyStr("clear")),
        };
        foreach (var args in targets)
        {
            rig.Sim.Say(new SimNotify((ulong)session.SessionId, "OnTarget", "shipid",
                MarshalCodec.Encode((PyTuple)args)));
        }
        var exploding = Py.Tuple(new PyStr("otherlost"), new PyLong(other), new PyStr("Exploding"));
        rig.Sim.Say(new SimNotify((ulong)session.SessionId, "OnTarget", "shipid", MarshalCodec.Encode(exploding)));
        var damage = Py.Tuple(
            Py.Tuple(new PyReal(0.5), new PyReal(110000.0), new PyLong(134351527136350000)), new PyReal(1.0), new PyReal(0.25));
        var action = Py.Tuple(new PyInt(1790679103), Py.Tuple(new PyStr("OnDamageStateChange"), Py.Tuple(new PyLong(other), damage)));
        rig.Sim.Say(new SimNotify((ulong)session.SessionId, "DoDestinyUpdate", "clientID",
            MarshalCodec.Encode(Py.Tuple(new PyList([action]), PyBool.False))));

        var events = Events.Of(session);
        Assert.Equal(["OnMultiEvent", "OnMultiEvent", "OnMultiEvent", "OnTarget", "DoDestinyUpdate"], events.Select(e => e.Name));
        Assert.All(events.Take(3), e => Assert.Equal("clientID", e.IdType));
        Assert.Equal("shipid", events[3].IdType);
        Assert.Equal(
            ["lost", "otherlost", "clear"],
            events.Take(3).Select(e => JsSemantics.StringValue(TargetEvent(e).Items[0])));
        Assert.Equal(other, Id(TargetEvent(events[0]).Items[1]));
        Assert.Equal(3, events[3].Args.Length);
        Assert.Equal("otherlost", JsSemantics.StringValue(events[3].Args[0]));
        Assert.Equal(other, Id(events[3].Args[1]));
        Assert.Equal("Exploding", JsSemantics.StringValue(events[3].Args[2]));
        var delivered = (PyTuple)((PyTuple)((PyList)events[4].Args[0]).Items.Single()).Items[1];
        Assert.Equal("OnDamageStateChange", JsSemantics.StringValue(delivered.Items[0]));
        Assert.Equal(damage, ((PyTuple)delivered.Items[1]).Items[1]);
    }

    private static PyTuple TargetEvent(Events.Event notification)
    {
        var pair = Assert.Single(Assert.IsType<PyList>(Assert.Single(notification.Args)).Items);
        var timedEvent = Assert.IsType<PyTuple>(pair);
        Assert.True(Id(timedEvent.Items[1]) > 0);
        var words = (PyTuple)timedEvent.Items[0];
        Assert.Equal("OnTarget", JsSemantics.StringValue(words.Items[0]));
        return new PyTuple(words.Items.Skip(1).ToArray());
    }

    private static void AssertTargetDogmaEvent(Events.Event notification, string action, long target)
    {
        var words = TargetEvent(notification);
        Assert.Equal(action, JsSemantics.StringValue(words.Items[0]));
        Assert.Equal(target, Id(words.Items[1]));
    }

    [PgFact]
    public async Task A_forced_decloak_notice_reaches_the_pilot_with_the_message_and_its_arguments()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var proximity = Py.Tuple(new PyStr("CloakDeactivatedByProximityToType"), Py.Dict(("proximityTypeID", new PyInt(5))));
        var custom = Py.Tuple(new PyStr("CustomNotify"), Py.Dict(
            ("notify", new PyStr("Your cloak has been deactivated.")),
            ("decloakReason", new PyStr("remoteDecloakPing")),
            ("itemID", new PyLong(1_000_000_000_042)),
            ("distanceMeters", new PyReal(1234.568))));
        foreach (var notice in new[] { proximity, custom })
            rig.Sim.Say(new SimNotify((ulong)session.SessionId, "OnCloakModuleForceDeactivated", "shipid", MarshalCodec.Encode(notice)));

        var events = Events.Of(session);
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(("OnCloakModuleForceDeactivated", "shipid"), (e.Name, e.IdType)));
        string Text(PyValue value) => JsSemantics.StringValue(value)!;
        Assert.Equal(["CloakDeactivatedByProximityToType", "CustomNotify"], events.Select(e => Text(e.Args[0])));
        var proximityArgs = Assert.IsType<PyDict>(events[0].Args[1]).Entries;
        Assert.Equal(("proximityTypeID", 5L), (Text(proximityArgs.Single().Key), Id(proximityArgs.Single().Value)));
        var customArgs = Assert.IsType<PyDict>(events[1].Args[1]).Entries.ToDictionary(e => Text(e.Key), e => e.Value);
        Assert.Equal(
            ["notify", "decloakReason", "itemID", "distanceMeters"], customArgs.Keys);
        Assert.Equal("remoteDecloakPing", Text(customArgs["decloakReason"]));
        Assert.Equal(1_000_000_000_042, Id(customArgs["itemID"]));
        Assert.Equal(new PyReal(1234.568), customArgs["distanceMeters"]);
    }

    [PgFact]
    public async Task A_dock_returns_nothing_on_acceptance_and_a_user_error_for_a_simulation_refusal()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, _, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);

        var answer = await rig.BeyonceCallAsync(session, "CmdDock", oid, new PyInt((int)Rig.Station), new PyLong(session.GetInt("shipid")!.Value));
        Assert.Equal(PyNone.Instance, answer);
        Assert.Equal(Describe(new SimCommand((ulong)session.SessionId, SimCommands.Dock, [Rig.Station])), Describe(rig.Sim.Heard.Last()));

        rig.Sim.DockAnswer = new CommandReply(false, 0, "STATION_NOT_FOUND");
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.BeyonceCallAsync(session, "CmdDock", oid, new PyLong(Rig.Station), new PyLong(session.GetInt("shipid")!.Value)));
        Assert.Equal("DockingRequestDenied", error.Error.UserErrorMessage);
        Assert.True(rig.Space.IsInSpace(session), "a refused docking leaves the ship where it is");
    }

    [Fact]
    public async Task Station_dock_reports_simulation_refusals_and_a_lost_link_and_can_be_retried()
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        Task<PyValue> Dock() => space.RequestStationDockAsync(1, Rig.Station, CancellationToken.None);
        foreach (var reason in new[] { "IMMOBILE", "DOCKING_BLOCKED", "DOCKING_DISRUPTED", "UNKNOWN" })
        {
            sim.DockAnswer = new CommandReply(false, 0, reason);
            var error = await Assert.ThrowsAsync<MachoWrappedException>(Dock);
            Assert.Equal("DockingRequestDenied", error.Error.UserErrorMessage);
            var values = (PyDict)((PyTuple)((PyTuple)((PyObjectEx)error.Error.Payload).Header).Items[1]).Items[1];
            var entry = Assert.Single(values.Entries);
            Assert.Equal("reason", JsSemantics.StringValue(entry.Key));
            Assert.False(string.IsNullOrWhiteSpace(JsSemantics.StringValue(entry.Value)));
        }
        sim.IsConnected = false;
        Assert.Equal("CustomNotify", (await Assert.ThrowsAsync<MachoWrappedException>(Dock)).Error.UserErrorMessage);
        sim.IsConnected = true;
        sim.DockAnswer = new CommandReply(true, 0, null);
        Assert.Equal(PyNone.Instance, await Dock());
    }

    [PgFact]
    public async Task A_dock_from_beyond_the_range_is_answered_with_the_reference_user_error_and_the_distance_rounded_half_up()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, _, session) = await DockedAsync(localTimers: timers);
        await using var _ = rig;
        await InSpaceSettledAsync(rig, session);
        var oid = await rig.BindBeyonceAsync(session);

        async Task<MachoWrappedException> Asked(double distance)
        {
            rig.Sim.DockAnswer = new CommandReply(false, 0, null, distance);
            return await Assert.ThrowsAsync<MachoWrappedException>(() => rig.BeyonceCallAsync(session, "CmdDock", oid, new PyInt((int)Rig.Station), new PyLong(1)));
        }

        static long DistanceOf(MachoWrappedException error)
        {
            var values = (PyDict)((PyTuple)((PyTuple)((PyObjectEx)error.Error.Payload).Header).Items[1]).Items[1];
            var (name, distance) = Assert.Single(values.Entries.Select(e => (JsSemantics.StringValue(e.Key), Id(e.Value))));
            Assert.Equal("distance", name);
            return distance;
        }

        var error = await Asked(15974.5);
        Assert.True(error.Error.IsUserError);
        Assert.Equal("DockingApproach", error.Error.UserErrorMessage);
        Assert.Equal(15975, DistanceOf(error));
        Assert.Equal(15974, DistanceOf(await Asked(15974.4)));
        Assert.Equal(0, DistanceOf(await Asked(0.4)));
        Assert.True(rig.Space.IsInSpace(session), "the ship is on its way, not gone");
    }

    [PgFact]
    public async Task When_the_simulation_says_the_ship_has_docked_the_client_is_told_in_the_reference_order_and_the_ship_is_in_the_hangar()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        var system = session.GetInt("solarsystemid2")!.Value;
        var characterBindings = new[] { "corpRegistry", "skillHandler", "agentMgr" }.Select(name =>
        {
            var service = new DockingBinding(name);
            var characterOid = $"N={session.NodeId}:{BoundObjectIds.Next()}";
            rig.Registry.RegisterBoundObjectForSession(characterOid, service, session);
            return (Oid: characterOid, Service: service);
        }).ToArray();
        await InSpaceAsync(rig, session);
        foreach (var binding in characterBindings)
            Assert.Same(binding.Service, rig.Registry.Lookup(binding.Oid, session));

        var oid = await rig.BindBeyonceAsync(session);
        Events.Of(session, clear: false);
        var sink = (Sink)session.Sink!;
        sink.Sent.Clear();

        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station));
        // the docking's notifications are finished by background work: they are all done before the sequence is asserted
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => session.GetInt("stationid") == Rig.Station);

        Assert.Equal(["OnInvulnCancelled", "OnMachoObjectDisconnect", "OnItemsChanged", "$sessionchange", "OnDockingFinished"], Sequence.Of(session, clear: false));
        Assert.Equal(
            [("stationid", PyNone.Instance, new PyInt(Rig.Station)), ("locationid", new PyInt(system), new PyInt(Rig.Station)), ("solarsystemid", new PyInt(system), PyNone.Instance)],
            Sequence.LastChange(session));
        Assert.False(rig.Space.IsInSpace(session));

        var events = Events.Of(session);
        Assert.Equal((oid, "+clientID"), (JsSemantics.StringValue(events[1].Args[0]), events[1].IdType));
        Assert.Null(rig.Registry.Lookup(oid, session));
        foreach (var binding in characterBindings)
            Assert.Same(binding.Service, rig.Registry.Lookup(binding.Oid, session));
        var items = events[2];
        Assert.Equal(("OnItemsChanged", "charid"), (items.Name, items.IdType));
        var row = (PyPackedRow)((PyList)items.Args[0]).Items.Single();
        Assert.Equal((character.ShipId, (long)Rig.Station, (long)ItemFlags.Hangar), (Id(row.Values[0]), Id(row.Values[3]), Id(row.Values[4])));
        Assert.Equal("", JsSemantics.StringValue(row.Values[8]));
        Assert.Equal([(3L, (long)system), (4L, 0L)], ((PyDict)items.Args[1]).Entries.Select(e => (Id(e.Key), Id(e.Value))));
        var place = (PyTuple)items.Args[2];
        Assert.Equal(("Station", Rig.Station, "StationHangar"), (JsSemantics.StringValue(place.Items[0]), Id(place.Items[1]), JsSemantics.StringValue(place.Items[2])));
        Assert.Equal(("OnDockingFinished", "charid", (long)Rig.Station), (events[3].Name, events[3].IdType, Id(events[3].Args[0])));

        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Rig.Station, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
    }

    [Fact]
    public async Task Replacing_a_pod_releases_location_objects_and_keeps_character_monikers()
    {
        var registry = new ServiceRegistry();
        using var space = new SpaceSessions(new FakeSim(), null!, null!, null!, null!, () => 0) { Registry = registry };
        var session = new ClientSession();
        var corporation = new DockingBinding("corpRegistry");
        var skills = new DockingBinding("skillHandler");
        registry.RegisterBoundObjectForSession("N=1:corp", corporation, session);
        registry.RegisterBoundObjectForSession("N=1:skills", skills, session);
        registry.RegisterBoundObjectForSession("N=1:inventory", new DockingBinding("invbroker"), session);

        await space.ReleasePodBindingsAsync(session, notify: false);

        Assert.Same(corporation, registry.Lookup("N=1:corp", session));
        Assert.Same(skills, registry.Lookup("N=1:skills", session));
        Assert.Null(registry.Lookup("N=1:inventory", session));
        Assert.Equal(2, await registry.ReleaseSessionBoundObjectsAsync(session));
        Assert.Empty(session.BoundOids);
    }

    private sealed class DockingBinding(string name) : IService
    {
        public string Name => name;
        public bool HasMethod(string method) => false;
        public ValueTask<PyValue> CallAsync(ServiceCall call) => throw new InvalidOperationException();
    }

    [PgFact]
    public async Task A_docking_that_is_reported_twice_is_finished_once()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        ((Sink)session.Sink!).Sent.Clear();

        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station));
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station));
        // the docking's notifications are finished by background work: they are all done before the sequence is asserted
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => session.GetInt("stationid") == Rig.Station);
        await Task.Delay(100);

        var told = Sequence.Of(session);
        Assert.Equal(1, told.Count(name => name == "OnDockingFinished"));
        Assert.Equal(1, told.Count(name => name == "OnInvulnCancelled"));
        Assert.Equal(1, told.Count(name => name == "OnItemsChanged"));
    }

    [PgFact]
    public async Task A_ship_can_undock_again_after_it_has_docked()
    {
        var (rig, _, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station));
        // the docking's notifications are finished by background work: they are all done before the sequence is asserted
        await rig.Space.QuiesceAsync();
        await Rig.UntilAsync(() => session.GetInt("stationid") == Rig.Station);

        var (_, answer) = await UndockAsync(rig, session);
        Assert.Equal(PyNone.Instance, answer);
        Assert.True(rig.Space.IsInSpace(session));
    }

    [PgFact]
    public async Task Simulation_loss_in_a_stationless_system_restores_the_last_station_and_its_system()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var lifetime = rig;
        await InSpaceSettledAsync(rig, session);
        var from = (int)session.GetInt("solarsystemid2")!.Value;
        var occupied = rig.Stations.All.Select(station => station.SolarSystemId).ToHashSet();
        var destination = rig.Systems.Systems.First(system => !occupied.Contains(system.Id)).Id;
        rig.Sim.Say(new SimJumped((ulong)session.SessionId, from, Gate, destination, NextGate));
        await rig.Space.QuiesceAsync();
        Assert.Equal(destination, session.GetInt("solarsystemid"));

        rig.Sim.Lose();
        await rig.Space.QuiesceAsync();

        Assert.Equal(Rig.Station, session.GetInt("stationid"));
        Assert.Equal(from, session.GetInt("solarsystemid2"));
        Assert.Equal(from, (await rig.Characters.GetAsync(character.CharacterId))!.SolarSystemId);
        Assert.Equal(Rig.Station, (await rig.Items.GetAsync(character.ShipId))!.LocationId);
        Assert.False(rig.Space.IsInSpace(session));
        Assert.Contains("OnDockingFinished", Sequence.Of(session));
    }

    [PgFact]
    public async Task Failed_emergency_docking_disconnects_the_session_for_normal_recovery()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var inSpace = (await rig.Items.GetAsync(character.ShipId))!;
        var disconnect = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.AttachDisconnectClient(reason =>
        {
            disconnect.TrySetResult(reason);
            session.Close();
        });
        await using (var command = rig.Source.CreateCommand($"""
            ALTER TABLE {rig.InventorySchema}.items
            ADD CONSTRAINT emergency_dock_failure CHECK (id <> {character.ShipId} OR location_id <> {Rig.Station}) NOT VALID
            """))
            await command.ExecuteNonQueryAsync();

        rig.Sim.Lose();
        Assert.Equal("NODEDEATH", await disconnect.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await rig.Space.QuiesceAsync();
        Assert.True(session.IsClosed);
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((inSpace.LocationId, inSpace.Flag), (ship.LocationId, ship.Flag));
    }

    [PgFact]
    public async Task When_the_simulation_is_lost_the_ship_docks_at_the_station_the_character_left()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        ((Sink)session.Sink!).Sent.Clear();

        rig.Sim.Lose();
        await Rig.UntilAsync(() => session.GetInt("stationid") == Rig.Station);
        await rig.Space.QuiesceAsync();

        Assert.Contains("OnDockingFinished", Sequence.Of(session));
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((Rig.Station, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
        Assert.False(rig.Space.IsInSpace(session));
    }

    [PgFact]
    public async Task Simulation_loss_closes_a_pilots_session_when_a_pending_gate_jump_cannot_be_recovered_by_docking()
    {
        using var timers = CooldownElapsedTimers();
        var (rig, character, session) = await DockedAsync(localTimers: timers);
        await using var lifetime = rig;
        await InSpaceSettledAsync(rig, session);
        await Rig.UntilAsync(() => !rig.Space.IsSessionChanging(session));
        var oid = await rig.BindBeyonceAsync(session);
        AssertJumpReturnsNone(await JumpAsync(rig, session, oid, character.ShipId));

        // The ship was already moved in storage, so the docking transition refuses it.
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, character.ShipId, Rig.Station, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }

        rig.Sim.Lose();
        await rig.Space.QuiesceAsync();

        Assert.True(session.IsClosed);
    }

    [PgFact]
    public async Task Space_recovery_uses_the_home_station_when_the_last_station_is_gone()
    {
        var (rig, character, session) = await DockedAsync();
        await using var lifetime = rig;
        await InSpaceAsync(rig, session);
        var owner = (await rig.Characters.GetAsync(character.CharacterId))!;
        Assert.True(owner.HomeStationId > 0);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetStationAsync(connection, transaction, character.CharacterId, 999);
            await transaction.CommitAsync();
        }

        Assert.True(await rig.Ships.RecoverFromSpaceAsync(character.CharacterId,
            id => id == owner.HomeStationId ? (owner.SolarSystemId, owner.ConstellationId, owner.RegionId) : null));
        Assert.Equal(owner.HomeStationId, (await rig.Characters.GetAsync(character.CharacterId))!.StationId);
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        Assert.Equal((owner.HomeStationId, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
    }

    [PgFact]
    public async Task When_a_session_ends_in_space_the_simulation_is_told_and_the_ship_is_put_back_in_the_hangar()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);

        session.Close();

        var leave = new SimLeave((ulong)session.SessionId, LeaveWhy.LoggedOff);
        await Rig.UntilAsync(() => rig.Sim.Heard.Contains(leave));
        await rig.Space.QuiesceAsync();
        Assert.Contains(leave, rig.Sim.Heard);
        var ship = (await rig.Items.GetAsync(character.ShipId))!;
        var system = (int)session.GetInt("solarsystemid")!.Value;
        Assert.Equal((long)system, ship.LocationId);
        Assert.Equal(Eve.Ships.CharacterShips.InSpaceFlag, ship.Flag);
        Assert.Equal(system, (await rig.SpaceItems.GetAsync(character.ShipId))?.SolarSystemId);
        Assert.False(rig.Space.IsInSpace(session));
    }

    [PgFact]
    public async Task A_ship_disconnected_during_its_capsuleer_logoff_timer_stays_targetable_in_space()
    {
        var (rig, character, session) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, session);
        var systemId = session.GetInt("solarsystemid")!.Value;
        var pvpUntil = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        rig.Space.CrimewatchStateOf = (_, _) => Task.FromResult(
            new Eve.Crimewatch.CombatState(0, pvpUntil, 0, 0, Eve.Crimewatch.Flag.None, 0, systemId));

        session.Close();
        await rig.Space.QuiesceAsync();

        Assert.Contains(rig.Sim.Heard, message => message is SimLeave
        {
            SessionId: var sessionId,
            Why: LeaveWhy.CombatLogoff
        } && sessionId == (ulong)session.SessionId);
        Assert.DoesNotContain(rig.Sim.Heard, message => message is SimLeave
        {
            SessionId: var sessionId,
            Why: LeaveWhy.LoggedOff
        } && sessionId == (ulong)session.SessionId);
        var saved = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        Assert.Equal(SpaceItemKind.CombatLogoffShip, saved.Kind);
        Assert.Equal(pvpUntil, saved.ExpiresAtMs);

        rig.Now = pvpUntil;
        await rig.Containers.SweepAsync();

        Assert.Contains(rig.Sim.Heard, message => message is SimRemoveUnpilotedShip removal
            && removal.ShipId == character.ShipId && removal.Scene.LocationId == systemId);
        saved = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(character.ShipId));
        Assert.Equal(SpaceItemKind.ActiveShip, saved.Kind);
        Assert.Equal(long.MaxValue, saved.ExpiresAtMs);
    }

    [PgFact]
    public async Task Space_entry_reloads_authoritative_state_after_preflight_and_previous_pilot_leave()
    {
        var (rig, previous, previousSession) = await DockedAsync();
        await using var _ = rig;
        var entering = await rig.NewCharacterAsync("Second Space Tester");
        var enteringSession = await rig.SessionAsync(entering, id: 2);
        var sim = new FakeSim();
        using var space = new SpaceSessions(
            sim, rig.Ships, rig.Statics, rig.Stations, rig.Systems, () => rig.Now, spaceItems: rig.SpaceItems);
          var crimewatchEntries = new List<(long Character, long System, double Security)>();
          space.PilotEnteredSystem = (characterId, systemId, security, _) =>
          {
              crimewatchEntries.Add((characterId, systemId, security));
              return Task.CompletedTask;
          };

        async Task SaveSpaceItemAsync(long characterId, IReadOnlyList<double> position)
        {
            var snapshot = await rig.Ships.LoadAsync(characterId, CancellationToken.None);
            Assert.NotNull(snapshot);
            var ship = SimShips.Of(snapshot!, rig.Statics);
            await rig.SpaceItems.SaveAsync(new Eve.Ships.SpaceItem(
                ship.ShipId,
                snapshot!.Character.SolarSystemId,
                position,
                [0d, 0d, 1d],
                ship.Radius,
                ship.GroupId,
                0,
                ship.CharacterId,
                ship.CorporationId,
                ship.AllianceId,
                ship.WarFactionId,
                long.MaxValue), CancellationToken.None);
        }

        async Task PutShipInSpaceAsync(long characterId, IReadOnlyList<double> position)
        {
            Assert.NotNull((await rig.Ships.UndockAsync(characterId, CancellationToken.None)).Moved);
            await SaveSpaceItemAsync(characterId, position);
        }

        double[] previousInitialPose = [100d, 200d, 300d];
        double[] previousSavedPose = [400d, 500d, 600d];
        double[] enteringPreparedPose = [10d, 20d, 30d];
        double[] enteringCurrentPose = [40d, 50d, 60d];
        await PutShipInSpaceAsync(previous.CharacterId, previousInitialPose);
        await PutShipInSpaceAsync(entering.CharacterId, enteringPreparedPose);
        sim.PositionAnswers[previous.ShipId] = previousSavedPose;

        var previousAttributes = await space.GetSessionAttributesAsync(previousSession, previous.CharacterId, CancellationToken.None);
        previousSession.Change([.. previousAttributes]);
        await space.OnCharacterEnteredAsync(previousSession, previous.CharacterId, CancellationToken.None);
        Assert.True(space.IsInSpace(previousSession));
          var entry = Assert.Single(crimewatchEntries);
          Assert.Equal(previous.CharacterId, entry.Character);
          Assert.Equal(previousSession.GetInt("solarsystemid"), entry.System);
          Assert.InRange(entry.Security, 0, 1);
        var repeatedAttributes = await space.GetSessionAttributesAsync(previousSession, previous.CharacterId, CancellationToken.None);
        Assert.Equal(PyNone.Instance, Assert.Single(repeatedAttributes, attribute => attribute.Name == "stationid").Value);
        Assert.Equal(Eve.Ships.CharacterShips.InSpaceFlag, (await rig.Ships.LoadAsync(previous.CharacterId, CancellationToken.None))!.Ship.Flag);

        var enteringAttributes = await space.GetSessionAttributesAsync(previousSession, entering.CharacterId, CancellationToken.None);
        Assert.True(space.IsInSpace(previousSession));
        Assert.DoesNotContain(sim.Heard.OfType<SimLeave>(), leave => leave.SessionId == (ulong)previousSession.SessionId);
        await SaveSpaceItemAsync(entering.CharacterId, enteringCurrentPose);

        await space.OnCharacterLeavingAsync(previousSession, previous.CharacterId, CancellationToken.None);
        Assert.False(space.IsInSpace(previousSession));
        Assert.Contains(new SimLeave((ulong)previousSession.SessionId, LeaveWhy.LoggedOff), sim.Heard);

        await space.OnCharacterEnteredAsync(previousSession, previous.CharacterId, CancellationToken.None);
        Assert.True(space.IsInSpace(previousSession));
        var previousEnters = sim.Heard.OfType<SimEnter>()
            .Where(enter => enter.SessionId == (ulong)previousSession.SessionId)
            .ToArray();
        Assert.Equal(2, previousEnters.Length);
        Assert.Equal(previousInitialPose, previousEnters[0].Position);
        Assert.Equal(previousSavedPose, previousEnters[1].Position);

        enteringSession.Change([.. enteringAttributes]);
        await space.OnCharacterEnteredAsync(enteringSession, entering.CharacterId, CancellationToken.None);
        Assert.True(space.IsInSpace(enteringSession));
        var enteringEnter = Assert.Single(sim.Heard.OfType<SimEnter>(),
            enter => enter.SessionId == (ulong)enteringSession.SessionId);
        Assert.Equal(enteringCurrentPose, enteringEnter.Position);

        await space.OnCharacterLeavingAsync(previousSession, previous.CharacterId, CancellationToken.None);
        Assert.True(await rig.SpaceItems.RemoveAsync(previous.ShipId, CancellationToken.None));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await space.OnCharacterEnteredAsync(previousSession, previous.CharacterId, CancellationToken.None));
        Assert.Equal("Space login cannot restore a ship without a valid persisted pose.", error.Message);
        Assert.False(space.IsInSpace(previousSession));
        await space.OnCharacterLeavingAsync(enteringSession, entering.CharacterId, CancellationToken.None);
    }

    [Fact]
    public void Fleet_role_parser_refuses_values_that_overflow_int32()
    {
        Assert.Equal(Eve.Services.Space.FleetStore.SquadCommander,
            Eve.Services.Space.FleetObjectService.FleetRole(new PyLong(Eve.Services.Space.FleetStore.SquadCommander)));
        var error = Assert.Throws<Eve.Services.MachoWrappedException>(() =>
            Eve.Services.Space.FleetObjectService.FleetRole(new PyLong(4_294_967_298L)));
        Assert.Equal("FLEET_ROLE_OUT_OF_RANGE", error.Error.UserErrorMessage);
    }

    [Fact]
    public void Fleet_roles_are_limited_to_valid_hierarchy_positions()
    {
        Assert.Equal(25, Eve.Services.Space.FleetStore.MaxWings);
        Assert.Equal(25, Eve.Services.Space.FleetStore.MaxSquadsPerWing);
        Assert.Equal(256, Eve.Services.Space.FleetStore.MaxMembers);
        Assert.True(Eve.Services.Space.FleetStore.HasBossJob(Eve.Services.Space.FleetStore.CreatorJob));
        Assert.True(Eve.Services.Space.FleetStore.HasBossJob(Eve.Services.Space.FleetStore.CreatorJob | 4));
        Assert.False(Eve.Services.Space.FleetStore.HasBossJob(4));
        Assert.True(Eve.Services.Space.FleetStore.IsValidAssignment(Eve.Services.Space.FleetStore.Leader, -1, -1));
        Assert.True(Eve.Services.Space.FleetStore.IsValidAssignment(Eve.Services.Space.FleetStore.WingCommander, 10, -1));
        Assert.True(Eve.Services.Space.FleetStore.IsValidAssignment(Eve.Services.Space.FleetStore.SquadCommander, 10, 20));
        Assert.True(Eve.Services.Space.FleetStore.IsValidAssignment(Eve.Services.Space.FleetStore.Member, -1, -1));
        Assert.False(Eve.Services.Space.FleetStore.IsValidAssignment(Eve.Services.Space.FleetStore.WingCommander, -1, -1));
        Assert.False(Eve.Services.Space.FleetStore.IsValidAssignment(Eve.Services.Space.FleetStore.SquadCommander, 10, -1));
        Assert.False(Eve.Services.Space.FleetStore.IsValidAssignment(Eve.Services.Space.FleetStore.Leader, 10, 20));
    }

    private sealed class FleetNoticeSink : IPacketSink
    {
        public List<PyBuffer> Bodies { get; } = [];

        public void Send(PyValue packet)
        {
            var fields = (PyTuple)((PyObject)packet).Args;
            var payload = (PyTuple)fields.Items[4];
            Bodies.Add((PyBuffer)((PyTuple)payload.Items[0]).Items[1]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fleet_disband_clears_sessions_then_sends_one_roster_and_invalidates_only_public_ads(bool advertised)
    {
        var online = new CharacterSessions();
        var leader = new ClientSession(new Sink()) { CharacterId = 101 };
        var member = new ClientSession(new Sink()) { CharacterId = 102 };
        var observer = new ClientSession(new Sink()) { CharacterId = 103 };
        online.Enter(101, leader);
        online.Enter(102, member);
        online.Enter(103, observer);
        leader.Set("fleetid", new PyLong(10));
        member.Set("fleetid", new PyLong(10));
        var service = new FleetObjectService(null!, () => 0, online.Of) { OnlineCharacters = online };
        var boss = new FleetMemberSnapshot(101, -1, -1, FleetStore.Leader, FleetStore.CreatorJob);
        var other = new FleetMemberSnapshot(102, 1, 2, FleetStore.Member, 0);
        var departure = new FleetDeparture(boss, [boss, other], [], advertised);

        await service.PublishDepartureAsync(leader, 10, departure, default);

        foreach (var session in new[] { leader, member })
        {
            var expected = new List<string> { "$sessionchange", "OnFleetDisbanded" };
            if (advertised) expected.Add("OnMemberlessFleetUnregistered");
            Assert.Equal(expected, Sequence.Of(session, clear: false));
            var notice = Events.Of(session)[0];
            Assert.Equal("fleetid", notice.IdType);
            var ids = Assert.IsType<PyList>(Assert.Single(notice.Args));
            Assert.Equal(new long[] { 101, 102 }, ids.Items.Select(Events.Number));
            Assert.Null(session.GetInt("fleetid"));
        }
        if (advertised)
        {
            var refresh = Assert.Single(Events.Of(observer));
            Assert.Equal(("OnMemberlessFleetUnregistered", "clientID"), (refresh.Name, refresh.IdType));
            Assert.Empty(refresh.Args);
        }
        else
            Assert.Empty(Events.Of(observer));
    }

    [Fact]
    public async Task Fleet_disband_after_disconnect_excludes_the_departing_character_from_both_notices()
    {
        var online = new CharacterSessions();
        var leader = new ClientSession(new Sink()) { CharacterId = 101 };
        var observer = new ClientSession(new Sink()) { CharacterId = 102 };
        online.Enter(101, leader);
        online.Enter(102, observer);
        var service = new FleetObjectService(null!, () => 0, online.Of) { OnlineCharacters = online };
        var boss = new FleetMemberSnapshot(101, -1, -1, FleetStore.Leader, FleetStore.CreatorJob);

        await service.PublishDepartureAsync(null, 10, new FleetDeparture(boss, [boss], [], true), default, 101);

        Assert.Empty(Sequence.Of(leader));
        Assert.Equal("OnMemberlessFleetUnregistered", Assert.Single(Events.Of(observer)).Name);
    }

    [PgFact]
    public async Task Fleet_disband_removes_an_advert_once_on_explicit_disband_or_last_departure()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var leader = new ClientSession(new Sink()) { CharacterId = leaderId };
        var observer = new ClientSession(new Sink()) { CharacterId = leaderId + 1 };
        var online = new CharacterSessions();
        online.Enter(leaderId, leader);
        online.Enter(leaderId + 1, observer);
        var service = new FleetObjectService(store, () => Rig.ClockMs, online.Of) { OnlineCharacters = online };
        foreach (var method in new[] { "DisbandFleet", "LeaveFleet" })
        {
            var fleetId = await store.CreateAsync(leaderId);
            leader.Set("fleetid", new PyLong(fleetId));
            try
            {
                var advert = Py.KeyVal([
                    ("fleetName", new PyWString("Public fleet")),
                    ("description", new PyWString("Open")),
                    ("inviteScope", new PyInt(16)),
                    ("joinNeedsApproval", PyBool.False),
                    ("advertJoinLimit", new PyInt(2))
                ]);
                Assert.IsType<PyDict>(await store.FleetFinderAdvertOperationAsync(
                    "AddFleetFinderAdvert", leaderId, [advert], leader));
                Events.Of(leader);
                await FleetObjectCallAsync(service, fleetId, leader, method, []);
                Assert.Null(await store.SnapshotAsync(fleetId));
                Assert.Equal(new[] { "$sessionchange", "OnFleetDisbanded", "OnMemberlessFleetUnregistered" },
                    Sequence.Of(leader));
                Assert.Equal("OnMemberlessFleetUnregistered", Assert.Single(Events.Of(observer)).Name);
                Assert.Null(await store.DisbandWithChangesAsync(fleetId, leaderId, default));
            }
            finally
            {
                await store.DisbandAsync(fleetId, leaderId);
            }
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(64)]
    public async Task Fleet_joins_read_skills_once_and_share_each_body_in_order(int count)
    {
        var members = Enumerable.Range(1, count).Select(id =>
            new FleetMemberSnapshot(id, 10, 20, FleetStore.Member, 0)).ToArray();
        var sessions = members.ToDictionary(member => member.CharacterId,
            member => new ClientSession(new FleetNoticeSink()) { CharacterId = member.CharacterId });
        var before = new FleetSnapshot(1, null, members, [], []);
        var after = before with { Members = [.. members, members[0] with { CharacterId = 101 }, members[0] with { CharacterId = 102 }] };
        var reads = 0;
        var service = new FleetObjectService(null!, () => 0, id => sessions.GetValueOrDefault(id),
            memberSkillsForMembers: (ids, _) =>
            {
                reads++;
                Assert.Equal(new long[] { 101, 102 }, ids);
                return Task.FromResult<IReadOnlyDictionary<long, IReadOnlyList<int>>>(
                    ids.ToDictionary(id => id, _ => (IReadOnlyList<int>)new[] { 1, 2, 3 }));
            });
        await service.PublishMemberChangesAsync(sessions[1], 1, before, after, default);
        Assert.Equal(1, reads);
        var first = Assert.IsType<FleetNoticeSink>(sessions[1].Sink).Bodies;
        Assert.Equal(2, first.Count);
        Assert.NotEqual(first[0], first[1]);
        foreach (var session in sessions.Values)
        {
            var bodies = Assert.IsType<FleetNoticeSink>(session.Sink).Bodies;
            Assert.Equal(2, bodies.Count);
            Assert.Same(first[0], bodies[0]);
            Assert.Same(first[1], bodies[1]);
        }
    }

    [Fact]
    public void Fleet_broadcasts_include_squad_peers_and_commanders_in_the_senders_wing()
    {
        var leader = new FleetMemberSnapshot(1, -1, -1, FleetStore.Leader, 0);
        var wing = new FleetMemberSnapshot(2, 10, -1, FleetStore.WingCommander, 0);
        var squad = new FleetMemberSnapshot(3, 10, 20, FleetStore.SquadCommander, 0);
        var otherSquad = new FleetMemberSnapshot(4, 10, 21, FleetStore.SquadCommander, 0);
        var member = new FleetMemberSnapshot(5, 10, 20, FleetStore.Member, 0);
        var peer = member with { CharacterId = 6 };

        Assert.True(FleetBroadcasts.ShouldReceive(leader, member, 2));
        Assert.True(FleetBroadcasts.ShouldReceive(wing, member, 2));
        Assert.True(FleetBroadcasts.ShouldReceive(squad, member, 2));
        Assert.True(FleetBroadcasts.ShouldReceive(otherSquad, member, 2));
        Assert.True(FleetBroadcasts.ShouldReceive(peer, member, 1));
        Assert.True(FleetBroadcasts.ShouldReceive(member, squad, 1));
        Assert.False(FleetBroadcasts.ShouldReceive(otherSquad, squad, 1));
        Assert.True(FleetBroadcasts.ShouldReceive(otherSquad, wing, 1));
    }

    [Fact]
    public void Fleet_warp_formations_use_metre_settings_and_their_skill_levels()
    {
        var parsed = FleetWarpFormation.Parse(Py.Dict(
            ("formationType", new PyInt(4)),
            ("formationSpacing", new PyInt(5_000)),
            ("formationSize", new PyInt(50_000))));

        var settings = Assert.IsType<FleetFormationSettings>(parsed);
        Assert.Equal(new FleetFormationSettings(4, 5_000, 50_000, SpacingSkillLevel: 4, SizeSkillLevel: 4), settings);
        Assert.True(FleetWarpFormation.Available(settings, 4, 4));
        Assert.False(FleetWarpFormation.Available(settings, 4, 3));
    }

    [Fact]
    public void Fleet_warp_formations_decode_settings_and_keep_relative_fleet_positions()
    {
        var parsed = FleetWarpFormation.Parse(new PyDict([
            new(new PyStr("formationType"), new PyInt(4)),
            new(new PyStr("formationSpacing"), new PyInt(103)),
            new(new PyStr("formationSize"), new PyInt(106)),
        ]));

        Assert.Equal(new FleetFormationSettings(4, 4_000, 50_000, SpacingSkillLevel: 3, SizeSkillLevel: 4), parsed);
        Assert.Null(FleetWarpFormation.Parse(PyNone.Instance));

        var start = new WarpCoordinates(30_000_142, 0, 0, 0);
        var landing = new WarpCoordinates(30_000_142, 1_000_000, 100_000, 0);
        foreach (var type in Enumerable.Range(0, 5))
        {
            var settings = new FleetFormationSettings(type, 2_000, 20_000);
            var destinations = Enumerable.Range(0, 4)
                .Select(index => FleetWarpFormation.Destination(settings, index, 4, start, landing, null))
                .ToArray();

            Assert.All(destinations, point => Assert.NotNull(point));
            Assert.Equal(4, destinations.Distinct().Count());
            Assert.All(destinations, point =>
            {
                var distance = Math.Sqrt(
                    Math.Pow(point!.Value.X - landing.X, 2)
                    + Math.Pow(point.Value.Y - landing.Y, 2)
                    + Math.Pow(point.Value.Z - landing.Z, 2));
                Assert.InRange(distance, 1, 20_000.000001);
            });
        }

        var relative = new FleetFormationSettings(5, 1_000, 10_000);
        var nearStart = new WarpCoordinates(30_000_142, 10_000, 5_000, -2_000);
        var nearLanding = FleetWarpFormation.Destination(relative, 0, 1, start, landing, nearStart);
        Assert.Equal(
            new WarpCoordinates(30_000_142, landing.X + 10_000, landing.Y + 5_000, landing.Z - 2_000),
            nearLanding);
        Assert.Equal(landing with { X = landing.X + 200_000 }, FleetWarpFormation.Destination(
            relative, 0, 1, start, landing, new WarpCoordinates(30_000_142, 250_000, 0, 0)));
    }

    [Fact]
    public void Fleet_warp_formations_apply_their_client_shapes_within_configured_size()
    {
        const int system = 30_000_142;
        var origin = new WarpCoordinates(system, 0, 0, 0);
        var landing = new WarpCoordinates(system, 1_000_000, 0, 0);
        WarpCoordinates?[] Destinations(int type) => Enumerable.Range(0, 4)
            .Select(index => FleetWarpFormation.Destination(
                new FleetFormationSettings(type, 2_000, 20_000),
                index, 4, origin, landing, null))
            .ToArray();
        static double Distance(WarpCoordinates point, WarpCoordinates center) =>
            Math.Sqrt(Math.Pow(point.X - center.X, 2) + Math.Pow(point.Y - center.Y, 2) + Math.Pow(point.Z - center.Z, 2));

        var point = Destinations(0);
        Assert.All(point, destination => Assert.Equal(500d, Distance(destination!.Value, landing)));
        var capitalSlots = FleetWarpFormation.PointDestinations(8, origin, landing, 3_000, 0);
        Assert.Equal(landing with { Y = -6_100 }, capitalSlots[0]);
        foreach (var a in capitalSlots)
            Assert.All(capitalSlots.Where(b => b != a), b => Assert.True(Distance(a, b) >= 6_100));

        var sphere = Destinations(1);
        Assert.All(sphere, destination => Assert.Equal(20_000, Distance(destination!.Value, landing), precision: 6));

        var plane = Destinations(2);
        Assert.All(plane, destination => Assert.Equal(landing.Y, destination!.Value.Y));

        var wall = Destinations(3);
        Assert.All(wall, destination => Assert.Equal(landing.X, destination!.Value.X));

        var arrow = Destinations(4);
        Assert.All(arrow, destination => Assert.True(destination!.Value.X < landing.X));
    }

    [Fact]
    public void Fleet_warp_formations_enforce_pinned_skill_and_distance_levels()
    {
        Assert.Equal(57317, FleetWarpFormation.FormationSkillTypeId);
        Assert.Equal(57318, FleetWarpFormation.FormationDistanceSkillTypeId);

        var point = new FleetFormationSettings(0, 1_000, 10_000);
        Assert.True(FleetWarpFormation.Available(point, 0, 0));

        var sphere = new FleetFormationSettings(1, 1_000, 10_000);
        Assert.False(FleetWarpFormation.Available(sphere, 0, 0));
        Assert.True(FleetWarpFormation.Available(sphere, 1, 0));

        var largeSphere = new FleetFormationSettings(1, 1_000, 50_000, SizeSkillLevel: 4);
        Assert.False(FleetWarpFormation.Available(largeSphere, 1, 3));
        Assert.True(FleetWarpFormation.Available(largeSphere, 1, 4));

        var widePlane = new FleetFormationSettings(2, 4_000, 30_000, SpacingSkillLevel: 4, SizeSkillLevel: 2);
        Assert.False(FleetWarpFormation.Available(widePlane, 2, 3));
        Assert.True(FleetWarpFormation.Available(widePlane, 2, 4));

        var relative = new FleetFormationSettings(5, 1_000, 10_000);
        Assert.False(FleetWarpFormation.Available(relative, 4, 5));
        Assert.True(FleetWarpFormation.Available(relative, 5, 0));
    }

    [PgFact]
    public async Task Map_beacon_fleet_lookup_returns_only_current_members_among_requested_characters()
    {
        await using var rig = await Rig.CreateAsync();
        var leader = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_998);
        var store = rig.FleetStore;
        var fleet = await store.CreateAsync(leader);
        try
        {
            var members = await store.FleetMemberIdsAsync([leader, leader, leader + 1], CancellationToken.None);
            Assert.Equal(leader, Assert.Single(members));
        }
        finally
        {
            await store.DisbandAsync(fleet, leader);
        }
        Assert.Empty(await store.FleetMemberIdsAsync([leader], CancellationToken.None));
    }

    [PgFact]
    public async Task Fleet_concurrent_creation_for_one_character_persists_one_fleet_and_default_structure()
    {
        await using var rig = await Rig.CreateAsync();
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var store = rig.FleetStore;

        var createdIds = await Task.WhenAll(store.CreateAsync(leaderId), store.CreateAsync(leaderId));

        var fleetId = Assert.Single(createdIds, id => id > 0);
        Assert.Single(createdIds, id => id == 0);
        Assert.Equal(fleetId, await store.FleetIdForCharacterAsync(leaderId));
        var snapshot = await store.SnapshotAsync(fleetId);
        Assert.NotNull(snapshot);
        var wing = Assert.Single(snapshot!.Wings);
        Assert.Single(wing.Squads);

        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var count = connection.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM {rig.FleetSchema}.fleets WHERE leader_character_id = $1";
        var leader = count.CreateParameter();
        leader.Value = leaderId;
        count.Parameters.Add(leader);
        Assert.Equal(1L, Convert.ToInt64(await count.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));

        await store.DisbandAsync(fleetId, leaderId);
    }

    [PgFact]
    public async Task Fleet_invite_refuses_an_offline_target_before_persisting()
    {
        await using var rig = await Rig.CreateAsync();
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var inviteeId = leaderId + 1;
        var leaderSession = new ClientSession(new Sink());
        leaderSession.Set("charid", new PyLong(leaderId));
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leaderId);
        var wingId = await store.CreateWingAsync(fleetId, leaderId);
        var squadId = await store.CreateSquadAsync(fleetId, leaderId, wingId);
        var fleet = new Eve.Services.Space.FleetObjectService(
            store, () => Rig.ClockMs,
            sessionForCharacter: id => id == leaderId ? leaderSession : null);
        try
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
                FleetObjectCallAsync(fleet, fleetId, leaderSession, "Invite",
                    [new PyLong(inviteeId), new PyLong(wingId), new PyLong(squadId),
                     new PyInt(Eve.Services.Space.FleetStore.Member)]));
            Assert.Equal("FleetCandidateOffline", error.Error.UserErrorMessage);
            var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header);
            var arguments = Assert.IsType<PyTuple>(header.Items[1]);
            var values = Assert.IsType<PyDict>(arguments.Items[1]);
            var invitee = Assert.IsType<PyTuple>(
                values.Entries.Single(entry => ((PyStr)entry.Key).Value == "invitee").Value);
            Assert.Equal(new PyInt(2), invitee.Items[0]);
            Assert.Equal(new PyLong(inviteeId), invitee.Items[1]);
            Assert.Null(await store.JoinAsync(fleetId, inviteeId, null));
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leaderId);
        }
    }

    [PgFact]
    public async Task Fleet_invite_join_and_leave_are_persisted_with_the_member_hierarchy()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var reloaded = new Eve.Services.Space.FleetStore(rig.Source, rig.FleetSchema);
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var memberId = leaderId + 1;
        var fleetId = await store.CreateAsync(leaderId);
        try
        {
            Assert.True(fleetId > 0);
            var initial = await store.SnapshotAsync(fleetId);
            Assert.NotNull(initial);
            var wing = Assert.Single(initial!.Wings);
            var wingId = wing.WingId;
            var squadId = Assert.Single(wing.Squads).SquadId;
            Assert.True(wingId > 0);
            Assert.True(squadId > 0);
            Assert.True(await store.InviteAsync(fleetId, leaderId, memberId, wingId, squadId, Eve.Services.Space.FleetStore.SquadCommander));

            var joined = await store.JoinAsync(fleetId, memberId);
            Assert.NotNull(joined);
            Assert.Equal(Eve.Services.Space.FleetStore.SquadCommander, joined.Role);
            Assert.Equal(wingId, joined.WingId);
            Assert.Equal(squadId, joined.SquadId);
            Assert.Equal(fleetId, await store.FleetIdForCharacterAsync(leaderId));
            Assert.Equal(fleetId, await store.FleetIdForCharacterAsync(memberId));

            var persisted = await reloaded.SnapshotAsync(fleetId);
            Assert.NotNull(persisted);
            Assert.Equal(2, persisted.Members.Count);
            Assert.Single(persisted.Wings);
            Assert.Single(persisted.Wings[0].Squads);
            Assert.Equal(joined, persisted.Members.Single(member => member.CharacterId == memberId));

            Assert.NotNull(await store.LeaveAsync(fleetId, memberId));
            Assert.Null(await reloaded.MemberForCharacterAsync(memberId));
            Assert.Null(await reloaded.FleetIdForCharacterAsync(memberId));
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leaderId);
        }
    }

    [PgFact]
    public async Task Fleet_invites_and_membership_publish_client_notifications_and_session_changes()
    {
        await using var rig = await Rig.CreateAsync();
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var inviteeId = leaderId + 1;
        var leaderSession = new ClientSession(new Sink());
        var inviteeSession = new ClientSession(new Sink());
        leaderSession.Set("charid", new PyLong(leaderId));
        inviteeSession.Set("charid", new PyLong(inviteeId));
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leaderId);
        var fleet = new Eve.Services.Space.FleetObjectService(
            store, () => Rig.ClockMs,
            sessionForCharacter: id => id == leaderId ? leaderSession : id == inviteeId ? inviteeSession : null,
            memberSkillsForCharacter: (_, _) => Task.FromResult<IReadOnlyList<int>>([0, 0, 0]));
        PyValue Field(PyValue value, string name)
        {
            var dict = value is PyObject keyVal ? Assert.IsType<PyDict>(keyVal.Args) : Assert.IsType<PyDict>(value);
            return Assert.Single(dict.Entries, entry => JsSemantics.StringValue(entry.Key) == name).Value;
        }
        try
        {
            var invite = await FleetObjectCallAsync(fleet, fleetId, leaderSession, "Invite",
                [new PyLong(inviteeId)]);
            Assert.Equal(PyBool.True, invite);

            var inviteEvent = Assert.Single(Events.Of(inviteeSession));
            Assert.Equal("OnFleetInvite", inviteEvent.Name);
            Assert.Equal("clientID", inviteEvent.IdType);
            Assert.Equal(new PyLong(fleetId), inviteEvent.Args[0]);
            Assert.Equal(new PyLong(leaderId), inviteEvent.Args[1]);
            Assert.Equal("AskJoinFleet", JsSemantics.StringValue(inviteEvent.Args[2]));
            Assert.Equal(PyBool.False, Field(inviteEvent.Args[3], "autoAccept"));
            var inviterName = Assert.IsType<PyTuple>(Field(inviteEvent.Args[3], "name"));
            Assert.Equal(new PyInt(2), inviterName.Items[0]);
            Assert.Equal(new PyLong(leaderId), inviterName.Items[1]);

            Assert.Equal(PyBool.True, await FleetObjectCallAsync(fleet, fleetId, inviteeSession, "AcceptInvite", [new PyInt(603)]));
            Assert.Equal(fleetId, inviteeSession.GetInt("fleetid"));
            Assert.Equal(Eve.Services.Space.FleetStore.Member, inviteeSession.GetInt("fleetrole"));

            var joinNotifications = Events.Of(inviteeSession);
            var joinFlowEvents = joinNotifications
                .Where(item => item.Name is "OnFleetRespawnPointsUpdate" or "OnFleetStateChange" or "OnFleetJoin")
                .Select(item => item.Name).ToArray();
            Assert.Equal(["OnFleetRespawnPointsUpdate", "OnFleetStateChange", "OnFleetJoin"], joinFlowEvents);
            var joinedEvent = Assert.Single(joinNotifications, item => item.Name == "OnFleetJoin");
            Assert.Equal(new PyLong(603), Field(joinedEvent.Args[0], "shipTypeID"));
            Assert.Equal([0, 0, 0], Assert.IsType<PyList>(Field(joinedEvent.Args[0], "skills")).Items.Cast<PyInt>().Select(level => level.Value));
            Assert.Contains(Events.Of(leaderSession), item => item.Name == "OnFleetJoin");
            Assert.Equal(603, (await store.MemberForCharacterAsync(inviteeId))?.ShipTypeId);

            Assert.Equal(PyNone.Instance, await FleetObjectCallAsync(fleet, fleetId, inviteeSession, "LeaveFleet", []));
            Assert.Null(inviteeSession.GetInt("fleetid"));
            Assert.DoesNotContain(Events.Of(inviteeSession), item => item.Name == "OnFleetLeave");
            Assert.Equal(new PyLong(inviteeId),
                Assert.Single(Events.Of(leaderSession), item => item.Name == "OnFleetLeave").Args[0]);
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leaderId);
        }
    }

    [PgFact]
    public async Task Fleet_invites_do_not_disclose_other_fleet_membership_to_non_members()
    {
        await using var rig = await Rig.CreateAsync();
        var actorId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_000);
        var firstLeaderId = actorId + 1;
        var secondLeaderId = actorId + 2;
        var unrelatedId = actorId + 3;
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(firstLeaderId);
        var otherFleetId = await store.CreateAsync(secondLeaderId);
        var actor = new ClientSession(new Sink());
        actor.Set("charid", new PyLong(actorId));
        var fleet = new Eve.Services.Space.FleetObjectService(store, () => Rig.ClockMs);

        try
        {
            var fractionalFleetResolution = await ((Eve.Services.IService)fleet).CallAsync(
                new Eve.Services.ServiceCall
                {
                    Method = "MachoResolveObject",
                    Args = [new PyReal(fleetId + 0.5)],
                    Session = actor
                });
            Assert.IsType<PyNone>(fractionalFleetResolution);
            Assert.Equal(PyBool.False,
                await FleetObjectCallAsync(fleet, fleetId, actor, "Invite", [new PyLong(secondLeaderId)]));
            Assert.Equal(PyBool.False,
                await FleetObjectCallAsync(fleet, fleetId, actor, "Invite", [new PyLong(unrelatedId)]));

            var hiddenMember = Assert.IsType<PyList>(await FleetObjectCallAsync(
                fleet, fleetId, actor, "MassInvite", [new PyList([new PyLong(secondLeaderId)])]));
            var unrelated = Assert.IsType<PyList>(await FleetObjectCallAsync(
                fleet, fleetId, actor, "MassInvite", [new PyList([new PyLong(unrelatedId)])]));
            Assert.Empty(hiddenMember.Items);
            Assert.Empty(unrelated.Items);
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, firstLeaderId);
            if (otherFleetId > 0) await store.DisbandAsync(otherFleetId, secondLeaderId);
        }
    }

[PgFact]
    public async Task Fleet_warp_is_scoped_to_the_commander_group_and_honors_opt_outs()
    {
        var (rig, leader, leaderSession) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, leaderSession);
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leader.CharacterId);
        try
        {
            var wing = await store.CreateWingAsync(fleetId, leader.CharacterId);
            var squad = await store.CreateSquadAsync(fleetId, leader.CharacterId, wing);

            var wingCommander = await rig.NewCharacterAsync("Warp Commander");
            var wingCommanderSession = await rig.SessionAsync(wingCommander, id: 2);
            await InSpaceAsync(rig, wingCommanderSession);
            var inScope = await rig.NewCharacterAsync("Warp Member");
            var inScopeSession = await rig.SessionAsync(inScope, id: 3);
            await InSpaceAsync(rig, inScopeSession);

            Assert.True(await store.InviteAsync(fleetId, leader.CharacterId, wingCommander.CharacterId,
                wing, FleetStore.NoUnit, FleetStore.WingCommander));
            Assert.NotNull(await store.JoinAsync(fleetId, wingCommander.CharacterId));
            Assert.True(await store.InviteAsync(fleetId, leader.CharacterId, inScope.CharacterId,
                wing, squad, FleetStore.Member));
            Assert.NotNull(await store.JoinAsync(fleetId, inScope.CharacterId));

            Assert.NotNull(await store.SetMemberOptionsAsync(fleetId, inScope.CharacterId, acceptsFleetWarp: false));
            var oid = await rig.BindBeyonceAsync(wingCommanderSession);

            var beforeOptOutWarp = rig.Sim.Heard.Count;
            var optedOutAnswer = await rig.BeyonceCallWithAsync(
                wingCommanderSession, "CmdWarpToStuff", oid,
                [new PyStr("item"), new PyLong(40491233)],
                ("fleet", new PyInt(1)));

            Assert.Equal(PyNone.Instance, optedOutAnswer);
            var optedOutWarps = rig.Sim.Heard.Skip(beforeOptOutWarp).OfType<SimCommand>()
                .Where(command => command.Code == SimCommands.WarpTo)
                .OrderBy(command => command.SessionId)
                .ToArray();
            Assert.Equal(new ulong[] { 2 }, optedOutWarps.Select(command => command.SessionId));

            Assert.NotNull(await store.SetMemberOptionsAsync(fleetId, inScope.CharacterId, acceptsFleetWarp: true));
            rig.Sim.PositionAnswers[wingCommander.ShipId] = [0, 0, 0];
            rig.Sim.WarpDestinationAnswer = [1_000_000, 0, 0];
            Task<PyValue> WarpInFormation() => rig.BeyonceCallWithAsync(
                wingCommanderSession, "CmdWarpToStuff", oid,
                [new PyStr("item"), new PyLong(40491233)],
                ("fleet", new PyInt(1)),
                ("fleetFormationSettings", Py.Dict(
                    ("formationType", new PyInt(4)),
                    ("formationSpacing", new PyInt(5_000)),
                    ("formationSize", new PyInt(50_000)))));
            var beforeUntrained = rig.Sim.Heard.Count;
            await Assert.ThrowsAsync<MachoWrappedException>(WarpInFormation);
            Assert.Equal(beforeUntrained, rig.Sim.Heard.Count);
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await rig.Skills.GrantAsync(connection, transaction, wingCommander.CharacterId,
                    [new(FleetWarpFormation.FormationSkillTypeId, 4, 0), new(FleetWarpFormation.FormationDistanceSkillTypeId, 4, 0)]);
                await transaction.CommitAsync();
            }

            var beforeAcceptedWarp = rig.Sim.Heard.Count;
            var acceptedAnswer = await WarpInFormation();

            Assert.Equal(PyNone.Instance, acceptedAnswer);
            var acceptedCommands = rig.Sim.Heard.Skip(beforeAcceptedWarp).OfType<SimCommand>().ToArray();
            var acceptedWarps = acceptedCommands
                .Where(command => command.Code == SimCommands.WarpTo)
                .OrderBy(command => command.SessionId)
                .ToArray();
            var formationWarps = acceptedCommands
                .Where(command => command.Code == SimCommands.WarpToPoint)
                .ToArray();
            Assert.Equal(new ulong[] { 2 }, acceptedWarps.Select(command => command.SessionId));
            var memberWarp = Assert.Single(formationWarps);
            Assert.Equal((ulong)3, memberWarp.SessionId);
            Assert.Equal(new double[] { 995_000, 0, -5_000, 0 }, memberWarp.Args);
            Assert.Contains(acceptedCommands, command => command.Code == SimCommands.ResolveWarpTarget && command.Args.Count == 0);
            Assert.Contains(acceptedCommands, command => command.Code == SimCommands.PositionOf);
            var beforeRepeat = rig.Sim.Heard.Count;
            Assert.True(rig.Space.IsWarping(inScopeSession));
            Assert.Equal(PyNone.Instance, await WarpInFormation());
            Assert.DoesNotContain(rig.Sim.Heard.Skip(beforeRepeat).OfType<SimCommand>(),
                command => command.SessionId == (ulong)inScopeSession.SessionId);

            var pointWarpStart = rig.Sim.Heard.Count;
            Assert.Equal(PyNone.Instance, await rig.BeyonceCallWithAsync(
                wingCommanderSession, "CmdWarpToStuff", oid, [new PyStr("item"), new PyLong(40491233)],
                ("fleet", new PyInt(1))));
            Assert.DoesNotContain(rig.Sim.Heard.Skip(pointWarpStart).OfType<SimCommand>(),
                command => command.SessionId == (ulong)inScopeSession.SessionId);
            await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, wingCommanderSession, oid);
            var memberOid = await rig.BindBeyonceAsync(inScopeSession);
            await WarpArrivalAssertions.AssertArrivalAllowsAnotherWarpAndDockAsync(rig, inScopeSession, memberOid);
        }
        finally
        {
            if (fleetId > 0)
                await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

[PgFact]
    public async Task Fleet_warp_to_member_uses_the_members_live_ship()
    {
        var (rig, leader, leaderSession) = await DockedAsync();
        await using var _ = rig;
        await InSpaceAsync(rig, leaderSession);
        var member = await rig.NewCharacterAsync("Warp Member");
        var memberSession = await rig.SessionAsync(member, id: 2);
        await InSpaceAsync(rig, memberSession);
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leader.CharacterId);
        try
        {
            var wing = await store.CreateWingAsync(fleetId, leader.CharacterId);
            var squad = await store.CreateSquadAsync(fleetId, leader.CharacterId, wing);
            Assert.True(await store.InviteAsync(fleetId, leader.CharacterId, member.CharacterId,
                wing, squad, FleetStore.Member));
            Assert.NotNull(await store.JoinAsync(fleetId, member.CharacterId));

            var oid = await rig.BindBeyonceAsync(leaderSession);
            var before = rig.Sim.Heard.Count;
            var answer = await rig.BeyonceCallWithAsync(
                leaderSession, "CmdWarpToStuff", oid,
                [new PyStr("char"), new PyLong(member.CharacterId)],
                ("fleet", new PyInt(1)));

            Assert.Equal(PyNone.Instance, answer);
            var warps = rig.Sim.Heard.Skip(before).OfType<SimCommand>()
                .Where(command => command.Code is SimCommands.WarpTo or SimCommands.WarpToPoint)
                .OrderBy(command => command.SessionId)
                .ToArray();
            Assert.Equal(new ulong[] { 1, 2 }, warps.Select(command => command.SessionId));
            Assert.Equal(SimCommands.WarpTo, warps[0].Code);
            Assert.Equal((double)member.ShipId, warps[0].Args[0]);
            Assert.Equal(SimCommands.WarpToPoint, warps[1].Code);
            Assert.Equal(new double[] { 0 }, warps[1].Args.Skip(3));
        }
        finally
        {
            if (fleetId > 0)
                await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

    [PgFact]
    public async Task Fleet_boss_leaving_transfers_the_boss_job_to_the_fleet_commander()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var bossId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var commanderId = bossId + 1;
        var fleetId = await store.CreateAsync(bossId);
        try
        {
            Assert.True(await store.InviteAsync(fleetId, bossId, commanderId,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit,
                Eve.Services.Space.FleetStore.Member));
            Assert.NotNull(await store.JoinAsync(fleetId, commanderId));
            Assert.True(await store.MakeLeaderAsync(fleetId, bossId, commanderId));

            var afterTransfer = await store.SnapshotAsync(fleetId);
            Assert.NotNull(afterTransfer);
            Assert.Equal(Eve.Services.Space.FleetStore.Leader,
                afterTransfer!.Members.Single(member => member.CharacterId == bossId).Role);
            Assert.False(Eve.Services.Space.FleetStore.HasBossJob(
                afterTransfer.Members.Single(member => member.CharacterId == bossId).Job));
            Assert.Equal(Eve.Services.Space.FleetStore.Member,
                afterTransfer.Members.Single(member => member.CharacterId == commanderId).Role);
            Assert.True(Eve.Services.Space.FleetStore.HasBossJob(
                afterTransfer.Members.Single(member => member.CharacterId == commanderId).Job));
            var initialWing = Assert.Single(afterTransfer.Wings);
            var initialSquad = Assert.Single(initialWing.Squads);
            Assert.True(await store.MoveMemberAsync(fleetId, commanderId, bossId,
                initialWing.WingId, initialSquad.SquadId, Eve.Services.Space.FleetStore.Member));

            Assert.NotNull(await store.LeaveAsync(fleetId, bossId));

            var current = await store.SnapshotAsync(fleetId);
            Assert.NotNull(current);
            Assert.DoesNotContain(current.Members, member => member.CharacterId == bossId);
            var commander = current.Members.Single(member => member.CharacterId == commanderId);
            Assert.Equal(Eve.Services.Space.FleetStore.Member, commander.Role);
            Assert.True(Eve.Services.Space.FleetStore.HasBossJob(commander.Job));
        }
        finally
        {
            if (fleetId > 0 &&
                !await store.DisbandAsync(fleetId, commanderId))
                await store.DisbandAsync(fleetId, bossId);
        }
    }

    [PgFact]
    public async Task Fleet_boss_who_is_commander_leaves_and_promotes_a_member_in_the_top_squad()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var bossId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var memberId = bossId + 1;
        var fleetId = await store.CreateAsync(bossId);
        try
        {
            var wingId = await store.CreateWingAsync(fleetId, bossId);
            var squadId = await store.CreateSquadAsync(fleetId, bossId, wingId);
            Assert.True(await store.InviteAsync(fleetId, bossId, memberId, wingId, squadId,
                Eve.Services.Space.FleetStore.Member));
            Assert.NotNull(await store.JoinAsync(fleetId, memberId));

            Assert.NotNull(await store.LeaveAsync(fleetId, bossId));

            var current = await store.SnapshotAsync(fleetId);
            Assert.NotNull(current);
            Assert.DoesNotContain(current.Members, member => member.CharacterId == bossId);
            var successor = current.Members.Single(member => member.CharacterId == memberId);
            Assert.Equal(Eve.Services.Space.FleetStore.Member, successor.Role);
            Assert.True(Eve.Services.Space.FleetStore.HasBossJob(successor.Job));
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, memberId);
        }
    }

    [PgFact]
    public async Task Fleet_lone_boss_leaving_disbands_the_fleet()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var bossId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var fleetId = await store.CreateAsync(bossId);

        Assert.NotNull(await store.LeaveAsync(fleetId, bossId));

        Assert.Null(await store.SnapshotAsync(fleetId));
        Assert.Null(await store.FleetIdForCharacterAsync(bossId));
    }

    [Fact]
    public void Fleet_added_bound_manager_and_proxy_rpcs_are_registered_for_dispatch()
    {
        using var source = Npgsql.NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest("Host=127.0.0.1;Database=unused;Username=unused;Password=unused"));
        var store = new Eve.Services.Space.FleetStore(source);
        Eve.Services.IService bound = new Eve.Services.Space.FleetObjectService(store, () => Rig.ClockMs);
        Eve.Services.IService manager = new Eve.Services.Space.FleetManagerService(store);
        Eve.Services.IService proxy = new Eve.Services.Space.FleetProxyService(store);

        string[] boundMethods =
        [
            "SetTakesFleetWarp", "SetAcceptsConduitJumpsValue", "SetAcceptsRegroupValue", "SetOptions",
            "GetFleetComposition", "SendBroadcast", "GetWings", "GetInitState", "UpdateMemberInfo", "SetMotdEx", "GetMotd",
            "GetFleetMaxSize", "LoadFleetSetup", "SetFleetMaxSize", "MassInvite", "Reconnect", "FinishMove"
        ];
        string[] managerMethods =
        [
            "AddToWatchlist", "RemoveFromWatchlist", "RegisterForDamageUpdates",
            "BroadcastToBubble", "BroadcastToSystem"
        ];
        string[] proxyMethods =
        [
            "GetAvailableFleetAds", "AddFleetFinderAdvert", "UpdateFleetAdvertWithNewLeader",
            "RemoveFleetFinderAdvert", "GetMyFleetFinderAdvert", "UpdateAdvertInfo",
            "UpdateAdvertAllowedEntities"
        ];

        Assert.Equal(29, boundMethods.Length + managerMethods.Length + proxyMethods.Length);
        Assert.All(boundMethods, method => Assert.True(bound.HasMethod(method), method));
        Assert.All(managerMethods, method => Assert.True(manager.HasMethod(method), method));
        Assert.All(proxyMethods, method => Assert.True(proxy.HasMethod(method), method));
    }

    [PgFact]
    public async Task Fleet_free_move_round_trips_the_client_options_object_and_notifies_other_members()
    {
        await using var rig = await Rig.CreateAsync();
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var memberId = leaderId + 1;
        var leader = new ClientSession(new Sink()) { CharacterId = leaderId };
        var member = new ClientSession(new Sink()) { CharacterId = memberId };
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leaderId);
        var fleet = new FleetObjectService(store, () => Rig.ClockMs,
            sessionForCharacter: id => id == memberId ? member : null,
            memberSkillsForCharacter: (_, _) => Task.FromResult<IReadOnlyList<int>>([0, 0, 0]));

        try
        {
            Assert.True(await store.InviteAsync(fleetId, leaderId, memberId, FleetStore.NoUnit, FleetStore.NoUnit, FleetStore.Member));
            Assert.NotNull(await store.JoinAsync(fleetId, memberId));
            async Task<PyObject> OptionsAsync()
            {
                var init = Assert.IsType<PyObject>(await FleetObjectCallAsync(fleet, fleetId, leader, "GetInitState", []));
                return Assert.IsType<PyObject>(Field(init, "options"));
            }
            static PyValue Field(PyObject value, string key) =>
                Assert.IsType<PyDict>(value.Args).Entries.Single(entry => JsSemantics.StringValue(entry.Key) == key).Value;

            foreach (var enabled in new[] { true, false })
            {
                var options = await OptionsAsync();
                var value = enabled ? PyBool.True : PyBool.False;
                var args = Assert.IsType<PyDict>(options.Args).Entries.Select(entry =>
                    JsSemantics.StringValue(entry.Key) == "isFreeMove" ? new(entry.Key, value) : entry).ToArray();
                await FleetObjectCallAsync(fleet, fleetId, leader, "SetOptions", [new PyObject(options.Name, new PyDict(args))]);
                var changed = Assert.Single(Events.Of(member), item => item.Name == "OnFleetOptionsChanged");
                Assert.Equal(value, Field(Assert.IsType<PyObject>(changed.Args[1]), "isFreeMove"));
                Assert.Equal(value, Field(await OptionsAsync(), "isFreeMove"));
            }
        }
        finally
        {
            await store.DisbandAsync(fleetId, leaderId);
        }
    }

    [PgFact]
    public async Task Fleet_max_member_count_wire_limits_joins_and_init_state_tracks_members()
    {
        await using var rig = await Rig.CreateAsync();
        var leader = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(leader);
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leader.CharacterId);
        var memberOne = Random.Shared.NextInt64(8_000_000_000_000, 9_000_000_000_000);
        var memberTwo = memberOne + 1;
        var skillReads = 0;
        var fleet = new Eve.Services.Space.FleetObjectService(
            store, () => Rig.ClockMs,
            memberSkillsForMembers: (ids, _) =>
            {
                skillReads++;
                Assert.Equal([leader.CharacterId, memberOne], ids);
                return Task.FromResult<IReadOnlyDictionary<long, IReadOnlyList<int>>>(new Dictionary<long, IReadOnlyList<int>>
                {
                    [leader.CharacterId] = [4, 0, 2],
                    [memberOne] = [0, 1, 3]
                });
            });

        try
        {
            Assert.Equal(PyNone.Instance, await FleetObjectCallAsync(
                fleet, fleetId, session, "SetFleetMaxSize", [new PyInt(2)]));
            Assert.Equal(new PyInt(2), await FleetObjectCallAsync(
                fleet, fleetId, session, "GetFleetMaxSize", []));

            var wingId = await store.CreateWingAsync(fleetId, leader.CharacterId);
            var squadId = await store.CreateSquadAsync(fleetId, leader.CharacterId, wingId);
            Assert.True(wingId > 0);
            Assert.True(squadId > 0);
            Assert.True(await store.InviteAsync(fleetId, leader.CharacterId, memberOne,
                wingId, squadId, Eve.Services.Space.FleetStore.Member));
            Assert.True(await store.InviteAsync(fleetId, leader.CharacterId, memberTwo,
                wingId, squadId, Eve.Services.Space.FleetStore.Member));

            Assert.NotNull(await store.JoinAsync(fleetId, memberOne));
            Assert.Null(await store.JoinAsync(fleetId, memberTwo));

            var snapshot = await store.SnapshotAsync(fleetId);
            Assert.NotNull(snapshot);
            Assert.Equal(2, snapshot!.Members.Count);
            Assert.Equal(2, await store.MaxMemberCountAsync(fleetId));
            Assert.Contains(snapshot.Members, member => member.CharacterId == leader.CharacterId);
            Assert.Contains(snapshot.Members, member => member.CharacterId == memberOne);
            Assert.DoesNotContain(snapshot.Members, member => member.CharacterId == memberTwo);

            var initState = Assert.IsType<PyObject>(await FleetObjectCallAsync(
                fleet, fleetId, session, "GetInitState", []));
            Assert.Equal(1, skillReads);
            Assert.Equal(new PyStr("util.KeyVal"), initState.Name);
            var fields = Assert.IsType<PyDict>(initState.Args).Entries
                .ToDictionary(entry => JsSemantics.StringValue(entry.Key)!, entry => entry.Value);
            var members = Assert.IsType<PyDict>(fields["members"]);
            Assert.Equal(2, members.Entries.Count);
            Assert.Contains(members.Entries, entry => entry.Key == new PyLong(leader.CharacterId));
            Assert.Contains(members.Entries, entry => entry.Key == new PyLong(memberOne));
            var leaderState = Assert.IsType<PyObject>(members.Entries.Single(entry => entry.Key == new PyLong(leader.CharacterId)).Value);
            var leaderFields = Assert.IsType<PyDict>(leaderState.Args).Entries
                .ToDictionary(entry => JsSemantics.StringValue(entry.Key)!, entry => entry.Value);
            Assert.Equal([4, 0, 2], Assert.IsType<PyList>(leaderFields["skills"]).Items.Cast<PyInt>().Select(level => level.Value));
            var memberState = Assert.IsType<PyObject>(members.Entries.Single(entry => entry.Key == new PyLong(memberOne)).Value);
            var memberFields = Assert.IsType<PyDict>(memberState.Args).Entries
                .ToDictionary(entry => JsSemantics.StringValue(entry.Key)!, entry => entry.Value);
            Assert.Equal([0, 1, 3], Assert.IsType<PyList>(memberFields["skills"]).Items.Cast<PyInt>().Select(level => level.Value));

            Assert.Equal(PyNone.Instance, await FleetObjectCallAsync(
                fleet, fleetId, session, "UpdateMemberInfo", [new PyInt(587)]));
            var updatedLeader = Assert.Single((await store.SnapshotAsync(fleetId))!.Members,
                member => member.CharacterId == leader.CharacterId);
            Assert.Equal((long?)587, updatedLeader.ShipTypeId);
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

[PgFact]
    public async Task Fleet_motd_is_bounded_before_store_and_notification_work()
    {
        await using var rig = await Rig.CreateAsync();
        var leader = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(leader);
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leader.CharacterId);
        var fleet = new Eve.Services.Space.FleetObjectService(store, () => Rig.ClockMs);

        try
        {
            var before = await store.GetMotdAsync(fleetId);
            var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() =>
                FleetObjectCallAsync(fleet, fleetId, session, "SetMotdEx",
                    [new PyWString(new string('x', 4097))]));
            Assert.Equal(MachoErrors.UserErrorClass, refusal.Error.ClassName);
            var errorHeader = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(refusal.Error.Payload).Header);
            Assert.Equal(new PyStr("FleetError"), Assert.IsType<PyTuple>(errorHeader.Items[1]).Items[0]);
            Assert.Equal(before, await store.GetMotdAsync(fleetId));
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

    [PgFact]
    public async Task Fleet_join_requests_and_invites_remain_consistent_through_acceptance_and_replay()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var applicantId = leaderId + 1;
        var fleetId = await store.CreateAsync(leaderId);
        try
        {
            Assert.True(await store.RequestJoinAsync(fleetId, applicantId));
            Assert.Contains((await store.SnapshotAsync(fleetId))!.JoinRequests, request => request.CharacterId == applicantId);

            Assert.True(await store.InviteAsync(fleetId, leaderId, applicantId,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.Member));
            Assert.DoesNotContain((await store.SnapshotAsync(fleetId))!.JoinRequests, request => request.CharacterId == applicantId);
            Assert.False(await store.RequestJoinAsync(fleetId, applicantId), "an outstanding invite excludes a join request");

            Assert.NotNull(await store.JoinAsync(fleetId, applicantId));
            Assert.Null(await store.JoinAsync(fleetId, applicantId));
            Assert.Equal(fleetId, await store.FleetIdForCharacterAsync(applicantId));
            Assert.DoesNotContain((await store.SnapshotAsync(fleetId))!.JoinRequests, request => request.CharacterId == applicantId);
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leaderId);
        }
    }

    [PgFact]
    public async Task Fleet_join_persists_the_ship_type_supplied_by_acceptance()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var memberId = leaderId + 1;
        var fleetId = await store.CreateAsync(leaderId);
        try
        {
            Assert.True(await store.InviteAsync(fleetId, leaderId, memberId,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit,
                Eve.Services.Space.FleetStore.Member));
            var joined = await store.JoinAsync(fleetId, memberId, 603);
            Assert.Equal(603, joined?.ShipTypeId);
            Assert.Equal(603, (await store.MemberForCharacterAsync(memberId))?.ShipTypeId);
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leaderId);
        }
    }

    [PgFact]
    public async Task Fleet_invite_acceptance_enforces_the_advert_join_limit()
    {
        await using var rig = await Rig.CreateAsync();
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var firstId = leaderId + 1;
        var secondId = leaderId + 2;
        var leaderSession = new ClientSession(new Sink());
        var firstSession = new ClientSession(new Sink());
        var secondSession = new ClientSession(new Sink());
        leaderSession.Set("charid", new PyLong(leaderId));
        firstSession.Set("charid", new PyLong(firstId));
        secondSession.Set("charid", new PyLong(secondId));
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leaderId);
        var wingId = await store.CreateWingAsync(fleetId, leaderId);
        var squadId = await store.CreateSquadAsync(fleetId, leaderId, wingId);
        var advert = Py.KeyVal([
            ("fleetName", new PyWString("Capped fleet")),
            ("description", new PyWString("two pilots")),
            ("inviteScope", new PyInt(16)),
            ("joinNeedsApproval", PyBool.False),
            ("advertJoinLimit", new PyInt(2))
        ]);
        var fleet = new Eve.Services.Space.FleetObjectService(
            store, () => Rig.ClockMs,
            sessionForCharacter: id => id switch
            {
                var value when value == leaderId => leaderSession,
                var value when value == firstId => firstSession,
                var value when value == secondId => secondSession,
                _ => null
            },
            memberSkillsForCharacter: (_, _) => Task.FromResult<IReadOnlyList<int>>([0, 0, 0]));
        try
        {
            Assert.IsType<PyDict>(await store.FleetFinderAdvertOperationAsync(
                "AddFleetFinderAdvert", leaderId, [advert], leaderSession));
            Assert.True(await store.InviteAsync(fleetId, leaderId, firstId, wingId, squadId,
                Eve.Services.Space.FleetStore.Member));
            Assert.True(await store.InviteAsync(fleetId, leaderId, secondId, wingId, squadId,
                Eve.Services.Space.FleetStore.Member));

            Assert.Equal(PyBool.True, await FleetObjectCallAsync(
                fleet, fleetId, firstSession, "AcceptInvite", [new PyInt(603)]));
            await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() =>
                FleetObjectCallAsync(fleet, fleetId, secondSession, "AcceptInvite", [new PyInt(603)]));

            var snapshot = await store.SnapshotAsync(fleetId);
            Assert.Equal(2, snapshot!.Members.Count);
            Assert.DoesNotContain(snapshot.Members, member => member.CharacterId == secondId);
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leaderId);
        }
    }

    [PgFact]
    public async Task Fleet_mass_invite_move_reconnect_and_finishmove_match_client_events()
    {
        await using var rig = await Rig.CreateAsync();
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var memberId = leaderId + 1;
        var leaderSession = new ClientSession(new Sink());
        var memberSession = new ClientSession(new Sink());
        leaderSession.Set("charid", new PyLong(leaderId));
        memberSession.Set("charid", new PyLong(memberId));
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leaderId);
        var firstWing = await store.CreateWingAsync(fleetId, leaderId);
        var firstSquad = await store.CreateSquadAsync(fleetId, leaderId, firstWing);
        var nextWing = await store.CreateWingAsync(fleetId, leaderId);
        var nextSquad = await store.CreateSquadAsync(fleetId, leaderId, nextWing);
        var fleet = new Eve.Services.Space.FleetObjectService(
            store, () => Rig.ClockMs,
            sessionForCharacter: id => id == leaderId ? leaderSession : id == memberId ? memberSession : null,
            memberSkillsForCharacter: (_, _) => Task.FromResult<IReadOnlyList<int>>([0, 0, 0]))
        {
            IsKnownInviteeAsync = (id, _) => Task.FromResult(id == memberId + 1),
        };
        try
        {
            var tooManyMembers = Enumerable.Range(1, Eve.Services.Space.FleetStore.MaxMembers + 1)
                .Select(id => (PyValue)new PyLong(leaderId + 100 + id)).ToArray();
            await Assert.ThrowsAsync<MachoWrappedException>(() => FleetObjectCallAsync(
                fleet, fleetId, leaderSession, "MassMoveMembers",
                [new PyList(tooManyMembers), new PyLong(firstWing), new PyLong(firstSquad),
                 new PyInt(Eve.Services.Space.FleetStore.Member)]));
            await Assert.ThrowsAsync<MachoWrappedException>(() => FleetObjectCallAsync(
                fleet, fleetId, leaderSession, "MassInvite",
                [new PyList([new PyLong(memberId), new PyLong(-1)]), new PyLong(firstWing),
                 new PyLong(firstSquad), new PyInt(Eve.Services.Space.FleetStore.Member)]));
            await Assert.ThrowsAsync<MachoWrappedException>(() => FleetObjectCallAsync(
                fleet, fleetId, leaderSession, "MassInvite",
                [new PyList([new PyReal(memberId + 0.5)]), new PyLong(firstWing),
                 new PyLong(firstSquad), new PyInt(Eve.Services.Space.FleetStore.Member)]));
            await Assert.ThrowsAsync<MachoWrappedException>(() => FleetObjectCallAsync(
                fleet, fleetId, leaderSession, "MassInvite",
                [new PyList([new PyStr(memberId.ToString(System.Globalization.CultureInfo.InvariantCulture))]),
                 new PyLong(firstWing), new PyLong(firstSquad), new PyInt(Eve.Services.Space.FleetStore.Member)]));
            Assert.Equal(PyBool.False, await FleetObjectCallAsync(
                fleet, fleetId, leaderSession, "Invite", [new PyReal(memberId + 0.5)]));
            await Assert.ThrowsAsync<MachoWrappedException>(() => FleetObjectCallAsync(
                fleet, fleetId, leaderSession, "MassInvite",
                [new PyStr("not-a-list"), new PyLong(firstWing), new PyLong(firstSquad),
                 new PyInt(Eve.Services.Space.FleetStore.Member)]));
            Assert.Empty(Events.Of(memberSession));

            var inviteResult = await FleetObjectCallAsync(fleet, fleetId, leaderSession, "MassInvite",
                [new PyList([.. tooManyMembers, new PyLong(memberId), new PyLong(memberId + 1), new PyLong(memberId), new PyLong(leaderId)]),
                 new PyLong(firstWing), new PyLong(firstSquad), new PyInt(Eve.Services.Space.FleetStore.Member)]);
            Assert.Equal(new PyList([new PyLong(memberId), new PyLong(memberId + 1)]), inviteResult);
            var inviteEvent = Assert.Single(Events.Of(memberSession));
            Assert.Equal("OnFleetInvite", inviteEvent.Name);
            Assert.Equal(new PyLong(leaderId), inviteEvent.Args[1]);

            Assert.Equal(PyBool.True, await FleetObjectCallAsync(
                fleet, fleetId, memberSession, "AcceptInvite", [new PyInt(603)]));
            Assert.Equal(firstWing, memberSession.GetInt("wingid"));
            Assert.Equal(firstSquad, memberSession.GetInt("squadid"));
            Events.Of(memberSession);
            Events.Of(leaderSession);
            await Assert.ThrowsAsync<MachoWrappedException>(() => FleetObjectCallAsync(
                fleet, fleetId, leaderSession, "MassMoveMembers",
                [new PyList([new PyLong(memberId), new PyLong(-1)]), new PyLong(nextWing),
                 new PyLong(nextSquad), new PyInt(Eve.Services.Space.FleetStore.Member)]));
            Assert.Equal(firstWing, memberSession.GetInt("wingid"));
            Assert.Equal(firstSquad, memberSession.GetInt("squadid"));

            await FleetObjectCallAsync(fleet, fleetId, leaderSession, "MoveMember",
                [new PyLong(memberId), new PyLong(nextWing), new PyLong(nextSquad),
                 new PyInt(Eve.Services.Space.FleetStore.Member)]);
            var movementEvents = Events.Of(memberSession)
                .Where(item => item.Name is "OnFleetMemberChanged" or "OnFleetMove")
                .Select(item => item.Name).ToArray();
            Assert.Equal(["OnFleetMemberChanged", "OnFleetMove"], movementEvents);
            Assert.Equal(firstWing, memberSession.GetInt("wingid"));
            Assert.Equal(firstSquad, memberSession.GetInt("squadid"));

            Assert.Equal(PyBool.True, await FleetObjectCallAsync(fleet, fleetId, memberSession, "FinishMove", []));
            Assert.Equal(nextWing, memberSession.GetInt("wingid"));
            Assert.Equal(nextSquad, memberSession.GetInt("squadid"));

            await fleet.MarkDisconnectedAsync(memberSession, memberId, CancellationToken.None);
            memberSession.Set("fleetid", PyNone.Instance);
            memberSession.Set("fleetrole", PyNone.Instance);
            memberSession.Set("wingid", PyNone.Instance);
            memberSession.Set("squadid", PyNone.Instance);
            Assert.Equal(PyBool.True, await FleetObjectCallAsync(fleet, fleetId, memberSession, "Reconnect", []));
            Assert.Equal(fleetId, memberSession.GetInt("fleetid"));
            Assert.Equal(nextWing, memberSession.GetInt("wingid"));
            Assert.Equal(nextSquad, memberSession.GetInt("squadid"));

            var offlineInvitee = Assert.IsType<FleetMemberSnapshot>(await store.JoinAsync(fleetId, memberId + 1));
            Assert.Equal(firstSquad, offlineInvitee.SquadId);
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leaderId);
        }
    }

    [PgFact]
    public async Task Fleet_commander_can_leave_after_transferring_the_boss_job()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var commander = new ClientSession(new Sink()) { CharacterId = 101 };
        var boss = new ClientSession(new Sink()) { CharacterId = 102 };
        var fleetId = await store.CreateAsync(101);
        var fleets = new FleetObjectService(store, () => Rig.ClockMs,
            sessionForCharacter: id => id == 102 ? boss : null);
        Assert.True(await store.InviteAsync(fleetId, 101, 102, FleetStore.NoUnit, FleetStore.NoUnit, FleetStore.Member));
        Assert.NotNull(await store.JoinAsync(fleetId, 102));
        Assert.True(await store.MakeLeaderAsync(fleetId, 101, 102));
        commander.Set("fleetid", new PyLong(fleetId));

        await FleetObjectCallAsync(fleets, fleetId, commander, "LeaveFleet", []);

        Assert.Null(commander.GetInt("fleetid"));
        Assert.Null(await store.MemberForCharacterAsync(101));
        var left = Assert.Single(Events.Of(boss), item => item.Name == "OnFleetLeave");
        Assert.Equal(101, Events.Number(Assert.Single(left.Args)));
        var nextFleet = await store.CreateAsync(103);
        Assert.True(await store.InviteAsync(nextFleet, 103, 101, FleetStore.NoUnit, FleetStore.NoUnit, FleetStore.Member));
        Assert.NotNull(await store.JoinAsync(nextFleet, 101));
    }

    [PgFact]
    public async Task Fleet_boss_can_kick_the_commander_but_the_commander_cannot_kick_the_boss()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(101);
        Assert.True(await store.InviteAsync(fleetId, 101, 102, FleetStore.NoUnit, FleetStore.NoUnit, FleetStore.Member));
        Assert.NotNull(await store.JoinAsync(fleetId, 102));
        Assert.True(await store.MakeLeaderAsync(fleetId, 101, 102));

        Assert.False(await store.KickMemberAsync(fleetId, 101, 102));
        Assert.True(await store.KickMemberAsync(fleetId, 102, 101));
        var boss = Assert.Single((await store.SnapshotAsync(fleetId))!.Members);
        Assert.Equal(102, boss.CharacterId);
        Assert.True(FleetStore.HasBossJob(boss.Job));
    }

    [Fact]
    public void Fleet_broadcast_scope_matches_the_client_recipient_rules()
    {
        var fleet = new FleetMemberSnapshot(1, -1, -1, FleetStore.Leader, 0);
        var wing = new FleetMemberSnapshot(2, 1, -1, FleetStore.WingCommander, 0);
        var squad = new FleetMemberSnapshot(3, 1, 1, FleetStore.SquadCommander, 0);
        var siblingSquad = new FleetMemberSnapshot(4, 1, 2, FleetStore.SquadCommander, 0);
        var member = new FleetMemberSnapshot(5, 1, 1, FleetStore.Member, FleetStore.CreatorJob);
        var otherWing = new FleetMemberSnapshot(6, 2, -1, FleetStore.WingCommander, 0);
        var roster = new[] { fleet, wing, squad, siblingSquad, member, otherWing };
        long[] Recipients(FleetMemberSnapshot sender, int scope) =>
            roster.Where(recipient => FleetBroadcasts.ShouldReceive(recipient, sender, scope))
                .Select(recipient => recipient.CharacterId).ToArray();

        Assert.Equal([1L, 2, 3, 4, 5], Recipients(member, 2));
        Assert.Equal([1L, 2], Recipients(wing, 2));
        Assert.Equal([3L, 5], Recipients(member, 1));
        Assert.Equal([3L, 5], Recipients(squad, 1));
        Assert.Equal([2L, 3, 4, 5], Recipients(wing, 1));
        Assert.Equal([1L, 2, 3, 4, 5, 6], Recipients(member, 3));
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fleet_finder_reports_full_fleet_even_with_a_higher_advert_limit(bool approval)
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(101);
        var boss = new ClientSession(new Sink()) { CharacterId = 101 };
        var applicant = new ClientSession(new Sink()) { CharacterId = 102 };
        Eve.Services.IService proxy = new FleetProxyService(store, store.FleetFinderAdvertOperationAsync);
        Assert.True(await store.SetMaxMemberCountAsync(fleetId, 101, 1));
        await proxy.CallAsync(new ServiceCall
        {
            Method = "AddFleetFinderAdvert", Session = boss, CallId = new PyInt(1),
            Args = [Py.KeyVal([("fleetName", new PyWString("Fleet Finder test")),
                ("inviteScope", new PyInt(16)), ("joinNeedsApproval", approval ? PyBool.True : PyBool.False)])]
        });

        var error = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await proxy.CallAsync(new ServiceCall
            {
                Method = "ApplyToJoinFleet", Session = applicant, CallId = new PyInt(2),
                Args = [new PyLong(fleetId), PyBool.False]
            }));
        Assert.Equal("FleetTooManyMembers", error.Error.UserErrorMessage);
        Assert.Empty((await store.SnapshotAsync(fleetId))!.JoinRequests);
        Assert.Empty(Events.Of(applicant));
    }

    [PgFact]
    public async Task Fleet_auto_join_squad_set_and_clear_notify_the_boss_and_other_members()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(101);
        var boss = new ClientSession(new Sink()) { CharacterId = 101 };
        var member = new ClientSession(new Sink()) { CharacterId = 102 };
        var fleets = new FleetObjectService(store, () => Rig.ClockMs,
            sessionForCharacter: id => id == 102 ? member : null);
        Assert.True(await store.InviteAsync(fleetId, 101, 102, FleetStore.NoUnit, FleetStore.NoUnit, FleetStore.Member));
        Assert.NotNull(await store.JoinAsync(fleetId, 102));
        var squadId = (await store.SnapshotAsync(fleetId))!.Wings[0].Squads[0].SquadId;
        PyValue Squad(PyValue options) => Assert.Single(
            Assert.IsType<PyDict>(Assert.IsType<PyObject>(options).Args).Entries,
            entry => JsSemantics.StringValue(entry.Key) == "autoJoinSquadID").Value;

        foreach (var (previous, next) in new (PyValue, PyValue)[]
                 { (PyNone.Instance, new PyLong(squadId)), (new PyLong(squadId), PyNone.Instance) })
        {
            await FleetObjectCallAsync(fleets, fleetId, boss, "SetAutoJoinSquadID", [next]);
            Assert.Equal(next is PyLong id ? id.Value : (long?)null,
                (await store.SnapshotAsync(fleetId))!.AutoJoinSquadId);
            foreach (var client in new[] { boss, member })
            {
                var changed = Assert.Single(Events.Of(client), item => item.Name == "OnFleetOptionsChanged");
                Assert.Equal("fleetid", changed.IdType);
                Assert.Equal(new[] { previous, next }, changed.Args.Select(Squad));
            }
        }
    }

    [PgFact]
    public async Task Fleet_disconnect_during_invite_acceptance_notifies_the_remaining_member_once()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(101);
        var boss = new ClientSession(new Sink()) { CharacterId = 101 };
        var leaving = new ClientSession(new Sink()) { CharacterId = 102 };
        var joining = new ClientSession(new Sink()) { CharacterId = 103 };
        var fleets = new FleetObjectService(store, () => Rig.ClockMs,
            sessionForCharacter: id => id == 101 ? boss : null,
            memberSkillsForCharacter: (_, _) => Task.FromResult<IReadOnlyList<int>>([0, 0, 0]));
        Assert.True(await store.InviteAsync(fleetId, 101, 102, FleetStore.NoUnit, FleetStore.NoUnit, FleetStore.Member));
        Assert.NotNull(await store.JoinAsync(fleetId, 102));
        Assert.True(await store.InviteAsync(fleetId, 101, 103, FleetStore.NoUnit, FleetStore.NoUnit, FleetStore.Member));

        // Queue the disconnect before the acceptance, while both can still read the old roster.
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var gate = await connection.BeginTransactionAsync();
        await using var hold = new Npgsql.NpgsqlCommand(
            $"SELECT fleet_id FROM {rig.FleetSchema}.fleets WHERE fleet_id = $1 FOR UPDATE", connection, gate);
        hold.Parameters.AddWithValue(fleetId);
        await hold.ExecuteScalarAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task WaitForFleetWritersAsync(long count)
        {
            await using var query = rig.Source.CreateCommand("""
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database() AND wait_event_type = 'Lock'
                    AND position($1 in query) > 0 AND query LIKE '%FOR UPDATE%'
                """);
            query.Parameters.AddWithValue(rig.FleetSchema + ".fleets");
            while ((long)(await query.ExecuteScalarAsync(timeout.Token))! < count)
                await Task.Delay(20, timeout.Token);
        }

        var disconnect = fleets.RemoveDisconnectedMemberAsync(leaving, 102, timeout.Token);
        await WaitForFleetWritersAsync(1);
        var accept = FleetObjectCallAsync(fleets, fleetId, joining, "AcceptInvite", []);
        await WaitForFleetWritersAsync(2);
        await gate.CommitAsync(timeout.Token);
        await disconnect;
        Assert.Equal(PyBool.True, await accept);

        var notices = Events.Of(boss);
        Assert.Equal(102, Events.Number(Assert.Single(notices, item => item.Name == "OnFleetLeave").Args[0]));
        Assert.Single(notices, item => item.Name == "OnFleetJoin");
        Assert.Null(await store.MemberForCharacterAsync(102));
        Assert.NotNull(await store.MemberForCharacterAsync(103));
    }

    [PgFact]
    public async Task Fleet_finder_joins_create_invites_or_approval_requests_with_client_notifications()
    {
        await using var rig = await Rig.CreateAsync(maxFleetJoinRequests: 1);
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var leaderSession = new ClientSession(new Sink());
        leaderSession.Set("charid", new PyLong(leaderId));
        leaderSession.Set("corpid", new PyLong(980000123));
        leaderSession.Set("allianceid", new PyLong(990000123));
        leaderSession.Set("warfactionid", new PyLong(990000124));
        leaderSession.Set("securityStatus", new PyReal(0.75));
        leaderSession.Set("solarsystemid2", new PyLong(30000142));
        var approvedApplicantId = leaderId + 1;
        var openApplicantId = leaderId + 2;
        var requestLimitApplicantId = leaderId + 3;
        var approvedApplicant = new ClientSession(new Sink());
        var openApplicant = new ClientSession(new Sink());
        var requestLimitApplicant = new ClientSession(new Sink());
        approvedApplicant.Set("charid", new PyLong(approvedApplicantId));
        approvedApplicant.Set("corpid", new PyLong(980000123));
        approvedApplicant.Set("allianceid", new PyLong(990000123));
        approvedApplicant.Set("warfactionid", new PyLong(990000124));
        approvedApplicant.Set("securityStatus", new PyReal(0.75));
        openApplicant.Set("charid", new PyLong(openApplicantId));
        requestLimitApplicant.Set("charid", new PyLong(requestLimitApplicantId));
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leaderId);
        var wingId = await store.CreateWingAsync(fleetId, leaderId);
        var squadId = await store.CreateSquadAsync(fleetId, leaderId, wingId);
        ClientSession? SessionForCharacter(long id) => id switch
        {
            var value when value == leaderId => leaderSession,
            var value when value == approvedApplicantId => approvedApplicant,
            var value when value == openApplicantId => openApplicant,
            var value when value == requestLimitApplicantId => requestLimitApplicant,
            _ => null
        };
        Eve.Services.IService proxy = new Eve.Services.Space.FleetProxyService(
            store, store.FleetFinderAdvertOperationAsync, SessionForCharacter);
        var fleet = new Eve.Services.Space.FleetObjectService(
            store, () => Rig.ClockMs, sessionForCharacter: SessionForCharacter,
            memberSkillsForCharacter: (_, _) => Task.FromResult<IReadOnlyList<int>>([0, 0, 0]));
        var callId = 0;
        async Task<PyValue> ProxyCall(string method, ClientSession caller, params PyValue[] args) =>
            await proxy.CallAsync(new Eve.Services.ServiceCall
            {
                Method = method,
                Args = args,
                Session = caller,
                CallId = new PyInt(++callId)
            });
        async Task<PyValue> Apply(ClientSession applicant, bool autoAccept) =>
            await ProxyCall("ApplyToJoinFleet", applicant, new PyLong(fleetId),
                autoAccept ? PyBool.True : PyBool.False);
        PyValue Field(PyValue value, string name)
        {
            var dict = value is PyObject keyVal ? Assert.IsType<PyDict>(keyVal.Args) : Assert.IsType<PyDict>(value);
            return Assert.Single(dict.Entries, entry => JsSemantics.StringValue(entry.Key) == name).Value;
        }
        PyValue Advert(bool approval) => Py.KeyVal([
            ("fleetName", new PyWString("Fleet Finder test")),
            ("description", new PyWString("join flow")),
            ("inviteScope", new PyInt(16)),
            ("joinNeedsApproval", approval ? PyBool.True : PyBool.False),
            ("advertJoinLimit", new PyInt(10))
        ]);

        try
        {
            Assert.IsType<PyDict>(await ProxyCall("AddFleetFinderAdvert", leaderSession, Advert(approval: false)));
            Assert.Equal(PyBool.False, await Apply(openApplicant, autoAccept: true));
            var inviteEvent = Assert.Single(Events.Of(openApplicant));
            Assert.Equal("OnFleetInvite", inviteEvent.Name);
            Assert.Equal("clientID", inviteEvent.IdType);
            Assert.Equal(new PyLong(leaderId), inviteEvent.Args[1]);
            Assert.Equal(PyBool.True, Field(inviteEvent.Args[3], "autoAccept"));
            Assert.Null(await store.FleetIdForCharacterAsync(openApplicantId));

            Assert.Equal(PyBool.True, await FleetObjectCallAsync(fleet, fleetId, openApplicant,
                "AcceptInvite", [new PyInt(603)]));
            Assert.Equal(fleetId, await store.FleetIdForCharacterAsync(openApplicantId));
            Events.Of(leaderSession);

            await ProxyCall("RemoveFleetFinderAdvert", leaderSession);
            Assert.IsType<PyDict>(await ProxyCall("AddFleetFinderAdvert", leaderSession, Advert(approval: true)));
            Events.Of(leaderSession);

            Assert.Equal(PyBool.True, await Apply(approvedApplicant, autoAccept: false));
            var requestEvent = Assert.Single(Events.Of(leaderSession));
            Assert.Equal("OnFleetJoinRequest", requestEvent.Name);
            Assert.Equal("fleetid", requestEvent.IdType);
            Assert.Equal(new PyLong(approvedApplicantId), Field(requestEvent.Args[0], "charID"));
            Assert.Equal(new PyLong(980000123), Field(requestEvent.Args[0], "corpID"));
            Assert.Equal(new PyLong(990000123), Field(requestEvent.Args[0], "allianceID"));
            Assert.Equal(new PyLong(990000124), Field(requestEvent.Args[0], "warFactionID"));
            Assert.Equal(new PyReal(0.75), Field(requestEvent.Args[0], "securityStatus"));
            await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() =>
                Apply(requestLimitApplicant, autoAccept: false));

            var requests = Assert.IsType<PyDict>(await FleetObjectCallAsync(
                fleet, fleetId, leaderSession, "GetJoinRequests", []));
            Assert.Contains(requests.Entries, entry => entry.Key == new PyLong(approvedApplicantId));

            var reloadedStore = new Eve.Services.Space.FleetStore(rig.Source, rig.FleetSchema);
            var persistedRequest = Assert.Single((await reloadedStore.SnapshotAsync(fleetId))!.JoinRequests);
            Assert.Equal(980000123, persistedRequest.CorporationId);
            Assert.Equal(990000123, persistedRequest.AllianceId);
            Assert.Equal(990000124, persistedRequest.WarFactionId);
            Assert.Equal(0.75, persistedRequest.SecurityStatus);
            var offlineFleet = new Eve.Services.Space.FleetObjectService(
                reloadedStore, () => Rig.ClockMs,
                sessionForCharacter: id => id == leaderId ? leaderSession : null);
            var offlineRequests = Assert.IsType<PyDict>(await FleetObjectCallAsync(
                offlineFleet, fleetId, leaderSession, "GetJoinRequests", []));
            var offlineRequest = Assert.Single(offlineRequests.Entries).Value;
            Assert.Equal(new PyLong(980000123), Field(offlineRequest, "corpID"));
            Assert.Equal(new PyReal(0.75), Field(offlineRequest, "securityStatus"));

            Assert.Equal(PyBool.True, await FleetObjectCallAsync(fleet, fleetId, leaderSession, "Invite",
                [new PyLong(approvedApplicantId), new PyLong(wingId), new PyLong(squadId),
                 new PyInt(Eve.Services.Space.FleetStore.Member)]));
            Assert.Empty((await store.SnapshotAsync(fleetId))!.JoinRequests);
            var requestUpdates = Events.Of(leaderSession).Where(item => item.Name == "OnJoinRequestUpdate").ToArray();
            Assert.Single(requestUpdates);
            Assert.Empty(Assert.IsType<PyDict>(requestUpdates[0].Args[0]).Entries);
            Assert.Equal("OnFleetInvite", Assert.Single(Events.Of(approvedApplicant)).Name);
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leaderId);
        }
    }

    [PgFact]
    public async Task Fleet_parallel_accepts_across_fleets_preserve_one_membership_without_throwing()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var leaderOne = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var leaderTwo = leaderOne + 10;
        var memberId = leaderOne + 20;
        var fleetOne = await store.CreateAsync(leaderOne);
        var fleetTwo = await store.CreateAsync(leaderTwo);
        try
        {
            Assert.True(await store.InviteAsync(fleetOne, leaderOne, memberId,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.Member));
            Assert.True(await store.InviteAsync(fleetTwo, leaderTwo, memberId,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.Member));

            var joins = await Task.WhenAll(store.JoinAsync(fleetOne, memberId), store.JoinAsync(fleetTwo, memberId));
            Assert.Single(joins, member => member is not null);
            var joinedFleet = await store.FleetIdForCharacterAsync(memberId);
            Assert.Contains(joinedFleet, new long?[] { fleetOne, fleetTwo });
            var snapshots = await Task.WhenAll(store.SnapshotAsync(fleetOne), store.SnapshotAsync(fleetTwo));
            Assert.Equal(1, snapshots.Sum(snapshot => snapshot!.Members.Count(member => member.CharacterId == memberId)));
            Assert.Null(await store.JoinAsync(joinedFleet == fleetOne ? fleetTwo : fleetOne, memberId));
            Assert.Equal(joinedFleet, await store.FleetIdForCharacterAsync(memberId));
        }
        finally
        {
            if (fleetOne > 0) await store.DisbandAsync(fleetOne, leaderOne);
            if (fleetTwo > 0) await store.DisbandAsync(fleetTwo, leaderTwo);
        }
    }

    [PgFact]
    public async Task Fleet_parallel_joins_do_not_exceed_the_member_limit()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var leaderId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var memberOne = leaderId + 1;
        var memberTwo = leaderId + 2;
        var fleetId = await store.CreateAsync(leaderId);
        try
        {
            Assert.True(await store.SetMaxMemberCountAsync(fleetId, leaderId, 2));
            Assert.True(await store.InviteAsync(fleetId, leaderId, memberOne,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.Member));
            Assert.True(await store.InviteAsync(fleetId, leaderId, memberTwo,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.Member));

            var joins = await Task.WhenAll(store.JoinAsync(fleetId, memberOne), store.JoinAsync(fleetId, memberTwo));
            Assert.Single(joins, member => member is not null);
            var snapshot = await store.SnapshotAsync(fleetId);
            Assert.NotNull(snapshot);
            Assert.Equal(2, snapshot.Members.Count);
            Assert.Equal(2, await store.MaxMemberCountAsync(fleetId));
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leaderId);
        }
    }

    [PgFact]
    public async Task Fleet_invite_authorization_waits_for_a_manager_revocation()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var bossId = Random.Shared.NextInt64(8_000_000_000_000, 8_999_999_999_999);
        var commanderId = bossId + 1;
        var inviteeId = bossId + 2;
        var fleetId = await store.CreateAsync(bossId);
        try
        {
            Assert.True(await store.InviteAsync(fleetId, bossId, commanderId,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.Member));
            Assert.NotNull(await store.JoinAsync(fleetId, commanderId));
            Assert.True(await store.MakeLeaderAsync(fleetId, bossId, commanderId));

            var invite = false;
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await using (var revoke = connection.CreateCommand())
                {
                    revoke.Transaction = transaction;
                    revoke.CommandText = $"UPDATE {rig.FleetSchema}.fleet_members SET job = 0, role = $3 WHERE fleet_id = $1 AND character_id = $2";
                    var fleetParameter = revoke.CreateParameter();
                    fleetParameter.Value = fleetId;
                    revoke.Parameters.Add(fleetParameter);
                    var bossParameter = revoke.CreateParameter();
                    bossParameter.Value = bossId;
                    revoke.Parameters.Add(bossParameter);
                    var roleParameter = revoke.CreateParameter();
                    roleParameter.Value = Eve.Services.Space.FleetStore.Member;
                    revoke.Parameters.Add(roleParameter);
                    Assert.Equal(1, await revoke.ExecuteNonQueryAsync());
                }

                var inviteTask = store.InviteAsync(fleetId, bossId, inviteeId,
                    Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.Member);
                await Task.Delay(250);
                var waitedForRevocation = !inviteTask.IsCompleted;
                await transaction.CommitAsync();
                invite = await inviteTask;
                Assert.True(waitedForRevocation, "invite authorization must wait for the manager row lock");
            }

            Assert.False(invite);
        }
        finally
        {
            if (fleetId > 0)
            {
                await using var connection = await rig.Source.OpenConnectionAsync();
                await using var restore = connection.CreateCommand();
                restore.CommandText = $"UPDATE {rig.FleetSchema}.fleet_members SET job = $1, role = $4 WHERE fleet_id = $2 AND character_id = $3";
                var job = restore.CreateParameter();
                job.Value = Eve.Services.Space.FleetStore.CreatorJob;
                restore.Parameters.Add(job);
                var fleet = restore.CreateParameter();
                fleet.Value = fleetId;
                restore.Parameters.Add(fleet);
                var boss = restore.CreateParameter();
                boss.Value = bossId;
                restore.Parameters.Add(boss);
                var role = restore.CreateParameter();
                role.Value = Eve.Services.Space.FleetStore.Leader;
                restore.Parameters.Add(role);
                await restore.ExecuteNonQueryAsync();
                await store.DisbandAsync(fleetId, bossId);
            }
        }
    }

[PgFact]
    public async Task Fleet_finder_advert_operations_match_evejs_arguments_and_persist_the_full_payload()
    {
        await using var rig = await Rig.CreateAsync();
        var leader = await rig.NewCharacterAsync("Fleet Finder Leader");
        var member = await rig.NewCharacterAsync("Fleet Finder Member");
        var leaderSession = await rig.SessionAsync(leader);
        var memberSession = await rig.SessionAsync(member);
        const long leaderCorporationId = 980000123;
        const long leaderAllianceId = 990000123;
        const long leaderWarFactionId = 990000124;
        leaderSession.Set("corpid", new PyLong(leaderCorporationId));
        leaderSession.Set("allianceid", new PyLong(leaderAllianceId));
        leaderSession.Set("warfactionid", new PyLong(leaderWarFactionId));
        leaderSession.Set("securityStatus", new PyReal(0.75));
        leaderSession.Set("solarsystemid2", new PyLong(30000142));
        memberSession.Set("corpid", new PyLong(leaderCorporationId));

        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leader.CharacterId);
        try
        {
            Assert.True(await store.InviteAsync(fleetId, leader.CharacterId, member.CharacterId,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit,
                Eve.Services.Space.FleetStore.Member));
            Assert.NotNull(await store.JoinAsync(fleetId, member.CharacterId));
            Eve.Services.IService proxy = new Eve.Services.Space.FleetProxyService(
                store, store.FleetFinderAdvertOperationAsync,
                characterId => characterId == member.CharacterId ? memberSession : leaderSession);

            async Task<PyValue> Call(string method, ClientSession caller, params PyValue[] args) =>
                await proxy.CallAsync(new Eve.Services.ServiceCall
                {
                    Method = method,
                    Args = args,
                    Session = caller,
                    CallId = new PyInt(1)
                });

            PyValue Field(PyValue advert, string name)
            {
                var fields = Assert.IsType<PyDict>(advert).Entries;
                return Assert.Single(fields, entry => entry.Key == new PyStr(name)).Value;
            }

            PyValue LeaderField(PyValue advert, string name)
            {
                var keyVal = Assert.IsType<PyObject>(Field(advert, "leader"));
                Assert.Equal(new PyStr("util.KeyVal"), keyVal.Name);
                var fields = Assert.IsType<PyDict>(keyVal.Args).Entries;
                return Assert.Single(fields, entry => entry.Key == new PyStr(name)).Value;
            }

            string[] expectedFields =
            [
                "fleetID", "leader", "solarSystemID", "numMembers", "advertTime", "dateCreated",
                "fleetName", "description", "inviteScope", "activityValue", "useAdvanceOptions",
                "newPlayerFriendly", "public_minStanding", "public_minSecurity", "public_allowedEntities",
                "public_disallowedEntities", "membergroups_minStanding", "membergroups_minSecurity",
                "membergroups_allowedEntities", "membergroups_disallowedEntities", "joinNeedsApproval",
                "hideInfo", "updateOnBossChange", "advertJoinLimit"
            ];

            Assert.Equal(PyNone.Instance, await Call("AddFleetFinderAdvert", memberSession, new PyDict([])));
            Assert.Equal(PyNone.Instance, await Call("UpdateFleetAdvertWithNewLeader", leaderSession, new PyDict([])));
            Assert.Equal(PyNone.Instance, await Call("RemoveFleetFinderAdvert", leaderSession));
            Assert.Equal(PyNone.Instance, await Call("UpdateAdvertInfo", leaderSession, new PyInt(1), new PyDict([])));
            Assert.Equal(PyNone.Instance, await Call("UpdateAdvertAllowedEntities", leaderSession, new PyDict([])));

            var input = Py.KeyVal([
                ("fleetName", new PyWString("Durable fleet")),
                ("description", new PyWString("Persisted description")),
                ("inviteScope", new PyInt(1)),
                ("activityValue", new PyInt(7)),
                ("useAdvanceOptions", PyBool.True),
                ("newPlayerFriendly", PyBool.True),
                ("public_minStanding", new PyReal(0.5)),
                ("public_minSecurity", new PyReal(-0.2)),
                ("public_allowedEntities", new PyList([new PyLong(leaderCorporationId)])),
                ("public_disallowedEntities", new PyList([new PyLong(980000124)])),
                ("membergroups_minStanding", new PyReal(1.25)),
                ("membergroups_minSecurity", new PyReal(0.1)),
                ("membergroups_allowedEntities", new PyList([new PyLong(leaderAllianceId)])),
                ("membergroups_disallowedEntities", new PyList([new PyLong(980000126)])),
                ("joinNeedsApproval", PyBool.True),
                ("hideInfo", PyBool.False),
                ("updateOnBossChange", PyBool.False),
                ("advertJoinLimit", new PyInt(12))
            ]);

            var added = await Call("AddFleetFinderAdvert", leaderSession, input);
            Assert.IsType<PyDict>(added);
            Assert.Equal(expectedFields, Assert.IsType<PyDict>(added).Entries
                .Select(entry => ((PyStr)entry.Key).Value).ToArray());
            Assert.Equal(new PyLong(fleetId), Field(added, "fleetID"));
            Assert.Equal(new PyLong(leader.CharacterId), LeaderField(added, "charID"));
            Assert.Equal(new PyLong(leaderCorporationId), LeaderField(added, "corpID"));
            Assert.Equal(new PyLong(leaderAllianceId), LeaderField(added, "allianceID"));
            Assert.Equal(new PyLong(leaderWarFactionId), LeaderField(added, "warFactionID"));
            Assert.Equal(new PyReal(0.75), LeaderField(added, "securityStatus"));
            Assert.Equal(new PyLong(30000142), Field(added, "solarSystemID"));
            Assert.Equal(new PyInt(2), Field(added, "numMembers"));
            Assert.True(((PyLong)Field(added, "advertTime")).Value > 0);
            Assert.True(((PyLong)Field(added, "dateCreated")).Value > 0);
            Assert.Equal(new PyWString("Durable fleet"), Field(added, "fleetName"));
            Assert.Equal(new PyWString("Persisted description"), Field(added, "description"));
            Assert.Equal(new PyInt(1), Field(added, "inviteScope"));
            Assert.Equal(new PyInt(7), Field(added, "activityValue"));
            Assert.Equal(PyBool.True, Field(added, "useAdvanceOptions"));
            Assert.Equal(PyBool.True, Field(added, "newPlayerFriendly"));
            Assert.Equal(new PyReal(0.5), Field(added, "public_minStanding"));
            Assert.Equal(new PyReal(-0.2), Field(added, "public_minSecurity"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(leaderCorporationId)]), Field(added, "public_allowedEntities"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(980000124)]), Field(added, "public_disallowedEntities"));
            Assert.Equal(new PyReal(1.25), Field(added, "membergroups_minStanding"));
            Assert.Equal(new PyReal(0.1), Field(added, "membergroups_minSecurity"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(leaderAllianceId)]), Field(added, "membergroups_allowedEntities"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(980000126)]), Field(added, "membergroups_disallowedEntities"));
            Assert.Equal(PyBool.True, Field(added, "joinNeedsApproval"));
            Assert.Equal(PyBool.False, Field(added, "hideInfo"));
            Assert.Equal(PyBool.False, Field(added, "updateOnBossChange"));
            Assert.Equal(new PyInt(12), Field(added, "advertJoinLimit"));

            Assert.Equal(["OnFleetOptionsChanged"], Events.Of(leaderSession).Select(item => item.Name));
            Assert.Equal(["OnFleetOptionsChanged"], Events.Of(memberSession).Select(item => item.Name));
            added = Assert.IsType<PyDict>(await Call("AddFleetFinderAdvert", leaderSession, input));
            Assert.Equal(["OnFleetOptionsChanged"], Events.Of(leaderSession).Select(item => item.Name));
            Assert.Equal(["OnFleetOptionsChanged"], Events.Of(memberSession).Select(item => item.Name));

            var reloadedStore = rig.FleetStore;
            Eve.Services.IService reloadedProxy = new Eve.Services.Space.FleetProxyService(
                reloadedStore, reloadedStore.FleetFinderAdvertOperationAsync);
            var advert = await reloadedProxy.CallAsync(new Eve.Services.ServiceCall
            {
                Method = "GetMyFleetFinderAdvert",
                Args = [],
                Session = leaderSession,
                CallId = new PyInt(2)
            });
            Assert.Equal(added, advert);

            memberSession.Set("allianceid", new PyLong(leaderAllianceId));
            memberSession.Set("securityStatus", new PyReal(0));
            Assert.Empty(Assert.IsType<PyDict>(await Call("GetAvailableFleetAds", memberSession)).Entries);
            memberSession.Set("securityStatus", new PyReal(0.1));
            var available = Assert.IsType<PyDict>(await Call("GetAvailableFleetAds", memberSession));
            var advertised = Assert.Single(available.Entries);
            Assert.Equal(new PyLong(fleetId), advertised.Key);
            Assert.Equal(added, advertised.Value);
            memberSession.Set("corpid", new PyLong(leaderCorporationId + 1));
            Assert.Empty(Assert.IsType<PyDict>(await Call("GetAvailableFleetAds", memberSession)).Entries);
            memberSession.Set("corpid", new PyLong(leaderCorporationId));

            Assert.NotNull(await store.LeaveAsync(fleetId, member.CharacterId));
            var availableAfterLeave = Assert.IsType<PyDict>(await Call("GetAvailableFleetAds", memberSession));
            Assert.Equal(new PyInt(1), Field(Assert.Single(availableAfterLeave.Entries).Value, "numMembers"));
            var ownerAdvertAfterLeave = await Call("GetMyFleetFinderAdvert", leaderSession);
            Assert.Equal(new PyInt(1), Field(ownerAdvertAfterLeave, "numMembers"));
            Assert.True(await store.InviteAsync(fleetId, leader.CharacterId, member.CharacterId,
                Eve.Services.Space.FleetStore.NoUnit, Eve.Services.Space.FleetStore.NoUnit,
                Eve.Services.Space.FleetStore.Member));
            Assert.NotNull(await store.JoinAsync(fleetId, member.CharacterId));

            Assert.Equal(PyNone.Instance, await store.FleetFinderAdvertOperationAsync(
                "UpdateAdvertInfo", member.CharacterId,
                [new PyInt(2), Py.KeyVal([("publicToAddToAllowed", new PyList([new PyLong(leaderCorporationId + 1)]))])],
                memberSession));

            var infoUpdate = await Call("UpdateAdvertInfo", leaderSession, new PyInt(9), Py.KeyVal([
                ("publicToAddToAllowed", new PyList([new PyLong(leaderCorporationId + 1)])),
                ("publicToRemoveFromAllowed", new PyList([new PyLong(leaderCorporationId)])),
                ("publicToAddToDisallowed", new PyList([new PyLong(980000127)])),
                ("membergroupsToAddToAllowed", new PyList([new PyLong(980000128)])),
                ("membergroupsToRemoveFromDisallowed", new PyList([new PyLong(980000126)]))
            ]));
            Assert.Equal(new PyInt(2), Field(infoUpdate, "numMembers"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(leaderCorporationId + 1)]), Field(infoUpdate, "public_allowedEntities"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(980000124), new PyLong(980000127)]), Field(infoUpdate, "public_disallowedEntities"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(980000128), new PyLong(leaderAllianceId)]), Field(infoUpdate, "membergroups_allowedEntities"));
            Assert.Equal(Eve.Services.InventoryWire.Set([]), Field(infoUpdate, "membergroups_disallowedEntities"));

            var allowedUpdate = await Call("UpdateAdvertAllowedEntities", leaderSession, Py.KeyVal([
                ("public_allowedEntities", new PyList([new PyLong(980000129)])),
                ("public_disallowedEntities", new PyList([new PyLong(980000130)])),
                ("membergroups_allowedEntities", new PyList([new PyLong(980000131)])),
                ("membergroups_disallowedEntities", new PyList([new PyLong(980000132)]))
            ]));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(980000129)]), Field(allowedUpdate, "public_allowedEntities"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(980000130)]), Field(allowedUpdate, "public_disallowedEntities"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(980000131)]), Field(allowedUpdate, "membergroups_allowedEntities"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(980000132)]), Field(allowedUpdate, "membergroups_disallowedEntities"));

            Assert.True(await store.MakeLeaderAsync(fleetId, leader.CharacterId, member.CharacterId));
            memberSession.Set("corpid", new PyLong(980000200));
            memberSession.Set("allianceid", new PyLong(990000200));
            memberSession.Set("warfactionid", new PyLong(990000201));
            memberSession.Set("securityStatus", new PyReal(1.5));
            memberSession.Set("solarsystemid2", new PyLong(30000143));
            var leaderUpdate = await Call("UpdateFleetAdvertWithNewLeader", memberSession, Py.KeyVal([
                ("public_allowedEntities", new PyList([new PyLong(980000133)])),
                ("membergroups_allowedEntities", new PyList([new PyLong(980000134)]))
            ]));
            Assert.Equal(new PyLong(member.CharacterId), LeaderField(leaderUpdate, "charID"));
            Assert.Equal(new PyLong(980000200), LeaderField(leaderUpdate, "corpID"));
            Assert.Equal(new PyLong(990000200), LeaderField(leaderUpdate, "allianceID"));
            Assert.Equal(new PyLong(990000201), LeaderField(leaderUpdate, "warFactionID"));
            Assert.Equal(new PyReal(1.5), LeaderField(leaderUpdate, "securityStatus"));
            Assert.Equal(new PyLong(30000143), Field(leaderUpdate, "solarSystemID"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(980000133)]), Field(leaderUpdate, "public_allowedEntities"));
            Assert.Equal(Eve.Services.InventoryWire.Set([new PyLong(980000134)]), Field(leaderUpdate, "membergroups_allowedEntities"));
            var newBoss = await store.MemberForCharacterAsync(member.CharacterId);
            Assert.NotNull(newBoss);
            Assert.Equal(Eve.Services.Space.FleetStore.Member, newBoss!.Role);
            Assert.True(Eve.Services.Space.FleetStore.HasBossJob(newBoss.Job));

            var removed = await Call("RemoveFleetFinderAdvert", memberSession);
            Assert.Equal(leaderUpdate, removed);
            Assert.Equal(PyNone.Instance, await Call("UpdateFleetAdvertWithNewLeader", memberSession, new PyDict([])));
            Assert.Equal(PyNone.Instance, await Call("RemoveFleetFinderAdvert", memberSession));
            Assert.Equal(PyNone.Instance, await Call("UpdateAdvertInfo", memberSession, new PyInt(1), new PyDict([])));
            Assert.Equal(PyNone.Instance, await Call("UpdateAdvertAllowedEntities", memberSession, new PyDict([])));
            Assert.Empty(Assert.IsType<PyDict>(await Call("GetAvailableFleetAds", leaderSession)).Entries);
            Assert.Equal(PyNone.Instance, await Call("GetMyFleetFinderAdvert", memberSession));
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

    [PgFact]
    public async Task Fleet_watchlist_updates_keep_only_members_and_clear_removed_damage_targets()
    {
        await using var rig = await Rig.CreateAsync();
        var store = rig.FleetStore;
        var leader = await rig.NewCharacterAsync("Fleet Watch Leader", 31);
        var member = await rig.NewCharacterAsync("Fleet Watch Member", 32);
        var outsider = await rig.NewCharacterAsync("Fleet Watch Outsider", 33);
        var session = await rig.SessionAsync(leader);
        var fleetId = await store.CreateAsync(leader.CharacterId);
        try
        {
            var wingId = await store.CreateWingAsync(fleetId, leader.CharacterId);
            var squadId = await store.CreateSquadAsync(fleetId, leader.CharacterId, wingId);
            Assert.True(await store.InviteAsync(fleetId, leader.CharacterId, member.CharacterId, wingId, squadId, Eve.Services.Space.FleetStore.Member));
            Assert.NotNull(await store.JoinAsync(fleetId, member.CharacterId));

            Eve.Services.IService manager = new Eve.Services.Space.FleetManagerService(store);
            async ValueTask<PyValue> Call(string method, params PyValue[] args) => await manager.CallAsync(new ServiceCall
            {
                Method = method,
                Args = args,
                Session = session,
            });
            static PyObjectEx Set(params PyValue[] values) => new(
                ObjectExKind.Ex1,
                new PyTuple([new PyToken("__builtin__.set"), new PyList([new PyList(values)])]),
                [],
                []);

            Assert.Equal(PyBool.True, await Call("AddToWatchlist",
                new PyList([new PyLong(member.CharacterId), new PyLong(outsider.CharacterId)]),
                Set(new PyLong(member.CharacterId))));
            Assert.Equal([member.CharacterId], ((PyList)session.Get("fleetWatchlist")!).Items.Cast<PyLong>().Select(value => value.Value));

            Assert.Equal(PyBool.True, await Call("RegisterForDamageUpdates",
                Set(new PyLong(member.CharacterId), new PyLong(outsider.CharacterId))));
            Assert.Equal([member.CharacterId], ((PyList)session.Get("fleetWatchlist")!).Items.Cast<PyLong>().Select(value => value.Value));

            Assert.Equal(PyBool.True, await Call("RemoveFromWatchlist", new PyLong(member.CharacterId),
                Set(new PyLong(member.CharacterId), new PyLong(outsider.CharacterId))));
            Assert.Empty(((PyList)session.Get("fleetWatchlist")!).Items);

            Assert.Equal(PyBool.True, await Call("AddToWatchlist", new PyList([new PyLong(member.CharacterId)]), PyNone.Instance));
            Assert.Empty(((PyList)session.Get("fleetWatchlist")!).Items);
            Assert.Equal(PyBool.True, await Call("RemoveFromWatchlist", new PyLong(member.CharacterId), PyNone.Instance));
            Assert.Empty(((PyList)session.Get("fleetWatchlist")!).Items);

            async Task AssertRefused(string method, params PyValue[] args)
            {
                var error = await Assert.ThrowsAsync<MachoWrappedException>(async () => await Call(method,args));
                Assert.Equal("FleetError",error.Error.UserErrorMessage);
                Assert.Empty(((PyList)session.Get("fleetWatchlist")!).Items);
            }
            await AssertRefused("AddToWatchlist",new PyStr("not-a-list"),new PyList([]));
            await AssertRefused("RegisterForDamageUpdates",new PyList(
                Enumerable.Range(1,501).Select(id => (PyValue)new PyLong(id)).ToArray()));
            await AssertRefused("RegisterForDamageUpdates",new PyList([new PyReal(1.5)]));
            await AssertRefused("RemoveFromWatchlist",new PyLong(-1),new PyList([]));
            await AssertRefused("RemoveFromWatchlist",new PyStr("123"),new PyList([]));
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

    [PgFact]
    public async Task Fleet_watchlist_mutations_reject_a_caller_without_fleet_membership()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Fleetless Watchlist Pilot", 34);
        var session = await rig.SessionAsync(pilot);
        Eve.Services.IService manager = new Eve.Services.Space.FleetManagerService(rig.FleetStore);
        async ValueTask<PyValue> Call(string method, params PyValue[] args) => await manager.CallAsync(new ServiceCall
        {
            Method = method,
            Args = args,
            Session = session,
        });

        foreach (var (method, args) in new (string Method, PyValue[] Args)[]
        {
            ("AddToWatchlist", [new PyList([]), new PyList([])]),
            ("RemoveFromWatchlist", [new PyLong(pilot.CharacterId), new PyList([])]),
            ("RegisterForDamageUpdates", [new PyList([new PyLong(pilot.CharacterId)])]),
        })
        {
            var error = await Assert.ThrowsAsync<MachoWrappedException>(async () => await Call(method, args));
            Assert.Equal("FleetNotInFleet", error.Error.UserErrorMessage);
        }

        session.Set("fleetWatchlist", new PyList([new PyLong(pilot.CharacterId)]));
        Assert.Equal(PyBool.True, await Call("RegisterForDamageUpdates", new PyList([])));
        Assert.Empty(((PyList)session.Get("fleetWatchlist")!).Items);
    }

    [PgFact]
    public async Task Fleet_object_init_advert_callback_persists_through_fleet_store()
    {
        await using var rig = await Rig.CreateAsync();
        var leader = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(leader);
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leader.CharacterId);
        PyValue Field(PyValue value, string name)
        {
            var entries = Assert.IsType<PyDict>(value).Entries;
            return Assert.Single(entries, entry => entry.Key == new PyStr(name)).Value;
        }
        try
        {
            var advertData = Py.KeyVal([
                ("fleetName", new PyWString("Init advert")),
                ("description", new PyWString("Saved through FleetStore"))
            ]);
            var kwargs = new PyDict([
                new KeyValuePair<PyValue, PyValue>(new PyStr("adInfoData"), advertData)
            ]);
            var fleet = new Eve.Services.Space.FleetObjectService(
                store, () => Rig.ClockMs,
                createFleetAdvert: (id, characterId, data, callbackSession, cancellationToken) =>
                    store.FleetFinderAdvertOperationAsync(
                        "AddFleetFinderAdvert", characterId, [data], callbackSession, cancellationToken));

            var initReply = await FleetObjectCallAsync(
                fleet, fleetId, session, "Init", [new PyInt(0), PyNone.Instance], kwargs);
            Assert.IsType<PyDict>(initReply);

            Eve.Services.IService proxy = new Eve.Services.Space.FleetProxyService(
                store, store.FleetFinderAdvertOperationAsync);
            var advert = await proxy.CallAsync(new Eve.Services.ServiceCall
            {
                Method = "GetMyFleetFinderAdvert",
                Args = [],
                Session = session,
                CallId = new PyInt(2)
            });
            Assert.IsType<PyDict>(advert);
            Assert.Equal(Field(initReply, "fleetName"), Field(advert, "fleetName"));
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

    [Fact]
    public void Saved_fleet_setup_refreshes_changed_units_options_and_motd_for_all_members_once()
    {
        var leader = new ClientSession(new Sink()) { CharacterId = 1 };
        var member = new ClientSession(new Sink()) { CharacterId = 2 };
        var service = new FleetObjectService(null!, () => 0, id => id == 2 ? member : null);
        var before = new FleetSnapshot(10, 201,
            [new FleetMemberSnapshot(1, -1, -1, FleetStore.Leader, FleetStore.CreatorJob),
             new FleetMemberSnapshot(2, 101, 202, FleetStore.Member, 0)],
            [new FleetWingSnapshot(101, "Previous", [new(201, ""), new(202, "Old")]),
             new FleetWingSnapshot(102, "", [])], []);
        var after = before with
        {
            Wings = [new FleetWingSnapshot(101, "Current", [new(202, "New")]),
                     new FleetWingSnapshot(103, "Reserve", [new(203, "Support")])],
            IsFreeMove = true, AutoJoinSquadId = 203, Motd = "Regroup"
        };

        service.NotifySetupChanges(before, after, leader);
        service.NotifySetupChanges(after, after, leader);
        foreach (var session in new[] { leader, member })
        {
            var notices = Events.Of(session);
            Assert.Equal(["OnFleetWingDeleted", "OnFleetWingNameChanged", "OnFleetSquadDeleted",
                "OnFleetSquadNameChanged", "OnFleetWingAdded", "OnFleetSquadAdded", "OnFleetOptionsChanged",
                "OnFleetMotdChanged"], notices.Select(entry => entry.Name));
            Assert.All(notices, entry => Assert.Equal("fleetid", entry.IdType));
            Assert.Equal(102, Events.Number(notices[0].Args[0]));
            Assert.Equal("Current", JsSemantics.StringValue(notices[1].Args[1]));
            Assert.Equal(201, Events.Number(notices[2].Args[0]));
            Assert.Equal("New", JsSemantics.StringValue(notices[3].Args[1]));
            Assert.Equal([103L, 203L], notices[5].Args.Select(Events.Number));
            Assert.Equal("Regroup", JsSemantics.StringValue(notices[7].Args[0]));
            Assert.Equal(PyBool.True, notices[7].Args[1]);
        }
    }

    [PgFact]
    public async Task Fleet_store_applies_saved_character_setup_atomically()
    {
        await using var rig = await Rig.CreateAsync();
        var leader = await rig.NewCharacterAsync("Fleet Setup Leader");
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leader.CharacterId);
        try
        {
            var setup = System.Text.Json.Nodes.JsonNode.Parse("""
                {
                  "wingsInfo": {
                    "first": { "wingName": "Alpha", "wingIdx": 0, "squadNames": ["Scout", "Heavy"] }
                  },
                  "defaultSquad": ["Alpha", 1],
                  "motd": "Fleet setup loaded",
                  "isFreeMove": true,
                  "maxFleetSize": 50
                }
                """)!.AsObject();

            Assert.True(await store.ApplyFleetSetupAsync(fleetId, leader.CharacterId, setup));
            var snapshot = await store.SnapshotAsync(fleetId);
            var wing = Assert.Single(snapshot!.Wings);
            Assert.Equal("Alpha", wing.Name);
            Assert.Equal(["Scout", "Heavy"], wing.Squads.Select(squad => squad.Name));
            Assert.Equal(wing.Squads[1].SquadId, snapshot.AutoJoinSquadId);
            Assert.Equal("Fleet setup loaded", snapshot.Motd);
            Assert.True(snapshot.IsFreeMove);
            Assert.Equal(50, snapshot.MaxMemberCount);

            var invalidSetup = System.Text.Json.Nodes.JsonNode.Parse("""
                {
                  "wingsInfo": {
                    "first": { "wingName": "Must rollback", "wingIdx": 0, "squadNames": ["Changed"] }
                  },
                  "motd": "Must roll back",
                  "maxFleetSize": 999
                }
                """)!.AsObject();
            Assert.False(await store.ApplyFleetSetupAsync(fleetId, leader.CharacterId, invalidSetup));
            var afterRollback = await store.SnapshotAsync(fleetId);
            Assert.Equal("Alpha", Assert.Single(afterRollback!.Wings).Name);
            Assert.Equal("Fleet setup loaded", afterRollback.Motd);
            Assert.Equal(50, afterRollback.MaxMemberCount);
            Assert.Equal(["Scout", "Heavy"], afterRollback.Wings[0].Squads.Select(squad => squad.Name));
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

    [PgFact]
    public async Task Fleet_setup_and_advert_rpcs_forward_client_data_to_host_callbacks()
    {
        await using var rig = await Rig.CreateAsync();
        var leader = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(leader);
        var store = rig.FleetStore;
        var fleetId = await store.CreateAsync(leader.CharacterId);
        var setupCalls = new List<(long FleetId, long CharacterId, string Name, ClientSession Session)>();
        var createAdvertCalls = new List<(long FleetId, long CharacterId, PyValue Data, ClientSession Session)>();

        Task<PyValue?> LoadSetup(long id, long characterId, string name, ClientSession callbackSession, CancellationToken cancellationToken)
        {
            setupCalls.Add((id, characterId, name, callbackSession));
            return Task.FromResult<PyValue?>(null);
        }

        Task<PyValue?> CreateAdvert(long id, long characterId, PyValue data, ClientSession callbackSession, CancellationToken cancellationToken)
        {
            createAdvertCalls.Add((id, characterId, data, callbackSession));
            return Task.FromResult<PyValue?>(new PyStr("advert-persisted"));
        }

        var fleet = new Eve.Services.Space.FleetObjectService(
            store, () => Rig.ClockMs, loadFleetSetup: LoadSetup, createFleetAdvert: CreateAdvert);
        var advertData = new PyDict([]);
        var kwargs = new PyDict([
            new KeyValuePair<PyValue, PyValue>(new PyStr("adInfoData"), advertData)
        ]);

        try
        {
            Assert.Equal(new PyStr("advert-persisted"), await FleetObjectCallAsync(
                fleet, fleetId, session, "Init", [new PyInt(1234), new PyStr("Saved setup")], kwargs));
            var initSetup = Assert.Single(setupCalls);
            Assert.Equal((fleetId, leader.CharacterId, "Saved setup"), (initSetup.FleetId, initSetup.CharacterId, initSetup.Name));
            Assert.Same(session, initSetup.Session);
            var advert = Assert.Single(createAdvertCalls);
            Assert.Equal((fleetId, leader.CharacterId), (advert.FleetId, advert.CharacterId));
            Assert.Same(advertData, advert.Data);
            Assert.Same(session, advert.Session);

            Assert.Equal(PyNone.Instance, await FleetObjectCallAsync(
                fleet, fleetId, session, "LoadFleetSetup", [new PyStr("Second setup")]));
            Assert.Equal(["Saved setup", "Second setup"], setupCalls.Select(call => call.Name));

            var finderCalls = new List<(string Operation, long CharacterId, PyValue[] Args, ClientSession Session)>();
            Task<PyValue?> FleetFinder(string operation, long characterId, IReadOnlyList<PyValue> args,
                ClientSession callbackSession, CancellationToken cancellationToken)
            {
                finderCalls.Add((operation, characterId, [.. args], callbackSession));
                return Task.FromResult<PyValue?>(operation == "GetAvailableFleetAds"
                    ? new PyDict([])
                    : new PyStr(operation));
            }

            Eve.Services.IService proxy = new Eve.Services.Space.FleetProxyService(
                store, FleetFinder, _ => session);
            (string Method, PyValue[] Args)[] requests =
            [
                ("GetAvailableFleetAds", []),
                ("AddFleetFinderAdvert", [advertData]),
                ("UpdateFleetAdvertWithNewLeader", [new PyLong(leader.CharacterId + 1)]),
                ("RemoveFleetFinderAdvert", []),
                ("GetMyFleetFinderAdvert", []),
                ("UpdateAdvertInfo", [new PyStr("Fleet name"), new PyStr("Fleet description")]),
                ("UpdateAdvertAllowedEntities", [new PyList([new PyLong(leader.CharacterId + 1)])])
            ];

            for (var i = 0; i < requests.Length; i++)
            {
                var (method, args) = requests[i];
                var reply = await proxy.CallAsync(new Eve.Services.ServiceCall
                {
                    Method = method,
                    Args = args,
                    Session = session,
                    CallId = new PyInt(1)
                });
                if (method == "GetAvailableFleetAds")
                    Assert.IsType<PyDict>(reply);
                else
                    Assert.Equal(new PyStr(method), reply);

                Assert.Equal(method, finderCalls[i].Operation);
                Assert.Equal(leader.CharacterId, finderCalls[i].CharacterId);
                Assert.Equal(args, finderCalls[i].Args);
                Assert.Same(session, finderCalls[i].Session);
            }
            Assert.Equal(requests.Length, finderCalls.Count);
        }
        finally
        {
            if (fleetId > 0) await store.DisbandAsync(fleetId, leader.CharacterId);
        }
    }

    private static async Task<PyValue> FleetObjectCallAsync(
        Eve.Services.Space.FleetObjectService service,
        long fleetId,
        ClientSession session,
        string method,
        IReadOnlyList<PyValue> args,
        PyValue? kwargs = null)
    {
        var nestedCall = Eve.Services.Py.Tuple(
            new PyStr(method),
            new PyTuple(args),
            kwargs ?? PyNone.Instance);
        var reply = Assert.IsType<PyTuple>(await ((Eve.Services.IService)service).CallAsync(
            new Eve.Services.ServiceCall
            {
                Method = "MachoBindObject",
                Args = [new PyLong(fleetId), nestedCall],
                Session = session,
                CallId = new PyInt(1)
            }));
        return reply.Items[1];
    }

}
