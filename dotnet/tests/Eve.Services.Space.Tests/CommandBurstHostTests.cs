using Eve.Inventory;
using Eve.Dogma;
using Eve.Marshal;
using Eve.Services.Space.Effects;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The host's side of a command burst (track C6, protocol 43): a cycle settles the buffs of its source's fleet in reach, gives each ship the buffed numbers and tells
/// each pilot its buff state (<c>OnDbuffUpdated</c>); a later cycle refreshes them, and they run out when their time does.
/// </summary>
public class CommandBurstHostTests
{

    private const int ShieldCommandBurstI = 42529, ShieldHarmonizing = 42695;
    private const int ShieldResistance = 10;
    private const long FleetId = 701;
    private const long TestControlTowerId = 9_988_500_000_099L;
    private const long BuffMs = 60_000;
    /// <summary>The Pulse Activated Nexus Invulnerability Core (42522) and its duration (panicDuration, 240 s), and the collections it grants.</summary>
    private const int PanicCore = 42522, ShieldInvulnerability = 8, DisallowWeapons = 59;
    private const long CoreMs = 240_000;

    private static Task<IReadOnlySet<long>> AllFleetMates(long source, long[] candidates, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<long>>(candidates.ToHashSet());

    private static PyTuple AttributeChange(IEnumerable<Events.Event> notifications, long itemId, int attributeId) =>
        notifications.Where(notification => notification.Name == "OnModuleAttributeChanges")
            .SelectMany(notification => ((PyList)notification.Args[0]).Items.OfType<PyTuple>())
            .Last(change => Events.Number(change.Items[2]) == itemId && Events.Number(change.Items[3]) == attributeId);

    [PgFact]
    public async Task Every_burst_family_delivers_its_charge_values_to_a_fleet_member()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await DroneHostTests.FlyingWithADroneAsync(rig);
        var ally = await DroneHostTests.FlyingWithADroneAsync(
            rig,
            characterName: $"Burst Mate {Guid.NewGuid().ToString("N")[..8]}",
            sessionId: Random.Shared.Next(100, int.MaxValue));
        rig.Space.FleetMatesAmongAsync = AllFleetMates;
        (int Module, int Charge)[] families =
        [
            (42526, 42832), // Armor
            (42527, 42835), // Information
            (42528, 42829),
            (42529, 42695), // Shield
            (42530, 42838), // Skirmish
            (89608, 89612), // Expedition
        ];

        ulong cycleId = 100;
        foreach (var (moduleTypeId, chargeTypeId) in families)
        {
            var moduleId = await FitOnlineMidSlotModuleAsync(rig, source, moduleTypeId);
            var burstSource = source with { Module = moduleId };
            await LoadChargeAsync(rig, burstSource, chargeTypeId);
            var sourceSnapshot = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(source.Character));
            var expected = CommandBurstBuffs.Of(sourceSnapshot.World, rig.Statics, moduleId);
            Assert.NotEmpty(expected);

            rig.Space.StartModuleForTest((ulong)source.Session.SessionId, moduleId);
            var result = await ModuleFuelHostTests.SettleAsync(
                rig,
                BurstCycle(burstSource, cycleId++, ShipIdOf(source), ShipIdOf(ally)));

            Assert.True(result.Accepted, result.Reason);
            var received = rig.Space.Buffs.StateOf(ShipIdOf(ally), rig.Now);
            foreach (var (collection, value) in expected)
            {
                Assert.Contains(received, state => state.CollectionId == collection.Id && state.Value == value);
                Assert.Contains(
                    rig.Sim.BuffStates,
                    told => told.SessionId == (ulong)ally.Session.SessionId
                        && told.ShipId == ShipIdOf(ally)
                        && told.Entries.Any(entry => entry.CollectionId == collection.Id && entry.Value == value));
            }

            if (chargeTypeId == 42829)
            {
                Assert.Contains(expected, buff => buff.Collection.Id == 2474 && buff.Value != 0);
                Assert.Contains(received, state => state.CollectionId == 2474 && state.Value != 0);
            }
        }
    }

    [PgFact]
    public async Task Rapid_deployment_buffs_a_fleet_members_afterburner_without_changing_unpropelled_speed()
    {
        const int skirmishCommandBurst = 42530, rapidDeployment = 42840, rapidDeploymentBuff = 22;
        const int afterburner = 439, tristan = 593;
        await using var rig = await Rig.CreateAsync();
        await rig.Statics.EnsureTypesAsync([tristan]);
        var source = await FlyingWithAsync(rig, skirmishCommandBurst);
        var ally = await DroneHostTests.FlyingWithADroneAsync(
            rig, characterName: Guid.NewGuid().ToString("N")[..12], sessionId: 2, shipTypeId: tristan);
        var propulsion = await FitOnlineMidSlotModuleAsync(rig, ally, afterburner);
        await LoadChargeAsync(rig, source, rapidDeployment);
        rig.Space.FleetMatesAmongAsync = AllFleetMates;
        rig.Space.StartModuleForTest((ulong)source.Session.SessionId, source.Module);

        var snapshot = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(ally.Character));
        SimEffect AfterburnerEffect() => Assert.IsType<SimEffect>(ModulePackages.Of(
            snapshot, rig.Statics, propulsion, "moduleBonusAfterburner", targetId: 0, repeat: 1).Effect);
        static (double Mass, double Speed, double Signature) Movement(SimNumbers numbers) =>
            (numbers.Mass, numbers.MaxVelocity, numbers.SignatureRadius);
        var before = AfterburnerEffect();
        Assert.Equal(ModuleResult.Done, await rig.Space.ActivateAsync(ally.Session, propulsion, "moduleBonusAfterburner", 0, 1000, CancellationToken.None));
        var work = BurstCycle(source, 1, ShipIdOf(source), ShipIdOf(ally)) with { ChargeTypeId = rapidDeployment };

        var settled = await ModuleFuelHostTests.SettleAsync(rig, work);

        Assert.True(settled.Accepted, settled.Reason);
        Assert.Single(rig.Sim.BuffStates, state =>
            state.SessionId == (ulong)ally.Session.SessionId && state.ShipId == ShipIdOf(ally)
            && state.Entries.Any(entry => entry.CollectionId == rapidDeploymentBuff && entry.Value > 0 && entry.RemainingMs > 0));
        await rig.Space.PrepareSpaceDogmaAsync(ally.Session, snapshot, CancellationToken.None);
        var after = AfterburnerEffect();
        Assert.Equal(Movement(before.Off!), Movement(after.Off!));
        Assert.True(Assert.IsType<SimNumbers>(after.On).MaxVelocity > Assert.IsType<SimNumbers>(before.On).MaxVelocity);
        var refreshed = rig.Sim.Heard.OfType<SimShipChanged>().Last(change => change.SessionId == (ulong)ally.Session.SessionId).Ship;
        Assert.Equal(Movement(after.On!), (refreshed.Mass, refreshed.MaxVelocity, refreshed.SignatureRadius));
        rig.Now = (long)rig.Space.Buffs.StateOf(ShipIdOf(ally), rig.Now).Single(entry => entry.CollectionId == rapidDeploymentBuff).ExpiresAtMs + 1;
        await rig.Containers.SweepAsync();
        var expired = rig.Sim.Heard.OfType<SimShipChanged>().Last(change => change.SessionId == (ulong)ally.Session.SessionId).Ship;
        Assert.Equal(Movement(before.On!), (expired.Mass, expired.MaxVelocity, expired.SignatureRadius));
    }

    [PgFact]
    public async Task A_burst_cycle_buffs_the_source_and_its_fleet_ship_in_reach_and_tells_each_pilot_its_state()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        var ally = await DroneHostTests.FlyingWithADroneAsync(rig, characterName: "Fleet Mate", sessionId: 2);
        rig.Space.FleetMatesAmongAsync = AllFleetMates;
        await LoadChargeAsync(rig, source, ShieldHarmonizing);
        rig.Space.StartModuleForTest((ulong)source.Session.SessionId, source.Module);

        var result = await ModuleFuelHostTests.SettleAsync(rig, BurstCycle(source, 1, ShipIdOf(source), ShipIdOf(ally)));

        Assert.True(result.Accepted, result.Reason);
        Assert.Contains(rig.Space.Buffs.StateOf(ShipIdOf(source), rig.Now), state => state.CollectionId == ShieldResistance && state.Value == -8);
        Assert.Contains(rig.Space.Buffs.StateOf(ShipIdOf(ally), rig.Now), state => state.CollectionId == ShieldResistance && state.Value == -8);
        foreach (var pilot in new[] { source, ally })
        {
            Assert.Contains(
                rig.Sim.BuffStates,
                told => told.SessionId == (ulong)pilot.Session.SessionId && told.ShipId == ShipIdOf(pilot)
                    && told.Entries.Any(entry => entry.CollectionId == ShieldResistance && entry.Value == -8 && entry.RemainingMs == BuffMs));
        }

        var allySnapshot = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(ally.Character));
        var baseResonance = allySnapshot.World.Get(allySnapshot.Ship.Id, 271);
        await rig.Space.PrepareSpaceDogmaAsync(ally.Session, allySnapshot, CancellationToken.None);
        var activeBuff = Assert.Single(rig.Space.Buffs.StateOf(ShipIdOf(ally), rig.Now));
        var expectedResonance = baseResonance * (100 + activeBuff.Value) / 100;
        Assert.Equal(expectedResonance, allySnapshot.World.Get(allySnapshot.Ship.Id, 271), 9);
        var attributeUpdate = AttributeChange(Events.Of(ally.Session), ShipIdOf(ally), 271);
        Assert.Equal(expectedResonance, Eve.Macho.JsSemantics.NumberValue(attributeUpdate.Items[5]), 9);
    }

    [PgFact]
    public async Task A_stronger_burst_outlives_its_departing_source_then_yields_to_the_later_weaker_burst()
    {
        const int shieldCommandBurstII = 43555;
        await using var rig = await Rig.CreateAsync();
        var strong = await FlyingWithAsync(rig, shieldCommandBurstII, sessionId: 1);
        var weak = await FlyingWithAsync(rig, ShieldCommandBurstI, characterName: Guid.NewGuid().ToString("N")[..8], sessionId: 2);
        var receiver = await DroneHostTests.FlyingWithADroneAsync(rig, characterName: Guid.NewGuid().ToString("N")[..8], sessionId: 3);
        rig.Space.FleetMatesAmongAsync = AllFleetMates;
        await LoadChargeAsync(rig, strong, ShieldHarmonizing);
        await LoadChargeAsync(rig, weak, ShieldHarmonizing);
        rig.Space.StartModuleForTest((ulong)strong.Session.SessionId, strong.Module);
        rig.Space.StartModuleForTest((ulong)weak.Session.SessionId, weak.Module);

        Events.Of(strong.Session);
        var confirmationWasSentBeforeHud = false;
        rig.Sim.OnBuffState = state =>
        {
            if (state.ShipId == ShipIdOf(receiver))
                confirmationWasSentBeforeHud = Events.Of(strong.Session, clear: false).Any(notice => notice.Name == "OnFleetBoosted");
        };
        var start = rig.Now;
        Assert.True((await ModuleFuelHostTests.SettleAsync(rig, BurstCycle(strong, 1, ShipIdOf(receiver)))).Accepted);
        Assert.True(confirmationWasSentBeforeHud);
        rig.Sim.OnBuffState = null;
        rig.Now += 1_000;
        Assert.True((await ModuleFuelHostTests.SettleAsync(rig, BurstCycle(weak, 2, ShipIdOf(receiver)))).Accepted);
        strong.Session.Close();
        await Rig.UntilAsync(() => !rig.Space.IsInSpace(strong.Session));

        BuffState Current() => Assert.Single(rig.Space.Buffs.StateOf(ShipIdOf(receiver), rig.Now));
        Assert.Equal(-10, Current().Value);
        Assert.Equal(start + BuffMs + 1_000, Current().ExpiresAtMs);
        rig.Now = start + BuffMs + 1;
        await rig.Containers.SweepAsync();
        Assert.Equal(-8, Current().Value);
        Assert.Equal(-8, Assert.Single(rig.Sim.BuffStates.Last(state => state.ShipId == ShipIdOf(receiver)).Entries).Value);
        rig.Now = start + BuffMs + 1_001;
        await rig.Containers.SweepAsync();
        Assert.Empty(rig.Space.Buffs.StateOf(ShipIdOf(receiver), rig.Now));
    }

    [PgFact]
    public async Task A_successful_burst_reads_fleet_membership_once_and_counts_only_boosted_ships()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        var ally = await DroneHostTests.FlyingWithADroneAsync(rig, characterName: "Boosted Fleet Mate", sessionId: 2);
        var outsider = await DroneHostTests.FlyingWithADroneAsync(
            rig, characterName: $"Test {Guid.NewGuid().ToString("N")[..8]}", sessionId: 3);
        var store = rig.FleetStore;
        var fleet = await store.CreateAsync(source.Character);
        Assert.True(await store.InviteAsync(fleet, source.Character, ally.Character,
            FleetStore.NoUnit, FleetStore.NoUnit, FleetStore.Member));
        Assert.NotNull(await store.JoinAsync(fleet, ally.Character));
        var lookups = 0;
        rig.Space.FleetMatesAmongAsync = (character, candidates, ct) =>
        {
            lookups++;
            Assert.Equal(source.Character, character);
            Assert.Equal(new[] { ally.Character, outsider.Character }.Order(), candidates.Order());
            return store.FleetMatesAmongAsync(character, candidates, ct);
        };
        await LoadChargeAsync(rig, source, ShieldHarmonizing);
        rig.Space.StartModuleForTest((ulong)source.Session.SessionId, source.Module);
        Events.Of(source.Session);
        Events.Of(ally.Session);

        var result = await ModuleFuelHostTests.SettleAsync(rig,
            BurstCycle(source, 10, ShipIdOf(source), ShipIdOf(ally), ShipIdOf(outsider)));

        Assert.True(result.Accepted, result.Reason);
        Assert.Equal(1, lookups);
        Assert.Empty(rig.Space.Buffs.StateOf(ShipIdOf(outsider), rig.Now));
        var boosted = Assert.Single(Events.Of(source.Session), notification => notification.Name == "OnFleetBoosted");
        Assert.Equal("clientID", boosted.IdType);
        Assert.Equal(new PyValue[] { new PyInt(ShieldCommandBurstI), new PyInt(2) }, boosted.Args);
        Assert.DoesNotContain(Events.Of(ally.Session), notification => notification.Name == "OnFleetBoosted");
    }

    [PgFact]
    public async Task A_pilot_outside_the_source_fleet_is_not_buffed_though_its_ship_is_in_reach()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        var outsider = await DroneHostTests.FlyingWithADroneAsync(rig, characterName: "Outsider", sessionId: 3);
        rig.Space.FleetMatesAmongAsync = (_, _, _) => Task.FromResult<IReadOnlySet<long>>(new HashSet<long>());
        await LoadChargeAsync(rig, source, ShieldHarmonizing);
        rig.Space.StartModuleForTest((ulong)source.Session.SessionId, source.Module);

        var result = await ModuleFuelHostTests.SettleAsync(rig, BurstCycle(source, 2, ShipIdOf(source), ShipIdOf(outsider)));

        Assert.True(result.Accepted, result.Reason);
        Assert.Empty(rig.Space.Buffs.StateOf(ShipIdOf(outsider), rig.Now));
        Assert.DoesNotContain(rig.Sim.BuffStates, told => told.ShipId == ShipIdOf(outsider) && told.Entries.Count > 0);
    }

    [PgFact]
    public async Task A_fleet_ship_inside_an_online_control_tower_force_field_does_not_receive_a_command_burst()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        var ally = await DroneHostTests.FlyingWithADroneAsync(
            rig, characterName: $"FieldMate{Guid.NewGuid().ToString("N")[..8]}", sessionId: 2);
        rig.Space.FleetMatesAmongAsync = AllFleetMates;
        await LoadChargeAsync(rig, source, ShieldHarmonizing);
        rig.Space.StartModuleForTest((ulong)source.Session.SessionId, source.Module);

        var shieldRadius = await AddOnlineControlTowerAsync(rig, source);
        rig.Sim.PositionAnswers[ShipIdOf(source)] = [shieldRadius + 4_000, 0, 0];
        rig.Sim.PositionAnswers[ShipIdOf(ally)] = [shieldRadius - 4_000, 0, 0];

        var result = await ModuleFuelHostTests.SettleAsync(
            rig,
            BurstCycle(source, 11, ShipIdOf(source), ShipIdOf(ally)));

        Assert.True(result.Accepted, result.Reason);
        Assert.Contains(rig.Space.Buffs.StateOf(ShipIdOf(source), rig.Now), state => state.CollectionId == ShieldResistance);
        Assert.Empty(rig.Space.Buffs.StateOf(ShipIdOf(ally), rig.Now));
        Assert.DoesNotContain(rig.Sim.BuffStates, told => told.ShipId == ShipIdOf(ally) && told.Entries.Count > 0);
        var boosted = Assert.Single(Events.Of(source.Session), notification => notification.Name == "OnFleetBoosted");
        Assert.Equal(new PyValue[] { new PyInt(ShieldCommandBurstI), new PyInt(1) }, boosted.Args);
    }

    [PgFact]
    public async Task A_burst_source_inside_an_online_control_tower_force_field_stops_its_cycle()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        await LoadChargeAsync(rig, source, ShieldHarmonizing);
        rig.Space.StartModuleForTest((ulong)source.Session.SessionId, source.Module);

        var shieldRadius = await AddOnlineControlTowerAsync(rig, source);
        rig.Sim.PositionAnswers[ShipIdOf(source)] = [shieldRadius - 4_000, 0, 0];
        Events.Of(source.Session);

        var result = await ModuleFuelHostTests.SettleAsync(rig, BurstCycle(source, 12, ShipIdOf(source)));

        Assert.False(result.Accepted);
        Assert.Equal("FORCE_FIELD", result.Reason);
        Assert.Empty(rig.Space.Buffs.StateOf(ShipIdOf(source), rig.Now));
        Assert.DoesNotContain(Events.Of(source.Session), notification => notification.Name == "OnFleetBoosted");
    }

    [PgFact]
    public async Task A_command_burst_inside_an_online_control_tower_force_field_does_not_start()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        await LoadChargeAsync(rig, source, ShieldHarmonizing);
        var shieldRadius = await AddOnlineControlTowerAsync(rig, source);
        rig.Sim.PositionAnswers[ShipIdOf(source)] = [shieldRadius - 4_000, 0, 0];

        var result = await rig.Space.ActivateAsync(
            source.Session, source.Module, "moduleBonusWarfareLinkShield", 0, 1, CancellationToken.None);

        Assert.False(result?.Ok);
        Assert.Equal("SHIP_IN_FORCE_FIELD", result?.Reason);
        Assert.Empty(rig.Sim.Heard.OfType<SimActivate>());
        Assert.False(rig.Space.IsModuleActive((ulong)source.Session.SessionId, source.Module));
    }

    [PgFact]
    public async Task A_command_burst_outside_an_online_control_tower_force_field_starts()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        await LoadChargeAsync(rig, source, ShieldHarmonizing);
        var shieldRadius = await AddOnlineControlTowerAsync(rig, source);
        rig.Sim.PositionAnswers[ShipIdOf(source)] = [shieldRadius + 4_000, 0, 0];

        var result = await rig.Space.ActivateAsync(
            source.Session, source.Module, "moduleBonusWarfareLinkShield", 0, 1, CancellationToken.None);

        Assert.Equal(ModuleResult.Done, result);
        Assert.Single(rig.Sim.Heard.OfType<SimActivate>());
        Assert.True(rig.Space.IsModuleActive((ulong)source.Session.SessionId, source.Module));
    }

    [PgFact]
    public async Task A_command_burst_inside_an_offline_control_tower_force_field_starts()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        await LoadChargeAsync(rig, source, ShieldHarmonizing);
        var shieldRadius = await AddOnlineControlTowerAsync(rig, source);
        await rig.Deployed.SetTowerStateAsync(TestControlTowerId, "offline");
        rig.Sim.PositionAnswers[ShipIdOf(source)] = [shieldRadius - 4_000, 0, 0];

        var result = await rig.Space.ActivateAsync(
            source.Session, source.Module, "moduleBonusWarfareLinkShield", 0, 1, CancellationToken.None);

        Assert.Equal(ModuleResult.Done, result);
        Assert.Single(rig.Sim.Heard.OfType<SimActivate>());
        Assert.True(rig.Space.IsModuleActive((ulong)source.Session.SessionId, source.Module));
    }

    [PgFact]
    public async Task A_later_cycle_refreshes_the_buffs_to_a_new_duration()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        await LoadChargeAsync(rig, source, ShieldHarmonizing);
        rig.Space.StartModuleForTest((ulong)source.Session.SessionId, source.Module);
        var first = rig.Now;
        Assert.True((await ModuleFuelHostTests.SettleAsync(rig, BurstCycle(source, 3, ShipIdOf(source)))).Accepted);

        rig.Now += 30_000;
        Assert.True((await ModuleFuelHostTests.SettleAsync(rig, BurstCycle(source, 4, ShipIdOf(source)))).Accepted);

        // the second cycle's buff runs to its own expiry, 60 s after it was applied: still on at 61 s after the first cycle
        var state = Assert.Single(rig.Space.Buffs.StateOf(ShipIdOf(source), first + 61_000));
        Assert.Equal((ShieldResistance, -8d, rig.Now + BuffMs), (state.CollectionId, state.Value, state.ExpiresAtMs));
    }

    [PgFact]
    public async Task The_buffs_run_out_when_their_time_does_and_the_pilot_is_told_its_state_without_them()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        var ally = await DroneHostTests.FlyingWithADroneAsync(rig, characterName: "Expiring Fleet Mate", sessionId: 2);
        rig.Space.FleetMatesAmongAsync = AllFleetMates;
        await LoadChargeAsync(rig, source, ShieldHarmonizing);
        rig.Space.StartModuleForTest((ulong)source.Session.SessionId, source.Module);
        Assert.True((await ModuleFuelHostTests.SettleAsync(rig, BurstCycle(source, 5, ShipIdOf(source), ShipIdOf(ally)))).Accepted);
        var allySnapshot = Assert.IsType<ShipSnapshot>(await rig.Ships.LoadAsync(ally.Character));
        var baseResonance = allySnapshot.World.Get(allySnapshot.Ship.Id, 271);

        rig.Now += BuffMs + 1;
        await rig.Containers.SweepAsync();

        Assert.Empty(rig.Space.Buffs.StateOf(ShipIdOf(source), rig.Now));
        Assert.Empty(rig.Space.Buffs.StateOf(ShipIdOf(ally), rig.Now));
        await rig.Space.PrepareSpaceDogmaAsync(ally.Session, allySnapshot, CancellationToken.None);
        Assert.Equal(baseResonance, allySnapshot.World.Get(allySnapshot.Ship.Id, 271), 9);
        var attributeUpdate = AttributeChange(Events.Of(ally.Session), ShipIdOf(ally), 271);
        Assert.Equal(baseResonance, Eve.Macho.JsSemantics.NumberValue(attributeUpdate.Items[5]), 9);
        var last = rig.Sim.BuffStates.Last(told => told.ShipId == ShipIdOf(source));
        Assert.Empty(last.Entries);
    }

    [PgFact]
    public async Task A_burst_whose_module_does_not_run_is_refused_as_not_controlled_and_buffs_nobody()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, ShieldCommandBurstI);
        await LoadChargeAsync(rig, source, ShieldHarmonizing);

        var result = await ModuleFuelHostTests.SettleAsync(rig, BurstCycle(source, 6, ShipIdOf(source)));

        Assert.False(result.Accepted);
        Assert.Equal("NOT_CONTROLLED", result.Reason);
        Assert.Empty(rig.Space.Buffs.StateOf(ShipIdOf(source), rig.Now));
    }

    [PgFact]
    public async Task The_invulnerability_core_grant_gives_the_source_its_buffs_for_the_core_duration_and_not_a_frigate_of_the_fleet()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, PanicCore);
        var frigate = await DroneHostTests.FlyingWithADroneAsync(rig, characterName: "Fleet Frigate", sessionId: 2);
        rig.Space.FleetIdOfAsync = (_, _) => Task.FromResult<long?>(FleetId);
        rig.Space.StartModuleForTest((ulong)source.Session.SessionId, source.Module);

        var result = await ModuleFuelHostTests.SettleAsync(rig, GrantCycle(source, 7, ShipIdOf(source), ShipIdOf(frigate)));

        Assert.True(result.Accepted, result.Reason);
        var granted = rig.Space.Buffs.StateOf(ShipIdOf(source), rig.Now);
        Assert.Contains(granted, state => state.CollectionId == ShieldInvulnerability && state.Value == -100);
        Assert.Contains(granted, state => state.CollectionId == DisallowWeapons && state.Value == 1);
        Assert.All(granted, state => Assert.Equal(rig.Now + CoreMs, state.ExpiresAtMs));
        Assert.Empty(rig.Space.Buffs.StateOf(ShipIdOf(frigate), rig.Now));
        Assert.Contains(
            rig.Sim.BuffStates,
            told => told.SessionId == (ulong)source.Session.SessionId && told.Entries.Any(entry => entry.CollectionId == ShieldInvulnerability));
    }

    [PgFact]
    public async Task A_granted_ship_is_stopped_and_takes_no_movement_order_while_the_grant_holds()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, PanicCore);
        rig.Space.StartModuleForTest((ulong)source.Session.SessionId, source.Module);
        var before = rig.Sim.Heard.Count;

        var result = await ModuleFuelHostTests.SettleAsync(rig, GrantCycle(source, 9, ShipIdOf(source)));
        Assert.True(result.Accepted, result.Reason);
        var sent = rig.Sim.Heard.Skip(before).OfType<SimCommand>().Select(command => command.Code).ToList();
        Assert.Contains(SimCommands.Stop, sent);

        // a movement order is not sent while the grant holds the ship still; a stop is still allowed
        var moved = rig.Sim.Heard.Count;
        rig.Space.Command(source.Session, SimCommands.GotoDirection, 1, 0, 0);
        rig.Space.Command(source.Session, SimCommands.SetSpeedFraction, 0.5);
        rig.Space.Command(source.Session, SimCommands.Stop);
        var after = rig.Sim.Heard.Skip(moved).OfType<SimCommand>().Select(command => command.Code).ToList();
        Assert.DoesNotContain(SimCommands.GotoDirection, after);
        Assert.DoesNotContain(SimCommands.SetSpeedFraction, after);
        Assert.Contains(SimCommands.Stop, after);
    }

    [PgFact]
    public async Task A_grant_for_a_core_that_the_pilot_does_not_run_is_refused_and_buffs_nobody()
    {
        await using var rig = await Rig.CreateAsync();
        var source = await FlyingWithAsync(rig, PanicCore);

        var result = await ModuleFuelHostTests.SettleAsync(rig, GrantCycle(source, 8, ShipIdOf(source)));

        Assert.False(result.Accepted);
        Assert.Equal("NOT_CONTROLLED", result.Reason);
        Assert.Empty(rig.Space.Buffs.StateOf(ShipIdOf(source), rig.Now));
    }

    [Fact]
    public void The_grant_reaches_the_subcapital_mining_and_hauling_groups_and_no_other_ship()
    {
        Assert.All(new[] { 463, 543, 28, 380, 1202, 513, 902, 941 }, group => Assert.True(PanicGroups.Allows(group)));
        // another Rorqual (883) and a frigate (Rifter, 25) are not granted
        Assert.All(new[] { 883, 25 }, group => Assert.False(PanicGroups.Allows(group)));
    }

    [PgFact]
    public async Task The_core_buffs_are_the_static_datas_collections_with_the_client_values()
    {
        await using var rig = await Rig.CreateAsync();

        var buffs = PanicBuffs.Of(rig.Statics);

        Assert.Equal(PanicBuffs.Values.Count, buffs.Count);
        Assert.Equal(
            new[] { 3, 4, 5, 6, 8, 9, 55, 56, 57, 58, 59, 61 },
            buffs.Select(buff => buff.Collection.Id).Order().ToArray());
    }

    /// <summary>
    /// A pilot in space with a module of this type fitted and online in a free mid slot (the helper's own module goes in a high slot, where the default fit of the
    /// ship already sits, so a charge loaded into it would pair with the wrong item).
    /// </summary>
    private static async Task<long> FitOnlineMidSlotModuleAsync(Rig rig, DroneHostTests.Flying flying, int moduleTypeId)
    {
        var shipId = ShipIdOf(flying);
        var used = (await rig.Items.InLocationAsync(shipId, flying.Character)).Select(item => item.Flag).ToHashSet();
        var flag = Enumerable.Range(ItemFlags.MedSlot0, 8).First(candidate => !used.Contains(candidate));
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var moduleId = await rig.Items.CreateAsync(connection, transaction, new NewItem(moduleTypeId, flying.Character, shipId, flag, 1, true));
        await rig.Modules.SetAsync(connection, transaction, moduleId, ItemState.Online);
        await transaction.CommitAsync();
        return moduleId;
    }

    private static async Task<DroneHostTests.Flying> FlyingWithAsync(
        Rig rig,
        int moduleTypeId,
        string? characterName = null,
        long sessionId = 1)
    {
        var flying = await DroneHostTests.FlyingWithADroneAsync(
            rig,
            characterName: characterName ?? "Space Tester",
            sessionId: sessionId);
        var shipId = ShipIdOf(flying);
        var used = (await rig.Items.InLocationAsync(shipId, flying.Character)).Select(item => item.Flag).ToHashSet();
        var flag = Enumerable.Range(ItemFlags.MedSlot0, 8).First(candidate => !used.Contains(candidate));
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var moduleId = await rig.Items.CreateAsync(connection, transaction, new NewItem(moduleTypeId, flying.Character, shipId, flag, 1, true));
        await rig.Modules.SetAsync(connection, transaction, moduleId, ItemState.Online);
        await transaction.CommitAsync();
        return flying with { Module = moduleId };
    }

    private static async Task<double> AddOnlineControlTowerAsync(Rig rig, DroneHostTests.Flying source)
    {
        const int AmarrControlTower = 12235;
        await rig.Statics.EnsureTypesAsync([AmarrControlTower]);
        var towerType = Assert.IsType<TypeDef>(rig.Statics.Type(AmarrControlTower));
        var shieldRadius = towerType.Attributes.GetValueOrDefault(680);
        Assert.True(shieldRadius > 10_000, "the SDE tower shield must reach around the test ships");
        await rig.Deployed.SaveAsync(new DeployedRecord(
            TestControlTowerId, "control_tower", source.System, towerType.Name, towerType.TypeId, towerType.GroupId,
            [0, 0, 0], towerType.Attributes.GetValueOrDefault(162), source.Character, 98000001, 0,
            source.Session.GetInt("shipid")!.Value, long.MaxValue, rig.Now));
        await rig.Deployed.SetTowerStateAsync(TestControlTowerId, "online");
        return shieldRadius;
    }

    /// <summary>The invulnerability core's grant as the simulation sends it at the start: the ships it found in reach, the source among them.</summary>
    private static SimModuleWorkCycle GrantCycle(DroneHostTests.Flying flying, ulong cycleId, params long[] recipients) => new(
        (ulong)flying.Session.SessionId, flying.Character, ShipIdOf(flying), flying.System, flying.Module, 0, cycleId, SimModuleWorkCommands.Panic,
        0, 0, 0, 0, 0, 0, 0, 0, 0, recipients);

    /// <summary>A burst's work request at cycle start, with the ships in reach, including the source.</summary>
    private static SimModuleWorkCycle BurstCycle(DroneHostTests.Flying flying, ulong cycleId, params long[] recipients) => new(
        (ulong)flying.Session.SessionId, flying.Character, ShipIdOf(flying), flying.System, flying.Module, 0, cycleId, SimModuleWorkCommands.Burst,
        0, 0, 0, 0, 0, 0, 0, 0, 0, recipients, ShieldHarmonizing);

    private static long ShipIdOf(DroneHostTests.Flying flying) => flying.Session.GetInt("shipid")!.Value;

    /// <summary>Loads a charge into the module's slot (its flag), two rounds of it.</summary>
    private static async Task LoadChargeAsync(Rig rig, DroneHostTests.Flying flying, int chargeTypeId)
    {
        var module = (await rig.Items.GetAsync(flying.Module))!;
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Items.CreateAsync(connection, transaction, new NewItem(chargeTypeId, flying.Character, ShipIdOf(flying), module.Flag, 2));
        await transaction.CommitAsync();
    }
}
