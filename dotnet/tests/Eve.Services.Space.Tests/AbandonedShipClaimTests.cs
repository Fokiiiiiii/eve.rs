using Eve.Characters;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class AbandonedShipClaimTests
{
    [PgFact]
    public async Task Combat_logoff_hulls_remain_selected_and_cannot_be_boarded_or_scooped_after_restart()
    {
        using var timers = Rig.CooldownElapsedTimers();
        await using var rig = await Rig.CreateAsync(localTimers: timers);
        const int victimType = 587;
        var victim = await rig.NewCharacterAsync(shipTypeId: victimType);
        var boarder = await rig.NewCharacterAsync("Boarding fixture", account: 2, shipTypeId: CharacterShips.CapsuleTypeId);
        var carrier = await rig.NewCharacterAsync("Maintenance fixture", account: 3, shipTypeId: 28606);
        await SpaceServiceTests.TrainBoardingSkillsAsync(rig, boarder.CharacterId, victimType);
        var victimSession = await UndockAsync(rig, victim, 1);
        var boarderSession = await UndockAsync(rig, boarder, 2);
        var carrierSession = await UndockAsync(rig, carrier, 3);
        long cargo;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            cargo = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(215, victim.CharacterId, victim.ShipId, CharacterShips.CargoFlag, 10, false));
            await transaction.CommitAsync();
        }
        var system = checked((int)victimSession.GetInt("solarsystemid")!.Value);
        var deadline = rig.Now + Eve.Crimewatch.CombatState.PvpDurationMs;
        rig.Space.CrimewatchStateOf = (character, _) => Task.FromResult(character == victim.CharacterId
            ? new Eve.Crimewatch.CombatState(0, deadline, 0, 0, Eve.Crimewatch.Flag.None, 0, system)
            : new Eve.Crimewatch.CombatState(0, 0, 0, 0, Eve.Crimewatch.Flag.None, 0, system));
        victimSession.Close();
        await rig.Space.QuiesceAsync();
        var offline = Assert.IsType<SpaceItem>(await rig.SpaceItems.GetAsync(victim.ShipId));
        Assert.Equal(SpaceItemKind.CombatLogoffShip, offline.Kind);

        await AssertProtectedAsync(rig.Space, rig.Sim);

        await rig.Space.OnCharacterLeavingAsync(boarderSession, boarder.CharacterId, CancellationToken.None);
        await rig.Space.OnCharacterLeavingAsync(carrierSession, carrier.CharacterId, CancellationToken.None);
        await rig.Space.QuiesceAsync();
        var freshSimulation = new FakeSim();
        using var restarted = new SpaceSessions(
            freshSimulation, rig.Ships, rig.Statics, rig.Stations, rig.Systems, () => rig.Now,
            localTimers: timers, spaceItems: rig.SpaceItems);
        await restarted.OnCharacterEnteredAsync(boarderSession, boarder.CharacterId, CancellationToken.None);
        await restarted.OnCharacterEnteredAsync(carrierSession, carrier.CharacterId, CancellationToken.None);
        Assert.True(await restarted.RestoreCombatLogoffShipAsync(offline, CancellationToken.None));
        await AssertProtectedAsync(restarted, freshSimulation);

        async Task AssertProtectedAsync(SpaceSessions space, FakeSim simulation)
        {
            var insuranceInvalidations = 0;
            space.InvalidateInsuranceForBoarding = (_, _) =>
            {
                insuranceInvalidations++;
                return ValueTask.CompletedTask;
            };
            await Assert.ThrowsAsync<MachoWrappedException>(() =>
                space.BoardAsync(boarderSession, victim.ShipId, boarder.ShipId, CancellationToken.None).AsTask());
            await Assert.ThrowsAsync<MachoWrappedException>(() =>
                space.ScoopToSMAAsync(carrierSession, victim.ShipId, CancellationToken.None));

            // The persistence boundary must also reject a stale scene claim with the correct owner.
            Assert.Null(await rig.Ships.BoardInSpaceAsync(boarder.CharacterId, system, boarder.ShipId,
                victim.ShipId, victim.CharacterId, spaceItems: rig.SpaceItems));
            Assert.IsType<NothingHappened>(await rig.Ships.ScoopShipToMaintenanceBayAsync(
                carrier.CharacterId, carrier.ShipId, system, victim.ShipId, victim.CharacterId,
                (_, _, _) => throw new InvalidOperationException("An active hull must never be removed from the scene."),
                spaceItems: rig.SpaceItems));

            var hull = Assert.IsType<Eve.Inventory.Item>(await rig.Items.GetAsync(victim.ShipId));
            var stack = Assert.IsType<Eve.Inventory.Item>(await rig.Items.GetAsync(cargo));
            Assert.Equal((victim.CharacterId, (long)system, CharacterShips.InSpaceFlag),
                (hull.OwnerId, hull.LocationId, hull.Flag));
            Assert.Equal((victim.CharacterId, victim.ShipId), (stack.OwnerId, stack.LocationId));
            Assert.Equal(victim.ShipId, (await rig.Characters.GetAsync(victim.CharacterId))!.ShipId);
            Assert.Equal(boarder.ShipId, (await rig.Characters.GetAsync(boarder.CharacterId))!.ShipId);
            Assert.Equal(carrier.ShipId, (await rig.Characters.GetAsync(carrier.CharacterId))!.ShipId);
            Assert.Equal(SpaceItemKind.CombatLogoffShip, (await rig.SpaceItems.GetAsync(victim.ShipId))?.Kind);
            Assert.Empty(simulation.Heard.OfType<SimRemoveUnpilotedShip>());
            Assert.Equal(0, insuranceInvalidations);
        }
    }

    [PgFact]
    public async Task Simultaneous_boardings_can_claim_an_abandoned_hull_only_once()
    {
        using var timers = Rig.CooldownElapsedTimers();
        await using var rig = await Rig.CreateAsync(localTimers: timers);
        var owner = await rig.NewCharacterAsync();
        var first = await rig.NewCharacterAsync("First fixture", account: 2, shipTypeId: CharacterShips.CapsuleTypeId);
        var second = await rig.NewCharacterAsync("Second fixture", account: 3, shipTypeId: CharacterShips.CapsuleTypeId);
        var ownerSession = await UndockAsync(rig, owner, 1);
        await UndockAsync(rig, first, 2);
        await UndockAsync(rig, second, 3);
        var system = checked((int)ownerSession.GetInt("solarsystemid")!.Value);
        var cargo = await rig.GiveCargoAsync(owner.CharacterId, owner.ShipId);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        await rig.Space.EjectAsync(ownerSession, CancellationToken.None);
        await rig.SpaceItems.SaveAsync(new SpaceItem(owner.ShipId, system, [1000, 2000, 3000], [1, 0, 0],
            50, 0, 0, owner.CharacterId, 0, 0, 0, long.MaxValue, Kind: SpaceItemKind.LaunchedShip));

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ready = new CountdownEvent(2);
        async Task<ShipBoarding?> ClaimAsync(Created contender)
        {
            ready.Signal();
            await release.Task;
            return await rig.Ships.BoardInSpaceAsync(contender.CharacterId, system, contender.ShipId,
                owner.ShipId, owner.CharacterId, spaceItems: rig.SpaceItems);
        }

        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.NotNull(await rig.Items.LockAndGetAsync(connection, transaction, owner.ShipId));
        var claims = new[] { ClaimAsync(first), ClaimAsync(second) };
        Assert.True(ready.IsSet);
        release.SetResult();
        await transaction.CommitAsync();
        var winner = Assert.Single((await Task.WhenAll(claims).WaitAsync(TimeSpan.FromSeconds(10))).OfType<ShipBoarding>());
        var selected = new[]
        {
            (await rig.Characters.GetAsync(first.CharacterId))!.ShipId,
            (await rig.Characters.GetAsync(second.CharacterId))!.ShipId
        };
        Assert.Single(selected, id => id == owner.ShipId);
        Assert.Equal(winner.BoarderCharacterId, (await rig.Items.GetAsync(owner.ShipId))!.OwnerId);
        Assert.Equal(winner.BoarderCharacterId, (await rig.Items.GetAsync(cargo))!.OwnerId);
        Assert.Null(await rig.SpaceItems.GetAsync(owner.ShipId));
        Assert.NotEqual(owner.ShipId, (await rig.Characters.GetAsync(owner.CharacterId))!.ShipId);
    }

    private static async Task<ClientSession> UndockAsync(Rig rig, Created character, long sessionId)
    {
        var session = await rig.SessionAsync(character, sessionId);
        var bound = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", bound, new PyLong(character.ShipId), PyBool.False);
        rig.Space.Transitions.EndSessionChange((ulong)sessionId);
        return session;
    }
}
