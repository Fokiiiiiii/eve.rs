using System.Collections.Concurrent;
using System.Diagnostics;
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
    public async Task Docking_at_a_destination_station_updates_the_character_row_once()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        await rig.Ships.UndockAsync(c.CharacterId);
        const long station = 60003760;
        var destination = (SolarSystemId: 30000142, ConstellationId: 20000020, RegionId: 10000002);
        var schema = rig.CharacterSchema;
        await using (var track = rig.Source.CreateCommand($"""
            CREATE TABLE {schema}.location_updates (character_id bigint);
            CREATE FUNCTION {schema}.track_location_update() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                INSERT INTO {schema}.location_updates VALUES (NEW.id);
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER track_location_update AFTER UPDATE ON {schema}.characters
                FOR EACH ROW EXECUTE FUNCTION {schema}.track_location_update()
            """))
        {
            await track.ExecuteNonQueryAsync();
        }

        var moved = Assert.IsType<SpaceMove>((await rig.Ships.DockAtStationAsync(c.CharacterId, station,
            null, destination, CancellationToken.None)).Moved);
        var stored = Assert.IsType<Eve.Characters.Character>(await rig.Characters.GetAsync(c.CharacterId));
        Assert.Equal((station, destination.SolarSystemId, destination.ConstellationId, destination.RegionId),
            (stored.StationId, stored.SolarSystemId, stored.ConstellationId, stored.RegionId));
        Assert.Equal(station, moved.Ship.LocationId);
        Assert.Equal(ItemFlags.Hangar, moved.Ship.Flag);
        await using var count = rig.Source.CreateCommand($"SELECT count(*) FROM {schema}.location_updates");
        Assert.Equal(1L, Assert.IsType<long>(await count.ExecuteScalarAsync()));
    }

    [PgFact]
    public async Task Jump_spool_sweep_reads_only_rows_strictly_before_the_grace_cutoff()
    {
        await using var rig = await Rig.CreateAsync();
        var spools = new PgJumpSpoolStore(rig.Source, rig.SpaceSchema);
        const long cutoff = 60_000;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            for (var index = 0; index < 100; index++)
            {
                await spools.InsertAsync(connection, transaction, new JumpSpool(
                    index + 1, index + 1, 1, 30000142, cutoff - 1 + index, 16274, 1, JumpFatigueState.None));
            }
            await transaction.CommitAsync();
        }

        Assert.Equal(1, Assert.Single(await spools.ListAsync(endsBeforeMs: cutoff)).CharacterId);
        Assert.Empty(await spools.ListAsync(endsBeforeMs: cutoff - 1));
        Assert.Equal(100, (await spools.ListAsync()).Count);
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
    public async Task Fleet_relocation_reads_and_locks_in_batches_before_any_ship_moves()
    {
        await using var rig = await Rig.CreateAsync();
        var first = await rig.NewCharacterAsync("First Fleet Pilot");
        var second = await rig.NewCharacterAsync("Second Fleet Pilot");
        const int destination = 30000142, constellation = 20000020, region = 10000002;
        var firstUndocked = Assert.IsType<SpaceMove>((await rig.Ships.UndockAsync(first.CharacterId)).Moved);
        var secondUndocked = Assert.IsType<SpaceMove>((await rig.Ships.UndockAsync(second.CharacterId)).Moved);
        var firstRequest = new SpaceRelocationRequest(first.CharacterId, first.ShipId,
            firstUndocked.Character.SolarSystemId, destination, constellation, region);
        var secondRequest = new SpaceRelocationRequest(second.CharacterId, second.ShipId,
            secondUndocked.Character.SolarSystemId, destination, constellation, region);
        var transitions = new List<ShipTransitionEvent>();
        rig.Ships.TransitionEventWriter = (_, _, change, _) =>
        {
            transitions.Add(change);
            return Task.CompletedTask;
        };

        await using var connection = await rig.Source.OpenConnectionAsync();
        await using (var rejection = await connection.BeginTransactionAsync())
        {
            var moved = await rig.Ships.RelocateFleetInTransactionAsync(connection, rejection,
                [firstRequest, secondRequest with { ShipId = first.ShipId }]);
            Assert.Null(moved);
            await rejection.CommitAsync();
        }
        Assert.Empty(transitions);
        Assert.Equal(firstRequest.FromSolarSystemId, (await rig.Items.GetAsync(first.ShipId))!.LocationId);
        Assert.Equal(secondRequest.FromSolarSystemId, (await rig.Items.GetAsync(second.ShipId))!.LocationId);

        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var (moved, commands) = await ObserveTransitionCommandsAsync(() =>
                rig.Ships.RelocateFleetInTransactionAsync(connection, transaction, [secondRequest, firstRequest]));
            Assert.NotNull(moved);
            Assert.Equal(new[] { first.CharacterId, second.CharacterId }, moved.Select(move => move.Character.Id));
            Assert.Single(commands, query => query.Contains("pg_advisory_xact_lock(", StringComparison.Ordinal));
            Assert.Single(commands, query => query.Contains(".characters WHERE id = ANY", StringComparison.Ordinal));
            Assert.Single(commands, query => query.Contains(".items WHERE id = ANY", StringComparison.Ordinal) &&
                query.Contains("FOR UPDATE", StringComparison.Ordinal));

            await using (var competing = rig.Source.CreateCommand(
                "SELECT pg_try_advisory_xact_lock($1), pg_try_advisory_xact_lock($2)"))
            {
                competing.Parameters.AddWithValue(first.CharacterId);
                competing.Parameters.AddWithValue(second.CharacterId);
                await using var held = await competing.ExecuteReaderAsync();
                Assert.True(await held.ReadAsync());
                Assert.False(held.GetBoolean(0));
                Assert.False(held.GetBoolean(1));
            }
            await transaction.CommitAsync();
        }

        Assert.Equal(new[] { first.CharacterId, second.CharacterId }, transitions.Select(change => change.CharacterId));
        Assert.All(transitions, change => Assert.Equal("needlejack", change.Kind));
        foreach (var request in new[] { firstRequest, secondRequest })
        {
            var item = (await rig.Items.GetAsync(request.ShipId))!;
            var character = (await rig.Characters.GetAsync(request.CharacterId))!;
            Assert.Equal((request.CharacterId, (long)destination, CharacterShips.InSpaceFlag),
                (item.OwnerId, item.LocationId, item.Flag));
            Assert.Equal((destination, constellation, region),
                (character.SolarSystemId, character.ConstellationId, character.RegionId));
        }
    }

    [PgFact]
    public async Task Recovery_to_home_after_the_last_station_disappears_updates_station_and_system_together()
    {
        await using var rig = await Rig.CreateAsync();
        var c = await rig.NewCharacterAsync();
        var home = (await rig.Characters.GetAsync(c.CharacterId))!;
        const long missingStation = 60003760;
        var undocked = Assert.IsType<SpaceMove>((await rig.Ships.UndockAsync(c.CharacterId)).Moved);
        Assert.Equal(home.HomeStationId, undocked.PreviousLocationId);
        Assert.NotNull((await rig.Ships.JumpAsync(c.CharacterId, 30000142, 20000020, 10000002)).Moved);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetStationAsync(connection, transaction, c.CharacterId, missingStation);
            await transaction.CommitAsync();
        }

        var (recovered, commands) = await ObserveTransitionCommandsAsync(() =>
            rig.Ships.RecoverFromSpaceAsync(c.CharacterId, station => station == home.HomeStationId
                ? (home.SolarSystemId, home.ConstellationId, home.RegionId)
                : null));
        Assert.True(recovered);
        Assert.Single(commands, sql => sql.StartsWith($"UPDATE {rig.CharacterSchema}.characters ", StringComparison.Ordinal));
        var character = (await rig.Characters.GetAsync(c.CharacterId))!;
        var ship = (await rig.Items.GetAsync(c.ShipId))!;
        Assert.Equal((home.HomeStationId, home.SolarSystemId, home.ConstellationId, home.RegionId),
            (character.StationId, character.SolarSystemId, character.ConstellationId, character.RegionId));
        Assert.Null(character.StructureId);
        Assert.Equal((home.HomeStationId, ItemFlags.Hangar), (ship.LocationId, ship.Flag));
    }

    private static async Task<(T Result, string[] Commands)> ObserveTransitionCommandsAsync<T>(Func<Task<T>> read)
    {
        using var scope = new Activity("ship transition").Start();
        var commands = new ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.ParentId == scope.Id && activity.GetTagItem("db.query.text") is string command)
                    commands.Enqueue(command);
            },
        };
        ActivitySource.AddActivityListener(listener);
        var result = await read();
        return (result, commands.ToArray());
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
