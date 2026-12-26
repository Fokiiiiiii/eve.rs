using Eve.Inventory;

namespace Eve.Ships.Tests;

public class SpaceTests
{
    [PgFact]
    public async Task Undocking_puts_the_ship_in_the_solar_system_and_keeps_the_station_the_character_left()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        var character = (await rig.Characters.GetAsync(c.CharacterId))!;

        var moved = Assert.IsType<SpaceMove>((await rig.Ships.UndockAsync(c.CharacterId)).Moved);

        Assert.Equal((character.SolarSystemId, CharacterShips.InSpaceFlag, Rig.Station, ItemFlags.Hangar), (moved.Ship.LocationId, moved.Ship.Flag, moved.PreviousLocationId, moved.PreviousFlag));
        var stored = (await rig.Items.GetAsync(c.ShipId))!;
        Assert.Equal((character.SolarSystemId, 0), (stored.LocationId, stored.Flag));
        Assert.Equal(Rig.Station, (await rig.Characters.GetAsync(c.CharacterId))!.StationId);
        // what is fitted goes with the ship
        Assert.Equal(3, (await rig.InShipAsync(c.CharacterId, c.ShipId)).Count);
    }

    [PgFact]
    public async Task A_ship_that_is_in_space_cannot_undock_and_a_character_without_a_ship_has_nothing_to_undock()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        await rig.Ships.UndockAsync(c.CharacterId);
        Assert.Equal("ALREADY_IN_SPACE", (await rig.Ships.UndockAsync(c.CharacterId)).Refusal);
        Assert.Equal("NO_SHIP", (await rig.Ships.UndockAsync(999)).Refusal);
    }

    [PgFact]
    public async Task A_ship_that_is_not_in_the_hangar_of_the_characters_station_cannot_undock()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Items.MoveAsync(connection, transaction, c.ShipId, 60000001, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }
        Assert.Equal("NOT_DOCKED", (await rig.Ships.UndockAsync(c.CharacterId)).Refusal);
    }

    [PgFact]
    public async Task Docking_puts_the_ship_in_the_hangar_of_the_station_and_the_character_there()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        await rig.Ships.UndockAsync(c.CharacterId);
        const long other = 60015250;

        var moved = Assert.IsType<SpaceMove>((await rig.Ships.DockAsync(c.CharacterId, other)).Moved);

        Assert.Equal((other, ItemFlags.Hangar, CharacterShips.InSpaceFlag), (moved.Ship.LocationId, moved.Ship.Flag, moved.PreviousFlag));
        var stored = (await rig.Items.GetAsync(c.ShipId))!;
        Assert.Equal((other, ItemFlags.Hangar), (stored.LocationId, stored.Flag));
        Assert.Equal(other, (await rig.Characters.GetAsync(c.CharacterId))!.StationId);
        Assert.Equal(other, moved.Character.StationId);
    }

    [PgFact]
    public async Task A_ship_that_is_docked_cannot_dock()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        Assert.Equal("NOT_IN_SPACE", (await rig.Ships.DockAsync(c.CharacterId, Rig.Station)).Refusal);
        Assert.Equal("NO_SHIP", (await rig.Ships.DockAsync(999, Rig.Station)).Refusal);
    }

    [PgFact]
    public async Task A_ship_left_in_space_is_put_back_where_the_character_last_was_and_only_then()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        Assert.False(await rig.Ships.RecoverFromSpaceAsync(c.CharacterId), "nothing to recover while docked");

        await rig.Ships.UndockAsync(c.CharacterId);
        Assert.True(await rig.Ships.RecoverFromSpaceAsync(c.CharacterId));

        var stored = (await rig.Items.GetAsync(c.ShipId))!;
        Assert.Equal((Rig.Station, ItemFlags.Hangar), (stored.LocationId, stored.Flag));
        Assert.False(await rig.Ships.RecoverFromSpaceAsync(c.CharacterId));
    }

    [PgFact]
    public async Task Structure_undock_clears_the_dock_and_normal_recovery_returns_to_the_last_station()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        var character = (await rig.Characters.GetAsync(c.CharacterId))!;
        const long structureId = 1_000_000_000_001;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetStructureAsync(connection, transaction, c.CharacterId, structureId);
            await rig.Items.MoveAsync(connection, transaction, c.ShipId, structureId, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }

        var undocked = Assert.IsType<SpaceMove>((await rig.Ships.UndockAsync(c.CharacterId)).Moved);
        Assert.Equal(structureId, undocked.PreviousLocationId);
        Assert.Null((await rig.Characters.GetAsync(c.CharacterId))!.StructureId);
        const int destinationSystemId = 30_000_001;
        Assert.True((await rig.Ships.JumpAsync(c.CharacterId, destinationSystemId,
            character.ConstellationId, character.RegionId)).Moved is not null);
        Assert.True(await rig.Ships.RecoverFromSpaceAsync(c.CharacterId, locationId =>
            locationId == character.StationId
                ? (character.SolarSystemId, character.ConstellationId, character.RegionId)
                : null));

        var recoveredCharacter = (await rig.Characters.GetAsync(c.CharacterId))!;
        Assert.Equal((character.StationId, ItemFlags.Hangar),
            ((await rig.Items.GetAsync(c.ShipId))!.LocationId, (await rig.Items.GetAsync(c.ShipId))!.Flag));
        Assert.Equal((character.SolarSystemId, character.ConstellationId, character.RegionId),
            (recoveredCharacter.SolarSystemId, recoveredCharacter.ConstellationId, recoveredCharacter.RegionId));
        Assert.Null(recoveredCharacter.StructureId);

        var retried = Assert.IsType<SpaceMove>((await rig.Ships.UndockAsync(c.CharacterId)).Moved);
        Assert.Equal(character.StationId, retried.PreviousLocationId);
    }

    [PgFact]
    public async Task A_refused_structure_undock_rolls_back_to_the_structure_and_can_be_retried()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        const long structureId = 1_000_000_000_003;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetStructureAsync(connection, transaction, c.CharacterId, structureId);
            await rig.Items.MoveAsync(connection, transaction, c.ShipId, structureId, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }

        var move = Assert.IsType<SpaceMove>((await rig.Ships.UndockAsync(c.CharacterId)).Moved);
        Assert.Null((await rig.Characters.GetAsync(c.CharacterId))!.StructureId);
        Assert.True(await rig.Ships.RollbackUndockAsync(move));

        var restoredCharacter = (await rig.Characters.GetAsync(c.CharacterId))!;
        var restoredShip = (await rig.Items.GetAsync(c.ShipId))!;
        Assert.Equal(structureId, restoredCharacter.StructureId);
        Assert.Equal((structureId, ItemFlags.Hangar), (restoredShip.LocationId, restoredShip.Flag));
        Assert.Equal(structureId,
            Assert.IsType<SpaceMove>((await rig.Ships.UndockAsync(c.CharacterId)).Moved).PreviousLocationId);
    }

    [PgFact]
    public async Task Docked_ship_changes_in_a_structure_use_the_structure_location()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        const long structureId = 1_000_000_000_002;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetStructureAsync(connection, transaction, c.CharacterId, structureId);
            await rig.Items.MoveAsync(connection, transaction, c.ShipId, structureId, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }
        var nextShipId = await rig.GiveAsync(c.CharacterId, Rig.Cockroach, location: structureId);

        const int polaris = 9955;
        var refused = await rig.Ships.BoardDockedAsync(c.CharacterId, structureId, c.ShipId, nextShipId, CancellationToken.None);
        Assert.False(refused.Changed);
        var missing = Assert.IsType<BoardingSkillDeficit>(refused.MissingSkills);
        Assert.Equal(Rig.Cockroach, missing.ShipTypeId);
        Assert.Equal((polaris, 5), Assert.Single(missing.Missing));
        Assert.Equal(c.ShipId, (await rig.Characters.GetAsync(c.CharacterId))!.ShipId);

        await rig.SetSkillAsync(c.CharacterId, polaris, 5);
        var boarded = await rig.Ships.BoardDockedAsync(c.CharacterId, structureId, c.ShipId, nextShipId, CancellationToken.None);
        Assert.True(boarded.Changed);
        Assert.Null(boarded.MissingSkills);
        Assert.Equal(nextShipId, (await rig.Characters.GetAsync(c.CharacterId))!.ShipId);

        var capsule = Assert.IsType<Item>((await rig.Ships.LeaveShipAsync(c.CharacterId, structureId, nextShipId)).Capsule);
        Assert.Equal((CharacterShips.CapsuleTypeId, structureId, ItemFlags.Hangar), (capsule.TypeId, capsule.LocationId, capsule.Flag));
        Assert.Equal(capsule.Id, (await rig.Characters.GetAsync(c.CharacterId))!.ShipId);
    }

    [PgFact]
    public async Task A_host_that_starts_puts_back_every_ship_a_host_that_stopped_left_in_space()
    {
        await using var rig = await Rig.CreateAsync();
        var inSpace = await rig.NewCharacterAsync();
        var docked = await rig.NewCharacterAsync("Ship Stayer", account: 2);
        await rig.Ships.UndockAsync(inSpace.CharacterId);
        Assert.Equal(ItemFlags.Hangar, (await rig.Items.GetAsync(docked.ShipId))!.Flag);

        Assert.Equal(1, await rig.Ships.RecoverAllFromSpaceAsync(null));

        var stored = (await rig.Items.GetAsync(inSpace.ShipId))!;
        Assert.Equal((Rig.Station, ItemFlags.Hangar), (stored.LocationId, stored.Flag));
        // the one that was docked stays where it was, and a second sweep has nothing left to do
        Assert.Equal((Rig.Station, ItemFlags.Hangar), ((await rig.Items.GetAsync(docked.ShipId))!.LocationId, (await rig.Items.GetAsync(docked.ShipId))!.Flag));
        Assert.Equal(0, await rig.Ships.RecoverAllFromSpaceAsync(null));
    }

    [PgFact]
    public async Task Two_undocks_at_once_move_the_ship_once()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => rig.Ships.UndockAsync(c.CharacterId)));
        Assert.Equal(1, results.Count(r => r.Moved is not null));
        Assert.All(results.Where(r => r.Moved is null), r => Assert.Equal("ALREADY_IN_SPACE", r.Refusal));
    }
}
