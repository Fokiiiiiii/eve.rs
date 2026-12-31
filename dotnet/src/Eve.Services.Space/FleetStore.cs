using Eve.Macho;
using Eve.Marshal;
using Eve.Space;
using Npgsql;

namespace Eve.Services.Space;

/// <summary>Durable fleet membership and hierarchy state. The fleet schema is supplied by the host migration.</summary>
public sealed class FleetJoinRequestLimitException : Exception
{
    public FleetJoinRequestLimitException() : base("The fleet join-request limit has been reached.") { }
}

public enum FleetUnitDeletionResult
{
    Deleted,
    NotFound,
    NotAuthorized,
    Occupied
}

internal enum FleetUnitCreationRefusal
{
    NotFound,
    NotAuthorized,
    AtCapacity
}

internal sealed class FleetRoleConflictException : Exception
{
    public FleetRoleConflictException() : base("The requested fleet command role is already assigned in that position.") { }
}

internal sealed class FleetAtCapacityException : Exception
{
    public FleetAtCapacityException() : base("The fleet has reached its member limit.") { }
}

internal sealed class FleetInviteTargetAlreadyInFleetException(long inviterId)
    : Exception("The invited character joined another fleet before accepting the invitation.")
{
    public long InviterId { get; } = inviterId;
}

internal sealed record FleetDeparture(FleetMemberSnapshot Member,
    IReadOnlyList<FleetMemberSnapshot> Before, IReadOnlyList<FleetMemberSnapshot> After, bool RemovedAdvert);

internal sealed record FleetArrival(FleetMemberSnapshot Member, IReadOnlyList<FleetMemberSnapshot> Roster);

