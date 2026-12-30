using Eve.Characters;
using Npgsql;

namespace Eve.Characters.Tests;

public sealed class ProjectDiscoveryTutorialStoreTests
{
    private static NewCharacter Pilot(string name) =>
        new(1, name, Gender: 1, RaceId: 1, BloodlineId: 1, AncestryId: 10, SchoolId: 35, TypeId: 1373,
            CorporationId: 1000006, FactionId: 500001, StationId: 60000610, SolarSystemId: 30002775, ConstellationId: 20000406, RegionId: 10000033,
            DollInfo: null, PortraitInfo: null);

    [PgFact]
    public async Task A_character_without_a_tutorial_has_none_and_the_written_tutorial_survives_a_restart()
    {
        await using var s = await PgSchemas.CreateAsync();
        var characterId = await Insert(s, Pilot("Tutorial Store"));
        var store = new ProjectDiscoveryTutorialStore(s.Source, s.CharactersSchema);
        Assert.Null(await store.ReadAsync(characterId));

        await store.WriteAsync(characterId, new ProjectDiscoveryTutorial(false, 3), 1_000);
        await store.WriteAsync(characterId, new ProjectDiscoveryTutorial(true, 8), 2_000);

        var restarted = await new ProjectDiscoveryTutorialStore(s.Source, s.CharactersSchema).ReadAsync(characterId);
        Assert.Equal(new ProjectDiscoveryTutorial(true, 8), restarted);
    }

    [PgFact]
    public async Task First_increase_is_not_finished_until_eighth_level()
    {
        await using var s = await PgSchemas.CreateAsync();
        var characterId = await Insert(s, Pilot("Tutorial Levels"));
        var store = new ProjectDiscoveryTutorialStore(s.Source, s.CharactersSchema);
        for (var level = 1; level <= 8; level++)
            Assert.Equal(new ProjectDiscoveryTutorial(level == 8, level), await store.TransitionAsync(characterId, "increase", level));
        Assert.Equal(new ProjectDiscoveryTutorial(true, 8), await new ProjectDiscoveryTutorialStore(s.Source, s.CharactersSchema).ReadAsync(characterId));
    }

    [PgFact]
    public async Task Increase_saturates_maximum_stored_level_without_overflow()
    {
        await using var s = await PgSchemas.CreateAsync();
        var id = await Insert(s, Pilot("Tutorial Maximum"));
        var store = new ProjectDiscoveryTutorialStore(s.Source, s.CharactersSchema);
        await store.WriteAsync(id, new ProjectDiscoveryTutorial(false, int.MaxValue), 1000);
        Assert.Equal(new ProjectDiscoveryTutorial(false, int.MaxValue), await store.ReadAsync(id));
        Assert.Equal(new ProjectDiscoveryTutorial(true, 8), await store.TransitionAsync(id, "increase", 2000));
        Assert.Equal(new ProjectDiscoveryTutorial(true, 8), await store.ReadAsync(id));
        Assert.Equal((1, false, 2000L), await ReadParticipation(s, id));
    }

    [PgFact]
    public async Task Increase_saturates_maximum_stored_participation_without_overflow()
    {
        await using var s = await PgSchemas.CreateAsync();
        var id = await Insert(s, Pilot("Participation Maximum"));
        var store = new ProjectDiscoveryTutorialStore(s.Source, s.CharactersSchema);
        await store.WriteAsync(id, new ProjectDiscoveryTutorial(false, 0), 1000);
        await SetParticipation(s, id, int.MaxValue, false);
        Assert.Equal((int.MaxValue, false, 1000L), await ReadParticipation(s, id));
        Assert.Equal(new ProjectDiscoveryTutorial(false, 1), await store.TransitionAsync(id, "increase", 2000));
        Assert.Equal(new ProjectDiscoveryTutorial(false, 1), await store.ReadAsync(id));
        Assert.Equal((8, false, 2000L), await ReadParticipation(s, id));
    }

    [PgFact]
    public async Task Increase_preserves_prior_integer_boundaries_and_inactive_participation()
    {
        await using var s = await PgSchemas.CreateAsync();
        var id = await Insert(s, Pilot("Tutorial Boundaries"));
        var store = new ProjectDiscoveryTutorialStore(s.Source, s.CharactersSchema);
        foreach (var level in new[] {0, 1, 6, 7, 8, 9, int.MaxValue - 1})
        foreach (var steps in new[] {int.MinValue, -1, 0, 1, 7, 8, 9, int.MaxValue - 1})
        {
            await store.WriteAsync(id, new ProjectDiscoveryTutorial(false, level), 1000);
            await SetParticipation(s, id, steps, false);
            var expected = new ProjectDiscoveryTutorial(level >= 7, Math.Min(8, level + 1));
            Assert.Equal(expected, await store.TransitionAsync(id, "increase", 2000));
            Assert.Equal(expected, await store.ReadAsync(id));
            Assert.Equal((Math.Min(8, steps + 1), false, 2000L), await ReadParticipation(s, id));
        }
        foreach (var (finished, skipped) in new[] {(true, false), (false, true), (true, true)})
        {
            await store.WriteAsync(id, new ProjectDiscoveryTutorial(finished, 8), 1000);
            await SetParticipation(s, id, int.MaxValue, skipped);
            Assert.Equal(new ProjectDiscoveryTutorial(true, 8), await store.TransitionAsync(id, "increase", 2000));
            Assert.Equal((int.MaxValue, skipped, 2000L), await ReadParticipation(s, id));
        }
        foreach (var (action, finished, level, skipped) in new[] {("reset", false, 0, false), ("skip", true, 8, true)})
        {
            await store.WriteAsync(id, new ProjectDiscoveryTutorial(false, int.MaxValue), 1000);
            await SetParticipation(s, id, int.MaxValue, false);
            Assert.Equal(new ProjectDiscoveryTutorial(finished, level), await store.TransitionAsync(id, action, 3000));
            Assert.Equal(new ProjectDiscoveryTutorial(finished, level), await store.ReadAsync(id));
            Assert.Equal((0, skipped, 3000L), await ReadParticipation(s, id));
        }
    }

    private static async Task SetParticipation(PgSchemas s, long id, int steps, bool skipped)
    {
        await using var cmd = s.Source.CreateCommand($"UPDATE {s.CharactersSchema}.project_discovery_tutorials SET participation_steps=$2, participation_skipped=$3 WHERE character_id=$1");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(steps);
        cmd.Parameters.AddWithValue(skipped);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    private static async Task<(int Steps, bool Skipped, long Updated)> ReadParticipation(PgSchemas s, long id)
    {
        await using var cmd = s.Source.CreateCommand($"SELECT participation_steps, participation_skipped, updated_ms FROM {s.CharactersSchema}.project_discovery_tutorials WHERE character_id=$1");
        cmd.Parameters.AddWithValue(id);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt32(0), reader.GetBoolean(1), reader.GetInt64(2));
    }

    private static async Task<long> Insert(PgSchemas s, NewCharacter c)
    {
        await using var connection = await s.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await s.Characters.InsertAsync(connection, transaction, c);
        await transaction.CommitAsync();
        return id;
    }
}
