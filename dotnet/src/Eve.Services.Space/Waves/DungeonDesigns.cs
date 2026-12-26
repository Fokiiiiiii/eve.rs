using Eve.Data;
using Eve.Dungeons;
using Npgsql;

namespace Eve.Services.Space.Waves;

public sealed record SavedDungeon(long Revision, DungeonDesign Design);

public sealed partial class DungeonWaveDirector
{
    private const string DesignMigration = """
        CREATE TABLE dungeon_revisions (
            dungeon_id bigint NOT NULL,
            revision bigint GENERATED ALWAYS AS IDENTITY,
            design jsonb NOT NULL,
            author bigint NOT NULL,
            PRIMARY KEY (dungeon_id, revision)
        );
        CREATE TABLE dungeon_publications (
            dungeon_id bigint PRIMARY KEY,
            revision bigint NOT NULL,
            FOREIGN KEY (dungeon_id, revision) REFERENCES dungeon_revisions
        );
        """;

    public Func<IReadOnlyList<int>, CancellationToken, Task<IReadOnlySet<int>>>? KnownTypesAsync { get; set; }

    private Dungeon Installed(long id) => _catalog.GetDungeon(id) is DungeonFound found ? found.Dungeon
        : throw new InvalidDataException("Unknown dungeon.");

    private Dungeon? Snapshot(DungeonInstanceData data) => _catalog.GetDungeon(data.DungeonID) is DungeonFound found
        ? data.Design?.Build(found.Dungeon) ?? found.Dungeon : null;

    public async Task ValidateDesignAsync(long id, DungeonDesign design, CancellationToken token)
    {
        var dungeon = design.Build(Installed(id));
        if (dungeon.Rooms.Count > SpaceContainers.IdSlotsPerInstance || dungeon.Gates.Count > SpaceContainers.IdSlotsPerInstance)
            throw new InvalidDataException("Room or gate IDs would overlap another instance.");
        if (design.Gates.Any(g => !GateRadii.ContainsKey(g.TypeId)))
            throw new InvalidDataException("Unknown acceleration gate type.");
        var ids = design.Objects.Select(o => o.TypeId).Concat(design.Loot.Select(l => l.TypeId)).Distinct().ToArray();
        if (ids.Length != 0 && (KnownTypesAsync is not { } lookup || !ids.All((await lookup(ids, token)).Contains)))
            throw new InvalidDataException("Unknown object or loot type.");
        if (ValidatedPlan(id, out _, dungeon) is { } refusal)
            throw new InvalidDataException(refusal);
    }

    public async Task<long> SaveDesignAsync(long id, string json, long author, CancellationToken token)
    {
        var design = DungeonDesign.Parse(json);
        await ValidateDesignAsync(id, design, token);
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Sql.Command(connection, null, Q("""
            INSERT INTO {schema}.dungeon_revisions(dungeon_id,design,author)
            VALUES ($1,$2::jsonb,$3) RETURNING revision
            """), id, design.ToJson(), author);
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    public async Task<SavedDungeon?> ReadDesignAsync(long id, long? revision, CancellationToken token)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        return await ReadDesignAsync(connection, null, id, revision, token);
    }

    private async Task<SavedDungeon?> ReadDesignAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long id, long? revision, CancellationToken token)
    {
        await using var command = Sql.Command(connection, transaction, Q("""
            SELECT revision,design::text FROM {schema}.dungeon_revisions WHERE dungeon_id=$1 AND
            revision=COALESCE(NULLIF($2::bigint,0),(SELECT revision FROM {schema}.dungeon_publications WHERE dungeon_id=$1))
            """), id, revision ?? 0L);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (await reader.ReadAsync(token))
            return new(reader.GetInt64(0), DungeonDesign.Parse(reader.GetString(1)));
        if (revision.HasValue) throw new InvalidDataException("No such revision of this dungeon.");
        return null;
    }

    public async Task PublishDesignAsync(long id, long? revision, CancellationToken token)
    {
        _ = Installed(id);
        if (revision is not null)
        {
            var saved = await ReadDesignAsync(id, revision, token);
            await ValidateDesignAsync(id, saved!.Design, token);
        }
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = revision is { } number
            ? Sql.Command(connection, null, Q("""
                INSERT INTO {schema}.dungeon_publications(dungeon_id,revision) VALUES ($1,$2)
                ON CONFLICT (dungeon_id) DO UPDATE SET revision=EXCLUDED.revision
                """), id, number)
            : Sql.Command(connection, null, Q("DELETE FROM {schema}.dungeon_publications WHERE dungeon_id=$1"), id);
        await command.ExecuteNonQueryAsync(token);
    }

    public async Task<IReadOnlyDictionary<long, DungeonDesign>> PublishedAsync(CancellationToken token)
    {
        var designs = new Dictionary<long, DungeonDesign>();
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Sql.Command(connection, null, Q("""
            SELECT dungeon_id,design::text FROM {schema}.dungeon_publications
            JOIN {schema}.dungeon_revisions USING(dungeon_id,revision)
            """));
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            designs.Add(reader.GetInt64(0), DungeonDesign.Parse(reader.GetString(1)));
        return designs;
    }
}