public sealed partial class FleetStore(System.Data.Common.DbDataSource source, string schema = "fleet", int maxJoinRequests = 4096,
    Func<long, CancellationToken, Task<double>>? advertSecurityStatus = null)
{
    public const string DefaultSchema = "fleet";
    public const long NoUnit = -1;
    public const int Leader = 1;
    public const int WingCommander = 2;
    public const int SquadCommander = 3;
    public const int Member = 4;
    public const int CreatorJob = 2;
    public const int MaxMembers = 256;
    public const int DefaultMaxJoinRequests = 4096;
    public const int MaximumConfiguredJoinRequests = 65536;
    private readonly int _maxJoinRequests = maxJoinRequests is >= 1 and <= MaximumConfiguredJoinRequests
        ? maxJoinRequests
        : throw new ArgumentOutOfRangeException(nameof(maxJoinRequests));
    public const int MaxWings = 25;
    public const int MaxSquadsPerWing = 25;
    public const int MaxNameLength = 10;
    private const int InviteCorp = 1;
    private const int InviteAlliance = 2;
    private const int InviteMilitia = 4;
    private const int InvitePublic = 8;
    private const int InvitePublicOpen = 16;
    private const int MaxAdvertEntities = 1000;

    public static readonly Eve.Data.Migration FleetFinderAllowedEntitiesMigration = new(
        "005_fleet_finder_allowed_entities",
        """
        CREATE TABLE fleet_advert_allowed_entities (
            fleet_id bigint NOT NULL REFERENCES fleets(fleet_id) ON DELETE CASCADE,
            entity_id bigint NOT NULL CHECK (entity_id > 0),
            PRIMARY KEY (fleet_id, entity_id)
        );
        """);

    public static readonly Eve.Data.Migration FleetFinderAdvertPayloadMigration = new(
        "006_fleet_finder_advert_payload",
        """
        ALTER TABLE fleets ADD COLUMN IF NOT EXISTS date_created_filetime bigint;
        UPDATE fleets
        SET date_created_filetime = (extract(epoch FROM clock_timestamp()) * 10000000)::bigint + 116444736000000000
        WHERE date_created_filetime IS NULL;
        ALTER TABLE fleets ALTER COLUMN date_created_filetime SET DEFAULT 0;
        ALTER TABLE fleets ALTER COLUMN date_created_filetime SET NOT NULL;
        ALTER TABLE fleets ADD COLUMN IF NOT EXISTS advert_payload jsonb;

        UPDATE fleets f
        SET advert_payload = jsonb_build_object(
            'fleetID', f.fleet_id,
            'leader', jsonb_build_object('charID', COALESCE(f.leader_character_id, 0), 'corpID', NULL,
                'allianceID', NULL, 'warFactionID', NULL, 'securityStatus', 0),
            'solarSystemID', NULL,
            'numMembers', (SELECT count(*) FROM fleet_members m WHERE m.fleet_id = f.fleet_id),
            'advertTime', 0,
            'dateCreated', f.date_created_filetime,
            'fleetName', f.fleet_name,
            'description', f.description,
            'inviteScope', f.invite_scope,
            'activityValue', NULL,
            'useAdvanceOptions', false,
            'newPlayerFriendly', false,
            'public_minStanding', CASE WHEN f.public_min_standing <= -10 THEN NULL ELSE f.public_min_standing END,
            'public_minSecurity', NULL,
            'public_allowedEntities', COALESCE((SELECT jsonb_agg(e.entity_id ORDER BY e.entity_id)
                FROM fleet_advert_allowed_entities e WHERE e.fleet_id = f.fleet_id), '[]'::jsonb),
            'public_disallowedEntities', '[]'::jsonb,
            'membergroups_minStanding', NULL,
            'membergroups_minSecurity', NULL,
            'membergroups_allowedEntities', '[]'::jsonb,
            'membergroups_disallowedEntities', '[]'::jsonb,
            'joinNeedsApproval', f.join_needs_approval,
            'hideInfo', f.hide_info,
            'updateOnBossChange', true,
            'advertJoinLimit', f.advert_join_limit)
        WHERE f.advert_active AND f.advert_payload IS NULL;
        DROP TABLE fleet_advert_allowed_entities;
        """);

    private readonly string _schema = System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]*$")
        ? schema : throw new ArgumentException("not a usable fleet schema name", nameof(schema));
    private readonly Dictionary<long, Dictionary<long, string>> _targetTags = [];

    internal void PublishTargetTags(long fleetId, Action<PyValue> publish)
    {
        lock (_targetTags)
            publish(TargetTagsValue(_targetTags.GetValueOrDefault(fleetId)));
    }

    internal void SetTargetTag(long fleetId, long itemId, string? tag, Action<PyValue> publish)
    {
        lock (_targetTags)
        {
            var tags = _targetTags.GetValueOrDefault(fleetId);
            if (tag is null)
            {
                if (tags is null || !tags.Remove(itemId)) return;
                if (tags.Count == 0) _targetTags.Remove(fleetId);
            }
            else
            {
                if (tags is null) _targetTags[fleetId] = tags = [];
                if (tags.GetValueOrDefault(itemId) == tag) return;
                var previous = tags.FirstOrDefault(entry => entry.Value == tag);
                if (previous.Key > 0) tags.Remove(previous.Key);
                tags[itemId] = tag;
            }
            publish(TargetTagsValue(tags));
        }
    }

    private static PyValue TargetTagsValue(Dictionary<long, string>? tags) => Py.KeyVal(
        ("targetTags", new PyDict(tags?.Select(tag =>
            new KeyValuePair<PyValue, PyValue>(new PyLong(tag.Key), new PyStr(tag.Value))).ToArray() ?? [])));

    private void ClearTargetTags(long fleetId)
    {
        lock (_targetTags)
            _targetTags.Remove(fleetId);
    }

    public static bool IsValidAssignment(int role, long wingId, long squadId) => role switch
    {
        Leader => wingId == NoUnit && squadId == NoUnit,
        WingCommander => wingId > 0 && squadId == NoUnit,
        SquadCommander => wingId > 0 && squadId > 0,
        Member => wingId == NoUnit && squadId == NoUnit || wingId > 0 && (squadId == NoUnit || squadId > 0),
        _ => false,
    };

    public static bool HasBossJob(int job) => (job & CreatorJob) != 0;

    internal static bool IsCommanderOrBoss(FleetMemberSnapshot member) =>
        HasBossJob(member.Job) || member.Role is Leader or WingCommander or SquadCommander;

    internal static bool CanPlaceInCommand(FleetMemberSnapshot commander, FleetMemberSnapshot? target,
        bool isFreeMove, long commanderId, long targetId, long wingId, long squadId, int role)
    {
        if (HasBossJob(commander.Job) || commander.Role == Leader) return true;
        if (role is not (Member or SquadCommander)) return false;
        if (isFreeMove && commanderId == targetId) return true;

        if (commander.Role == WingCommander)
        {
            var destinationWing = wingId > 0 ? wingId : target?.WingId ?? NoUnit;
            return (target is null || target.WingId == commander.WingId) && destinationWing == commander.WingId;
        }

        if (commander.Role == SquadCommander)
        {
            var destinationSquad = squadId > 0 ? squadId : target?.SquadId ?? NoUnit;
            return destinationSquad == commander.SquadId;
        }

        return false;
    }

    public static bool IsValidName(string? name) => name is not null && name.Length <= MaxNameLength;

    public static readonly Eve.Data.Migration FleetJoinRequestProfileMigration = new(
        "007_fleet_join_request_profile",
        """
        ALTER TABLE fleet_join_requests
            ADD COLUMN corporation_id bigint,
            ADD COLUMN alliance_id bigint,
            ADD COLUMN war_faction_id bigint,
            ADD COLUMN security_status double precision NOT NULL DEFAULT 0;
        """);

    public static readonly Eve.Data.Migration FleetReconnectMigration = new(
        "008_fleet_reconnect",
        """
        ALTER TABLE fleet_members ADD COLUMN reconnect_until_ms bigint;
        CREATE INDEX fleet_members_reconnect_expiry ON fleet_members (reconnect_until_ms)
            WHERE reconnect_until_ms IS NOT NULL;
        """);

    internal async Task MarkDisconnectedOnStartupAsync(long reconnectUntil, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null,
            $"UPDATE {_schema}.fleet_members SET reconnect_until_ms = $1 WHERE reconnect_until_ms IS NULL", reconnectUntil);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task MarkDisconnectedAsync(long fleetId, long characterId, long reconnectUntil,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null,
            $"UPDATE {_schema}.fleet_members SET reconnect_until_ms = $3 " +
            "WHERE fleet_id = $1 AND character_id = $2 AND reconnect_until_ms IS NULL",
            fleetId, characterId, reconnectUntil);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<FleetMemberSnapshot?> ClaimReconnectAsync(long fleetId, long characterId, long now,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null)
            return null;
        await using var command = Command(connection, transaction,
            $"UPDATE {_schema}.fleet_members SET reconnect_until_ms = NULL " +
            "WHERE fleet_id = $1 AND character_id = $2 AND reconnect_until_ms > $3 " +
            "RETURNING character_id, wing_id, squad_id, role, job, accepts_fleet_warp, accepts_conduit_jumps, accepts_fleet_regroups, ship_type_id",
            fleetId, characterId, now);
        FleetMemberSnapshot member;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            member = ReadMember(reader);
        }
        await transaction.CommitAsync(cancellationToken);
        return member;
    }

    internal async Task<IReadOnlyList<(long FleetId, long CharacterId)>> ExpiredReconnectsAsync(long now,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null,
            $"SELECT fleet_id, character_id FROM {_schema}.fleet_members WHERE reconnect_until_ms <= $1",
            now);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var expired = new List<(long, long)>();
        while (await reader.ReadAsync(cancellationToken))
            expired.Add((reader.GetInt64(0), reader.GetInt64(1)));
        return expired;
    }

    private static long CurrentFileTime() => DateTime.UtcNow.ToFileTimeUtc();

    public async Task<long> CreateAsync(long leaderCharacterId, CancellationToken cancellationToken = default)
    {
        if (leaderCharacterId <= 0) return 0;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var create = Command(connection, transaction,
            $"INSERT INTO {_schema}.fleets (leader_character_id, date_created_filetime) VALUES ($1, $2) RETURNING fleet_id",
            leaderCharacterId, CurrentFileTime());
        var fleetId = Convert.ToInt64(await create.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        await using var member = Command(connection, transaction,
            $"INSERT INTO {_schema}.fleet_members (fleet_id, character_id, wing_id, squad_id, role, job) VALUES ($1, $2, -1, -1, $3, $4) ON CONFLICT (character_id) DO NOTHING",
            fleetId, leaderCharacterId, Leader, CreatorJob);
        if (await member.ExecuteNonQueryAsync(cancellationToken) == 0) return 0;
        await using var wing = Command(connection, transaction,
            $"INSERT INTO {_schema}.fleet_wings (fleet_id, name, position) VALUES ($1, '', 0) RETURNING wing_id",
            fleetId);
        var wingId = Convert.ToInt64(await wing.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        await using var squad = Command(connection, transaction,
            $"INSERT INTO {_schema}.fleet_squads (fleet_id, wing_id, name, position) VALUES ($1, $2, '', 0)",
            fleetId, wingId);
        await squad.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return fleetId;
    }

    public async Task<bool> ExistsAsync(long fleetId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null,
            $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleets WHERE fleet_id = $1)", fleetId);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Locks the fleet while reading its current members for an all-or-nothing fleet action.</summary>
    public async Task<IReadOnlyList<FleetMemberSnapshot>> LockMembersInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long fleetId, CancellationToken cancellationToken = default)
    {
        if (fleetId <= 0)
            return [];
        await using (var fleet = Command(connection, transaction,
            $"SELECT fleet_id FROM {_schema}.fleets WHERE fleet_id = $1 FOR UPDATE", fleetId))
        await using (var reader = await fleet.ExecuteReaderAsync(cancellationToken))
            if (!await reader.ReadAsync(cancellationToken))
                return [];

        var members = new List<FleetMemberSnapshot>();
        await using var query = Command(connection, transaction,
            $"SELECT character_id, wing_id, squad_id, role, job, accepts_fleet_warp, accepts_conduit_jumps, accepts_fleet_regroups, ship_type_id FROM {_schema}.fleet_members WHERE fleet_id = $1 ORDER BY joined_at, character_id",
            fleetId);
        await using var rows = await query.ExecuteReaderAsync(cancellationToken);
        while (await rows.ReadAsync(cancellationToken))
            members.Add(new FleetMemberSnapshot(rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2),
                rows.GetInt16(3), rows.GetInt16(4), rows.GetBoolean(5), rows.GetBoolean(6), rows.GetBoolean(7),
                rows.IsDBNull(8) ? null : rows.GetInt64(8)) { FleetId = fleetId });
        return members;
    }

    public async Task<FleetSnapshot?> SnapshotAsync(long fleetId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        long? autoJoinSquadId;
        int maxMemberCount;
        bool isFreeMove, isRegistered;
        string motd;
        await using (var fleet = Command(connection, null,
            $"SELECT auto_join_squad_id, max_member_count, is_free_move, advert_active, motd FROM {_schema}.fleets WHERE fleet_id = $1", fleetId))
        await using (var reader = await fleet.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            autoJoinSquadId = reader.IsDBNull(0) ? null : reader.GetInt64(0);
            maxMemberCount = reader.GetInt16(1);
            isFreeMove = reader.GetBoolean(2);
            isRegistered = reader.GetBoolean(3);
            motd = reader.GetString(4);
        }

        var members = await MembersAsync(connection, null, fleetId, cancellationToken);

        var wingRows = new List<(long Id, string Name)>();
        await using (var query = Command(connection, null,
            $"SELECT wing_id, name FROM {_schema}.fleet_wings WHERE fleet_id = $1 ORDER BY position, wing_id", fleetId))
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) wingRows.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        var squadRows = new List<(long Id, long WingId, string Name)>();
        await using (var query = Command(connection, null,
            $"SELECT squad_id, wing_id, name FROM {_schema}.fleet_squads WHERE fleet_id = $1 ORDER BY position, squad_id", fleetId))
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) squadRows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)));
        }

        var requests = new List<FleetJoinRequest>();
        await using (var query = Command(connection, null,
            $"SELECT character_id, corporation_id, alliance_id, war_faction_id, security_status FROM {_schema}.fleet_join_requests WHERE fleet_id = $1 ORDER BY created_at, character_id", fleetId))
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                requests.Add(new FleetJoinRequest(reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : reader.GetInt64(1),
                    reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    reader.GetDouble(4)));
        }

        var wings = wingRows.Select(wing => new FleetWingSnapshot(wing.Id, wing.Name,
            squadRows.Where(squad => squad.WingId == wing.Id)
                .Select(squad => new FleetSquadSnapshot(squad.Id, squad.Name)).ToArray())).ToArray();
        return new FleetSnapshot(fleetId, autoJoinSquadId, members, wings, requests,
            maxMemberCount, isFreeMove, isRegistered, motd);
    }

    public async Task<bool> ApplyFleetSetupAsync(long fleetId, long issuerId,
        System.Text.Json.Nodes.JsonObject setup, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var lockFleet = Command(connection, transaction,
            $"SELECT fleet_id FROM {_schema}.fleets WHERE fleet_id = $1 FOR UPDATE", fleetId))
            if (await lockFleet.ExecuteScalarAsync(cancellationToken) is null) return false;
        if (!await CanManageAsync(connection, transaction, fleetId, issuerId, cancellationToken)) return false;

        static string Text(System.Text.Json.Nodes.JsonNode? value) =>
            value is System.Text.Json.Nodes.JsonValue json && json.TryGetValue<string>(out var text) ? text : "";
        static int Integer(System.Text.Json.Nodes.JsonNode? value) =>
            int.TryParse(value?.ToString(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : 0;
        static bool Truthy(System.Text.Json.Nodes.JsonNode? value)
        {
            if (value is null) return false;
            if (value is System.Text.Json.Nodes.JsonValue json)
            {
                if (json.TryGetValue<bool>(out var boolean)) return boolean;
                if (json.TryGetValue<string>(out var text)) return text.Length > 0;
                if (double.TryParse(value.ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var number))
                    return number != 0;
            }
            return true;
        }

        var rawWings = setup["wingsInfo"] switch
        {
            System.Text.Json.Nodes.JsonObject objectWings => objectWings.Select(entry => entry.Value).ToArray(),
            System.Text.Json.Nodes.JsonArray arrayWings => arrayWings.ToArray(),
            _ => []
        };
        var desiredWings = rawWings.OfType<System.Text.Json.Nodes.JsonObject>()
            .Select(wing =>
            {
                var squads = wing["squadNames"] is System.Text.Json.Nodes.JsonArray squadNames
                    ? squadNames.Select(name => Text(name) is { Length: > MaxNameLength } text ? text[..MaxNameLength] : Text(name)).ToArray()
                    : [];
                var name = Text(wing["wingName"]);
                return (Index: Integer(wing["wingIdx"]), Name: name.Length > MaxNameLength ? name[..MaxNameLength] : name, Squads: squads);
            })
            .OrderBy(wing => wing.Index)
            .ToArray();

        var memberWings = new HashSet<long>();
        var memberSquads = new HashSet<long>();
        await using (var members = Command(connection, transaction,
            $"SELECT wing_id, squad_id FROM {_schema}.fleet_members WHERE fleet_id = $1", fleetId))
        await using (var reader = await members.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                memberWings.Add(reader.GetInt64(0));
                memberSquads.Add(reader.GetInt64(1));
            }

        var wings = new List<(long WingId, string Name, List<FleetSquadSnapshot> Squads)>();
        await using (var wingQuery = Command(connection, transaction,
            $"SELECT wing_id, name FROM {_schema}.fleet_wings WHERE fleet_id = $1 ORDER BY position, wing_id", fleetId))
        await using (var reader = await wingQuery.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                wings.Add((reader.GetInt64(0), reader.GetString(1), []));

        var squadsByWing = wings.ToDictionary(wing => wing.WingId, _ => new List<FleetSquadSnapshot>());
        await using (var squadQuery = Command(connection, transaction,
            $"SELECT squad_id, wing_id, name FROM {_schema}.fleet_squads WHERE fleet_id = $1 ORDER BY position, squad_id", fleetId))
        await using (var reader = await squadQuery.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                if (squadsByWing.TryGetValue(reader.GetInt64(1), out var squads))
                    squads.Add(new FleetSquadSnapshot(reader.GetInt64(0), reader.GetString(2)));
        for (var i = 0; i < wings.Count; i++)
            wings[i] = (wings[i].WingId, wings[i].Name, squadsByWing[wings[i].WingId]);

        while (wings.Count < desiredWings.Length)
        {
            var position = await CountAsync(connection, transaction,
                $"SELECT COUNT(*) FROM {_schema}.fleet_wings WHERE fleet_id = $1", cancellationToken, fleetId);
            if (position >= MaxWings) break;
            await using var createWing = Command(connection, transaction,
                $"INSERT INTO {_schema}.fleet_wings (fleet_id, name, position) VALUES ($1, '', $2) RETURNING wing_id",
                fleetId, checked((int)position));
            var wingId = Convert.ToInt64(await createWing.ExecuteScalarAsync(cancellationToken),
                System.Globalization.CultureInfo.InvariantCulture);
            wings.Add((wingId, "", []));
            squadsByWing[wingId] = [];
        }

        for (var index = 0; index < desiredWings.Length && index < wings.Count; index++)
        {
            var desired = desiredWings[index];
            var current = wings[index];
            if (!string.Equals(current.Name, desired.Name, StringComparison.Ordinal))
            {
                await using var renameWing = Command(connection, transaction,
                    $"UPDATE {_schema}.fleet_wings SET name = $1 WHERE fleet_id = $2 AND wing_id = $3",
                    desired.Name, fleetId, current.WingId);
                if (await renameWing.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
                current = (current.WingId, desired.Name, current.Squads);
            }

            var squads = current.Squads;
            while (squads.Count < desired.Squads.Length)
            {
                var position = await CountAsync(connection, transaction,
                    $"SELECT COUNT(*) FROM {_schema}.fleet_squads WHERE fleet_id = $1 AND wing_id = $2",
                    cancellationToken, fleetId, current.WingId);
                if (position >= MaxSquadsPerWing) break;
                await using var createSquad = Command(connection, transaction,
                    $"INSERT INTO {_schema}.fleet_squads (fleet_id, wing_id, name, position) VALUES ($1, $2, '', $3) RETURNING squad_id",
                    fleetId, current.WingId, checked((int)position));
                var squadId = Convert.ToInt64(await createSquad.ExecuteScalarAsync(cancellationToken),
                    System.Globalization.CultureInfo.InvariantCulture);
                squads.Add(new FleetSquadSnapshot(squadId, ""));
            }
            for (var squadIndex = 0; squadIndex < desired.Squads.Length && squadIndex < squads.Count; squadIndex++)
            {
                var squad = squads[squadIndex];
                var desiredName = desired.Squads[squadIndex];
                if (string.Equals(squad.Name, desiredName, StringComparison.Ordinal)) continue;
                await using var renameSquad = Command(connection, transaction,
                    $"UPDATE {_schema}.fleet_squads SET name = $1 WHERE fleet_id = $2 AND squad_id = $3",
                    desiredName, fleetId, squad.SquadId);
                if (await renameSquad.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
                squads[squadIndex] = new FleetSquadSnapshot(squad.SquadId, desiredName);
            }
            for (var squadIndex = squads.Count - 1; squadIndex >= desired.Squads.Length; squadIndex--)
            {
                var squad = squads[squadIndex];
                if (memberSquads.Contains(squad.SquadId)) continue;
                await using var deleteSquad = Command(connection, transaction,
                    $"DELETE FROM {_schema}.fleet_squads WHERE fleet_id = $1 AND squad_id = $2", fleetId, squad.SquadId);
                if (await deleteSquad.ExecuteNonQueryAsync(cancellationToken) == 1)
                    squads.RemoveAt(squadIndex);
            }
            wings[index] = (current.WingId, current.Name, squads);
        }

        for (var index = wings.Count - 1; index >= desiredWings.Length; index--)
        {
            var wing = wings[index];
            if (memberWings.Contains(wing.WingId)) continue;
            await using var deleteWing = Command(connection, transaction,
                $"DELETE FROM {_schema}.fleet_wings WHERE fleet_id = $1 AND wing_id = $2", fleetId, wing.WingId);
            if (await deleteWing.ExecuteNonQueryAsync(cancellationToken) == 1)
                wings.RemoveAt(index);
        }

        if (setup.TryGetPropertyValue("defaultSquad", out var defaultNode) &&
            defaultNode is System.Text.Json.Nodes.JsonArray defaultSquad)
        {
            var targetWingName = defaultSquad.Count > 0 ? Text(defaultSquad[0]).ToLowerInvariant() : "";
            var squadIndex = defaultSquad.Count > 1 ? Integer(defaultSquad[1]) : -1;
            long? targetSquadId = null;
            var targetWing = wings.FirstOrDefault(wing =>
                string.Equals(wing.Name, targetWingName, StringComparison.OrdinalIgnoreCase));
            if (squadIndex >= 0 && targetWing.Squads is not null && squadIndex < targetWing.Squads.Count)
                targetSquadId = targetWing.Squads[squadIndex].SquadId;
            await using var updateAutoJoin = Command(connection, transaction,
                $"UPDATE {_schema}.fleets SET auto_join_squad_id = $1 WHERE fleet_id = $2", targetSquadId, fleetId);
            if (await updateAutoJoin.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        if (setup.TryGetPropertyValue("motd", out var motd))
        {
            await using var updateMotd = Command(connection, transaction,
                $"UPDATE {_schema}.fleets SET motd = $1 WHERE fleet_id = $2", Text(motd), fleetId);
            if (await updateMotd.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        if (setup.TryGetPropertyValue("isFreeMove", out var freeMove))
        {
            await using var updateFreeMove = Command(connection, transaction,
                $"UPDATE {_schema}.fleets SET is_free_move = $1 WHERE fleet_id = $2", Truthy(freeMove), fleetId);
            if (await updateFreeMove.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }
        if (setup.TryGetPropertyValue("maxFleetSize", out var maxFleetSize) &&
            Integer(maxFleetSize) is var requestedMax && requestedMax > 0)
        {
            if (requestedMax > MaxMembers) return false;
            await using var updateMax = Command(connection, transaction,
                $"UPDATE {_schema}.fleets SET max_member_count = $1 WHERE fleet_id = $2",
                checked((short)requestedMax), fleetId);
            if (await updateMax.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<FleetMemberSnapshot?> MemberForCharacterAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null,
            $"SELECT fleet_id, character_id, wing_id, squad_id, role, job, accepts_fleet_warp, accepts_conduit_jumps, accepts_fleet_regroups, ship_type_id FROM {_schema}.fleet_members WHERE character_id = $1",
            characterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new FleetMemberSnapshot(reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                reader.GetInt16(4), reader.GetInt16(5), reader.GetBoolean(6), reader.GetBoolean(7),
                reader.GetBoolean(8), reader.IsDBNull(9) ? null : reader.GetInt64(9))
            {
                FleetId = reader.GetInt64(0),
            }
            : null;
    }

    public async Task<bool> AreFleetMatesAsync(long viewerId, long ownerId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null,
            $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleet_members a JOIN {_schema}.fleet_members b USING (fleet_id) WHERE a.character_id = $1 AND b.character_id = $2)",
            viewerId, ownerId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<long?> FleetIdForCharacterAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return await FleetIdForCharacterAsync(connection, null, characterId, cancellationToken);
    }

    public async Task<IReadOnlySet<long>> FleetMatesAmongAsync(long characterId, long[] candidates,
        CancellationToken cancellationToken)
    {
        var members = new HashSet<long>();
        if (candidates.Length == 0) return members;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null,
            $"SELECT target.character_id FROM {_schema}.fleet_members pilot " +
            $"JOIN {_schema}.fleet_members target USING (fleet_id) WHERE pilot.character_id = $1 AND target.character_id = ANY($2)",
            characterId, candidates);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            members.Add(reader.GetInt64(0));
        return members;
    }

    public async Task<IReadOnlySet<long>> FleetMemberIdsAsync(long[] characterIds, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null,
            $"SELECT character_id FROM {_schema}.fleet_members WHERE character_id = ANY($1)", characterIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var members = new HashSet<long>();
        while (await reader.ReadAsync(cancellationToken))
            members.Add(reader.GetInt64(0));
        return members;
    }

    /// <summary>The fleet of each of the characters that is in one, in the caller's transaction.</summary>
    public async Task<IReadOnlyDictionary<long, long>> FleetIdsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyCollection<long> characterIds,
        CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction,
            $"SELECT character_id, fleet_id FROM {_schema}.fleet_members WHERE character_id = ANY($1)", characterIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var fleets = new Dictionary<long, long>();
        while (await reader.ReadAsync(cancellationToken))
            fleets[reader.GetInt64(0)] = reader.GetInt64(1);
        return fleets;
    }

    public async Task<IReadOnlyList<long>> BountySharersAsync(long hunterId, CancellationToken cancellationToken)
    {
        var members = await MembersOfCharacterAsync(hunterId, cancellationToken);
        return members.Count == 0 ? [hunterId] : members;
    }

    public async Task<IReadOnlyList<long>> MembersOfCharacterAsync(long characterId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = Command(connection, null, $"""
            SELECT character_id FROM {_schema}.fleet_members
            WHERE fleet_id = (SELECT fleet_id FROM {_schema}.fleet_members WHERE character_id = $1)
              AND character_id > 0 ORDER BY joined_at, character_id
            """, characterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var members = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
            members.Add(reader.GetInt64(0));
        return members;
    }

    public Task<bool> InviteAsync(long fleetId, long inviterId, long characterId, long wingId, long squadId, int role,
        CancellationToken cancellationToken = default, bool placementRequested = true) =>
        InviteAsync(fleetId, inviterId, characterId, wingId, squadId, role, cancellationToken, placementRequested,
            fromFinder: false);

    internal async Task<bool> InviteAsync(long fleetId, long inviterId, long characterId, long wingId, long squadId,
        int role, CancellationToken cancellationToken, bool placementRequested, bool fromFinder)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var invited = await StageInviteAsync(connection, transaction, fleetId, inviterId, characterId, wingId,
            squadId, role, cancellationToken, placementRequested, fromFinder);
        await transaction.CommitAsync(cancellationToken);
        return invited;
    }

    internal async Task<IReadOnlyList<long>> InvitePlayersAsync(long fleetId, long inviterId,
        IReadOnlyList<long> invitees, long wingId, long squadId, int role, bool placementRequested,
        Func<NpgsqlConnection, NpgsqlTransaction, IReadOnlyList<long>, CancellationToken, Task<Action?>>? approve,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var invited = new List<long>();
        foreach (var invitee in invitees)
            if (await StageInviteAsync(connection, transaction, fleetId, inviterId, invitee, wingId,
                    squadId, role, cancellationToken, placementRequested, fromFinder: false))
                invited.Add(invitee);
        var announce = invited.Count > 0 && approve is not null
            ? await approve((NpgsqlConnection)connection, (NpgsqlTransaction)transaction, invited, cancellationToken) : null;
        await transaction.CommitAsync(cancellationToken);
        announce?.Invoke();
        return invited;
    }

    private async Task<bool> StageInviteAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        long fleetId, long inviterId, long characterId, long wingId, long squadId, int role,
        CancellationToken cancellationToken, bool placementRequested, bool fromFinder)
    {
        if (characterId <= 0 || characterId == inviterId || !IsValidAssignment(role, wingId, squadId)) return false;
        var memberLimit = await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken);
        var inviter = await MemberAsync(connection, transaction, fleetId, inviterId, cancellationToken, forUpdate: true);
        if (memberLimit is null || inviter is null ||
            await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken) is not null ||
            await FleetIdForCharacterAsync(connection, transaction, characterId, cancellationToken) is not null)
            return false;
        var capacity = fromFinder
            ? await EffectiveAdvertLimitAsync(connection, transaction, fleetId, memberLimit.Value, cancellationToken)
            : memberLimit.Value;
        if (await CountAsync(connection, transaction, $"SELECT COUNT(*) FROM {_schema}.fleet_members WHERE fleet_id = $1",
                cancellationToken, fleetId) >= capacity)
        {
            if (fromFinder) throw new FleetAtCapacityException();
            return false;
        }

        if (placementRequested)
        {
            if (role == Member && wingId > 0 && squadId == NoUnit)
            {
                if (await FirstPositionAsync(connection, transaction, fleetId, cancellationToken, wingId) is not { } position)
                    return false;
                squadId = position.SquadId;
            }
            if (!await CanInviteInCommandAsync(connection, transaction, fleetId, inviterId, characterId,
                    wingId, squadId, role, cancellationToken) ||
                !await PositionExistsAsync(connection, transaction, fleetId, wingId, squadId, cancellationToken))
                return false;
        }
        else
        {
            if (role != Member ||
                await FirstPositionAsync(connection, transaction, fleetId, cancellationToken) is not { } firstPosition)
                return false;
            (wingId, squadId) = firstPosition;
        }

        await using var command = Command(connection, transaction,
            $"INSERT INTO {_schema}.fleet_invitations (fleet_id, character_id, inviter_id, wing_id, squad_id, role) VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT (fleet_id, character_id) DO UPDATE SET inviter_id = EXCLUDED.inviter_id, wing_id = EXCLUDED.wing_id, squad_id = EXCLUDED.squad_id, role = EXCLUDED.role, created_at = now()",
            fleetId, characterId, inviterId, wingId, squadId, role);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await using var removeRequest = Command(connection, transaction,
            $"DELETE FROM {_schema}.fleet_join_requests WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId);
        await removeRequest.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

public Task<FleetMemberSnapshot?> JoinAsync(long fleetId, long characterId,
        CancellationToken cancellationToken = default) =>
        JoinAsync(fleetId, characterId, null, cancellationToken);

    public async Task<FleetMemberSnapshot?> JoinAsync(long fleetId, long characterId, long? shipTypeId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return (await JoinForObjectServiceAsync(fleetId, characterId, shipTypeId, cancellationToken,
                captureRoster: false))?.Member;
        }
        catch (FleetInviteTargetAlreadyInFleetException)
        {
            return null;
        }
        catch (FleetRoleConflictException)
        {
            return null;
        }
    }

    internal async Task<FleetArrival?> JoinForObjectServiceAsync(long fleetId, long characterId, long? shipTypeId,
        CancellationToken cancellationToken, bool captureRoster = true)
    {
        if (shipTypeId is <= 0) shipTypeId = null;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var memberLimit = await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken);
        if (memberLimit is null) return null;
        long inviterId, wingId, squadId;
        int role;
        await using (var invitation = Command(connection, transaction,
            $"SELECT inviter_id, wing_id, squad_id, role FROM {_schema}.fleet_invitations WHERE fleet_id = $1 AND character_id = $2 FOR UPDATE",
            fleetId, characterId))
        await using (var reader = await invitation.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
            inviterId = reader.GetInt64(0);
            wingId = reader.GetInt64(1);
            squadId = reader.GetInt64(2);
            role = reader.GetInt16(3);
        }
        if (await FleetIdForCharacterAsync(connection, transaction, characterId, cancellationToken) is not null)
        {
            await using var removeInvitation = Command(connection, transaction,
                $"DELETE FROM {_schema}.fleet_invitations WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId);
            await removeInvitation.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new FleetInviteTargetAlreadyInFleetException(inviterId);
        }
        var memberCount = await CountAsync(connection, transaction,
            $"SELECT COUNT(*) FROM {_schema}.fleet_members WHERE fleet_id = $1", cancellationToken, fleetId);
        var advertLimitValue = await ScalarAsync(connection, transaction,
            $"SELECT advert_join_limit FROM {_schema}.fleets WHERE fleet_id = $1 AND advert_active",
            cancellationToken, fleetId);
        var effectiveLimit = memberLimit.Value;
        if (advertLimitValue is not null and not DBNull)
            effectiveLimit = Math.Min(effectiveLimit,
                Math.Max(1, Convert.ToInt32(advertLimitValue, System.Globalization.CultureInfo.InvariantCulture)));
        if (memberCount >= effectiveLimit)
        {
            await using var removeInvitation = Command(connection, transaction,
                $"DELETE FROM {_schema}.fleet_invitations WHERE fleet_id = $1 AND character_id = $2",
                fleetId, characterId);
            await removeInvitation.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        if (role == Member && wingId > 0 && squadId == NoUnit)
        {
            if (await FirstPositionAsync(connection, transaction, fleetId, cancellationToken, wingId) is not { } position)
                return null;
            squadId = position.SquadId;
        }
        if (!IsValidAssignment(role, wingId, squadId) ||
            !await PositionExistsAsync(connection, transaction, fleetId, wingId, squadId, cancellationToken)) return null;
        if (await HasCommandRoleConflictAsync(connection, transaction, fleetId, characterId,
                wingId, squadId, role, cancellationToken))
            throw new FleetRoleConflictException();

        await using (var add = Command(connection, transaction,
            $"INSERT INTO {_schema}.fleet_members (fleet_id, character_id, wing_id, squad_id, role, job, ship_type_id) VALUES ($1, $2, $3, $4, $5, 0, $6) ON CONFLICT (character_id) DO NOTHING",
            fleetId, characterId, wingId, squadId, role, shipTypeId))
        {
            if (await add.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                if (await FleetIdForCharacterAsync(connection, transaction, characterId, cancellationToken) is not null)
                {
                    await using var removeConflictedInvitation = Command(connection, transaction,
                        $"DELETE FROM {_schema}.fleet_invitations WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId);
                    await removeConflictedInvitation.ExecuteNonQueryAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    throw new FleetInviteTargetAlreadyInFleetException(inviterId);
                }
                await using var removeInvitation = Command(connection, transaction,
                    $"DELETE FROM {_schema}.fleet_invitations WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId);
                await removeInvitation.ExecuteNonQueryAsync(cancellationToken);
                await using var removeRequest = Command(connection, transaction,
                    $"DELETE FROM {_schema}.fleet_join_requests WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId);
                await removeRequest.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
        }
        await using (var remove = Command(connection, transaction,
            $"DELETE FROM {_schema}.fleet_invitations WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId))
            await remove.ExecuteNonQueryAsync(cancellationToken);
        await using (var removeRequest = Command(connection, transaction,
            $"DELETE FROM {_schema}.fleet_join_requests WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId))
            await removeRequest.ExecuteNonQueryAsync(cancellationToken);
        var roster = captureRoster ? await MembersAsync(connection, transaction, fleetId, cancellationToken) : [];
        await transaction.CommitAsync(cancellationToken);
        return new FleetArrival(new FleetMemberSnapshot(characterId, wingId, squadId, role, 0, ShipTypeId: shipTypeId), roster);
    }

    public async Task<long?> RejectInviteAsync(long fleetId, long characterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var query = Command(connection, transaction,
            $"SELECT inviter_id FROM {_schema}.fleet_invitations WHERE fleet_id = $1 AND character_id = $2 FOR UPDATE",
            fleetId, characterId);
        var value = await query.ExecuteScalarAsync(cancellationToken);
        if (value is null or DBNull) return null;
        var inviterId = Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        await using var command = Command(connection, transaction,
            $"DELETE FROM {_schema}.fleet_invitations WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
        await transaction.CommitAsync(cancellationToken);
        return inviterId;
    }

    public Task<bool> RequestJoinAsync(long fleetId, long characterId, CancellationToken cancellationToken = default) =>
        RequestJoinAsync(fleetId, new FleetJoinRequest(characterId), cancellationToken);

    public Task<bool> RequestJoinAsync(long fleetId, FleetJoinRequest request,
        CancellationToken cancellationToken = default) =>
        RequestJoinAsync(fleetId, request, cancellationToken, fromFinder: false);

    internal async Task<bool> RequestJoinAsync(long fleetId, FleetJoinRequest request,
        CancellationToken cancellationToken, bool fromFinder)
    {
        var characterId = request.CharacterId;
        if (characterId <= 0 || !double.IsFinite(request.SecurityStatus)) return false;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var memberLimitValue = await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken);
        if (memberLimitValue is not int memberLimit ||
            await FleetIdForCharacterAsync(connection, transaction, characterId, cancellationToken) is not null)
            return false;
        var memberCount = await CountAsync(connection, transaction,
            $"SELECT COUNT(*) FROM {_schema}.fleet_members WHERE fleet_id = $1", cancellationToken, fleetId);
        var effectiveLimit = await EffectiveAdvertLimitAsync(connection, transaction, fleetId, memberLimit, cancellationToken);
        if (memberCount >= effectiveLimit)
        {
            if (fromFinder) throw new FleetAtCapacityException();
            return false;
        }
        if (await CountAsync(connection, transaction,
                $"SELECT COUNT(*) FROM {_schema}.fleet_join_requests WHERE fleet_id = $1 AND character_id <> $2",
                cancellationToken, fleetId, characterId) >= _maxJoinRequests)
            throw new FleetJoinRequestLimitException();

        await using var invitation = Command(connection, transaction,
            $"SELECT 1 FROM {_schema}.fleet_invitations WHERE fleet_id = $1 AND character_id = $2 FOR UPDATE",
            fleetId, characterId);
        if (await invitation.ExecuteScalarAsync(cancellationToken) is not null and not DBNull) return false;

        await using var command = Command(connection, transaction,
            $"INSERT INTO {_schema}.fleet_join_requests (fleet_id, character_id, corporation_id, alliance_id, war_faction_id, security_status) VALUES ($1, $2, $3, $4, $5, $6) ON CONFLICT (fleet_id, character_id) DO UPDATE SET corporation_id = EXCLUDED.corporation_id, alliance_id = EXCLUDED.alliance_id, war_faction_id = EXCLUDED.war_faction_id, security_status = EXCLUDED.security_status, created_at = now()",
            fleetId, characterId, request.CorporationId, request.AllianceId,
            request.WarFactionId, request.SecurityStatus);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> RejectJoinRequestAsync(long fleetId, long issuerId, long characterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null ||
            !await CanManageAsync(connection, transaction, fleetId, issuerId, cancellationToken, lockMember: true))
            return false;
        await using var command = Command(connection, transaction,
            $"DELETE FROM {_schema}.fleet_join_requests WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId);
        var removed = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        if (removed) await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    public async Task<FleetMemberSnapshot?> LeaveAsync(long fleetId, long characterId, CancellationToken cancellationToken = default) =>
        (await LeaveWithChangesAsync(fleetId, characterId, cancellationToken))?.Member;

    internal async Task<FleetDeparture?> LeaveWithChangesAsync(long fleetId, long characterId, CancellationToken cancellationToken,
        long? reconnectCutoff = null, bool requireDisconnected = false)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var fleet = Command(connection, transaction,
            $"SELECT fleet_id FROM {_schema}.fleets WHERE fleet_id = $1 FOR UPDATE", fleetId))
        await using (var reader = await fleet.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return null;
        }

        if (reconnectCutoff is { } cutoff)
        {
            var deadline = await ScalarAsync(connection, transaction,
                $"SELECT reconnect_until_ms FROM {_schema}.fleet_members WHERE fleet_id = $1 AND character_id = $2 FOR UPDATE",
                cancellationToken, fleetId, characterId);
            if (deadline is long reconnectUntil && reconnectUntil > cutoff ||
                requireDisconnected && deadline is not long)
                return null;
        }

        var before = await MembersAsync(connection, transaction, fleetId, cancellationToken);
        var member = before.FirstOrDefault(candidate => candidate.CharacterId == characterId);
        if (member is null) return null;

        var remaining = before.Where(candidate => candidate.CharacterId != characterId).ToArray();
        long? successorId = null;
        var closesFleet = false;
        if (HasBossJob(member.Job))
        {
            closesFleet = remaining.Length == 0;
            if (!closesFleet) successorId = remaining.Min(candidate => candidate.CharacterId);
        }

        await using (var command = Command(connection, transaction,
            $"DELETE FROM {_schema}.fleet_members WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId))
            await command.ExecuteNonQueryAsync(cancellationToken);

        var removedAdvert = false;
        if (closesFleet)
        {
            if (await DeleteFleetAsync(connection, transaction, fleetId, cancellationToken) is not bool advertised)
                return null;
            removedAdvert = advertised;
        }

        if (successorId is { } nextBoss)
        {
            await using var promote = Command(connection, transaction,
                $"UPDATE {_schema}.fleet_members SET job = $1 WHERE fleet_id = $2 AND character_id = $3",
                (short)CreatorJob, fleetId, nextBoss);
            if (await promote.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
            await using var updateLeader = Command(connection, transaction,
                $"UPDATE {_schema}.fleets SET leader_character_id = $1 WHERE fleet_id = $2", nextBoss, fleetId);
            if (await updateLeader.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
            var index = Array.FindIndex(remaining, candidate => candidate.CharacterId == nextBoss);
            remaining[index] = remaining[index] with { Job = CreatorJob };
        }

        await transaction.CommitAsync(cancellationToken);
        if (closesFleet) ClearTargetTags(fleetId);
        return new FleetDeparture(member, before, remaining, removedAdvert);
    }

    public async Task<bool> DisbandAsync(long fleetId, long issuerId, CancellationToken cancellationToken = default) =>
        await DisbandWithChangesAsync(fleetId, issuerId, cancellationToken) is not null;

    internal async Task<FleetDeparture?> DisbandWithChangesAsync(long fleetId, long issuerId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null)
            return null;
        var members = await MembersAsync(connection, transaction, fleetId, cancellationToken);
        var boss = members.FirstOrDefault(member => member.CharacterId == issuerId && HasBossJob(member.Job));
        if (boss is null) return null;
        if (await DeleteFleetAsync(connection, transaction, fleetId, cancellationToken) is not bool advertised)
            return null;
        await transaction.CommitAsync(cancellationToken);
        ClearTargetTags(fleetId);
        return new FleetDeparture(boss, members, [], advertised);
    }

    private async Task<bool?> DeleteFleetAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        long fleetId, CancellationToken cancellationToken) =>
        await ScalarAsync(connection, transaction,
            $"DELETE FROM {_schema}.fleets WHERE fleet_id = $1 RETURNING advert_active", cancellationToken, fleetId) as bool?;

    public async Task<long> CreateWingAsync(long fleetId, long issuerId, CancellationToken cancellationToken = default) =>
        (await CreateWingWithResultAsync(fleetId, issuerId, cancellationToken)).UnitId;

    internal async Task<(long UnitId, FleetUnitCreationRefusal? Refusal)> CreateWingWithResultAsync(
        long fleetId, long issuerId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await CanManageAsync(connection, transaction, fleetId, issuerId, cancellationToken))
        {
            var exists = await MemberLimitAsync(connection, transaction, fleetId, lockFleet: false, cancellationToken) is not null;
            return (0, exists ? FleetUnitCreationRefusal.NotAuthorized : FleetUnitCreationRefusal.NotFound);
        }
        if (await CountAsync(connection, transaction, $"SELECT COUNT(*) FROM {_schema}.fleet_wings WHERE fleet_id = $1", cancellationToken, fleetId) >= MaxWings)
            return (0, FleetUnitCreationRefusal.AtCapacity);
        await using var command = Command(connection, transaction,
            $"INSERT INTO {_schema}.fleet_wings (fleet_id, name, position) VALUES ($1, '', (SELECT COUNT(*) FROM {_schema}.fleet_wings WHERE fleet_id = $1)) RETURNING wing_id",
            fleetId);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        await transaction.CommitAsync(cancellationToken);
        return (id, null);
    }

    public async Task<FleetUnitDeletionResult> DeleteWingAsync(long fleetId, long issuerId, long wingId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null)
            return FleetUnitDeletionResult.NotFound;
        if (!await CanManageAsync(connection, transaction, fleetId, issuerId, cancellationToken))
            return FleetUnitDeletionResult.NotAuthorized;
        if (!await UnitExistsAsync(connection, transaction,
                $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleet_wings WHERE fleet_id = $1 AND wing_id = $2)",
                cancellationToken, fleetId, wingId))
            return FleetUnitDeletionResult.NotFound;
        if (await UnitExistsAsync(connection, transaction,
                $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleet_members WHERE fleet_id = $1 AND wing_id = $2)",
                cancellationToken, fleetId, wingId))
            return FleetUnitDeletionResult.Occupied;
        await using (var clearAutoJoin = Command(connection, transaction,
            $"UPDATE {_schema}.fleets SET auto_join_squad_id = NULL WHERE fleet_id = $1 AND auto_join_squad_id IN (SELECT squad_id FROM {_schema}.fleet_squads WHERE fleet_id = $1 AND wing_id = $2)",
            fleetId, wingId))
            await clearAutoJoin.ExecuteNonQueryAsync(cancellationToken);
        await using var command = Command(connection, transaction,
            $"DELETE FROM {_schema}.fleet_wings WHERE fleet_id = $1 AND wing_id = $2", fleetId, wingId);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        if (!deleted) return FleetUnitDeletionResult.NotFound;
        await transaction.CommitAsync(cancellationToken);
        return FleetUnitDeletionResult.Deleted;
    }

    public async Task<long> CreateSquadAsync(long fleetId, long issuerId, long wingId, CancellationToken cancellationToken = default) =>
        (await CreateSquadWithResultAsync(fleetId, issuerId, wingId, cancellationToken)).UnitId;

    internal async Task<(long UnitId, FleetUnitCreationRefusal? Refusal)> CreateSquadWithResultAsync(
        long fleetId, long issuerId, long wingId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null)
            return (0, FleetUnitCreationRefusal.NotFound);
        if (!await CanCommandAsync(connection, transaction, fleetId, issuerId, cancellationToken))
            return (0, FleetUnitCreationRefusal.NotAuthorized);
        if (!await WingExistsAsync(connection, transaction, fleetId, wingId, cancellationToken))
            return (0, FleetUnitCreationRefusal.NotFound);
        if (await CountAsync(connection, transaction, $"SELECT COUNT(*) FROM {_schema}.fleet_squads WHERE wing_id = $1", cancellationToken, wingId) >= MaxSquadsPerWing)
            return (0, FleetUnitCreationRefusal.AtCapacity);
        await using var command = Command(connection, transaction,
            $"INSERT INTO {_schema}.fleet_squads (fleet_id, wing_id, name, position) VALUES ($1, $2, '', (SELECT COUNT(*) FROM {_schema}.fleet_squads WHERE wing_id = $2)) RETURNING squad_id",
            fleetId, wingId);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        await transaction.CommitAsync(cancellationToken);
        return (id, null);
    }

    public async Task<FleetUnitDeletionResult> DeleteSquadAsync(long fleetId, long issuerId, long squadId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null)
            return FleetUnitDeletionResult.NotFound;
        if (!await CanCommandAsync(connection, transaction, fleetId, issuerId, cancellationToken))
            return FleetUnitDeletionResult.NotAuthorized;
        long wingId;
        await using (var query = Command(connection, transaction,
            $"SELECT wing_id FROM {_schema}.fleet_squads WHERE fleet_id = $1 AND squad_id = $2", fleetId, squadId))
        {
            var value = await query.ExecuteScalarAsync(cancellationToken);
            if (value is null or DBNull) return FleetUnitDeletionResult.NotFound;
            wingId = Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        if (await UnitExistsAsync(connection, transaction,
                $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleet_members WHERE fleet_id = $1 AND squad_id = $2)",
                cancellationToken, fleetId, squadId))
            return FleetUnitDeletionResult.Occupied;
        await using (var clearAutoJoin = Command(connection, transaction,
            $"UPDATE {_schema}.fleets SET auto_join_squad_id = NULL WHERE fleet_id = $1 AND auto_join_squad_id = $2",
            fleetId, squadId))
            await clearAutoJoin.ExecuteNonQueryAsync(cancellationToken);
        await using var command = Command(connection, transaction,
            $"DELETE FROM {_schema}.fleet_squads WHERE fleet_id = $1 AND squad_id = $2", fleetId, squadId);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        if (!deleted) return FleetUnitDeletionResult.NotFound;
        await transaction.CommitAsync(cancellationToken);
        return FleetUnitDeletionResult.Deleted;
    }

    public async Task<bool> RenameWingAsync(long fleetId, long issuerId, long wingId, string name, CancellationToken cancellationToken = default) =>
        await RenameUnitAsync("fleet_wings", "wing_id", fleetId, issuerId, wingId, name, commanderOrBoss: false, cancellationToken);

    public async Task<bool> RenameSquadAsync(long fleetId, long issuerId, long squadId, string name, CancellationToken cancellationToken = default) =>
        await RenameUnitAsync("fleet_squads", "squad_id", fleetId, issuerId, squadId, name, commanderOrBoss: true, cancellationToken);

    private async Task<bool> RenameUnitAsync(string table, string idColumn, long fleetId, long issuerId, long id, string name,
        bool commanderOrBoss, CancellationToken cancellationToken)
    {
        if (!IsValidName(name)) return false;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null)
            return false;
        var issuer = await MemberAsync(connection, transaction, fleetId, issuerId, cancellationToken);
        if (issuer is null || !(commanderOrBoss ? IsCommanderOrBoss(issuer)
                : HasBossJob(issuer.Job) || issuer.Role == Leader || issuer.Role == WingCommander && issuer.WingId == id))
            return false;
        await using var command = Command(connection, transaction,
            $"UPDATE {_schema}.{table} SET name = $1 WHERE fleet_id = $2 AND {idColumn} = $3", name, fleetId, id);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> MoveMemberAsync(long fleetId, long issuerId, long characterId, long wingId, long squadId, int role,
        CancellationToken cancellationToken = default) =>
        await ChangeMemberPositionAsync(fleetId, issuerId, characterId, wingId, squadId, role, cancellationToken) == true;

    // Null means the member was already in the requested position.
    internal async Task<bool?> ChangeMemberPositionAsync(long fleetId, long issuerId, long characterId, long wingId, long squadId, int role,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidAssignment(role, wingId, squadId)) return false;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var moved = await MoveMemberAsync(connection, transaction, fleetId, issuerId, characterId, wingId, squadId, role, cancellationToken);
        if (moved == true) await transaction.CommitAsync(cancellationToken);
        return moved;
    }

    public async Task<IReadOnlyList<long>> MassMoveMembersAsync(long fleetId, long issuerId, IEnumerable<long> characterIds, long wingId, long squadId, int role,
        CancellationToken cancellationToken = default) =>
        (await ChangeMemberPositionsAsync(fleetId, issuerId, characterIds, wingId, squadId, role, cancellationToken)).Moved;

    internal async Task<(IReadOnlyList<long> Moved, IReadOnlyList<long> Failed)> ChangeMemberPositionsAsync(long fleetId, long issuerId, IEnumerable<long> characterIds, long wingId, long squadId, int role,
        CancellationToken cancellationToken = default)
    {
        var ids = characterIds.Where(id => id > 0).Distinct().ToArray();
        if (!IsValidAssignment(role, wingId, squadId)) return ([], ids);
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var moved = new List<long>();
        var failed = new List<long>();
        foreach (var characterId in ids)
        {
            var result = await MoveMemberAsync(connection, transaction, fleetId, issuerId, characterId, wingId, squadId, role, cancellationToken);
            if (result == true) moved.Add(characterId);
            if (result == false) failed.Add(characterId);
        }
        if (moved.Count > 0) await transaction.CommitAsync(cancellationToken);
        return (moved, failed);
    }

    public async Task<bool> MakeLeaderAsync(long fleetId, long issuerId, long characterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null) return false;
        var issuer = await MemberAsync(connection, transaction, fleetId, issuerId, cancellationToken, forUpdate: true);
        var target = await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken, forUpdate: true);
        if (issuer is null || !HasBossJob(issuer.Job) || target is null) return false;
        if (issuerId == characterId) return true;
        await using (var oldBoss = Command(connection, transaction,
            $"UPDATE {_schema}.fleet_members SET job = 0 WHERE fleet_id = $1 AND (job & $2::smallint) <> 0",
            fleetId, (short)CreatorJob))
            await oldBoss.ExecuteNonQueryAsync(cancellationToken);
        await using (var newBoss = Command(connection, transaction,
            $"UPDATE {_schema}.fleet_members SET job = $1 WHERE fleet_id = $2 AND character_id = $3",
            (short)CreatorJob, fleetId, characterId))
            if (await newBoss.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        await using (var fleet = Command(connection, transaction,
            $"UPDATE {_schema}.fleets SET leader_character_id = $1 WHERE fleet_id = $2", characterId, fleetId))
            if (await fleet.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> KickMemberAsync(long fleetId, long issuerId, long characterId, CancellationToken cancellationToken = default)
    {
        if (issuerId == characterId) return false;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null)
            return false;
        var issuer = await MemberAsync(connection, transaction, fleetId, issuerId, cancellationToken);
        var target = await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken);
        if (issuer is null || target is null || HasBossJob(target.Job) ||
            !HasBossJob(issuer.Job) && !IsInCommandChain(issuer, target))
            return false;
        await using var command = Command(connection, transaction,
            $"DELETE FROM {_schema}.fleet_members WHERE fleet_id = $1 AND character_id = $2", fleetId, characterId);
        var removed = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        if (removed) await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    internal static bool IsInCommandChain(FleetMemberSnapshot commander, FleetMemberSnapshot subordinate) =>
        commander.Role < subordinate.Role && commander.Role switch
        {
            Leader => true,
            WingCommander => commander.WingId > 0 && commander.WingId == subordinate.WingId,
            SquadCommander => commander.SquadId > 0 && commander.SquadId == subordinate.SquadId,
            _ => false
        };

    public async Task<bool> SetAutoJoinSquadAsync(long fleetId, long issuerId, long? squadId,
        CancellationToken cancellationToken = default) =>
        (await ChangeAutoJoinSquadAsync(fleetId, issuerId, squadId, cancellationToken)).Updated;

    internal async Task<(bool Updated, long? Previous)> ChangeAutoJoinSquadAsync(long fleetId, long issuerId,
        long? squadId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var previous = await ScalarAsync(connection, transaction,
            $"SELECT auto_join_squad_id FROM {_schema}.fleets WHERE fleet_id = $1 FOR UPDATE", cancellationToken, fleetId);
        if (previous is null) return (false, null);
        var previousId = previous is long idValue ? idValue : (long?)null;
        if (!await CanManageAsync(connection, transaction, fleetId, issuerId, cancellationToken) ||
            squadId is { } id && !await UnitExistsAsync(connection, transaction,
                $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleet_squads WHERE fleet_id = $1 AND squad_id = $2)", cancellationToken, fleetId, id))
            return (false, null);
        if (squadId == previousId) return (true, previousId);
        await using var command = Command(connection, transaction,
            $"UPDATE {_schema}.fleets SET auto_join_squad_id = $1 WHERE fleet_id = $2", squadId, fleetId);
        var updated = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
        if (updated) await transaction.CommitAsync(cancellationToken);
        return (updated, previousId);
    }

    private async Task<bool?> MoveMemberAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        long fleetId, long issuerId, long characterId, long wingId, long squadId, int role, CancellationToken cancellationToken)
    {
        if (!IsValidAssignment(role, wingId, squadId) ||
            await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null)
            return false;
        var member = await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken, forUpdate: true);
        if (member is null) return false;
        if (role == Member && wingId > 0 && squadId == NoUnit)
        {
            if (member.WingId == wingId && member.SquadId > 0)
                squadId = member.SquadId;
            else if (await FirstPositionAsync(connection, transaction, fleetId, cancellationToken, wingId) is { } position)
                squadId = position.SquadId;
            else
                return false;
        }
        if (!await PositionExistsAsync(connection, transaction, fleetId, wingId, squadId, cancellationToken) ||
            !await CanPlaceInCommandAsync(connection, transaction, fleetId, issuerId, characterId,
                wingId, squadId, role, cancellationToken))
            return false;
        if (member.WingId == wingId && member.SquadId == squadId && member.Role == role) return null;
        if (await HasCommandRoleConflictAsync(connection, transaction, fleetId, characterId,
                wingId, squadId, role, cancellationToken)) return false;
        await using var command = Command(connection, transaction,
            $"UPDATE {_schema}.fleet_members SET wing_id = $1, squad_id = $2, role = $3 WHERE fleet_id = $4 AND character_id = $5",
            wingId, squadId, role, fleetId, characterId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private async Task<bool> HasCommandRoleConflictAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, long fleetId, long characterId,
        long wingId, long squadId, int role, CancellationToken cancellationToken) => role switch
    {
        Leader => await UnitExistsAsync(connection, transaction,
            $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleet_members WHERE fleet_id = $1 AND role = $2 AND character_id <> $3)",
            cancellationToken, fleetId, role, characterId),
        WingCommander => await UnitExistsAsync(connection, transaction,
            $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleet_members WHERE fleet_id = $1 AND role = $2 AND wing_id = $3 AND character_id <> $4)",
            cancellationToken, fleetId, role, wingId, characterId),
        SquadCommander => await UnitExistsAsync(connection, transaction,
            $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleet_members WHERE fleet_id = $1 AND role = $2 AND squad_id = $3 AND character_id <> $4)",
            cancellationToken, fleetId, role, squadId, characterId),
        _ => false
    };

    private async Task<bool> CanManageAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction,
        long fleetId, long characterId, CancellationToken cancellationToken, bool lockMember = false)
    {
        var member = await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken, lockMember);
        return member is { } m && (m.Role == Leader || HasBossJob(m.Job));
    }

    private async Task<bool> CanCommandAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction,
        long fleetId, long characterId, CancellationToken cancellationToken, bool lockMember = false)
    {
        var member = await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken, lockMember);
        return member is { } m && IsCommanderOrBoss(m);
    }

    private async Task<bool> CanPlaceInCommandAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        long fleetId, long issuerId, long targetId, long wingId, long squadId, int role, CancellationToken cancellationToken)
    {
        var commander = await MemberAsync(connection, transaction, fleetId, issuerId, cancellationToken, forUpdate: true);
        var target = await MemberAsync(connection, transaction, fleetId, targetId, cancellationToken);
        if (commander is null || target is null) return false;
        var freeMove = Convert.ToBoolean(await ScalarAsync(connection, transaction,
            $"SELECT is_free_move FROM {_schema}.fleets WHERE fleet_id = $1", cancellationToken, fleetId),
            System.Globalization.CultureInfo.InvariantCulture);
        return CanPlaceInCommand(commander, target, freeMove, issuerId, targetId, wingId, squadId, role);
    }

    private async Task<bool> CanInviteInCommandAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction,
        long fleetId, long issuerId, long inviteeId, long wingId, long squadId, int role, CancellationToken cancellationToken)
    {
        var commander = await MemberAsync(connection, transaction, fleetId, issuerId, cancellationToken, forUpdate: true);
        if (commander is null) return false;
        var freeMove = Convert.ToBoolean(await ScalarAsync(connection, transaction,
            $"SELECT is_free_move FROM {_schema}.fleets WHERE fleet_id = $1", cancellationToken, fleetId),
            System.Globalization.CultureInfo.InvariantCulture);
        return CanPlaceInCommand(commander, null, freeMove, issuerId, inviteeId, wingId, squadId, role);
    }

    private async Task<(long WingId, long SquadId)?> FirstPositionAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, long fleetId, CancellationToken cancellationToken, long? wingId = null)
    {
        await using var command = Command(connection, transaction,
            $"SELECT w.wing_id, s.squad_id FROM {_schema}.fleet_wings w " +
            $"JOIN {_schema}.fleet_squads s ON s.fleet_id = w.fleet_id AND s.wing_id = w.wing_id " +
            $"WHERE w.fleet_id = $1 AND ($2::bigint IS NULL OR w.wing_id = $2) " +
            "ORDER BY w.position, w.wing_id, s.position, s.squad_id LIMIT 1", fleetId, wingId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetInt64(0), reader.GetInt64(1)) : null;
    }

    private async Task<FleetMemberSnapshot?> MemberAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction,
        long fleetId, long characterId, CancellationToken cancellationToken, bool forUpdate = false)
    {
        var sql = $"SELECT character_id, wing_id, squad_id, role, job, accepts_fleet_warp, accepts_conduit_jumps, accepts_fleet_regroups, ship_type_id FROM {_schema}.fleet_members WHERE fleet_id = $1 AND character_id = $2" +
            (forUpdate ? " FOR UPDATE" : "");
        await using var command = Command(connection, transaction, sql, fleetId, characterId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadMember(reader)
            : null;
    }

    internal async Task<IReadOnlyList<FleetMemberSnapshot>> MembersAsync(long fleetId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return await MembersAsync(connection, null, fleetId, cancellationToken);
    }

    private async Task<IReadOnlyList<FleetMemberSnapshot>> MembersAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction, long fleetId, CancellationToken cancellationToken)
    {
        var members = new List<FleetMemberSnapshot>();
        await using var query = Command(connection, transaction,
            $"SELECT character_id, wing_id, squad_id, role, job, accepts_fleet_warp, accepts_conduit_jumps, accepts_fleet_regroups, ship_type_id FROM {_schema}.fleet_members WHERE fleet_id = $1 ORDER BY joined_at, character_id", fleetId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            members.Add(ReadMember(reader));
        return members;
    }

    private static FleetMemberSnapshot ReadMember(System.Data.Common.DbDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt16(3),
            reader.GetInt16(4), reader.GetBoolean(5), reader.GetBoolean(6), reader.GetBoolean(7),
            reader.IsDBNull(8) ? null : reader.GetInt64(8));

    public async Task<FleetMemberSnapshot?> SetMemberOptionsAsync(long fleetId, long characterId,
        bool? acceptsFleetWarp = null, bool? acceptsConduitJumps = null, bool? acceptsFleetRegroups = null,
        CancellationToken cancellationToken = default)
    {
        if (acceptsFleetWarp is null && acceptsConduitJumps is null && acceptsFleetRegroups is null) return null;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken) is null) return null;
        await using var update = Command(connection, transaction,
            $"UPDATE {_schema}.fleet_members SET accepts_fleet_warp = COALESCE($1, accepts_fleet_warp), accepts_conduit_jumps = COALESCE($2, accepts_conduit_jumps), accepts_fleet_regroups = COALESCE($3, accepts_fleet_regroups) WHERE fleet_id = $4 AND character_id = $5",
            acceptsFleetWarp, acceptsConduitJumps, acceptsFleetRegroups, fleetId, characterId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
        var updated = await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken);
        if (updated is not null) await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<FleetMemberSnapshot?> SetMemberShipTypeAsync(long fleetId, long characterId, long? shipTypeId,
        CancellationToken cancellationToken = default)
    {
        if (shipTypeId is <= 0) shipTypeId = null;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken) is null) return null;
        await using var update = Command(connection, transaction,
            $"UPDATE {_schema}.fleet_members SET ship_type_id = $1 WHERE fleet_id = $2 AND character_id = $3",
            shipTypeId, fleetId, characterId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
        var updated = await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken);
        if (updated is not null) await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<bool> SetFreeMoveAsync(long fleetId, long characterId, bool isFreeMove,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await CanManageAsync(connection, transaction, fleetId, characterId, cancellationToken)) return false;
        await using var update = Command(connection, transaction,
            $"UPDATE {_schema}.fleets SET is_free_move = $1 WHERE fleet_id = $2", isFreeMove, fleetId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> SetMotdAsync(long fleetId, long characterId, string motd,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var member = await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken);
        if (member is null || !HasBossJob(member.Job)) return false;
        await using var update = Command(connection, transaction,
            $"UPDATE {_schema}.fleets SET motd = $1 WHERE fleet_id = $2", motd, fleetId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<string?> GetMotdAsync(long fleetId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var query = Command(connection, null,
            $"SELECT motd FROM {_schema}.fleets WHERE fleet_id = $1", fleetId);
        var value = await query.ExecuteScalarAsync(cancellationToken);
        return value is string motd ? motd : null;
    }

    private async Task<long?> FleetIdForCharacterAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction,
        long characterId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction,
            $"SELECT fleet_id FROM {_schema}.fleet_members WHERE character_id = $1", characterId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<bool> PositionExistsAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction,
        long fleetId, long wingId, long squadId, CancellationToken cancellationToken)
    {
        if (wingId == NoUnit) return squadId == NoUnit;
        if (!await WingExistsAsync(connection, transaction, fleetId, wingId, cancellationToken)) return false;
        return squadId == NoUnit || await UnitExistsAsync(connection, transaction,
            $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleet_squads WHERE fleet_id = $1 AND wing_id = $2 AND squad_id = $3)",
            cancellationToken, fleetId, wingId, squadId);
    }

    private async Task<bool> WingExistsAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction,
        long fleetId, long wingId, CancellationToken cancellationToken) =>
        await UnitExistsAsync(connection, transaction,
            $"SELECT EXISTS (SELECT 1 FROM {_schema}.fleet_wings WHERE fleet_id = $1 AND wing_id = $2)", cancellationToken, fleetId, wingId);

    private async Task<bool> UnitExistsAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction,
        string sql, CancellationToken cancellationToken, params object?[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<long> CountAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction,
        string sql, CancellationToken cancellationToken, params object?[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<int> MaxMemberCountAsync(long fleetId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return await MemberLimitAsync(connection, null, fleetId, lockFleet: false, cancellationToken) ?? 0;
    }

    public async Task<bool> SetMaxMemberCountAsync(long fleetId, long characterId, int maxMemberCount,
        CancellationToken cancellationToken = default)
    {
        if (maxMemberCount is < 1 or > MaxMembers) return false;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await MemberLimitAsync(connection, transaction, fleetId, lockFleet: true, cancellationToken) is null) return false;
        var member = await MemberAsync(connection, transaction, fleetId, characterId, cancellationToken, forUpdate: true);
        if (member is null || !HasBossJob(member.Job)) return false;
        await using var update = Command(connection, transaction,
            $"UPDATE {_schema}.fleets SET max_member_count = $1 WHERE fleet_id = $2", maxMemberCount, fleetId);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<int> EffectiveAdvertLimitAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction transaction, long fleetId, int memberLimit, CancellationToken cancellationToken)
    {
        var value = await ScalarAsync(connection, transaction,
            $"SELECT advert_join_limit FROM {_schema}.fleets WHERE fleet_id = $1 AND advert_active",
            cancellationToken, fleetId);
        return value is null or DBNull ? memberLimit :
            Math.Min(memberLimit, Math.Max(1, Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture)));
    }

    private async Task<int?> MemberLimitAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction, long fleetId, bool lockFleet,
        CancellationToken cancellationToken)
    {
        var sql = $"SELECT max_member_count FROM {_schema}.fleets WHERE fleet_id = $1" +
            (lockFleet ? " FOR UPDATE" : "");
        await using var command = Command(connection, transaction, sql, fleetId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null or DBNull) return null;
        var limit = Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        return limit is >= 1 and <= MaxMembers ? limit : null;
    }

    private static System.Data.Common.DbCommand Command(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction? transaction,
        string sql, params object?[] values)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var value in values)
        {
            var parameter = command.CreateParameter();
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
        return command;
    }
}
