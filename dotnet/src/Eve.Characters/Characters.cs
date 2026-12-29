using Eve.Data;
using Npgsql;

namespace Eve.Characters;

public enum HomeStationChangeResult
{
    Changed,
    AlreadyHome,
    RemoteCooldown,
    CharacterMissing,
}

public sealed record Character(
    long Id, int AccountId, string Name, int Gender, int RaceId, int BloodlineId, int AncestryId, int SchoolId, int TypeId,
    long CorporationId, long? FactionId, long? AllianceId, long StationId, long HomeStationId,
    int SolarSystemId, int ConstellationId, int RegionId, long? ShipId,
    DateTimeOffset CreatedAt, DateTimeOffset? LastLogoffAt, DateTimeOffset? DeletePrepareAt)
{
    /// <summary>A character queued for deletion cannot be played.</summary>
    public bool IsQueuedForDeletion => DeletePrepareAt is not null;

    /// <summary>When the character was deleted (it is then hidden from its account); null while it exists.</summary>
    public DateTimeOffset? DeletedAt { get; init; }

    public bool IsDeleted => DeletedAt is not null;

    /// <summary>The corporation whose rules apply to this character's permanent deletion.</summary>
    public long? DeletionCorporationId { get; init; }

    public string TutorialEntryMode { get; init; } = "disabled";

    public string TutorialFirstLoginHandoff { get; init; } = "none";

    public int AirNpeState { get; init; } = 2;

    public bool AirNpeRevealOnFirstLogin { get; init; }

    public long? DirectFactionId { get; init; }

    public long DirectEnlistmentCooldownFileTime { get; init; }

    public long NextRemoteHomeStationChangeFileTime { get; init; } = 0;

    public long? StructureId { get; init; }
}

public sealed record NewCharacter(
    int AccountId, string Name, int Gender, int RaceId, int BloodlineId, int AncestryId, int SchoolId, int TypeId,
    long CorporationId, long? FactionId, long StationId, int SolarSystemId, int ConstellationId, int RegionId,
    byte[]? DollInfo, byte[]? PortraitInfo)
{
    public string TutorialEntryMode { get; init; } = "disabled";

    public string TutorialFirstLoginHandoff { get; init; } = "none";

    public int AirNpeState { get; init; } = 2;

    public bool AirNpeRevealOnFirstLogin { get; init; }
}

/// <summary>The name is already a character's (in any spelling that folds to the same key).</summary>
public sealed class NameTakenException(string name) : Exception($"the name {name} is taken");

/// <summary>Characters in PostgreSQL, in the module's own schema (<c>characters</c> unless told otherwise).</summary>
public sealed partial class PgCharacterStore
{
    public const string DefaultSchema = "characters";

    private const string Columns =
        "id, account_id, name, gender, race_id, bloodline_id, ancestry_id, school_id, type_id, corporation_id, faction_id, alliance_id, " +
        "station_id, home_station_id, solar_system_id, constellation_id, region_id, ship_id, created_at, last_logoff_at, delete_prepare_at, " +
        "tutorial_entry_mode, tutorial_first_login_handoff, air_npe_state, air_npe_reveal_on_first_login, direct_faction_id, direct_enlistment_cooldown_filetime, " +
        "next_remote_home_station_change_filetime, deleted_at, structure_id, deletion_corporation_id";

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    private const long RemoteHomeStationChangeCooldownFileTime = 365L * TimeSpan.TicksPerDay;

