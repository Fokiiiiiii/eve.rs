using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;

namespace Eve.Ships.Tests;

public sealed class AcademyShipTests
{
    // Synthetic fitting. Rack order and stack sizes follow academyships/common/fit_layout.py:23-45.
    private static readonly AcademyOffer Offer = new(41, 101, true,
        [new(102, 1), new(103, 2), new(104, 3)], [new(105, 120)]);

    private static DogmaStatic Catalog() => new([], [], [
        new(101, 1, 6, new Dictionary<int, double> { [Slots.HighSlots] = 2, [Slots.LowSlots] = 1 }, []),
        new(102, 2, 7, new Dictionary<int, double>(), [11]),
        new(103, 3, 7, new Dictionary<int, double>(), [12]),
        new(104, 4, 18, new Dictionary<int, double>(), []),
        new(105, 5, 8, new Dictionary<int, double>(), []),
        new(CharacterShips.CapsuleTypeId, 29, 6, new Dictionary<int, double>(), []),
    ], academyTypeIds: new HashSet<int> { 101, 102, 103, 104, 105 });

    [Fact]
    public void LayoutExpandsRacksAndKeepsDroneAndCargoStacks()
    {
        var layout = Offer.Layout(Catalog());
        Assert.NotNull(layout);
        Assert.Equal([(103, 27, 1), (103, 28, 1), (102, 11, 1), (104, 87, 3), (105, 5, 120)],
            layout.Select(row => (row.TypeId, row.Flag, row.Quantity)).ToArray());
    }

    [Fact]
    public void IncompleteFittingsCannotReplaceALoan()
    {
        var catalog = Catalog();
        Assert.Null((Offer with { Modules = [new(103, 3)] }).Layout(catalog));
        Assert.Null((Offer with { Modules = [new(999, 1)] }).Layout(catalog));
        Assert.Null((Offer with { Cargo = [new(105, 0)] }).Layout(catalog));
    }

    [Fact]
    public void RestrictedLoanItemsAreDestroyedEvenWhenTheirContainerDrops()
    {
        // inventoryrestrictions/common/checks.py:34-35 excludes both soulbound and no-loot types.
        var module = new DeathNode(2, 103, ItemFlags.HiSlot0, true, 1, []) { CanDropAsLoot = false };
        var charges = new DeathNode(3, 105, ItemFlags.Cargo, false, 120, []) { CanDropAsLoot = false };
        var container = new DeathNode(4, 106, ItemFlags.Cargo, true, 1, [charges]);
        var outcome = DeathOutcome.ResolveWithItems([module, container], "academy-loss", new DeathOptions(ForceAllDropped: true));
        Assert.Equal([new DeathDestroy(2), new DeathMove(4, 1), new DeathDestroy(3)], outcome.Actions);
        Assert.Equal((0L, 1L), (outcome.Items[0].QuantityDropped, outcome.Items[0].QuantityDestroyed));
        var stack = Assert.Single(outcome.Items[1].Contents);
        Assert.Equal((0L, 120L), (stack.QuantityDropped, stack.QuantityDestroyed));
    }

    [PgFact]
    public async Task ReturningOlderHangarLoansRecoversEveryHullAndKeepsPersonalItemsAtTheirStations()
    {
        // academyShipRuntime.js:146-171, 492-519: newest first, return all starter-station loans.
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var id = pilot.CharacterId;
        const long remote = 60003760;
        var first = await rig.GiveAsync(id, 101, location: remote);
        var personal = await rig.GiveAsync(id, Rig.Miner, location: first, flag: ItemFlags.Cargo);
        var last = await rig.GiveAsync(id, 101);
        var outside = await rig.GiveAsync(id, 101, location: 60008494);
        var loose = await rig.GiveAsync(id, 103);
        var ships = new CharacterShips(rig.Source, Catalog(), rig.Characters, rig.Items, rig.Skills, rig.Modules,
            spaceSchema: rig.SpaceSchema);
        long[] stations = [Rig.Station, remote];
        var loan = await ships.AcademyLoanAsync(id, default, stations);
        Assert.Equal(new AcademyLoan(last, 101, null, Rig.Station), loan);
        var change = await ships.ChangeAcademyShipAsync(id, Rig.Station, pilot.ShipId, null, default, stations);
        Assert.Null(change.Error);
        Assert.Null(change.Active);
        Assert.Null(await rig.Items.GetAsync(first));
        Assert.Null(await rig.Items.GetAsync(last));
        Assert.Equal(remote, (await rig.Items.GetAsync(personal))?.LocationId);
        Assert.NotNull(await rig.Items.GetAsync(outside));
        Assert.NotNull(await rig.Items.GetAsync(loose));
        Assert.Null(await ships.AcademyLoanAsync(id, default, stations));
        Assert.Equal(pilot.ShipId, await ships.SelectedShipIdAsync(id, default));
    }

