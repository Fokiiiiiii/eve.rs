using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Eve.Crimewatch;
using Eve.Content;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Host;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Npc;
using Eve.Services;
using Eve.Services.Crimewatch;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;
using Eve.Universe;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

public sealed class NeedlejackActivationHostTests
{
    private const int NeedlejackGroupId = 4041;
    private const int CapacityAttributeId = 2832;
    private const int ActivityAttributeId = 3025;
    private const int CapitalSizeAttributeId = 1785;

    [PgFact]
    public async Task Host_registration_opens_one_owned_trace_before_moving_the_linked_fleet()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);
        var candidates = fixture.Systems.Systems
            .Where(system => system.Security <= 0 && system.RegionName != "Pochven" && system.Gates.Count > 0)
            .OrderBy(system => system.Id).ToArray();
        Assert.True(candidates.Length > 2);
        foreach (var mode in new[] { 0, 1 })
        {
            var run = await rig.CreateRun(enter: false);
            var session = await rig.ConnectPublic(run);
            var characterId = run.Data.CreatorCharacterId;
            var linkedRun = await rig.CreateRun(enter: false);
            var linkedSession = await rig.ConnectPublic(linkedRun);
            var linkedCharacterId = linkedRun.Data.CreatorCharacterId;
            var sourceSystemId = checked((int)session.GetInt("solarsystemid")!.Value);
            var activityCandidates = candidates.Where(system => system.Id != sourceSystemId).ToArray();
            Assert.True(activityCandidates.Length > 2);
            var activeSystem = activityCandidates[^1];
            var noiseDestination = activityCandidates.First(system => system.Id != activeSystem.Id).Id;
            var expectedDestination = mode == 0 ? noiseDestination : activeSystem.Id;
            var fleetId = mode + 1;
            await fixture.CrimewatchStore.SetSafetyAsync(characterId, SafetyLevel.Partial, rig.Now);
            await fixture.CrimewatchStore.SetSafetyAsync(linkedCharacterId, SafetyLevel.Partial, rig.Now);
            await AddFleetMemberAsync(rig, characterId, run.Data.CreatorShipId, fleetId, FleetStore.Leader);
            await AddFleetMemberAsync(rig, linkedCharacterId, linkedRun.Data.CreatorShipId, fleetId, FleetStore.Member);
            var filamentTypeId = await FilamentTypeAsync(rig, fixture.Dogma, mode);
            var filamentId = await CreateFilamentAsync(rig, characterId, run.Data.CreatorShipId, filamentTypeId, 2);
            if (mode == 0)
                await fixture.Bounties.RecordAsync(new BountyKill(characterId, activeSystem.Id, 0, 0, 1m), rig.Now);

            rig.Order.Clear();
            rig.ClientNotifications.Clear();
            rig.MessageOrder.Clear();
            var call = ActivateCall(session, filamentId, 10 + mode);
            Assert.Equal(PyNone.Instance, await fixture.Service.CallAsync(call));

            var opened = rig.Now;
            var trace = await TraceAsync(rig, session);
            Assert.Equal(53451, trace.TypeId);
            Assert.Equal(opened + (long)fixture.Dogma.Type(filamentTypeId)!.Attributes[5783] * 1000, trace.ActivateAtMs);
            Assert.Equal(sourceSystemId, session.GetInt("solarsystemid"));
            Assert.Equal(sourceSystemId, linkedSession.GetInt("solarsystemid"));
            Assert.Equal(1, (await rig.Items.GetAsync(filamentId))!.Quantity);
            Assert.Equal(new[] { "OnItemChange", "OnPvpTimerUpdate", "OnPvpTimerUpdate" }, rig.MessageOrder);
            AssertErrorCode(await Assert.ThrowsAsync<MachoWrappedException>(() => Jump(rig, session, trace)), 22);
            rig.Now = trace.ActivateAtMs;
            AssertErrorCode(await Assert.ThrowsAsync<MachoWrappedException>(() => Jump(rig, linkedSession, trace)), 3);
            foreach (var (blockedShip, blockedPilot) in new[]
            {
                (run.Data.CreatorShipId, characterId), (linkedRun.Data.CreatorShipId, linkedCharacterId),
            })
            {
                var before = fixture.Simulation!.Moves.Count;
                fixture.Simulation.ScrambledShipId = blockedShip;
                var refusal = await Assert.ThrowsAsync<MachoWrappedException>(() => Jump(rig, session, trace));
                AssertErrorCode(refusal, PvpFilamentJumpErrorCodes.ShipIsWarpScrambled);
                Assert.Equal(blockedPilot, Assert.Single(ErrorCharacterIds(refusal, PvpFilamentJumpErrorCodes.ShipIsWarpScrambled)));
                Assert.Equal(before, fixture.Simulation.Moves.Count);
                Assert.Equal(sourceSystemId, (await rig.Items.GetAsync(blockedShip))!.LocationId);
            }
            fixture.Simulation!.ScrambledShipId = null;
            Assert.Equal(PyNone.Instance, await Jump(rig, session, trace));
            Assert.Null(await new PgDeployedStore(rig.Source, rig.Schemas[4]).GetAsync(trace.DeployableId));
            AssertErrorCode(await Assert.ThrowsAsync<MachoWrappedException>(() => Jump(rig, session, trace)), 22);

            var ship = (await rig.Items.GetAsync(run.Data.CreatorShipId))!;
            var linkedShip = (await rig.Items.GetAsync(linkedRun.Data.CreatorShipId))!;
            var item = (await rig.Items.GetAsync(filamentId))!;
            var timer = await fixture.CrimewatchStore.StateOfAsync(characterId);
            var linkedTimer = await fixture.CrimewatchStore.StateOfAsync(linkedCharacterId);
            Assert.Equal(expectedDestination, ship.LocationId);
            Assert.Equal(expectedDestination, session.GetInt("solarsystemid"));
            Assert.Equal(expectedDestination, linkedShip.LocationId);
            Assert.Equal(expectedDestination, linkedSession.GetInt("solarsystemid"));
            Assert.Equal(1, item.Quantity);
            Assert.Equal(opened + CombatState.PvpDurationMs, timer.PvpUntilMs);
            Assert.Equal(expectedDestination, timer.SolarSystemId);
            Assert.Equal(opened + CombatState.PvpDurationMs, linkedTimer.PvpUntilMs);
            Assert.Equal(expectedDestination, linkedTimer.SolarSystemId);
            Assert.Equal(new[] { "OnItemChange", "OnItemChange", "SessionChange", "OnItemChange", "SessionChange" }, rig.Order.Take(5));
            Assert.Equal("OnItemChange", rig.ClientNotifications[0]);
            Assert.Equal(new[] { "OnItemChange", "OnPvpTimerUpdate", "OnPvpTimerUpdate",
                "OnItemChange", "SessionChange", "OnItemChange", "SessionChange" }, rig.MessageOrder);
            Assert.Equal((ulong)linkedSession.SessionId, fixture.Simulation!.PositionSessions[linkedShip.Id]);
        }
    }

    [PgFact]
    public async Task Restored_trace_keeps_its_deadlines_and_rejects_out_of_range_and_expired_component_calls()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);
        var run = await rig.CreateRun(enter: false);
        var session = await rig.ConnectPublic(run);
        var owner = run.Data.CreatorCharacterId;
        var ship = run.Data.CreatorShipId;
        await AddFleetMemberAsync(rig, owner, ship);
        await fixture.CrimewatchStore.SetSafetyAsync(owner, SafetyLevel.Partial, rig.Now);
        var type = await FilamentTypeAsync(rig, fixture.Dogma, 0);
        var item = await CreateFilamentAsync(rig, owner, ship, type, 1);
        await fixture.Service.CallAsync(ActivateCall(session, item, 81));
        var trace = await TraceAsync(rig, session);
        var sim = fixture.Simulation!;
        Assert.Equal(trace.DeployableId, Assert.Single(sim.Traces).DeployableId);
        Assert.Equal(new SimSlimInt(Py.FileTimeFromUnixMs(trace.ExpiresAtMs)), sim.Fields["component_decay"]);
        Assert.Equal(new SimSlimBool(false), Assert.IsType<SimSlimTuple>(sim.Fields["component_activate"]).Items[0]);
        sim.Traces.Clear();
        sim.Fields.Clear();
        var store = new PgDeployedStore(rig.Source, rig.Schemas[4]);
        using (var containers = new SpaceContainers((ISimulation)rig.Simulator, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.Schemas[4]), new EventBusFacts(rig.Foundations.Events), fixture.Dogma,
            rig.Space, () => rig.Now, deployed: store, scheduler: rig.Foundations.Scheduler, source: rig.Source))
        {
            rig.Now = trace.ActivateAtMs - 1;
            await containers.RestoreDeployedAsync(trace.SolarSystemId);
            Assert.Equal((double)(trace.ExpiresAtMs - rig.Now), Assert.Single(sim.Traces).LifetimeMs);
            Assert.Equal(new SimSlimInt(Py.FileTimeFromUnixMs(trace.ActivateAtMs)),
                Assert.IsType<SimSlimTuple>(sim.Fields["component_activate"]).Items[1]);
            rig.Now++;
            await containers.AnchorAsync(trace.DeployableId);
            Assert.Equal(new SimSlimBool(true), Assert.IsType<SimSlimTuple>(sim.Fields["component_activate"]).Items[0]);
        }
        var park = new BeyonceService(rig.Space, () => rig.Now);
        var binding = Assert.IsType<PyTuple>(await park.MachoBindObject(new ServiceCall
        {
            Session = session, Method = "MachoBindObject", Args = [new PyInt(trace.SolarSystemId), PyNone.Instance],
        }));
        var stream = Assert.IsType<PySubStream>(Assert.IsType<PySubStruct>(binding.Items[0]).Value);
        var oid = Assert.IsType<PyStr>(Assert.IsType<PyTuple>(stream.Decoded).Items[0]).Value;
        Task<PyValue> Traverse() => park.CallComponentFromClient(new ServiceCall
        {
            Session = session, Method = "CallComponentFromClient", BoundObjectId = oid,
            Args = [new PyLong(trace.DeployableId), new PyStr("filamentSpoolup"), new PyStr("JumpThroughRandomFilamentGate")],
        }).AsTask();
        sim.Positions[ship] = [trace.Position[0] + 20_000, trace.Position[1], trace.Position[2]];
        AssertErrorCode(await Assert.ThrowsAsync<MachoWrappedException>(Traverse), 25);
        sim.Positions[ship] = trace.Position;
        rig.Now = trace.ExpiresAtMs;
        AssertErrorCode(await Assert.ThrowsAsync<MachoWrappedException>(Traverse), 22);
        using var sweep = new SpaceContainers((ISimulation)rig.Simulator, rig.Ships, rig.Items, rig.SpaceItems,
            new PgWorkCycleLedger(rig.Source, rig.Schemas[4]), new EventBusFacts(rig.Foundations.Events), fixture.Dogma,
            rig.Space, () => rig.Now, deployed: store);
        await sweep.ExpireDueAsync(rig.Now);
        Assert.Null(await store.GetAsync(trace.DeployableId));
        Assert.Empty(sim.Moves);
    }

    [PgFact]
    public async Task Host_rejects_a_cloaked_activator_and_cloaked_linked_fleet_member()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);
        var cloakHullTypeId = rig.Catalog.AllowedShipTypeIdsByMode[AbyssalGameMode.SoloCruiser].Order().First();
        var activatorRun = await rig.CreateRun(enter: false, shipTypeId: cloakHullTypeId);
        var linkedRun = await rig.CreateRun(enter: false, shipTypeId: cloakHullTypeId);
        var activatorCharacterId = activatorRun.Data.CreatorCharacterId;
        var linkedCharacterId = linkedRun.Data.CreatorCharacterId;
        var activatorCloak = await AddCloakModuleAsync(rig, activatorCharacterId, activatorRun.Data.CreatorShipId);
        var linkedCloak = await AddCloakModuleAsync(rig, linkedCharacterId, linkedRun.Data.CreatorShipId);
        var activator = await rig.ConnectPublic(activatorRun);
        var linked = await rig.ConnectPublic(linkedRun);

        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(activator, activatorCloak, "cloakingPrototype", 0, 1, CancellationToken.None));
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(linked, linkedCloak, "cloakingPrototype", 0, 1, CancellationToken.None));
        Assert.Equal(2, fixture.Simulation!.Activations.Count);
        Assert.All(fixture.Simulation.Activations, effect => Assert.IsType<SimAction.Cloak>(effect.Action));
        Assert.True(rig.Space.IsCloaked(activator));
        Assert.True(rig.Space.IsCloaked(linked));

        await fixture.CrimewatchStore.SetSafetyAsync(activatorCharacterId, SafetyLevel.Partial, rig.Now);
        await fixture.CrimewatchStore.SetSafetyAsync(linkedCharacterId, SafetyLevel.Partial, rig.Now);
        await AddFleetMemberAsync(rig, activatorCharacterId, activatorRun.Data.CreatorShipId, 4, FleetStore.Leader);
        await AddFleetMemberAsync(rig, linkedCharacterId, linkedRun.Data.CreatorShipId, 4, FleetStore.Member);
        fixture.Simulation!.Positions[activatorRun.Data.CreatorShipId] = [10, 20, 30];
        fixture.Simulation.Positions[linkedRun.Data.CreatorShipId] = [10, 20, 30];
        var filamentTypeId = await FilamentTypeAsync(rig, fixture.Dogma, 0);
        var filamentId = await CreateFilamentAsync(rig, activatorCharacterId, activatorRun.Data.CreatorShipId, filamentTypeId, 1);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            fixture.Service.CallAsync(ActivateCall(activator, filamentId, 15)).AsTask());

        AssertErrorCode(error, 15);
        Assert.Equal(new[] { activatorCharacterId, linkedCharacterId }, ErrorCharacterIds(error, 15));
        Assert.Equal(1, (await rig.Items.GetAsync(filamentId))!.Quantity);
        Assert.Equal(0, await ActivationCountAsync(rig));
    }

    [PgFact]
    public async Task Host_uses_the_lowest_sde_system_id_when_no_pending_activity_is_recorded()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);
        var run = await rig.CreateRun(enter: false);
        var session = await rig.ConnectPublic(run);
        var characterId = run.Data.CreatorCharacterId;
        var candidates = fixture.Systems.Systems
            .Where(system => system.Id != run.Data.SpaceLocationId && system.Security <= 0 &&
                system.RegionName != "Pochven" && system.Gates.Count > 0)
            .OrderBy(system => system.Id).ToArray();
        Assert.NotEmpty(candidates);
        await fixture.CrimewatchStore.SetSafetyAsync(characterId, SafetyLevel.Partial, rig.Now);
        await AddFleetMemberAsync(rig, characterId, run.Data.CreatorShipId);
        var filamentTypeId = await FilamentTypeAsync(rig, fixture.Dogma, 1);
        var filamentId = await CreateFilamentAsync(rig, characterId, run.Data.CreatorShipId, filamentTypeId, 1);

        Assert.Equal(PyNone.Instance, await fixture.Service.CallAsync(ActivateCall(session, filamentId, 20)));

        var trace = await TraceAsync(rig, session);
        rig.Now = trace.ActivateAtMs;
        await Jump(rig, session, trace);
        Assert.Equal(candidates[0].Id, session.GetInt("solarsystemid"));
        Assert.Null(await rig.Items.GetAsync(filamentId));
    }

    [PgFact]
    public async Task Host_rejects_unfleeted_green_safety_and_active_capsuleer_timer_without_consuming()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);
        var run = await rig.CreateRun(enter: false);
        var session = await rig.ConnectPublic(run);
        var characterId = run.Data.CreatorCharacterId;
        var filamentTypeId = await FilamentTypeAsync(rig, fixture.Dogma, 0);
        var filamentId = await CreateFilamentAsync(rig, characterId, run.Data.CreatorShipId, filamentTypeId, 2);
        var callId = 30;

        var noFleet = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            fixture.Service.CallAsync(ActivateCall(session, filamentId, callId++)).AsTask());
        AssertErrorCode(noFleet, 23);

        await AddFleetMemberAsync(rig, characterId, run.Data.CreatorShipId);
        var greenSafety = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            fixture.Service.CallAsync(ActivateCall(session, filamentId, callId++)).AsTask());
        AssertErrorCode(greenSafety, 9);

        await fixture.CrimewatchStore.SetSafetyAsync(characterId, SafetyLevel.Partial, rig.Now);
        await fixture.CrimewatchStore.UpdateAsync(characterId,
            state => state with { PvpUntilMs = rig.Now + 60_000 }, rig.Now);
        var activeSystem = fixture.Systems.Systems.First(system => system.Id != run.Data.SpaceLocationId &&
            system.Security <= 0 && system.RegionName != "Pochven" && system.Gates.Count > 0);
        await fixture.Bounties.RecordAsync(new BountyKill(characterId, activeSystem.Id, 0, 0, 1m), rig.Now);
        var activeTimer = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            fixture.Service.CallAsync(ActivateCall(session, filamentId, callId)).AsTask());
        AssertErrorCode(activeTimer, 8);
        Assert.Equal(2, (await rig.Items.GetAsync(filamentId))!.Quantity);
        Assert.Equal(0, await ActivationCountAsync(rig));
    }

    [PgFact]
    public async Task Host_rejects_capital_hulls_and_fleets_above_the_sde_candidate_limit()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);

        var capitalTypeId = await CapitalShipTypeAsync(rig, fixture.Dogma);
        var capitalRun = await rig.CreateRun(enter: false, shipTypeId: capitalTypeId);
        var capitalSession = await rig.ConnectPublic(capitalRun);
        var capitalCharacterId = capitalRun.Data.CreatorCharacterId;
        var capitalFilamentTypeId = await FilamentTypeAsync(rig, fixture.Dogma, 0);
        var capitalFilamentId = await CreateFilamentAsync(rig, capitalCharacterId, capitalRun.Data.CreatorShipId, capitalFilamentTypeId, 1);
        await fixture.CrimewatchStore.SetSafetyAsync(capitalCharacterId, SafetyLevel.Partial, rig.Now);
        await AddFleetMemberAsync(rig, capitalCharacterId, capitalRun.Data.CreatorShipId);

        var capital = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            fixture.Service.CallAsync(ActivateCall(capitalSession, capitalFilamentId, 42)).AsTask());

        AssertErrorCode(capital, 4);
        Assert.Equal(1, (await rig.Items.GetAsync(capitalFilamentId))!.Quantity);

        var filamentTypeId = await FilamentTypeAsync(rig, fixture.Dogma, 0);
        var maximumShips = checked((int)fixture.Dogma.Type(filamentTypeId)!.Attributes[CapacityAttributeId]);
        var fleet = new List<(AbyssalRunState Run, ClientSession Session)>();
        for (var i = 0; i <= maximumShips; i++)
        {
            var run = await rig.CreateRun(enter: false);
            fleet.Add((run, await rig.ConnectPublic(run)));
        }
        for (var i = 0; i < fleet.Count; i++)
        {
            var run = fleet[i].Run;
            await fixture.CrimewatchStore.SetSafetyAsync(run.Data.CreatorCharacterId, SafetyLevel.Partial, rig.Now);
            await AddFleetMemberAsync(rig, run.Data.CreatorCharacterId, run.Data.CreatorShipId, 2,
                i == 0 ? FleetStore.Leader : FleetStore.Member);
        }

        var filamentId = await CreateFilamentAsync(rig, fleet[0].Run.Data.CreatorCharacterId,
            fleet[0].Run.Data.CreatorShipId, filamentTypeId, 1);
        var overCapacity = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            fixture.Service.CallAsync(ActivateCall(fleet[0].Session, filamentId, 43)).AsTask());

        Assert.Equal(PyList.Of(PyList.Of(new PyInt(24), PyList.Of(new PyInt(maximumShips)))), ErrorValue(overCapacity, "errors"));
        Assert.Equal(1, (await rig.Items.GetAsync(filamentId))!.Quantity);
        Assert.Equal(0, await ActivationCountAsync(rig));
        Assert.Empty(fixture.Simulation!.Moves);
        foreach (var (run, _) in fleet)
            Assert.Equal(0, (await fixture.CrimewatchStore.StateOfAsync(run.Data.CreatorCharacterId)).PvpUntilMs);
    }

    [PgFact]
    public async Task Host_rejects_activation_within_one_thousand_kilometers_of_a_station()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);
        var run = await rig.CreateRun(enter: false);
        var session = await rig.ConnectPublic(run);
        var characterId = run.Data.CreatorCharacterId;
        var shipId = run.Data.CreatorShipId;
        var sourceSystemId = checked((int)session.GetInt("solarsystemid")!.Value);
        var station = rig.Stations.InSystem(sourceSystemId).First();
        fixture.Simulation!.Positions[shipId] = [station.X, station.Y, station.Z];
        var filamentTypeId = await FilamentTypeAsync(rig, fixture.Dogma, 0);
        var filamentId = await CreateFilamentAsync(rig, characterId, shipId, filamentTypeId, 1);
        await fixture.CrimewatchStore.SetSafetyAsync(characterId, SafetyLevel.Partial, rig.Now);
        await AddFleetMemberAsync(rig, characterId, shipId);

        var proximity = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            fixture.Service.CallAsync(ActivateCall(session, filamentId, 40)).AsTask());

        AssertErrorCode(proximity, 7);
        Assert.Equal(1, (await rig.Items.GetAsync(filamentId))!.Quantity);
        Assert.Equal(0, await ActivationCountAsync(rig));
    }

    [PgFact]
    public async Task Host_applies_the_proximity_limit_to_the_activating_pilot_only()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);
        var run = await rig.CreateRun(enter: false);
        var session = await rig.ConnectPublic(run);
        var linkedRun = await rig.CreateRun(enter: false);
        var linkedSession = await rig.ConnectPublic(linkedRun);
        var characterId = run.Data.CreatorCharacterId;
        var linkedCharacterId = linkedRun.Data.CreatorCharacterId;
        var shipId = run.Data.CreatorShipId;
        var linkedShipId = linkedRun.Data.CreatorShipId;
        var sourceSystemId = checked((int)session.GetInt("solarsystemid")!.Value);
        var station = rig.Stations.InSystem(sourceSystemId).First();
        fixture.Simulation!.Positions[shipId] = [station.X + 1_002_000, station.Y, station.Z];
        fixture.Simulation.Positions[linkedShipId] = [station.X + 996_000, station.Y, station.Z];
        await fixture.CrimewatchStore.SetSafetyAsync(characterId, SafetyLevel.Partial, rig.Now);
        await fixture.CrimewatchStore.SetSafetyAsync(linkedCharacterId, SafetyLevel.Partial, rig.Now);
        await AddFleetMemberAsync(rig, characterId, shipId, 3, FleetStore.Leader);
        await AddFleetMemberAsync(rig, linkedCharacterId, linkedShipId, 3, FleetStore.Member);
        var filamentTypeId = await FilamentTypeAsync(rig, fixture.Dogma, 0);
        var filamentId = await CreateFilamentAsync(rig, characterId, shipId, filamentTypeId, 1);

        Assert.Equal(PyNone.Instance, await fixture.Service.CallAsync(ActivateCall(session, filamentId, 41)));

        var trace = await TraceAsync(rig, session);
        rig.Now = trace.ActivateAtMs;
        await Jump(rig, session, trace);
        Assert.Equal(session.GetInt("solarsystemid"), linkedSession.GetInt("solarsystemid"));
        Assert.NotEqual(sourceSystemId, session.GetInt("solarsystemid"));
        Assert.Equal((ulong)linkedSession.SessionId, fixture.Simulation.PositionSessions[linkedShipId]);
    }

    [PgFact]
    public async Task Host_serializes_concurrent_retries_and_consumes_the_filament_once()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);
        var run = await rig.CreateRun(enter: false);
        var session = await rig.ConnectPublic(run);
        var characterId = run.Data.CreatorCharacterId;
        var filamentTypeId = await FilamentTypeAsync(rig, fixture.Dogma, 1);
        var filamentId = await CreateFilamentAsync(rig, characterId, run.Data.CreatorShipId, filamentTypeId, 2);
        await fixture.CrimewatchStore.SetSafetyAsync(characterId, SafetyLevel.Partial, rig.Now);
        await AddFleetMemberAsync(rig, characterId, run.Data.CreatorShipId);
        var destination = fixture.Systems.Systems.First(system => system.Id != run.Data.SpaceLocationId &&
            system.Security <= 0 && system.RegionName != "Pochven" && system.Gates.Count > 0);
        await fixture.Bounties.RecordAsync(new BountyKill(characterId, destination.Id, 0, 0, 1m), rig.Now);

        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Simulation!.MoveEntered = entered;
        fixture.Simulation.MoveRelease = release;
        var call = ActivateCall(session, filamentId, 46);
        await Task.WhenAll(fixture.Service.CallAsync(call).AsTask(), fixture.Service.CallAsync(call).AsTask());
        var trace = await TraceAsync(rig, session);
        rig.Now = trace.ActivateAtMs;
        var first = Jump(rig, session, trace);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = Jump(rig, session, trace);
        try
        {
            AssertErrorCode(await Assert.ThrowsAsync<MachoWrappedException>(() => second), 22);
            Assert.Single(fixture.Simulation.Moves);
        }
        finally
        {
            release.TrySetResult(true);
        }
        Assert.Equal(PyNone.Instance, await first);
        Assert.Single(fixture.Simulation.Moves);
        Assert.Equal(1, (await rig.Items.GetAsync(filamentId))!.Quantity);
        Assert.Equal(1, await ActivationCountAsync(rig));
        Assert.Equal(destination.Id, session.GetInt("solarsystemid"));
    }

    [PgFact]
    public async Task Host_retries_lost_simulation_replies_and_keeps_the_timer_across_restart_and_expiry()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);
        var run = await rig.CreateRun(enter: false);
        var session = await rig.ConnectPublic(run);
        var sessionClosed = false;
        session.Closed += () => sessionClosed = true;
        var characterId = run.Data.CreatorCharacterId;
        var filamentTypeId = await FilamentTypeAsync(rig, fixture.Dogma, 0);
        var filamentId = await CreateFilamentAsync(rig, characterId, run.Data.CreatorShipId, filamentTypeId, 2);
        await fixture.CrimewatchStore.SetSafetyAsync(characterId, SafetyLevel.Partial, rig.Now);
        await AddFleetMemberAsync(rig, characterId, run.Data.CreatorShipId);
        var activeSystem = fixture.Systems.Systems
            .First(system => system.Id != run.Data.SpaceLocationId && system.Security <= 0 &&
                system.RegionName != "Pochven" && system.Gates.Count > 0);
        await fixture.Bounties.RecordAsync(new BountyKill(characterId, activeSystem.Id, 0, 0, 1m), rig.Now);

        var call = ActivateCall(session, filamentId, 45);
        rig.Simulator.DropNextPublicMoveReply = true;
        PyValue? activationResult = null;
        var activationFailure = await Record.ExceptionAsync(async () => activationResult = await fixture.Service.CallAsync(call));
        Assert.True(activationFailure is null,
            $"activation failed after commit: {activationFailure}; source={rig.Space.SolarSystemOf(session)}; " +
            $"session={session.GetInt("solarsystemid")}; problems={string.Join(" | ", rig.Problems)}");
        Assert.Equal(PyNone.Instance, activationResult);
        Assert.Equal(1, (await rig.Items.GetAsync(filamentId))!.Quantity);
        var started = rig.Now;
        var trace = await TraceAsync(rig, session);
        rig.Now = trace.ActivateAtMs;
        await Jump(rig, session, trace);
        Assert.True(!sessionClosed, "The public session closed after a lost simulation reply.");

        var committedDestination = await ActivationDestinationAsync(rig);
        var committedShip = (await rig.Items.GetAsync(run.Data.CreatorShipId))!;
        var committedCharacter = (await rig.Characters.GetAsync(characterId))!;
        Assert.Equal((committedDestination, committedDestination), (committedShip.LocationId, committedCharacter.SolarSystemId));
        await rig.Foundations.Scheduler.RunDueAsync();
        Assert.False(rig.Simulator.DropNextPublicMoveReply);
        var moves = fixture.Simulation!.Moves.ToArray();
        Assert.Equal(2, moves.Length);
        Assert.Equal(moves[0].OperationId, moves[1].OperationId);
        Assert.Equal(committedDestination, moves[0].Destination.LocationId);
        Assert.Equal(moves[0].Destination, moves[1].Destination);
        Assert.Equal(committedDestination, session.GetInt("solarsystemid"));
        Assert.Equal(committedDestination, rig.Space.SolarSystemOf(session));
        var snapshot = await rig.Ships.LoadAsync(characterId);
        Assert.NotNull(snapshot);
        Assert.Equal((committedDestination, CharacterShips.InSpaceFlag), (snapshot.Ship.LocationId, snapshot.Ship.Flag));
        var persisted = await fixture.CrimewatchStore.StateOfAsync(characterId);
        Assert.Equal(started + CombatState.PvpDurationMs, persisted.PvpUntilMs);

        PyValue? retryResult = null;
        var retryFailure = await Record.ExceptionAsync(async () => retryResult = await fixture.Service.CallAsync(call));
        Assert.True(retryFailure is null,
            $"retry failed: {retryFailure}; moves={fixture.Simulation.Moves.Count}; source={rig.Space.SolarSystemOf(session)}; " +
            $"session={session.GetInt("solarsystemid")}; problems={string.Join(" | ", rig.Problems)}");
        Assert.Equal(PyNone.Instance, retryResult);
        Assert.Equal(1, (await rig.Items.GetAsync(filamentId))!.Quantity);
        Assert.Equal(1, await ActivationCountAsync(rig));

        fixture.RestartCrimewatch(rig);
        rig.ClientNotifications.Clear();
        await fixture.CrimewatchRuntime.SyncAsync(characterId);
        Assert.Contains("OnPvpTimerUpdate", rig.ClientNotifications);
        rig.Now = persisted.PvpUntilMs + 1;
        rig.ClientNotifications.Clear();
        await fixture.CrimewatchRuntime.SyncAsync(characterId);
        Assert.Contains("OnPvpTimerUpdate", rig.ClientNotifications);
        Assert.Equal(1, (await rig.Items.GetAsync(filamentId))!.Quantity);
    }

    [PgFact]
    public async Task A_failed_fleet_move_does_not_block_the_other_pilot_and_the_scheduler_finishes_it()
    {
        await using var rig = await AbyssalHostFlowTests.Rig.Create();
        using var fixture = await SetupAsync(rig);
        var first = await rig.CreateRun(enter: false);
        var leader = await rig.ConnectPublic(first);
        var second = await rig.CreateRun(enter: false);
        var member = await rig.ConnectPublic(second);
        var owner = first.Data.CreatorCharacterId;
        var wingman = second.Data.CreatorCharacterId;
        var source = leader.GetInt("solarsystemid");
        await fixture.CrimewatchStore.SetSafetyAsync(owner, SafetyLevel.Partial, rig.Now);
        await fixture.CrimewatchStore.SetSafetyAsync(wingman, SafetyLevel.Partial, rig.Now);
        await AddFleetMemberAsync(rig, owner, first.Data.CreatorShipId, role: FleetStore.Leader);
        await AddFleetMemberAsync(rig, wingman, second.Data.CreatorShipId, role: FleetStore.Member);
        var filament = await CreateFilamentAsync(rig, owner, first.Data.CreatorShipId, await FilamentTypeAsync(rig, fixture.Dogma, 0), 1);
        await fixture.Service.CallAsync(ActivateCall(leader, filament, 76));
        var trace = await TraceAsync(rig, leader);
        rig.Now = trace.ActivateAtMs;
        fixture.Simulation!.FailNextMoveOf = first.Data.CreatorShipId;

        Assert.Equal(PyNone.Instance, await Jump(rig, leader, trace));
        var destination = await ActivationDestinationAsync(rig);
        Assert.Equal(source, leader.GetInt("solarsystemid"));
        Assert.Equal(destination, member.GetInt("solarsystemid"));
        Assert.Equal(destination, (await rig.Items.GetAsync(first.Data.CreatorShipId))!.LocationId);

        await rig.Foundations.Scheduler.RunDueAsync();
        Assert.Equal(destination, leader.GetInt("solarsystemid"));
        Assert.Equal(destination, (await fixture.CrimewatchStore.StateOfAsync(owner)).SolarSystemId);
        var attempts = fixture.Simulation.Moves.Where(move => move.ShipId == first.Data.CreatorShipId).ToArray();
        Assert.Equal(2, attempts.Length);
        Assert.Equal(attempts[0].OperationId, attempts[1].OperationId);
        Assert.Single(fixture.Simulation.Moves, move => move.ShipId == second.Data.CreatorShipId);
    }

    private static async Task<DeployedRecord> TraceAsync(AbyssalHostFlowTests.Rig rig, ClientSession session) =>
        Assert.Single(await new PgDeployedStore(rig.Source, rig.Schemas[4]).InSystemAsync((int)session.GetInt("solarsystemid")!),
            record => record.Kind == SpaceContainers.FilamentTraceKind && record.OwnerId == session.CharacterId);

    private static Task<PyValue> Jump(AbyssalHostFlowTests.Rig rig, ClientSession session, DeployedRecord trace) =>
        rig.Space.JumpThroughFilament!(session, trace.DeployableId, CancellationToken.None);

    private static async Task<ActivationFixture> SetupAsync(AbyssalHostFlowTests.Rig rig)
    {
        var spaceSchema = rig.Schemas[4];
        var structureSchema = rig.Schemas[11];
        var bountySchema = rig.Schemas[12];
        await NeedlejackActivation.MigrateAsync(rig.Source, spaceSchema);
        await StructureStore.MigrateAsync(rig.Source, structureSchema);
        await PgBountyStore.MigrateAsync(rig.Source, bountySchema);

        var crimewatchStore = new PgCrimewatchStore(rig.Source, rig.Schemas[10]);
        var runtime = new CrimewatchRuntime(crimewatchStore, rig.Sessions, () => rig.Now, new CrimewatchCallbackStub());
        var systems = await SolarSystemCatalog.LoadAsync(rig.Sde);
        var dogma = await DogmaStatic.LoadAsync(rig.Sde);
        var fixture = new ActivationFixture(crimewatchStore, runtime, systems, dogma,
            new PgBountyStore(rig.Source, null!, bountySchema));
        SetHostField(rig.Host, "spaceSchema", spaceSchema);
        SetHostField(rig.Host, "solarSystems", systems);
        SetHostField(rig.Host, "structureStore", new StructureStore(rig.Source, structureSchema));
        SetHostField(rig.Host, "deployedStore", new PgDeployedStore(rig.Source, spaceSchema));
        SetHostField(rig.Host, "bountyStore", fixture.Bounties);
        SetHostField(rig.Host, "crimewatchStore", crimewatchStore);
        SetHostField(rig.Host, "crimewatchRuntime", runtime);
        SetHostField(rig.Host, "now", (Func<long>)(() => rig.Now));
        var guestField = typeof(CharacterServicesComposition).GetField("stationGuestLedger", BindingFlags.Instance | BindingFlags.NonPublic)!;
        guestField.SetValue(rig.Host, RuntimeHelpers.GetUninitializedObject(guestField.FieldType));
        var simulation = DispatchProxy.Create<ISimulation, NeedlejackSimulation>();
        fixture.Simulation = (NeedlejackSimulation)(object)simulation;
        rig.Simulator.Inner = simulation;
        var spaceRpc = typeof(CharacterServicesComposition).GetMethod("SpaceRpc", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var services = Assert.IsAssignableFrom<IReadOnlyList<IService>>(spaceRpc.Invoke(rig.Host, null));
        fixture.Service = Assert.Single(services, service => service.Name == "randomJumpMgr");
        return fixture;
    }

    private static void SetHostField(CharacterServicesComposition host, string name, object value) =>
        typeof(CharacterServicesComposition).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, value);

    private static async Task<int> FilamentTypeAsync(AbyssalHostFlowTests.Rig rig, DogmaStatic dogma, int mode)
    {
        var rows = await rig.Sde.ReadAsync("types", cancellationToken: CancellationToken.None);
        await dogma.EnsureTypesAsync(rows.Where(row => row.Doc.GetProperty("groupID").GetInt32() == NeedlejackGroupId)
            .Select(row => (int)row.Key));
        foreach (var row in rows)
        {
            if (row.Doc.GetProperty("groupID").GetInt32() != NeedlejackGroupId) continue;
            var type = dogma.Type((int)row.Key);
            if (type is not null && type.Attributes.TryGetValue(CapacityAttributeId, out var capacity) && capacity > 0 &&
                type.Attributes.TryGetValue(ActivityAttributeId, out var activity) && activity == mode)
                return (int)row.Key;
        }
        throw new InvalidOperationException($"The pinned SDE has no Needlejack type for activity mode {mode}.");
    }

    private static async Task<int> CapitalShipTypeAsync(AbyssalHostFlowTests.Rig rig, DogmaStatic dogma)
    {
        var groups = await rig.Sde.ReadAsync("groups", cancellationToken: CancellationToken.None);
        var shipGroupIds = groups.Where(row => row.Doc.TryGetProperty("categoryID", out var category) && category.GetInt32() == 6)
            .Select(row => (int)row.Key).ToHashSet();
        var rows = await rig.Sde.ReadAsync("types", cancellationToken: CancellationToken.None);
        var shipTypeIds = rows.Where(row => row.Doc.TryGetProperty("groupID", out var group) && shipGroupIds.Contains(group.GetInt32()))
            .Select(row => (int)row.Key).ToArray();
        await dogma.EnsureTypesAsync(shipTypeIds);
        var capitalTypeId = shipTypeIds.FirstOrDefault(typeId => dogma.Type(typeId) is { CategoryId: 6 } hull &&
            hull.Attributes.TryGetValue(CapitalSizeAttributeId, out var capitalSize) && capitalSize > 0);
        if (capitalTypeId <= 0)
            throw new InvalidOperationException("The pinned SDE has no ship with a positive capital-size attribute.");
        return capitalTypeId;
    }

    private static async Task<long> AddCloakModuleAsync(AbyssalHostFlowTests.Rig rig, long characterId, long shipId)
    {
        long moduleId = 0;
        await rig.Transaction(async (connection, transaction) =>
        {
            moduleId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(11370, characterId, shipId, Slots.HighFirst, 1, Singleton: true));
            await new PgModuleStateStore(rig.Source, rig.Schemas[3]).SetAsync(
                connection, transaction, moduleId, ItemState.Online);
        });
        return moduleId;
    }

    private static async Task<long> CreateFilamentAsync(AbyssalHostFlowTests.Rig rig, long characterId, long shipId, int typeId, long quantity)
    {
        long itemId = 0;
        await rig.Transaction(async (connection, transaction) =>
            itemId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(typeId, characterId, shipId, CharacterShips.CargoFlag, quantity)));
        return itemId;
    }

    private static Task AddFleetMemberAsync(
        AbyssalHostFlowTests.Rig rig, long characterId, long shipId, int fleetId = 1, int role = FleetStore.Leader) =>
        rig.Transaction(async (connection, transaction) =>
        {
            await using (var fleet = new NpgsqlCommand($"INSERT INTO {rig.Schemas[9]}.fleets (fleet_id) VALUES ($1) ON CONFLICT DO NOTHING", connection, transaction))
            {
                fleet.Parameters.AddWithValue(fleetId);
                await fleet.ExecuteNonQueryAsync();
            }
            var ship = (await rig.Items.GetAsync(shipId))!;
            await using var member = new NpgsqlCommand($"""
                INSERT INTO {rig.Schemas[9]}.fleet_members (
                    fleet_id, character_id, wing_id, squad_id, role, job, accepts_fleet_warp,
                    accepts_conduit_jumps, accepts_fleet_regroups, ship_type_id, joined_at)
                VALUES ($1, $2, -1, -1, $3, 0, true, true, true, $4, 0)
                """, connection, transaction);
            member.Parameters.AddWithValue(fleetId);
            member.Parameters.AddWithValue(characterId);
            member.Parameters.AddWithValue((short)role);
            member.Parameters.AddWithValue(ship.TypeId);
            await member.ExecuteNonQueryAsync();
        });

    private static ServiceCall ActivateCall(ClientSession session, long itemId, long callId) => new()
    {
        Method = "ActivateRandomJumpFilament",
        Args = [new PyLong(itemId)],
        CallId = new PyLong(callId),
        Session = session,
    };

    private static async Task<long> ActivationCountAsync(AbyssalHostFlowTests.Rig rig)
    {
        await using var command = rig.Source.CreateCommand($"SELECT count(*) FROM {rig.Schemas[4]}.needlejack_activations");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<int> ActivationDestinationAsync(AbyssalHostFlowTests.Rig rig)
    {
        await using var command = rig.Source.CreateCommand($"SELECT destination_system_id FROM {rig.Schemas[4]}.needlejack_activations");
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static long[] ErrorCharacterIds(MachoWrappedException error, int code)
    {
        var errors = Assert.IsType<PyList>(ErrorValue(error, "errors"));
        return errors.Items.Select(value => Assert.IsType<PyList>(value))
            .Where(row => row.Items[0] == new PyInt(code))
            .Select(row => Assert.IsType<PyLong>(Assert.Single(Assert.IsType<PyList>(row.Items[1]).Items)).Value)
            .ToArray();
    }

    private static void AssertErrorCode(MachoWrappedException error, int expected)
    {
        Assert.Equal("RandomJumpError", error.Error.UserErrorMessage);
        var errors = Assert.IsType<PyList>(ErrorValue(error, "errors"));
        var first = Assert.IsType<PyList>(errors.Items[0]);
        Assert.Equal(new PyInt(expected), first.Items[0]);
        Assert.IsType<PyList>(first.Items[1]);
    }

    private static PyValue ErrorValue(MachoWrappedException error, string name)
    {
        var payload = Assert.IsType<PyObjectEx>(error.Error.Payload);
        var header = Assert.IsType<PyTuple>(payload.Header);
        var args = Assert.IsType<PyTuple>(header.Items[1]);
        var values = Assert.IsType<PyDict>(args.Items[1]);
        return Assert.Single(values.Entries, entry => entry.Key == new PyStr(name)).Value;
    }

    private sealed class ActivationFixture(
        PgCrimewatchStore crimewatchStore,
        CrimewatchRuntime crimewatchRuntime,
        SolarSystemCatalog systems,
        DogmaStatic dogma,
        PgBountyStore bounties) : IDisposable
    {
        public PgCrimewatchStore CrimewatchStore { get; } = crimewatchStore;
        public CrimewatchRuntime CrimewatchRuntime { get; private set; } = crimewatchRuntime;
        public SolarSystemCatalog Systems { get; } = systems;
        public DogmaStatic Dogma { get; } = dogma;
        public PgBountyStore Bounties { get; } = bounties;
        public IService Service { get; set; } = null!;
        public NeedlejackSimulation? Simulation { get; set; }

        public void RestartCrimewatch(AbyssalHostFlowTests.Rig target)
        {
            CrimewatchRuntime.Dispose();
            CrimewatchRuntime = new CrimewatchRuntime(CrimewatchStore, target.Sessions, () => target.Now, new CrimewatchCallbackStub());
            SetHostField(target.Host, "crimewatchRuntime", CrimewatchRuntime);
        }

        public void Dispose() => CrimewatchRuntime.Dispose();
    }

    private sealed class CrimewatchCallbackStub : ICrimewatchPersistenceCallbacks
    {
        public Task<IReadOnlyList<SecurityStatusTransaction>> SecurityStatusTransactionsOfAsync(long characterId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SecurityStatusTransaction>>([]);

        public Task<long?> StartDuelChallengeAsync(long challengerCharacterId, long targetCharacterId, long challengerCorporationId,
            long challengerAllianceId, CancellationToken cancellationToken) => Task.FromResult<long?>(null);

        public Task<IReadOnlyList<LimitedEngagement>> LimitedEngagementsAsync(long nowUnixMs, long? characterId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<LimitedEngagement>>([]);

        public Task UpsertLimitedEngagementAsync(long firstCharacterId, long secondCharacterId, long expiresAtUnixMs, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<bool> ExpireLimitedEngagementAsync(long firstCharacterId, long secondCharacterId, long expectedExpiresAtUnixMs,
            long nowUnixMs, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<bool> RespondToDuelChallengeAsync(long responderCharacterId, long challengerCharacterId,
            long challengeExpiresAtFileTime, bool accept, long? engagementExpiresAtUnixMs, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    public class NeedlejackSimulation : DispatchProxy
    {
        public ConcurrentQueue<SimMovePublicParticipant> Moves { get; } = new();
        public ConcurrentQueue<SimDeployed> Traces { get; } = new();
        public ConcurrentDictionary<string, SimSlimValue> Fields { get; } = new();
        public List<SimEffect> Activations { get; } = [];
        public ConcurrentDictionary<long, double[]> Positions { get; } = new();
        public ConcurrentDictionary<long, ulong> PositionSessions { get; } = new();
        public long? ScrambledShipId { get; set; }
        public long? FailNextMoveOf { get; set; }
        public TaskCompletionSource<bool>? MoveEntered { get; set; }
        public TaskCompletionSource<bool>? MoveRelease { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(method);
            if (method.Name == "get_IsConnected") return true;
            if (method.Name.StartsWith("add_") || method.Name.StartsWith("remove_")) return null;
            if (method.Name == nameof(ISimulation.EnterAsync)) return Task.FromResult<string?>(null);
            if (method.Name == nameof(ISimulation.BindAsync))
                return Task.FromResult(new CommandReply(true, 0, null));
            if (method.Name == nameof(ISimulation.QueueOneWayAsync) && args![0] is SimDeployed trace)
                Traces.Enqueue(trace);
            if (method.Name == nameof(ISimulation.TrySetSlimFieldAsync))
                Fields[(string)args![1]!] = (SimSlimValue)args[2]!;
            if (method.Name is nameof(ISimulation.QueueOneWayAsync) or nameof(ISimulation.TrySetSlimFieldAsync) or nameof(ISimulation.RemoveDeployedAsync))
                return Task.FromResult(true);
            if (method.Name == nameof(ISimulation.ActivateAsync))
            {
                Activations.Add((SimEffect)args![1]!);
                return Task.FromResult(new CommandReply(true, 0, null));
            }
            if (method.Name == nameof(ISimulation.MovePublicParticipantInOrderAsync))
                return MovePublicAsync((SimMovePublicParticipant)args![0]!,
                    (Action<SimMovePublicParticipantReply>)args[1]!);
            if (method.Name == nameof(ISimulation.GetAbyssalParticipantPoseAsync))
            {
                var request = (SimGetAbyssalParticipantPose)args![0]!;
                return Task.FromResult(new SimGetAbyssalParticipantPoseReply(request.RequestId, request.Scene, request.ShipId,
                    [1e15, 1e15, 1e15], [0, 0, 1], null)
                {
                    Deployment = new(false, false, false, false, request.ShipId == ScrambledShipId, []),
                });
            }
            if (method.Name == "CommandAsync")
            {
                var sessionId = (ulong)args![0]!;
                var command = (byte)args![1]!;
                var commandArgs = (double[])args[2]!;
                var shipId = commandArgs.Length > 0 ? (long)commandArgs[0] : 0;
                if (command == SimCommands.PositionOf)
                    PositionSessions[shipId] = sessionId;
                var position = command == SimCommands.PositionOf && Positions.TryGetValue(shipId, out var found)
                    ? found
                    : new double[] { 1e15, 1e15, 1e15 };
                return Task.FromResult(new CommandReply(true, 0, null)
                {
                    Position = position,
                    Direction = [0, 0, 1],
                    Condition = SimCondition.Full,
                });
            }
            if (method.ReturnType == typeof(Task<string>)) return Task.FromResult<string?>(null);
            if (method.ReturnType == typeof(Task)) return Task.CompletedTask;
            if (method.ReturnType == typeof(void)) return null;
            throw new NotSupportedException(method.Name);
        }

        private async Task<SimMovePublicParticipantReply> MovePublicAsync(
            SimMovePublicParticipant move, Action<SimMovePublicParticipantReply> notify)
        {
            Moves.Enqueue(move);
            if (move.ShipId == FailNextMoveOf)
            {
                FailNextMoveOf = null;
                throw new InvalidOperationException("Transient move failure");
            }
            MoveEntered?.TrySetResult(true);
            if (MoveRelease is { } release) await release.Task.ConfigureAwait(false);
            var reply = new SimMovePublicParticipantReply(move.RequestId, null);
            notify(reply);
            return reply;
        }
    }
}