    public PgCharacterStore(NpgsqlDataSource source, string schema = DefaultSchema)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
    }

    public static IReadOnlyList<Migration> MigrationSet() => Migrations.Embedded(typeof(PgCharacterStore).Assembly, "Migrations");

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    private static Character Read(NpgsqlDataReader r) => new(
        r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt16(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8),
        r.GetInt64(9), r.IsDBNull(10) ? null : r.GetInt64(10), r.IsDBNull(11) ? null : r.GetInt64(11), r.GetInt64(12), r.GetInt64(13),
        r.GetInt32(14), r.GetInt32(15), r.GetInt32(16), r.IsDBNull(17) ? null : r.GetInt64(17),
        r.GetFieldValue<DateTimeOffset>(18), r.IsDBNull(19) ? null : r.GetFieldValue<DateTimeOffset>(19), r.IsDBNull(20) ? null : r.GetFieldValue<DateTimeOffset>(20))
    {
        TutorialEntryMode = r.GetString(21),
        TutorialFirstLoginHandoff = r.GetString(22),
        AirNpeState = r.GetInt16(23),
        AirNpeRevealOnFirstLogin = r.GetBoolean(24),
        DirectFactionId = r.IsDBNull(25) ? null : r.GetInt64(25),
        DirectEnlistmentCooldownFileTime = r.GetInt64(26),
        NextRemoteHomeStationChangeFileTime = r.GetInt64(27),
        DeletedAt = r.IsDBNull(28) ? null : r.GetFieldValue<DateTimeOffset>(28),
        StructureId = r.IsDBNull(29) ? null : r.GetInt64(29),
        DeletionCorporationId = r.IsDBNull(30) ? null : r.GetInt64(30),
    };

    /// <summary>The account's characters, oldest first (the order the selection screen shows them).</summary>
    public async Task<IReadOnlyList<Character>> ForAccountAsync(int accountId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.characters WHERE account_id = $1 AND deleted_at IS NULL ORDER BY id");
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        var list = new List<Character>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }

    public async Task<IReadOnlyList<Character>> ForCorporationByIdsAsync(long corporationId, IReadOnlyCollection<long> characterIds,
        CancellationToken cancellationToken = default)
    {
        var characters = new List<Character>();
        if (characterIds.Count == 0) return characters;
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.characters WHERE corporation_id=$1 AND id=ANY($2) AND deleted_at IS NULL ORDER BY id");
        command.Parameters.AddWithValue(corporationId);
        command.Parameters.AddWithValue(characterIds.Distinct().ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) characters.Add(Read(reader));
        return characters;
    }

    public async Task<long?> AccountIdAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT account_id FROM {_schema}.characters WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        return await command.ExecuteScalarAsync(cancellationToken) is int accountId ? accountId : null;
    }

    public async Task<Character?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.characters WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    /// <summary>The characters with these ids, by id (an id that is not a character is left out).</summary>
    public async Task<IReadOnlyList<Character>> GetManyAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
        var wanted = ids.ToArray();
        if (wanted.Length == 0)
            return [];
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await GetManyAsync(connection, null, wanted, cancellationToken);
    }

    /// <summary>Reads these character rows using the caller's connection and transaction.</summary>
    public async Task<IReadOnlyList<Character>> GetManyAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, long[] ids,
        CancellationToken cancellationToken = default)
    {
        if (ids.Length == 0)
            return [];
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.characters WHERE id = ANY($1) ORDER BY id", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ids });
        var list = new List<Character>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            list.Add(Read(reader));
        }
        return list;
    }

    public async Task<IReadOnlyList<long>> AtHomeStationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long stationId, long[] characterIds, CancellationToken cancellationToken)
    {
        if (characterIds.Length == 0)
            return [];
        await using var command = new NpgsqlCommand(
            $"SELECT id FROM {_schema}.characters WHERE id = ANY($1) AND home_station_id = $2 AND deleted_at IS NULL",
            connection, transaction)
        {
            Parameters = { new() { Value = characterIds }, new() { Value = stationId } },
        };
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    public async Task<IReadOnlyList<long>> MoveLostHomesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long formerHome, Func<Character, long?> fallback, CancellationToken token)
    {
        var moves = new List<(long Character, long Home)>();
        await using (var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.characters WHERE home_station_id = $1 AND deleted_at IS NULL ORDER BY id FOR UPDATE",
            connection, transaction))
        {
            command.Parameters.AddWithValue(formerHome);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var character = Read(reader);
                if (fallback(character) is > 0 and var home && home != formerHome)
                    moves.Add((character.Id, home));
            }
        }
        foreach (var (character, home) in moves)
        {
            await using var update = new NpgsqlCommand(
                $"UPDATE {_schema}.characters SET home_station_id = $2 WHERE id = $1", connection, transaction);
            update.Parameters.AddWithValue(character);
            update.Parameters.AddWithValue(home);
            await update.ExecuteNonQueryAsync(token);
        }
        return [.. moves.Select(move => move.Character)];
    }

    /// <summary>The live characters in a caller's transaction. By default their rows are locked against deletion.</summary>
    public async Task<IReadOnlyList<Character>> GetLiveManyAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IEnumerable<long> ids,
        CancellationToken cancellationToken = default, bool forShare = true)
    {
        var wanted = ids.Distinct().ToArray();
        if (wanted.Length == 0)
            return [];
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM {_schema}.characters WHERE id = ANY($1) AND deleted_at IS NULL ORDER BY id{(forShare ? " FOR SHARE" : "")}",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = wanted });
        var list = new List<Character>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            list.Add(Read(reader));
        return list;
    }

    public async Task<IReadOnlyList<Character>> AllAsync(CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.characters ORDER BY id");
        var list = new List<Character>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            list.Add(Read(reader));
        return list;
    }

    /// <summary>Lookup terms have already been folded to lowercase ASCII letters and digits by the caller.</summary>
    public async Task<IReadOnlyList<Character>> FindNameCandidatesAsync(string[] terms, bool exact, CancellationToken cancellationToken = default)
    {
        if (terms.Length == 0) return [];
        // Fold the display name as lookupSvc does, independently of the database locale.
        // The Kelvin sign also lowercases to ASCII k under invariant casing.
        const string key = """regexp_replace(lower(replace(coalesce(nullif(name, ''), 'Character ' || id), 'K', 'k') COLLATE "C"), '[^a-z0-9]', '', 'g')""";
        var predicate = exact ? "= $1" : "LIKE ALL ($1)";
        await using var command = _source.CreateCommand($"SELECT {Columns} FROM {_schema}.characters WHERE {key} {predicate}");
        command.Parameters.Add(new NpgsqlParameter { Value = exact ? terms[0] : terms.Select(term => $"%{term}%").ToArray() });
        var rows = new List<Character>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(Read(reader));
        return rows;
    }

    public async Task<bool> SetGenderAsync(long characterId, int gender, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"UPDATE {_schema}.characters SET gender = $1 WHERE id = $2");
        command.Parameters.Add(new NpgsqlParameter { Value = (short)gender });
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> SetBloodlineAsync(long characterId, int bloodlineId, int raceId, int typeId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"UPDATE {_schema}.characters SET bloodline_id = $1, race_id = $2, type_id = $3 WHERE id = $4");
        command.Parameters.Add(new NpgsqlParameter { Value = bloodlineId });
        command.Parameters.Add(new NpgsqlParameter { Value = raceId });
        command.Parameters.Add(new NpgsqlParameter { Value = typeId });
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> SetFactionWarfareStateAsync(
        long characterId,
        long? directFactionId,
        long cooldownFileTime,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var saved = await SetFactionWarfareStateAsync(connection, transaction, characterId, directFactionId, cooldownFileTime, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    public async Task<bool> SetFactionWarfareStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long characterId,
        long? directFactionId,
        long cooldownFileTime,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.characters SET direct_faction_id = $1, direct_enlistment_cooldown_filetime = $2 WHERE id = $3",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = directFactionId is > 0 ? (object)directFactionId.Value : DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = Math.Max(0, cooldownFileTime) });
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> ClearDeletePrepareAsync(long characterId, int accountId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"UPDATE {_schema}.characters SET delete_prepare_at = NULL WHERE id = $1 AND account_id = $2");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>Moves a character into a corporation (the deletion moves a deleted character into the graveyard corporation).</summary>
    public async Task SetCorporationAsync(long characterId, long corporationId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"UPDATE {_schema}.characters SET corporation_id = $2 WHERE id = $1");
        await SetCorporationAsync(command, characterId, corporationId, cancellationToken);
    }

    public async Task SetCorporationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long corporationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.characters SET corporation_id = $2 WHERE id = $1", connection, transaction);
        await SetCorporationAsync(command, characterId, corporationId, cancellationToken);
    }

    private static async Task SetCorporationAsync(NpgsqlCommand command, long characterId, long corporationId, CancellationToken cancellationToken)
    {
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = corporationId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Queues a character for deletion at <paramref name="readyAt"/>. False when it is already queued, deleted, or not the account's.</summary>
    public async Task<bool> SetDeletePrepareAsync(long characterId, int accountId, DateTimeOffset readyAt, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(
            $"UPDATE {_schema}.characters SET delete_prepare_at = $3 WHERE id = $1 AND account_id = $2 AND delete_prepare_at IS NULL AND deleted_at IS NULL");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        command.Parameters.Add(new NpgsqlParameter { Value = readyAt });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>Marks a queued character deleted once its waiting time has passed. False when it is not queued, or the time has not come.</summary>
    public async Task<bool> MarkDeletedAsync(long characterId, int accountId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var changed = await MarkDeletedAsync(connection, transaction, characterId, accountId, at, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    public async Task<bool> MarkDeletedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, int accountId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.characters SET deleted_at = $3, deletion_corporation_id = corporation_id, delete_prepare_at = NULL WHERE id = $1 AND account_id = $2 " +
            "AND delete_prepare_at IS NOT NULL AND delete_prepare_at <= $3 AND deleted_at IS NULL", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        command.Parameters.Add(new NpgsqlParameter { Value = at });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<bool> FinalizeDeletionWithoutAssetsAsync(long characterId, int accountId, DateTimeOffset at,
        long graveyardCorporationId, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await LockAndGetAsync(connection, transaction, characterId, cancellationToken) is not { } character ||
            character.AccountId != accountId)
            return false;
        if (character.IsDeleted && character.CorporationId == graveyardCorporationId)
            return true;
        if (!character.IsDeleted && !await MarkDeletedAsync(connection, transaction, characterId, accountId, at, cancellationToken))
            return false;
        await SetCorporationAsync(connection, transaction, characterId, graveyardCorporationId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The shared persistence transition used by character selection and <c>air_npe.skip_air_npe</c>.
    /// Returns the new state only when this call changed it.
    /// </summary>
    public async Task<int?> MarkTutorialSkippedAsync(long characterId, bool airNpeEnabled, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(
            $"UPDATE {_schema}.characters SET air_npe_state = 3, air_graph = NULL, tutorial_first_login_handoff = 'none', air_npe_reveal_on_first_login = FALSE " +
            "WHERE id = $1 AND (($2 AND tutorial_entry_mode = 'tutorial' AND air_npe_state = 1) OR " +
            "(tutorial_entry_mode = 'cinematic_intro_overlay' AND tutorial_first_login_handoff <> 'none' AND air_npe_state = 2))");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = airNpeEnabled });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0 ? 3 : null;
    }

    public async Task<bool> ConsumeTutorialRevealOnFirstLoginAsync(long characterId, bool airNpeEnabled, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(
            $"UPDATE {_schema}.characters SET air_npe_reveal_on_first_login = FALSE WHERE id = $1 AND air_npe_state = 2 " +
            "AND air_npe_reveal_on_first_login = TRUE AND (($2 AND tutorial_entry_mode = 'tutorial') OR tutorial_entry_mode = 'cinematic_intro_overlay')");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new NpgsqlParameter { Value = airNpeEnabled });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>Counts only characters relevant to the faction warfare dashboard, retaining direct enlistment separately from corporation membership.</summary>
    public async Task<IReadOnlyList<(long? CorporationId, long? DirectFactionId, long Count)>> CountFactionMembershipsAsync(
        IReadOnlyList<long> factionIds, IReadOnlyList<long> corporationIds, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"""
            SELECT CASE WHEN corporation_id = ANY($1) THEN corporation_id END AS enlisted_corporation_id,
                   direct_faction_id, count(*) FROM {_schema}.characters
            WHERE deleted_at IS NULL AND (corporation_id = ANY($1) OR (direct_faction_id IS NOT NULL AND direct_faction_id = ANY($2)))
            GROUP BY enlisted_corporation_id, direct_faction_id
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = corporationIds.ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = factionIds.ToArray() });
        var counts = new List<(long? CorporationId, long? DirectFactionId, long Count)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            counts.Add((reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetInt64(2)));
        return counts;
    }

    public async Task<int> CountForAccountAsync(int accountId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT count(*) FROM {_schema}.characters WHERE account_id = $1 AND deleted_at IS NULL");
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>
    /// Serialises the creations of one account (until the transaction ends), so that two at once cannot both take the
    /// last free slot. Vault spending also takes this lock before reading wallet owners so it cannot miss a new grant.
    /// </summary>
    public static async Task LockAccountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int accountId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1, $2)", connection, transaction)
        {
            Parameters = { new() { Value = AccountLockClass }, new() { Value = accountId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private const int AccountLockClass = 0x43484152; // "CHAR"

    public async Task<long[]> IdsForAccountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int accountId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT id FROM {_schema}.characters WHERE account_id = $1 AND deleted_at IS NULL", connection, transaction)
        {
            Parameters = { new() { Value = accountId } },
        };
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids.ToArray();
    }

    // Vault balances remain account-owned after biomass. Mutations can require a live actor
    // in the same snapshot as the backing owners, without excluding historical wallets.
    public async Task<long[]> PlexOwnerIdsAsync(int accountId, CancellationToken cancellationToken,
        NpgsqlConnection? connection = null, NpgsqlTransaction? transaction = null, long activeCharacterId = 0)
    {
        var sql = $"""
            SELECT id FROM {_schema}.characters WHERE account_id = $1
              AND ($2 = 0 OR EXISTS (
                  SELECT 1 FROM {_schema}.characters
                  WHERE id = $2 AND account_id = $1 AND deleted_at IS NULL))
            """;
        await using var command = connection is null ? _source.CreateCommand(sql) : new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(accountId);
        command.Parameters.AddWithValue(activeCharacterId);
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids.ToArray();
    }

    /// <summary>Whether a character has this name (in any spelling that folds to the same key).</summary>
    public async Task<bool> NameTakenAsync(string name, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT EXISTS (SELECT 1 FROM {_schema}.characters WHERE name_key = $1)");
        command.Parameters.Add(new NpgsqlParameter { Value = CharacterNames.Key(name) });
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlySet<string>> ReadTakenNameKeysAsync(string[] nameKeys, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT name_key FROM {_schema}.characters WHERE name_key = ANY($1)");
        command.Parameters.Add(new NpgsqlParameter { Value = nameKeys });
        var taken = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            taken.Add(reader.GetString(0));
        return taken;
    }

    /// <summary>The id of the character with this name (in any spelling that folds to the same key), or null.</summary>
    public async Task<long?> FindIdByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT id FROM {_schema}.characters WHERE name_key = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = CharacterNames.Key(name) });
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Adds a character inside the caller's transaction. Throws <see cref="NameTakenException"/> for a taken name.</summary>
    public async Task<long> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, NewCharacter c, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {_schema}.characters (account_id, name, name_key, gender, race_id, bloodline_id, ancestry_id, school_id, type_id, " +
            "corporation_id, faction_id, station_id, home_station_id, solar_system_id, constellation_id, region_id, doll_info, portrait_info, " +
            "tutorial_entry_mode, tutorial_first_login_handoff, air_npe_state, air_npe_reveal_on_first_login) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21) RETURNING id",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = c.AccountId },
                new() { Value = c.Name },
                new() { Value = CharacterNames.Key(c.Name) },
                new() { Value = (short)c.Gender },
                new() { Value = c.RaceId },
                new() { Value = c.BloodlineId },
                new() { Value = c.AncestryId },
                new() { Value = c.SchoolId },
                new() { Value = c.TypeId },
                new() { Value = c.CorporationId },
                new() { Value = (object?)c.FactionId ?? DBNull.Value },
                new() { Value = c.StationId },
                new() { Value = c.SolarSystemId },
                new() { Value = c.ConstellationId },
                new() { Value = c.RegionId },
                new() { Value = (object?)c.DollInfo ?? DBNull.Value },
                new() { Value = (object?)c.PortraitInfo ?? DBNull.Value },
                new() { Value = c.TutorialEntryMode },
                new() { Value = c.TutorialFirstLoginHandoff },
                new() { Value = (short)c.AirNpeState },
                new() { Value = c.AirNpeRevealOnFirstLogin },
            },
        };
        try
        {
            return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation && error.ConstraintName?.Contains("name_key", StringComparison.Ordinal) == true)
        {
            throw new NameTakenException(c.Name);
        }
    }

    public async Task<IReadOnlyList<long>> DockedCharacterIdsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long structureId, CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction,
            $"SELECT id FROM {_schema}.characters WHERE deleted_at IS NULL AND COALESCE(structure_id, station_id) = $1 ORDER BY id",
            structureId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
            ids.Add(reader.GetInt64(0));
        return ids;
    }

    public async Task<bool> HasActiveShipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long shipId,
        CancellationToken cancellationToken)
    {
        await using var command = Sql.Command(connection, transaction,
            $"SELECT EXISTS (SELECT 1 FROM {_schema}.characters WHERE ship_id = $1)", shipId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task SetShipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long shipId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.characters SET ship_id = $1 WHERE id = $2", connection, transaction)
        {
            Parameters = { new() { Value = shipId }, new() { Value = characterId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Records the station a character is docked at (or last was), inside the caller's transaction.</summary>
    public async Task SetStationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long stationId,
        CancellationToken cancellationToken = default, (int SolarSystemId, int ConstellationId, int RegionId)? destination = null)
    {
        var location = destination is null ? "" : ", solar_system_id = $3, constellation_id = $4, region_id = $5";
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.characters SET station_id = $1, structure_id = NULL{location} WHERE id = $2", connection, transaction)
        {
            Parameters = { new() { Value = stationId }, new() { Value = characterId } },
        };
        if (destination is { } place)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = place.SolarSystemId });
            command.Parameters.Add(new NpgsqlParameter { Value = place.ConstellationId });
            command.Parameters.Add(new NpgsqlParameter { Value = place.RegionId });
        }
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Records a character's current Upwell structure, inside the caller's transaction.</summary>
    public async Task SetStructureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long? structureId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.characters SET structure_id = $1 WHERE id = $2", connection, transaction)
        {
            Parameters = { new() { Value = (object?)structureId ?? DBNull.Value }, new() { Value = characterId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<HomeStationChangeResult> TryChangeHomeStationAsync(
        long characterId, long stationId, bool isRemote, long nowFileTime, CancellationToken ct = default)
    {
        if (stationId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stationId));
        }
        _ = DateTime.FromFileTimeUtc(nowFileTime);
        var nextRemoteChangeFileTime = isRemote ? nowFileTime + RemoteHomeStationChangeCooldownFileTime : 0;
        if (isRemote)
        {
            _ = DateTime.FromFileTimeUtc(nextRemoteChangeFileTime);
        }

        await using var connection = await _source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        long currentHomeStationId;
        long currentNextRemoteChangeFileTime;
        await using (var select = new NpgsqlCommand(
            $"SELECT home_station_id, next_remote_home_station_change_filetime FROM {_schema}.characters WHERE id = $1 FOR UPDATE",
            connection, transaction))
        {
            select.Parameters.Add(new NpgsqlParameter { Value = characterId });
            await using var reader = await select.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return HomeStationChangeResult.CharacterMissing;
            }
            currentHomeStationId = reader.GetInt64(0);
            currentNextRemoteChangeFileTime = reader.GetInt64(1);
        }

        if (currentHomeStationId == stationId)
        {
            return HomeStationChangeResult.AlreadyHome;
        }
        if (isRemote && currentNextRemoteChangeFileTime > nowFileTime)
        {
            return HomeStationChangeResult.RemoteCooldown;
        }

        await using var update = new NpgsqlCommand(
            $"UPDATE {_schema}.characters SET home_station_id = $1, next_remote_home_station_change_filetime = CASE WHEN $2 THEN $3 ELSE next_remote_home_station_change_filetime END WHERE id = $4",
            connection, transaction)
        {
            Parameters =
            {
                new() { Value = stationId },
                new() { Value = isRemote },
                new() { Value = nextRemoteChangeFileTime },
                new() { Value = characterId },
            },
        };
        await update.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return HomeStationChangeResult.Changed;
    }

    public async Task<bool> ResetRemoteHomeStationChangeTimeAsync(long characterId, CancellationToken ct = default)
    {
        await using var command = _source.CreateCommand(
            $"UPDATE {_schema}.characters SET next_remote_home_station_change_filetime = 0 WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = characterId });
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>Moves a character to a solar system (with its constellation and region) in its own transaction; the station is not changed.</summary>
    public async Task SetSolarSystemAsync(long characterId, int solarSystemId, int constellationId, int regionId, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"UPDATE {_schema}.characters SET solar_system_id = $1, constellation_id = $2, region_id = $3 WHERE id = $4");
        command.Parameters.Add(new() { Value = solarSystemId });
        command.Parameters.Add(new() { Value = constellationId });
        command.Parameters.Add(new() { Value = regionId });
        command.Parameters.Add(new() { Value = characterId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Records when a character left the game (the selection screen sorts by it, and the corporation's last-online figure reads it).</summary>
    public async Task SetLastLogoffAsync(long characterId, DateTimeOffset loggedOffAt, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"UPDATE {_schema}.characters SET last_logoff_at = $1 WHERE id = $2");
        command.Parameters.Add(new() { Value = loggedOffAt });
        command.Parameters.Add(new() { Value = characterId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Records the solar system a character is in (with its constellation and region), inside the caller's transaction.</summary>
    public async Task SetLocationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, int solarSystemId, int constellationId, int regionId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.characters SET solar_system_id = $1, constellation_id = $2, region_id = $3 WHERE id = $4", connection, transaction)
        {
            Parameters = { new() { Value = solarSystemId }, new() { Value = constellationId }, new() { Value = regionId }, new() { Value = characterId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ClearActiveCloneNameAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.characters SET active_jump_clone_name = '' WHERE id = $1 AND active_jump_clone_name <> ''", connection, transaction)
        {
            Parameters = { new() { Value = characterId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>What the client sent for the paper doll and the portrait, as it was sent.</summary>
    public async Task<(byte[]? Doll, byte[]? Portrait)> AppearanceAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT doll_info, portrait_info FROM {_schema}.characters WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.IsDBNull(0) ? null : (byte[])reader[0], reader.IsDBNull(1) ? null : (byte[])reader[1])
            : (null, null);
    }

    /// <summary>The paper doll and portrait payloads for a batch of character ids.</summary>
    public async Task<IReadOnlyDictionary<long, (byte[]? Doll, byte[]? Portrait)>> AppearanceManyAsync(
        IEnumerable<long> ids, CancellationToken cancellationToken = default)
    {
        var wanted = ids.Distinct().ToArray();
        var result = new Dictionary<long, (byte[]? Doll, byte[]? Portrait)>();
        if (wanted.Length == 0) return result;
        await using var command = _source.CreateCommand(
            $"SELECT id, doll_info, portrait_info FROM {_schema}.characters WHERE id = ANY($1)");
        command.Parameters.Add(new NpgsqlParameter { Value = wanted });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result[reader.GetInt64(0)] = (
                reader.IsDBNull(1) ? null : (byte[])reader[1],
                reader.IsDBNull(2) ? null : (byte[])reader[2]);
        return result;
    }

    /// <summary>The recustomization state of the character (1, 3 or 4), or null when it has none.</summary>
    public async Task<int?> PaperdollStateAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand($"SELECT paperdoll_state FROM {_schema}.characters WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        return await command.ExecuteScalarAsync(cancellationToken) is short state ? state : null;
    }

    /// <summary>The client-facing paperdoll state, resolved from the character's persisted appearance and recustomization.</summary>
    public async Task<int> ResolvedPaperdollStateAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var command = _source.CreateCommand(
            $"SELECT paperdoll_state, doll_info, portrait_info FROM {_schema}.characters WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return 2;

        if (!reader.IsDBNull(0))
            return reader.GetInt16(0);

        return !reader.IsDBNull(1) || !reader.IsDBNull(2) ? 0 : 2;
    }

    /// <summary>Resolves and locks the current paperdoll state in the caller's transaction.</summary>
    public async Task<int> LockResolvedPaperdollStateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long id, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT paperdoll_state, doll_info, portrait_info FROM {_schema}.characters WHERE id = $1 FOR UPDATE",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return 2;
        if (!reader.IsDBNull(0))
            return reader.GetInt16(0);
        return !reader.IsDBNull(1) || !reader.IsDBNull(2) ? 0 : 2;
    }

    /// <summary>Sets a persisted paperdoll recustomization state (1, 3, or forced recustomization 4) in the caller's transaction.</summary>
    public async Task SetPaperdollStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, short state, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.characters SET paperdoll_state = $2 WHERE id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = state });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Updates only appearance fields the client supplied; a deleted doll clears both.</summary>
    public async Task<bool> SetAppearanceAsync(long id, byte[]? doll, bool updateDoll,
        byte[]? portrait, bool updatePortrait, CancellationToken cancellationToken = default)
    {
        // a save ends the recustomization state (the reference clears it after UpdateExistingCharacterFull/Limited)
        await using var command = _source.CreateCommand(
            $"UPDATE {_schema}.characters SET doll_info = CASE WHEN $2 THEN $3 ELSE doll_info END, " +
            "portrait_info = CASE WHEN $4 THEN $5 ELSE portrait_info END, paperdoll_state = NULL WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = updateDoll });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)doll ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = updatePortrait });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)portrait ?? DBNull.Value });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>Removes appearance data as part of the character deletion transaction.</summary>
    public async Task ClearAppearanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.characters SET doll_info = NULL, portrait_info = NULL, paperdoll_state = NULL WHERE id = $1",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