    [PgFact]
    public async Task BorrowReplaceAndReturnSurviveReopeningAndKeepPersonalCargo()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var id = pilot.CharacterId;
        CharacterShips Open() => new(rig.Source, Catalog(), rig.Characters, rig.Items, rig.Skills, rig.Modules,
            spaceSchema: rig.SpaceSchema);
        var ships = Open();
        var first = await ships.ChangeAcademyShipAsync(id, Rig.Station, pilot.ShipId, Offer, default);
        var hull = Assert.IsType<Item>(first.Active);
        Assert.Equal(hull.Id, await Open().SelectedShipIdAsync(id, default));
        Assert.Equal(new AcademyLoan(hull.Id, 101, 41, Rig.Station), await rig.Items.AcademyLoanAsync(id));
        Assert.Equal(5, (await rig.Items.InLocationAsync(hull.Id, id))!.Count);
        var fitted = await rig.InShipAsync(id, hull.Id);
        Assert.Equal([(102, 11, ItemState.Online), (103, 27, ItemState.Online), (103, 28, ItemState.Online)],
            fitted.Where(row => Slots.IsSlotFlag(row.Flag)).ToArray());
        var personal = await rig.GiveAsync(id, Rig.Miner, location: hull.Id, flag: ItemFlags.Cargo);
        var failed = await ships.ChangeAcademyShipAsync(id, Rig.Station, hull.Id,
            Offer with { Modules = [new(103, 3)] }, default);
        Assert.Equal("grant_failed", failed.Error);
        Assert.Equal(hull.Id, (await rig.Items.AcademyLoanAsync(id))?.ShipId);
        var next = await Open().ChangeAcademyShipAsync(id, Rig.Station, hull.Id, Offer, default);
        Assert.Null(await rig.Items.GetAsync(hull.Id));
        Assert.Equal(personal, next.Recovered[0].After.Id);
        Assert.Equal(hull.Id, next.Recovered[^1].After.Id);
        Assert.Equal(Rig.Station, (await rig.Items.GetAsync(personal))?.LocationId);
        Assert.Empty(await rig.Items.InLocationAsync(hull.Id, id) ?? []);
        var returned = await ships.ChangeAcademyShipAsync(id, Rig.Station, next.Active!.Id, null, default);
        Assert.Equal(CharacterShips.CapsuleTypeId, returned.Active?.TypeId);
        Assert.Null(await rig.Items.AcademyLoanAsync(id));
        Assert.Null(await rig.Items.GetAsync(next.Active.Id));
        var again = await ships.ChangeAcademyShipAsync(id, Rig.Station, returned.Active!.Id, null, default);
        Assert.Equal("no_ship_to_return", again.Error);
    }
    [PgFact]
    public async Task ConcurrentClaimsCannotCreateTwoHullsAndReturningAnInactiveLoanKeepsTheSelectedShip()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var ships = new CharacterShips(rig.Source, Catalog(), rig.Characters, rig.Items, rig.Skills, rig.Modules,
            spaceSchema: rig.SpaceSchema);
        var id = pilot.CharacterId;
        var claims = await Task.WhenAll(
            ships.ChangeAcademyShipAsync(id, Rig.Station, pilot.ShipId, Offer, default),
            ships.ChangeAcademyShipAsync(id, Rig.Station, pilot.ShipId, Offer, default));
        var loan = Assert.Single(claims, result => result.Error is null).Active!;
        Assert.Single(await rig.Items.InLocationAsync(Rig.Station, id), item => item.TypeId == 101);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetShipAsync(connection, transaction, id, pilot.ShipId);
            await transaction.CommitAsync();
        }
        var result = await ships.ChangeAcademyShipAsync(id, Rig.Station, pilot.ShipId, null, default);
        Assert.Null(result.Error);
        Assert.Null(result.Active);
        Assert.Null(await rig.Items.GetAsync(loan.Id));
        Assert.Equal(pilot.ShipId, await ships.SelectedShipIdAsync(id, default));
    }

    [PgFact]
    public async Task PinnedHullAndEquipmentSurviveRecoveryAndLossAllowsANewLoan()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync();
        var id = pilot.CharacterId;
        // A test layout using SDE 3720952 types, independent of the client offer catalogue.
        var offer = new AcademyOffer(41, 95860, true, [new(95863, 1), new(95881, 1)], [new(95874, 120)]);
        var claim = await rig.Ships.ChangeAcademyShipAsync(id, Rig.Station, pilot.ShipId, offer, default);
        var hull = Assert.IsType<Item>(claim.Active);
        await rig.Ships.UndockAsync(id);
        var reopened = new CharacterShips(rig.Source, rig.Statics, rig.Characters,
            new PgItemStore(rig.Source, rig.InventorySchema), rig.Skills, rig.Modules, spaceSchema: rig.SpaceSchema);
        Assert.True(await reopened.RecoverFromSpaceAsync(id));
        Assert.Equal(new AcademyLoan(hull.Id, 95860, 41, Rig.Station), await reopened.AcademyLoanAsync(id, default));
        var contents = await rig.Items.InLocationAsync(hull.Id, id);
        Assert.Equal([(95874, 5, 120L), (95863, 11, 1L), (95881, 87, 1L)],
            contents.OrderBy(item => item.Flag).Select(item => (item.TypeId, item.Flag, item.Quantity)).ToArray());
        await reopened.UndockAsync(id);
        var loss = Assert.IsType<ShipDeath>(await reopened.DestroyShipAsync(id, hull.Id, null, "academy-loss"));
        Assert.Null(await rig.Ships.AcademyLoanAsync(id, default));
        Assert.Empty(await rig.Items.InLocationAsync(hull.Id, id));
        await reopened.DockAsync(id, Rig.Station);
        var replacement = await reopened.ChangeAcademyShipAsync(id, Rig.Station, loss.PilotShip.Id, offer, default);
        var next = Assert.IsType<Item>(replacement.Active);
        Assert.NotEqual(hull.Id, next.Id);
        Assert.Null(await rig.Items.GetAsync(loss.PilotShip.Id));
        Assert.Equal(next.Id, (await rig.Ships.AcademyLoanAsync(id, default))?.ShipId);
    }

    [PgFact]
    public async Task ARestrictedAcademyHullInTheHoldNeverEntersTheWreck()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: 601);
        const int academyHull = 95860;
        await rig.Statics.EnsureTypesAsync([academyHull]);
        Assert.True(await rig.Statics.TypeListNamesAsync(142, academyHull));
        var item = await rig.GiveAsync(pilot.CharacterId, academyHull, location: pilot.ShipId, flag: ItemFlags.Cargo);
        await rig.Ships.UndockAsync(pilot.CharacterId);
        var seed = Enumerable.Range(0, 1000).Select(n => $"academy:{n}")
            .First(value => DeathOutcome.HashToDrop(value, item, 0));
        var loss = Assert.IsType<ShipDeath>(await rig.Ships.DestroyShipAsync(pilot.CharacterId, pilot.ShipId, 26506, seed));
        Assert.NotNull(loss.Wreck);
        Assert.Null(await rig.Items.GetAsync(item));
        Assert.DoesNotContain(loss.Moved, moved => moved.After.Id == item);
        var entry = Assert.Single(loss.KillmailItems, value => value.TypeId == academyHull);
        Assert.Equal((0L, 1L), (entry.QuantityDropped, entry.QuantityDestroyed));
    }

    [PgFact]
    public async Task LocationFollowsTheInventoryAndShipLossClearsTheLoan()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync(shipTypeId: 601);
        var id = pilot.CharacterId;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.RegisterAcademyLoanAsync(connection, transaction, id, pilot.ShipId, 41, default);
            await transaction.CommitAsync();
        }
        var reopened = new PgItemStore(rig.Source, rig.InventorySchema);
        await rig.Ships.UndockAsync(id);
        await rig.Ships.JumpAsync(id, 30000142, 20000020, 10000002);
        Assert.Equal(30000142, (await reopened.AcademyLoanAsync(id))?.LocationId);
        await rig.Ships.DockAsync(id, 60003760);
        Assert.Equal(60003760, (await reopened.AcademyLoanAsync(id))?.LocationId);
        await rig.Ships.UndockAsync(id);
        Assert.NotNull(await rig.Ships.DestroyShipAsync(id, pilot.ShipId, null, "academy-loss"));
        Assert.Null(await reopened.AcademyLoanAsync(id));
    }
}
