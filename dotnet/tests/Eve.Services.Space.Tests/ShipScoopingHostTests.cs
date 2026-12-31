using Eve.Dogma;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Dogma;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;

namespace Eve.Services.Space.Tests;

public sealed class ShipScoopingHostTests
{
    [PgFact]
    public async Task Scoop_uses_the_registered_ship_route_and_moves_the_container_tree_into_cargo()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var (session, bound, canId, cargoId, systemId, characterId, shipId) =
            await MakeSpaceCanAsync(rig, withCargo: true, shipTypeId: 28606);
        Events.Of(session);

        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(session, bound, "Scoop", new PyLong(canId)));

        var can = (await rig.Items.GetAsync(canId))!;
        Assert.Equal((characterId, shipId, CharacterShips.CargoFlag), (can.OwnerId, can.LocationId, can.Flag));
        Assert.Equal((canId, 0, 5L), ((await rig.Items.GetAsync(cargoId))!.LocationId,
            (await rig.Items.GetAsync(cargoId))!.Flag, (await rig.Items.GetAsync(cargoId))!.Quantity));
        Assert.Null(await rig.SpaceItems.GetAsync(canId));
        Assert.Contains(rig.Sim.Heard, message => message is SimRemoveWreck remove && remove.WreckId == canId);
        Assert.Equal("OnItemChange", Assert.Single(Events.Of(session)).Name);
    }

    [PgFact]
    public async Task Scoop_of_a_foreign_cargo_container_obeys_safety_and_flags_a_successful_theft()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var (_, _, can, cargo, system, _, _) = await MakeSpaceCanAsync(rig, withCargo: true);
        var (session, bound, pilotSystem, pilot, ship) = await MakeSpacePilotAsync(rig, shipTypeId: 28606, account: 2);
        Assert.Equal(system, pilotSystem);
        Assert.True(rig.Space.SecurityOfSystem(system) is > 0);
        var schema = $"cws_{Guid.NewGuid():N}"[..16];
        rig.KeepSchemas(schema);
        await Eve.Crimewatch.PgCrimewatchStore.MigrateAsync(rig.Source, schema);
        var crimewatch = new Eve.Crimewatch.PgCrimewatchStore(rig.Source, schema);
        rig.Containers.CrimewatchStore = crimewatch;

        var denied = await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await rig.RegisteredCallAsync(session, bound, "Scoop", new PyLong(can)));
        Assert.Equal("SafetyActivated", denied.Error.UserErrorMessage);
        Assert.False((await crimewatch.StateOfAsync(pilot)).IsSuspect(rig.Now));
        Assert.NotNull(await rig.SpaceItems.GetAsync(can));

        await crimewatch.SetSafetyAsync(pilot, Eve.Crimewatch.SafetyLevel.Partial, rig.Now);
        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(session, bound, "Scoop", new PyLong(can)));
        Assert.True((await crimewatch.StateOfAsync(pilot)).IsSuspect(rig.Now));
        Assert.Null(await rig.SpaceItems.GetAsync(can));
        Assert.Equal(ship, (await rig.Items.GetAsync(can))!.LocationId);
        var contents = (await rig.Items.GetAsync(cargo))!;
        Assert.Equal((pilot, can), (contents.OwnerId, contents.LocationId));
    }

    [PgTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_loaded_container_scooped_before_expiry_keeps_its_contents(bool restore)
    {
        await using var rig = await Rig.CreateAsync();
        var (_, _, can, cargo, system, owner, ship) = await MakeSpaceCanAsync(rig, withCargo: true, shipTypeId: 28606);
        rig.Now = (await rig.SpaceItems.GetAsync(can))!.ExpiresAtMs;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var scooping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitScoop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scoop = rig.Ships.ScoopSpaceItemToShipHoldAsync(owner, ship, system, can, CharacterShips.CargoFlag,
            rig.SpaceItems, removeFromScene: async token =>
            {
                scooping.SetResult();
                await commitScoop.Task.WaitAsync(token);
                return true;
            }, cancellationToken: timeout.Token);
        Task expiry = Task.CompletedTask;
        try
        {
            await scooping.Task.WaitAsync(timeout.Token);
            expiry = restore ? rig.Containers.RestoreAsync(system) : rig.Containers.ExpireDueAsync(rig.Now, timeout.Token);

            // Expiry has read the old placement once it is waiting on the scoop's inventory lock.
            await using var waiting = rig.Source.CreateCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM pg_stat_activity
                    WHERE wait_event_type = 'Lock' AND query LIKE $1
                )
                """);
            waiting.Parameters.AddWithValue($"%FROM {rig.InventorySchema}.items WHERE id=$1 FOR UPDATE%");
            while (!(bool)(await waiting.ExecuteScalarAsync(timeout.Token))!)
                await Task.Delay(10, timeout.Token);
        }
        finally
        {
            commitScoop.SetResult();
            await Task.WhenAll(scoop, expiry);
        }

        Assert.IsType<ShipChanged>(await scoop);
        var recovered = Assert.IsType<Item>(await rig.Items.GetAsync(can));
        Assert.Equal((owner, ship, CharacterShips.CargoFlag), (recovered.OwnerId, recovered.LocationId, recovered.Flag));
        var contents = Assert.Single(await rig.Items.InContainerAsync(can));
        Assert.Equal((cargo, owner, 5L), (contents.Id, contents.OwnerId, contents.Quantity));
        Assert.Null(await rig.SpaceItems.GetAsync(can));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimRemoveWreck>(), message => message.WreckId == can);
    }

    [PgFact]
    public async Task Scoop_returns_the_client_typed_range_error_without_mutating_a_distant_target()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var (session, bound, canId, _, _, _, _) = await MakeSpaceCanAsync(rig);
        rig.Sim.MeasureAnswer = 2_501;
        Events.Of(session);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.RegisteredCallAsync(
            session, bound, "Scoop", new PyLong(canId)));

        Assert.Equal("CantUseTooDistantWithType", error.Error.UserErrorMessage);
        Assert.Equal((session.GetInt("solarsystemid")!.Value, CharacterShips.InSpaceFlag),
            ((await rig.Items.GetAsync(canId))!.LocationId, (await rig.Items.GetAsync(canId))!.Flag));
        Assert.NotNull(await rig.SpaceItems.GetAsync(canId));
        Assert.Empty(Events.Of(session));
        Assert.DoesNotContain(rig.Sim.Heard, message => message is SimRemoveWreck remove && remove.WreckId == canId);
    }

    [PgFact]
    public async Task Scoop_never_recovers_a_legacy_anchored_secure_container_even_with_its_password()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var (session, bound, container, _, system, _, _) = await MakeSpaceContainerAsync(rig, 3467,
            "{\"secureContainerState\":{\"anchored\":true,\"generalPassword\":\"fixture-password\"}}", shipTypeId: 28606);
        Events.Of(session);

        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(session, bound, "Scoop", new PyLong(container)));
        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(session, bound, "Scoop", new PyLong(container), new PyStr("wrong")));
        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(session, bound, "Scoop", new PyLong(container), new PyStr("fixture-password")));

        var item = (await rig.Items.GetAsync(container))!;
        Assert.Equal(((long)system, CharacterShips.InSpaceFlag), (item.LocationId, item.Flag));
        Assert.NotNull(await rig.SpaceItems.GetAsync(container));
        Assert.Empty(Events.Of(session));
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimRemoveWreck>(), message => message.WreckId == container);
    }

    [PgTheory]
    [InlineData(false, 60_000L)]
    [InlineData(true, 12_345L)]
    public async Task Anchor_uses_the_bound_dogma_effect_and_completes_at_the_type_or_default_delay(
        bool overrideDelay, long delay)
    {
        await using var rig = await Rig.CreateAsync(staticsOverride: overrideDelay ? WithAnchorDelayAsync : null);
        RegisterContainerDogma(rig);
        var (session, _, _, owner, ship) = await MakeSpacePilotAsync(rig);
        var granted = (await rig.Ships.GrantAsync(owner, 3467, 1, singleton: true))!.Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, granted.Id, ship, CharacterShips.CargoFlag);
            await transaction.CommitAsync();
        }
        var container = granted.Id;
        Assert.Equal(container, await rig.Containers.LaunchFromShipAsync(session, container, default));
        Assert.Equal(SimContainerAnchor.Free, rig.Sim.Heard.OfType<SimPlaceWreck>().Last(p => p.WreckId == container).Anchor);
        var now = rig.Now;

        Assert.Equal(1, Events.Number(await ContainerEffectAsync(rig, session, container, 649)));
        var pending = (await rig.SpaceItems.GetAsync(container))!;
        Assert.Equal((ContainerAnchorState.Anchoring, now + delay), (pending.AnchorState, pending.AnchorCompletesAtMs));
        Assert.Same(PyNone.Instance, await ContainerEffectAsync(rig, session, container, 649));
        Assert.Same(PyNone.Instance, await ContainerEffectAsync(rig, session, container, 650));

        rig.Now = pending.AnchorCompletesAtMs - 1;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(ContainerAnchorState.Anchoring, (await rig.SpaceItems.GetAsync(container))!.AnchorState);

        rig.Now++;
        await rig.Scheduler.RunDueAsync();
        var anchored = (await rig.SpaceItems.GetAsync(container))!;
        Assert.Equal((ContainerAnchorState.Anchored, 0L), (anchored.AnchorState, anchored.AnchorCompletesAtMs));
        Assert.Equal(SimContainerAnchor.Anchored, rig.Sim.Heard.OfType<SimPlaceWreck>().Last(p => p.WreckId == container).Anchor);
    }

    [PgFact]
    public async Task Unanchor_uses_the_type_delay_then_allows_the_owner_to_scoop_with_contents_and_password()
    {
        await using var rig = await Rig.CreateAsync();
        RegisterContainerDogma(rig);
        rig.UseShipInventoryService();
        var (session, bound, container, _, _, owner, ship) = await MakeSpaceContainerAsync(rig, 3467, null, shipTypeId: 28606);
        long child;
        var passwordRevision = Guid.NewGuid();
        var verifier = new byte[48];
        System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2("open-me", verifier.AsSpan(0, 16), verifier.AsSpan(16), 600_000,
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            child = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(34, owner, container, CharacterShips.ContainerFlag, 5, Singleton: false));
            await rig.Items.SetSecurePasswordAsync(connection, transaction,
                container, 1, verifier, passwordRevision, audit: false, token: default);
            await transaction.CommitAsync();
        }
        Assert.True(await rig.Items.SetCustomNameAsync(container, "Field supplies"));
        await AnchorCompletelyAsync(rig, session, container);
        Assert.Equal("Field supplies", rig.Sim.Heard.OfType<SimPlaceWreck>().Last(p => p.WreckId == container).Kind.Name);

        var now = rig.Now;
        const long delay = 60_000;
        Assert.Equal(1, Events.Number(await ContainerEffectAsync(rig, session, container, 650)));
        var pending = (await rig.SpaceItems.GetAsync(container))!;
        Assert.Equal((ContainerAnchorState.Unanchoring, now + delay), (pending.AnchorState, pending.AnchorCompletesAtMs));
        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(session, bound, "Scoop", new PyLong(container)));
        Assert.NotNull(await rig.SpaceItems.GetAsync(container));

        rig.Now = now + delay;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(ContainerAnchorState.Free, (await rig.SpaceItems.GetAsync(container))!.AnchorState);
        Assert.Equal(SimContainerAnchor.Free, rig.Sim.Heard.OfType<SimPlaceWreck>().Last(p => p.WreckId == container).Anchor);
        Assert.False(await rig.Items.CanReadSecureContainerAsync(container, new HashSet<Guid>(), default));
        Assert.True(await rig.Items.CanReadSecureContainerAsync(container, new HashSet<Guid> { passwordRevision }, default));

        foreach (var password in new PyValue[][] { [], [new PyStr("wrong-one")] })
        {
            var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
                rig.RegisteredCallAsync(session, bound, "Scoop", [new PyLong(container), .. password]));
            Assert.Equal("ShpScoopSecureCC", refused.Error.UserErrorMessage);
        }
        Assert.NotNull(await rig.SpaceItems.GetAsync(container));
        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(session, bound, "Scoop", new PyLong(container), new PyStr("open-me")));
        Assert.Null(await rig.SpaceItems.GetAsync(container));
        var recovered = (await rig.Items.GetAsync(container))!;
        Assert.Equal((ship, "Field supplies"), (recovered.LocationId, recovered.CustomName));
        Assert.Equal(container, (await rig.Items.GetAsync(child))!.LocationId);
        Assert.False(await rig.Items.CanReadSecureContainerAsync(container, new HashSet<Guid>(), default));
    }

    [PgFact]
    public async Task An_unrelated_pilot_cannot_anchor_unanchor_or_scoop_a_secure_container()
    {
        await using var rig = await Rig.CreateAsync();
        RegisterContainerDogma(rig);
        rig.UseShipInventoryService();
        var (owner, _, container, _, system, _, _) = await MakeSpaceContainerAsync(rig, 3467, null);
        var (other, bound, otherSystem, _, _) = await MakeSpacePilotAsync(rig, account: 2);
        Assert.Equal(system, otherSystem);

        Assert.Same(PyNone.Instance, await ContainerEffectAsync(rig, other, container, 649));
        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(other, bound, "Scoop", new PyLong(container)));
        Assert.Equal(ContainerAnchorState.Legacy, (await rig.SpaceItems.GetAsync(container))!.AnchorState);

        await AnchorCompletelyAsync(rig, owner, container);
        Assert.Same(PyNone.Instance, await ContainerEffectAsync(rig, other, container, 650));
        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(other, bound, "Scoop", new PyLong(container)));
        Assert.Equal(ContainerAnchorState.Anchored, (await rig.SpaceItems.GetAsync(container))!.AnchorState);
    }

    [PgFact]
    public async Task A_pilot_may_anchor_a_container_owned_by_the_pilots_corporation()
    {
        await using var rig = await Rig.CreateAsync();
        RegisterContainerDogma(rig);
        var (session, _, system, owner, ship) = await MakeSpacePilotAsync(rig);
        var corporation = (await rig.Characters.GetAsync(owner))!.CorporationId;
        var container = await MakeSpaceContainerItemAsync(rig, corporation, ship, system, 3467, null);
        var position = (await rig.SpaceItems.GetAsync(container))!;
        await rig.SpaceItems.SaveAsync(position with { CharacterId = 0, CorporationId = corporation });

        await AnchorCompletelyAsync(rig, session, container);

        Assert.Equal(corporation, (await rig.Items.GetAsync(container))!.OwnerId);
        Assert.Equal(1, Events.Number(await ContainerEffectAsync(rig, session, container, 650)));
    }

    [PgFact]
    public async Task Anchor_checks_the_client_configuration_range_and_the_type_effect()
    {
        await using var rig = await Rig.CreateAsync();
        RegisterContainerDogma(rig);
        var (session, _, container, _, system, owner, ship) = await MakeSpaceContainerAsync(rig, 3467, null);
        var plain = await MakeSpaceContainerItemAsync(rig, owner, ship, system, 3296, null);
        rig.Sim.MeasureAnswer = 4999;
        Assert.Same(PyNone.Instance, await ContainerEffectAsync(rig, session, plain, 649));
        rig.Sim.MeasureAnswer = 5000;
        Assert.Same(PyNone.Instance, await ContainerEffectAsync(rig, session, container, 649));
        Assert.Equal(ContainerAnchorState.Legacy, (await rig.SpaceItems.GetAsync(container))!.AnchorState);
        rig.Sim.MeasureAnswer = 4999;
        Assert.Equal(1, Events.Number(await ContainerEffectAsync(rig, session, container, 649)));
    }

    [PgFact]
    public async Task Anchoring_replaces_the_floating_expiry_and_refreshes_it_when_contents_change()
    {
        await using var rig = await Rig.CreateAsync();
        RegisterContainerDogma(rig);
        var (session, _, container, _, _, owner, ship) = await MakeSpaceContainerAsync(rig, 3467, null);
        var floatingExpiry = (await rig.SpaceItems.GetAsync(container))!.ExpiresAtMs;
        var lifetime = (long)TimeSpan.FromDays(30).TotalMilliseconds;
        await AnchorCompletelyAsync(rig, session, container);
        Assert.Equal(rig.Now + lifetime, (await rig.SpaceItems.GetAsync(container))!.ExpiresAtMs);

        rig.Now = floatingExpiry;
        await rig.Containers.ExpireDueAsync(rig.Now);
        var ore = (await rig.Ships.GrantAsync(owner, 34, 1, singleton: false))!.Single().After;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, ore.Id, ship, CharacterShips.CargoFlag);
            await transaction.CommitAsync();
        }
        Assert.Equal(ore.Id, await rig.Containers.MoveAsync(session, ore.Id, ship, container, 1, default));
        var renewed = (await rig.SpaceItems.GetAsync(container))!.ExpiresAtMs;
        Assert.Equal(rig.Now + lifetime, renewed);
        await rig.Containers.ExpireDueAsync(renewed - 1);
        Assert.NotNull(await rig.Items.GetAsync(ore.Id));
        await rig.Containers.ExpireDueAsync(renewed);
        Assert.Null(await rig.SpaceItems.GetAsync(container));
        Assert.Null(await rig.Items.GetAsync(container));
        Assert.Null(await rig.Items.GetAsync(ore.Id));
    }

    [PgFact]
    public async Task A_pending_anchor_survives_a_host_restart_and_the_simulation_replays_the_final_state()
    {
        await using var rig = await Rig.CreateAsync();
        RegisterContainerDogma(rig);
        var (session, _, container, _, system, _, _) = await MakeSpaceContainerAsync(rig, 3467, null);
        Assert.Equal(1, Events.Number(await ContainerEffectAsync(rig, session, container, 649)));
        var pending = (await rig.SpaceItems.GetAsync(container))!;
        rig.Containers.Dispose();

        var reopened = new PgSpaceItemStore(rig.Source, rig.SpaceSchema);
        var scheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema);
        using var restarted = new SpaceContainers(rig.Sim, rig.Ships, rig.Items, reopened,
            new PgWorkCycleLedger(rig.Source, rig.SpaceSchema), new EventBusFacts(rig.Events), rig.Statics, rig.Space,
            () => rig.Now, scheduler: scheduler, source: rig.Source);
        rig.Sim.Lose();
        rig.Sim.Heard.Clear();
        await restarted.RestoreAsync(system);
        Assert.Equal(SimContainerAnchor.Anchoring, rig.Sim.Heard.OfType<SimPlaceWreck>().Last(p => p.WreckId == container).Anchor);

        rig.Now = pending.AnchorCompletesAtMs;
        await scheduler.RunDueAsync();
        Assert.Equal(ContainerAnchorState.Anchored, (await reopened.GetAsync(container))!.AnchorState);

        rig.Sim.Lose();
        rig.Sim.Heard.Clear();
        await restarted.RestoreAsync(system);
        var replayed = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), p => p.WreckId == container);
        Assert.Equal(SimContainerAnchor.Anchored, replayed.Anchor);
        Assert.Equal(pending.Position, replayed.Position);
    }

    private static async Task<DogmaStatic> WithAnchorDelayAsync(DogmaStatic statics)
    {
        const int secureContainerType = 3467;
        await statics.EnsureTypesAsync([secureContainerType]);
        var type = Assert.IsType<TypeDef>(statics.Type(secureContainerType));
        var attributes = new Dictionary<int, double>(type.Attributes) { [556] = 12_345 };
        return statics.WithFixtures([type with { Attributes = attributes }]);
    }

    private static void RegisterContainerDogma(Rig rig) =>
        rig.Registry.Register(new DogmaIMService(rig.Statics, rig.Ships, () => rig.Now,
            (_, _, _, _, _, _) => ValueTask.FromResult<bool?>(null), space: rig.Space,
            changeContainerAnchor: rig.Containers.ChangeContainerAnchorAsync));

    private static async Task<PyValue> ContainerEffectAsync(Rig rig, ClientSession session, long container, int effect)
    {
        var result = Assert.IsType<PyTuple>(await rig.RegisteredCallAsync(session, "dogmaIM", "MachoBindObject",
            Py.Tuple(new PyLong(session.GetInt("solarsystemid")!.Value), new PyInt(5)),
            Py.Tuple(new PyStr("Activate"), Py.Tuple(new PyLong(container), new PyInt(effect)), PyNone.Instance)));
        return result.Items[1];
    }

    private static async Task AnchorCompletelyAsync(Rig rig, ClientSession session, long container)
    {
        Assert.Equal(1, Events.Number(await ContainerEffectAsync(rig, session, container, 649)));
        var pending = (await rig.SpaceItems.GetAsync(container))!;
        Assert.Equal(ContainerAnchorState.Anchoring, pending.AnchorState);
        Assert.True(pending.AnchorCompletesAtMs > rig.Now);
        rig.Now = pending.AnchorCompletesAtMs;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(ContainerAnchorState.Anchored, (await rig.SpaceItems.GetAsync(container))!.AnchorState);
    }

    [PgFact]
    public async Task ScoopToFleetHangar_uses_the_registered_route_and_persists_the_selected_hold()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var (session, bound, canId, _, _, characterId, shipId) =
            await MakeSpaceCanAsync(rig, shipTypeId: 28_606);
        Events.Of(session);

        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(
            session, bound, "ScoopToFleetHangar", new PyLong(canId)));

        var can = (await rig.Items.GetAsync(canId))!;
        Assert.Equal((characterId, shipId, CharacterShips.FleetHangarFlag), (can.OwnerId, can.LocationId, can.Flag));
        Assert.Null(await rig.SpaceItems.GetAsync(canId));
        Assert.Contains(rig.Sim.Heard, message => message is SimRemoveWreck remove && remove.WreckId == canId);
        Assert.Equal("OnItemChange", Assert.Single(Events.Of(session)).Name);
    }

    [PgFact]
    public async Task ScoopToInfrastructureHold_accepts_a_mobile_depot_when_the_SDE_hull_has_that_hold()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        const int squallTypeId = 81_008;
        await rig.Statics.EnsureTypesAsync([squallTypeId]);
        var depotType = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"]))
            .First(type => type.Name == "Mobile Depot");
        var (session, bound, systemId, characterId, shipId) = await MakeSpacePilotAsync(rig, shipTypeId: squallTypeId);
        var depotId = await MakeSpaceContainerItemAsync(rig, characterId, shipId, systemId, depotType.TypeId, null);
        var character = await rig.Characters.GetAsync(characterId) ?? throw new InvalidOperationException("Test pilot is missing.");
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var depotSpace = (await rig.SpaceItems.GetAsync(connection, transaction, depotId))!;
            await rig.SpaceItems.SaveAsync(connection, transaction, depotSpace with
            {
                CharacterId = characterId,
                CorporationId = character.CorporationId,
                AllianceId = character.AllianceId ?? 0,
            });
            await rig.Deployed.SaveAsync(connection, transaction, new DeployedRecord(
                depotId, "mobile_depot", systemId, "Mobile Depot", depotType.TypeId, depotType.GroupId,
                [0, 0, 0], 50, characterId, checked((int)character.CorporationId), checked((int)(character.AllianceId ?? 0)),
                shipId, rig.Now + 86_400_000));
            await transaction.CommitAsync();
        }
        Events.Of(session);

        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(
            session, bound, "ScoopToInfrastructureHold", new PyLong(depotId)));

        var depot = (await rig.Items.GetAsync(depotId))!;
        Assert.Equal((characterId, shipId, 185), (depot.OwnerId, depot.LocationId, depot.Flag));
        Assert.Null(await rig.SpaceItems.GetAsync(depotId));
        Assert.Null(await rig.Deployed.GetAsync(depotId));
        Assert.Contains(rig.Sim.Heard.OfType<SimRemoveDeployed>(), removal => removal.DeployableId == depotId);
        Assert.Equal("OnItemsChanged", Assert.Single(Events.Of(session)).Name);
    }

    [PgTheory]
    [InlineData("Mobile Depot", "mobile_depot", "Scoop", CharacterShips.CargoFlag)]
    [InlineData("Mobile Depot", "mobile_depot", "ScoopToMobileDepotHold", 183)]
    [InlineData("Mobile Tractor Unit", "mobile_tractor_unit", "Scoop", CharacterShips.CargoFlag)]
    public async Task Mobile_storage_lists_legacy_and_new_cargo_then_ejects_both_on_scoop(
        string group, string kind, string method, int holdFlag)
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var depotType = (await rig.Statics.TypesInGroupsAsync([group])).First(type => type.Name == group);
        var (session, bound, systemId, characterId, shipId) = await MakeSpacePilotAsync(rig, shipTypeId: 77114);
        var depotId = await MakeSpaceContainerItemAsync(rig, characterId, shipId, systemId, depotType.TypeId, null);
        long contentId;
        long newContentId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            contentId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(34, characterId, depotId, CharacterShips.ContainerFlag, 3, Singleton: false));
            newContentId = await rig.Items.CreateAsync(connection, transaction,
                new NewItem(35, characterId, shipId, CharacterShips.CargoFlag, 2, Singleton: false));
            var depotSpace = (await rig.SpaceItems.GetAsync(connection, transaction, depotId))!;
            var character = await rig.Characters.GetAsync(characterId) ?? throw new InvalidOperationException("Test pilot is missing.");
            await rig.SpaceItems.SaveAsync(connection, transaction, depotSpace with
            {
                CharacterId = characterId,
                CorporationId = character.CorporationId,
                AllianceId = character.AllianceId ?? 0,
            });
            await rig.Deployed.SaveAsync(connection, transaction, new DeployedRecord(
                depotId, kind, systemId, group, depotType.TypeId, depotType.GroupId,
                [0, 0, 0], 50, characterId, checked((int)character.CorporationId), checked((int)(character.AllianceId ?? 0)),
                shipId, rig.Now + 86_400_000));
            await transaction.CommitAsync();
        }
        async Task<string> OpenInventory() => Rig.OidOf(await rig.InventoryCallAsync(session, "GetInventoryFromId", null,
            [new PyLong(depotId), new PyInt(0)]));
        var cargo = Eve.Services.Py.Dict(("flag", new PyInt(CharacterShips.CargoFlag)));
        var inv = await OpenInventory();
        var added = await rig.InventoryCallAsync(session, "Add", inv, [new PyLong(newContentId), new PyLong(shipId)], cargo);
        if (kind == "mobile_tractor_unit")
        {
            // A pilot cannot put cargo into a tractor unit: it fills its hold with what it collects.
            Assert.Same(PyNone.Instance, added);
            Assert.Equal(shipId, (await rig.Items.GetAsync(newContentId))!.LocationId);
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await rig.Items.MoveAsync(connection, transaction, newContentId, depotId, CharacterShips.CargoFlag);
            await transaction.CommitAsync();
        }
        else
        {
            Assert.Equal(newContentId, Events.Number(added));
        }
        Assert.Equal(CharacterShips.CargoFlag, (await rig.Items.GetAsync(newContentId))!.Flag);
        var rows = Assert.IsType<PyList>(await rig.InventoryCallAsync(session, "List", await OpenInventory(), [], cargo));
        Assert.Equal(new[] { contentId, newContentId }.Order(),
            rows.Items.Select(row => Events.Number(Assert.IsType<PyPackedRow>(row).Values[0])).Order());
        Assert.All(rows.Items.Cast<PyPackedRow>(), row =>
        {
            Assert.Equal(depotId, Events.Number(row.Values[3]));
            Assert.Equal((long)CharacterShips.CargoFlag, Events.Number(row.Values[4]));
        });
        Events.Of(session);

        Assert.Same(PyNone.Instance, await rig.RegisteredCallAsync(session, bound, method, new PyLong(depotId)));

        var ejected = Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), wreck => wreck.WreckId != depotId);
        var can = (await rig.Items.GetAsync(ejected.WreckId))!;
        var content = (await rig.Items.GetAsync(contentId))!;
        var depot = (await rig.Items.GetAsync(depotId))!;
        var canSpace = (await rig.SpaceItems.GetAsync(can.Id))!;
        Assert.Equal((characterId, systemId, CharacterShips.InSpaceFlag, 1L),
            (can.OwnerId, can.LocationId, can.Flag, can.Quantity));
        Assert.Equal((can.Id, CharacterShips.ContainerFlag, characterId, 3L),
            (content.LocationId, content.Flag, content.OwnerId, content.Quantity));
        Assert.Equal(can.Id, (await rig.Items.GetAsync(newContentId))!.LocationId);
        Assert.Equal((characterId, shipId, holdFlag), (depot.OwnerId, depot.LocationId, depot.Flag));
        Assert.Equal((systemId, shipId, rig.Now + 7_200_000),
            (canSpace.SolarSystemId, canSpace.LauncherId, canSpace.ExpiresAtMs));
        Assert.Null(await rig.SpaceItems.GetAsync(depotId));
        Assert.Null(await rig.Deployed.GetAsync(depotId));

        var notifications = Events.Of(session);
        Assert.Equal(["OnItemsChanged", "OnItemsChanged", "OnItemsChanged", "OnItemsChanged"], notifications.Select(e => e.Name));
        Assert.Contains(rig.Sim.Heard.OfType<SimRemoveDeployed>(), removal => removal.DeployableId == depotId);
        Assert.Equal(ejected.Position, canSpace.Position);
        Assert.Equal(ejected.Direction, canSpace.Direction);
    }

    [PgFact]
    public async Task ScoopToMobileDepotHold_names_the_depot_hold_when_the_depot_does_not_fit()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var depotType = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"]))
            .First(type => type.Name == "Mobile Depot");
        var (session, bound, systemId, characterId, shipId) = await MakeSpacePilotAsync(rig, shipTypeId: 77114);
        var depotId = await MakeMobileDepotAsync(rig, characterId, shipId, systemId, depotType.TypeId, depotType.GroupId);
        var capacity = (await rig.Ships.RoomAsync(characterId, shipId, 183))!.Value.Capacity;
        await rig.Statics.EnsureTypesAsync([34]);
        var unitVolume = rig.Statics.Type(34)!.Attributes[rig.Statics.AttributeId("volume")!.Value];
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.CreateAsync(connection, transaction,
                new NewItem(34, characterId, shipId, 183, (long)Math.Floor(capacity / unitVolume), Singleton: false));
            await transaction.CommitAsync();
        }
        Events.Of(session);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.RegisteredCallAsync(
            session, bound, "ScoopToMobileDepotHold", new PyLong(depotId)));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal("There is not enough room in the Mobile Depot Hold.", NoticeOf(error));
        var depot = (await rig.Items.GetAsync(depotId))!;
        Assert.Equal((systemId, CharacterShips.InSpaceFlag), (depot.LocationId, depot.Flag));
        Assert.NotNull(await rig.SpaceItems.GetAsync(depotId));
        Assert.NotNull(await rig.Deployed.GetAsync(depotId));
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task ScoopToMobileDepotHold_names_the_refusal_when_the_pilot_is_not_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var depotType = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"]))
            .First(type => type.Name == "Mobile Depot");
        var character = await rig.NewCharacterAsync("Docked scoop pilot", shipTypeId: 77114);
        var session = await rig.SessionAsync(character);
        var bound = await rig.BindShipAsync(session);
        // A docked session has no solar system; the depot only needs a system id, and the pilot is refused as not in space.
        const int systemId = 30000142;
        var depotId = await MakeMobileDepotAsync(rig, character.CharacterId, character.ShipId, systemId,
            depotType.TypeId, depotType.GroupId);
        Events.Of(session);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.RegisteredCallAsync(
            session, bound, "ScoopToMobileDepotHold", new PyLong(depotId)));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal("Unable to scoop this item.", NoticeOf(error));
        Assert.NotNull(await rig.SpaceItems.GetAsync(depotId));
        Assert.NotNull(await rig.Deployed.GetAsync(depotId));
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task ScoopToMobileDepotHold_names_the_refusal_when_the_depot_is_still_activating()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var depotType = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"]))
            .First(type => type.Name == "Mobile Depot");
        var (session, bound, systemId, characterId, shipId) = await MakeSpacePilotAsync(rig, shipTypeId: 77114);
        var depotId = await MakeMobileDepotAsync(rig, characterId, shipId, systemId, depotType.TypeId, depotType.GroupId);
        await ChangeDeployedAsync(rig, depotId, record => record with { ActivateAtMs = rig.Now + 60_000 });
        Events.Of(session);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.RegisteredCallAsync(
            session, bound, "ScoopToMobileDepotHold", new PyLong(depotId)));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal("Mobile Depot is still activating.", NoticeOf(error));
        var depot = (await rig.Items.GetAsync(depotId))!;
        Assert.Equal((systemId, CharacterShips.InSpaceFlag), (depot.LocationId, depot.Flag));
        Assert.NotNull(await rig.Deployed.GetAsync(depotId));
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task ScoopToMobileDepotHold_names_the_refusal_when_another_pilot_owns_the_depot()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var depotType = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"]))
            .First(type => type.Name == "Mobile Depot");
        var (session, bound, systemId, characterId, shipId) = await MakeSpacePilotAsync(rig, shipTypeId: 77114);
        var depotId = await MakeMobileDepotAsync(rig, characterId, shipId, systemId, depotType.TypeId, depotType.GroupId);
        await ChangeDeployedAsync(rig, depotId, record => record with { OwnerId = characterId + 1 });
        Events.Of(session);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.RegisteredCallAsync(
            session, bound, "ScoopToMobileDepotHold", new PyLong(depotId)));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal("Only the owner can scoop this Mobile Depot.", NoticeOf(error));
        var depot = (await rig.Items.GetAsync(depotId))!;
        Assert.Equal((systemId, CharacterShips.InSpaceFlag), (depot.LocationId, depot.Flag));
        Assert.NotNull(await rig.Deployed.GetAsync(depotId));
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task ScoopToMobileDepotHold_names_the_refusal_when_the_ship_has_no_mobile_depot_hold()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var depotType = (await rig.Statics.TypesInGroupsAsync(["Mobile Depot"]))
            .First(type => type.Name == "Mobile Depot");
        // The default space pilot flies a Rifter, whose hull has no Mobile Depot Hold.
        var (session, bound, systemId, characterId, shipId) = await MakeSpacePilotAsync(rig);
        var depotId = await MakeMobileDepotAsync(rig, characterId, shipId, systemId, depotType.TypeId, depotType.GroupId);
        Events.Of(session);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.RegisteredCallAsync(
            session, bound, "ScoopToMobileDepotHold", new PyLong(depotId)));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal("This ship does not have a Mobile Depot Hold.", NoticeOf(error));
        var depot = (await rig.Items.GetAsync(depotId))!;
        Assert.Equal((systemId, CharacterShips.InSpaceFlag), (depot.LocationId, depot.Flag));
        Assert.NotNull(await rig.Deployed.GetAsync(depotId));
        Assert.Empty(Events.Of(session));
    }

    [PgFact]
    public async Task ScoopToMobileDepotHold_names_the_refusal_for_an_item_id_that_is_not_positive()
    {
        await using var rig = await Rig.CreateAsync();
        rig.UseShipInventoryService();
        var (session, bound, _, _, _) = await MakeSpacePilotAsync(rig, shipTypeId: 77114);
        Events.Of(session);

        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.RegisteredCallAsync(
            session, bound, "ScoopToMobileDepotHold", new PyLong(0)));

        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        Assert.Equal("Unable to scoop this item.", NoticeOf(error));
        Assert.Empty(Events.Of(session));
    }

    private static async Task ChangeDeployedAsync(Rig rig, long depotId, Func<DeployedRecord, DeployedRecord> change)
    {
        var record = await rig.Deployed.GetAsync(depotId) ?? throw new InvalidOperationException("Test depot record is missing.");
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Deployed.SaveAsync(connection, transaction, change(record));
        await transaction.CommitAsync();
    }

    private static async Task<(ClientSession Session, string Bound, long Can, long Cargo, int System, long Character, long Ship)>
        MakeSpaceCanAsync(Rig rig, bool withCargo = false, int shipTypeId = 587)
    {
        var (session, bound, systemId, characterId, shipId) = await MakeSpacePilotAsync(rig, shipTypeId);
        var canId = await MakeSpaceContainerItemAsync(rig, characterId, shipId, systemId, 3296, null);
        long cargoId = 0;
        if (withCargo)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            cargoId = await rig.Items.CreateAsync(connection, transaction, new NewItem(34, characterId, canId, 0, 5, Singleton: false));
            await transaction.CommitAsync();
        }
        return (session, bound, canId, cargoId, systemId, characterId, shipId);
    }

    private static async Task<(ClientSession Session, string Bound, long Container, long Cargo, int System, long Character, long Ship)>
        MakeSpaceContainerAsync(Rig rig, int typeId, string? customInfo, int shipTypeId = 587)
    {
        var (session, bound, systemId, characterId, shipId) = await MakeSpacePilotAsync(rig, shipTypeId);
        var itemId = await MakeSpaceContainerItemAsync(rig, characterId, shipId, systemId, typeId, customInfo);
        return (session, bound, itemId, 0, systemId, characterId, shipId);
    }

    private static async Task<(ClientSession Session, string Bound, int System, long Character, long Ship)> MakeSpacePilotAsync(
        Rig rig, int shipTypeId = 587, int account = 1)
    {
        var character = await rig.NewCharacterAsync($"Scoop test {account}", account, shipTypeId);
        var session = await rig.SessionAsync(character, account);
        var bound = await rig.BindShipAsync(session);
        Assert.Same(PyNone.Instance, await rig.ShipCallAsync(session, "Undock", bound,
            new PyLong(session.GetInt("shipid")!.Value), PyBool.False));
        await rig.BindBeyonceAsync(session);
        bound = await rig.BindShipInSpaceAsync(session);
        return (session, bound, checked((int)session.GetInt("solarsystemid")!.Value), character.CharacterId, character.ShipId);
    }

    private static async Task<long> MakeSpaceContainerItemAsync(
        Rig rig, long characterId, long shipId, int systemId, int typeId, string? customInfo)
    {
        await rig.Statics.EnsureTypesAsync([typeId]);
        var type = rig.Statics.Type(typeId)!;
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var itemId = await rig.Items.CreateAsync(connection, transaction,
            new NewItem(typeId, characterId, systemId, CharacterShips.InSpaceFlag, 1, Singleton: true, CustomInfo: customInfo));
        await rig.SpaceItems.SaveAsync(connection, transaction, new SpaceItem(
            itemId, systemId, [0, 0, 0], [1, 0, 0], Math.Max(1, type.Attributes.GetValueOrDefault(162, 1)),
            type.GroupId, shipId, characterId, 0, 0, 0, rig.Now + 86_400_000));
        await transaction.CommitAsync();
        return itemId;
    }

    private static async Task<long> MakeMobileDepotAsync(
        Rig rig, long characterId, long shipId, int systemId, int typeId, int groupId)
    {
        var depotId = await MakeSpaceContainerItemAsync(rig, characterId, shipId, systemId, typeId, null);
        var character = await rig.Characters.GetAsync(characterId) ?? throw new InvalidOperationException("Test pilot is missing.");
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var depotSpace = (await rig.SpaceItems.GetAsync(connection, transaction, depotId))!;
        await rig.SpaceItems.SaveAsync(connection, transaction, depotSpace with
        {
            CharacterId = characterId,
            CorporationId = character.CorporationId,
            AllianceId = character.AllianceId ?? 0,
        });
        await rig.Deployed.SaveAsync(connection, transaction, new DeployedRecord(
            depotId, "mobile_depot", systemId, "Mobile Depot", typeId, groupId,
            [0, 0, 0], 50, characterId, checked((int)character.CorporationId), checked((int)(character.AllianceId ?? 0)),
            shipId, rig.Now + 86_400_000));
        await transaction.CommitAsync();
        return depotId;
    }

    private static string NoticeOf(MachoWrappedException error)
    {
        var header = (PyTuple)((PyObjectEx)error.Error.Payload).Header;
        var args = (PyTuple)header.Items[1];
        return Eve.Macho.JsSemantics.PlainText(Assert.Single(Assert.IsType<PyDict>(args.Items[1]).Entries).Value) ?? string.Empty;
    }

}
