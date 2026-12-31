using Eve.Characters;
using Npgsql;

namespace Eve.Corporations;

public sealed partial class CorporationStore
{
    public sealed record ApplicationChange(Application Application, long ActorId);
    public const string ApplicationTopic = "corporation.application.changed";
    public const string CeoChangedTopic = "corporation.ceo.changed";
    public sealed record CeoChange(long CorporationId, long FormerCeoId);

    private const string ApplicationColumns = "id,corporation_id,character_id,text,status,created_ms,updated_ms,response,archived";
    private static Application ReadApplication(NpgsqlDataReader r) => new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),
        r.GetString(3),r.GetInt32(4),r.GetInt64(5),r.GetInt64(6),r.GetString(7),r.GetBoolean(8));

    private async Task<Member?> MemberAsync(NpgsqlConnection connection,NpgsqlTransaction tx,long character,CancellationToken token,bool locked = false)
    {
        await using var command = Command(connection,tx,$"SELECT {MemberColumns} FROM {_schema}.members WHERE character_id=$1" + (locked ? " FOR UPDATE" : ""),character);
        await using var r = await command.ExecuteReaderAsync(token);
        return await r.ReadAsync(token) ? ReadMember(r) : null;
    }

    /// <summary>Checks the active role while holding the corporation, character and membership rows.</summary>
    public async Task<bool> HasLockedRoleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Corporation corporation, long characterId, long role, CancellationToken cancellationToken)
    {
        if (await _characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken) is not { } character
            || character.CorporationId != corporation.Id
            || await MemberAsync(connection, transaction, characterId, cancellationToken, locked: true) is not { } member
            || member.CorporationId != corporation.Id)
            return false;

        var titles = await TitlesAsync(connection, transaction, corporation.Id, cancellationToken);
        return (CorporationRoles.Session(corporation, member, character.StationId, titles).AtAll & role) != 0;
    }

    public async Task<bool> HasBillWalletAccessAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long corporationId, IReadOnlyCollection<int> accountKeys, IReadOnlyCollection<long> ownerIds,
        CancellationToken cancellationToken)
    {
        var allianceIds = ownerIds.Where(owner => owner != corporationId).Distinct().ToArray();
        if (allianceIds.Length > 1) return false;
        var alliance = allianceIds.Length == 0 ? null :
            await AllianceAsync(connection, transaction, allianceIds[0], true, cancellationToken);
        var corporation = await GetAsync(connection, transaction, corporationId, true, cancellationToken);
        var character = await _characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken);
        var member = await MemberAsync(connection, transaction, characterId, cancellationToken, locked: true);
        if (corporation is null || corporation.IsNpc || corporation.Deleted || character?.CorporationId != corporationId ||
            member?.CorporationId != corporationId)
            return false;
        var roles = CorporationRoles.Session(corporation, member, character.StationId,
            await TitlesAsync(connection, transaction, corporationId, cancellationToken));
        if ((roles.AtAll & CorporationRoles.Accountant) == 0 ||
            accountKeys.Any(key => !CorporationRoles.CanTakeWalletDivision(roles, key)))
            return false;
        return allianceIds.Length == 0 ||
            corporation.AllianceId == allianceIds[0] && alliance is { Deleted: false } && alliance.ActiveExecutorId == corporationId;
    }

    /// <summary>Live member mail recipients captured with the corporation and membership rows locked in the caller's transaction.</summary>
    public async Task<IReadOnlyList<long>> ActiveMemberCharacterIdsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long corporationId, CancellationToken cancellationToken = default)
    {
        var corporation = await GetAsync(connection, transaction, corporationId, locked: true, cancellationToken);
        if (corporation is not { IsNpc: false, Deleted: false })
            return [];

        var memberIds = new List<long>();
        await using (var command = Command(connection, transaction,
            $"SELECT character_id FROM {_schema}.members WHERE corporation_id=$1 ORDER BY character_id FOR SHARE", corporationId))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                memberIds.Add(reader.GetInt64(0));

        return (await _characters.GetLiveManyAsync(connection, transaction, memberIds, cancellationToken))
            .Select(character => character.Id)
            .ToArray();
    }

    public async Task<bool> HasHangarAccessAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long corporationId, long stationId, int divisionFlag, bool take, CancellationToken token = default)
    {
        var roles = await LockInventoryMemberRolesAsync(connection, transaction, characterId, corporationId, token);
        return CorporationRoles.HasHangarAccess(roles, stationId, divisionFlag, take);
    }

    public async Task<bool> HasCapsuleerDeliveriesTakeAccessAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long corporationId, long dockedLocation, CancellationToken token)
    {
        var roles = await LockInventoryMemberRolesAsync(connection, transaction, characterId, corporationId, token, dockedLocation);
        return roles is not null && CorporationRoles.CanManageProjects(roles.CorpRole);
    }

    private async Task<SessionRoles?> LockInventoryMemberRolesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long corporationId, CancellationToken token, long? dockedLocation = null)
    {
        var character = await _characters.LockAndGetAsync(connection, transaction, characterId, token);
        var corporation = await GetAsync(connection, transaction, corporationId, true, token);
        var member = await MemberAsync(connection, transaction, characterId, token, locked: true);
        if (corporation is not { IsNpc: false, Deleted: false } || character?.CorporationId != corporationId
            || member?.CorporationId != corporationId
            || dockedLocation is { } location && (character.StructureId ?? character.StationId) != location)
            return null;
        return CorporationRoles.Session(corporation, member, character.StationId,
            await TitlesAsync(connection, transaction, corporationId, token));
    }

    public async Task<long?> MemberCorpRolesAsync(long corporationId, long actor, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var corporation = await GetAsync(connection, transaction, corporationId, false, token);
        if (corporation is null || corporation.IsNpc || corporation.Deleted)
            return null;
        var character = await _characters.LockAndGetAsync(connection, transaction, actor, token);
        if (character is null || character.CorporationId != corporation.Id)
            return null;
        var member = await MemberAsync(connection, transaction, actor, token);
        if (member is null || member.CorporationId != corporation.Id)
            return null;
        var titles = await TitlesAsync(connection, transaction, corporation.Id, token);
        var roles = CorporationRoles.Session(corporation, member, character.StationId, titles).CorpRole;
        await transaction.CommitAsync(token);
        return roles;
    }

    public async Task<bool> HasRoleAsync(long actor, long corporationId, long role, CancellationToken token = default)
    {
        if (actor <= 0 || corporationId <= 0 || role <= 0) return false;
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var corporation = await GetAsync(connection, transaction, corporationId, locked: false, token);
        return corporation is not null && await HasRoleAsync(connection, transaction, corporation, actor, role, token);
    }

    private async Task<bool> HasRoleAsync(NpgsqlConnection connection,NpgsqlTransaction tx,Corporation corp,long actor,long role,CancellationToken token)
    {
        var character = await _characters.LockAndGetAsync(connection,tx,actor,token);
        if (character is null || character.CorporationId != corp.Id || corp.IsNpc || corp.Deleted) return false;
        if (corp.CeoId == actor && !corp.CeoRolesSuspended) return true;
        var member = await MemberAsync(connection,tx,actor,token);
        if (member is null || member.CorporationId != corp.Id) return false;
        var titles = await TitlesAsync(connection,tx,corp.Id,token);
        var roles = CorporationRoles.Session(corp,member,character.StationId,titles).AtAll;
        return (roles & CorporationRoles.Director) != 0 || (roles & role) == role;
    }
    public async Task RequireSkillPlanManagerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long corporation, long actor, CancellationToken cancellationToken = default) =>
        _ = await RequireRoleAsync(connection, transaction, corporation, actor, CorporationRoles.SkillPlanManager, cancellationToken);

    private async Task<Corporation> RequireRoleAsync(NpgsqlConnection connection,NpgsqlTransaction tx,long corporation,long actor,long role,CancellationToken token)
    {
        var corp = await GetAsync(connection,tx,corporation,true,token) ?? throw new CorporationError("CORPORATION_NOT_FOUND");
        if (!await HasRoleAsync(connection,tx,corp,actor,role,token)) throw new CorporationError("CORPORATION_ACCESS_DENIED");
        return corp;
    }

    public async Task<long> ApplyAsync(long character,long corporation,string text,bool invitation = false,long? inviter = null,CancellationToken token = default) =>
        (await ApplyCoreAsync(character,corporation,text,invitation,inviter,token)).Application.Id;

    public async Task<Application> SubmitApplicationAsync(long character,long corporation,string text,CancellationToken token = default) =>
        (await ApplyCoreAsync(character,corporation,text,false,null,token)).Application;

    public async Task<(long ApplicationId,long InvitationId)> CreateInvitationAsync(long character,long corporation,long inviter,CancellationToken token = default)
    {
        var result = await CreateInvitationWithApplicationAsync(character,corporation,inviter,token);
        return (result.Application.Id,result.InvitationId);
    }

    public async Task<(Application Application,long InvitationId)> CreateInvitationWithApplicationAsync(
        long character,long corporation,long inviter,CancellationToken token = default)
    {
        var result = await ApplyCoreAsync(character,corporation,"",true,inviter,token);
        return (result.Application,result.InvitationId ?? throw new InvalidOperationException("Invitation ID was not allocated."));
    }

    private Task<(Application Application,long? InvitationId)> ApplyCoreAsync(
        long character,long corporation,string text,bool invitation,long? inviter,CancellationToken token) =>
        WriteAsync<(Application Application,long? InvitationId)>(async (connection,tx) =>
        {
            var applicant = await _characters.LockAndGetAsync(connection,tx,character,token) ?? throw new CorporationError("CHARACTER_NOT_FOUND");
            var corp = await GetAsync(connection,tx,corporation,true,token) ?? throw new CorporationError("CORPORATION_NOT_FOUND");
            if (corp.Deleted || corp.IsNpc) throw new CorporationError("CUSTOM_CORPORATION_REQUIRED");
            if (invitation)
            {
                if (inviter is null || !await HasRoleAsync(connection,tx,corp,inviter.Value,CorporationRoles.PersonnelManager,token))
                    throw new CorporationError("CORPORATION_ACCESS_DENIED");
            }
            else if (corp.Settings.TryGetProperty("applicationsEnabled",out var enabled) && enabled.ValueKind == System.Text.Json.JsonValueKind.False)
                throw new CorporationError("APPLICATIONS_DISABLED");
            if (applicant.CorporationId == corporation) throw new CorporationError("ALREADY_A_MEMBER");
            var now = _now();
            var invitationIdSql = invitation ? $"nextval('{_schema}.invitation_ids')" : "NULL";
            var conflictSql = invitation ? "" : """
                ON CONFLICT(corporation_id,character_id) WHERE NOT archived AND status <> 8
                DO UPDATE SET text=$3,updated_ms=$5
                """;
            await using var command = Command(connection,tx,$"""
                INSERT INTO {_schema}.applications(corporation_id,character_id,text,status,created_ms,updated_ms,invitation_id,submitted_by_applicant)
                VALUES($1,$2,$3,$4,$5,$5,{invitationIdSql},$6)
                {conflictSql}
                RETURNING {ApplicationColumns},invitation_id
                """,corporation,character,text,invitation ? 8 : 0,now,!invitation);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Application insert returned no row.");
            var invitationOrdinal = reader.GetOrdinal("invitation_id");
            var application = ReadApplication(reader);
            long? invitationId = reader.IsDBNull(invitationOrdinal) ? null : reader.GetInt64(invitationOrdinal);
            await reader.CloseAsync();
            if (_events is not null && application.Status is 0 or 8)
                await _events.PublishOnceInTransactionAsync(connection, tx, ApplicationTopic,
                    new ApplicationChange(application, inviter ?? character), $"application:{application.Id}:created", token);
            return (application, invitationId);
        },token);

    public async Task<IReadOnlyList<Application>> ApplicationsAsync(long? corporation = null,long? character = null,bool archived = false,CancellationToken token = default)
    {
        await using var command = _source.CreateCommand($"SELECT {ApplicationColumns} FROM {_schema}.applications WHERE ($1::bigint IS NULL OR corporation_id=$1) AND ($2::bigint IS NULL OR character_id=$2) AND archived=$3 ORDER BY id");
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)corporation ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)character ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = archived });
        var result = new List<Application>();
        await using var r = await command.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) result.Add(ReadApplication(r));
        return result;
    }


    public async Task<Application?> ApplicationAsync(long id,long corporation,CancellationToken token = default)
    {
        await using var command = _source.CreateCommand($"SELECT {ApplicationColumns} FROM {_schema}.applications WHERE id=$1 AND corporation_id=$2 AND archived=false");
        command.Parameters.Add(new NpgsqlParameter { Value = id });
        command.Parameters.Add(new NpgsqlParameter { Value = corporation });
        await using var r = await command.ExecuteReaderAsync(token);
        return await r.ReadAsync(token) ? ReadApplication(r) : null;
    }

    public async Task<Application> RespondAsync(long actor,long applicationId,int status,string text,string response,CancellationToken token = default) =>
        (await RespondWithOutcomeAsync(actor, applicationId, status, text, response, token)).Application;

    public sealed record ApplicationOutcome(Application Application,bool Changed,Member? PreviousMember = null,Member? NewMember = null);

    public Task<ApplicationOutcome> RespondWithOutcomeAsync(long actor,long applicationId,int status,string text,string response,CancellationToken token = default) =>
        WriteAsync(async (connection,tx) =>
        {
            long applicantId, corporationId;
            await using (var lookup = Command(connection,tx,$"SELECT character_id, corporation_id FROM {_schema}.applications WHERE id=$1",applicationId))
            await using (var reader = await lookup.ExecuteReaderAsync(token))
            {
                if (!await reader.ReadAsync(token)) throw new CorporationError("APPLICATION_NOT_FOUND");
                applicantId = reader.GetInt64(0);
                corporationId = reader.GetInt64(1);
            }

            // Accepting here archives the pilot's other applications. Take the pilot lock before any application row.
            var applicant = await _characters.LockAndGetAsync(connection,tx,applicantId,token);
            var corp = await GetAsync(connection,tx,corporationId,true,token) ?? throw new CorporationError("CORPORATION_NOT_FOUND");
            Application application;
            await using (var command = Command(connection,tx,$"SELECT {ApplicationColumns} FROM {_schema}.applications WHERE id=$1 FOR UPDATE",applicationId))
            await using (var r = await command.ExecuteReaderAsync(token))
                application = await r.ReadAsync(token) ? ReadApplication(r) : throw new CorporationError("APPLICATION_NOT_FOUND");
            if (application.Archived)
            {
                var authorized = status is 2 or 3 or 7
                    ? actor == application.CharacterId
                    : status == 4 && await HasRoleAsync(connection,tx,corp,actor,CorporationRoles.PersonnelManager,token);
                if (!authorized || status != application.Status || text != application.Text || response != application.Response)
                    throw new CorporationError("CORPORATION_ACCESS_DENIED");
                return new ApplicationOutcome(application,false);
            }
            if (status is 1 or 2 or 3 or 7)
            {
                if (actor != application.CharacterId || (status == 2 && application.Status is not (6 or 8)))
                    throw new CorporationError("CORPORATION_ACCESS_DENIED");
            }
            else if (status is 4 or 5 or 6)
            {
                var canRespond = application.Status is 0 or 1 or 5 || (status == 4 && application.Status is 6 or 8);
                if (!canRespond || !await HasRoleAsync(connection,tx,corp,actor,CorporationRoles.PersonnelManager,token))
                    throw new CorporationError("CORPORATION_ACCESS_DENIED");
            }
            else throw new CorporationError("CORPORATION_ACCESS_DENIED");
            var now = _now();
            Member? previousMember = null;
            Member? newMember = null;
            if (status == 2)
            {
                await using (var count = Command(connection,tx,$"SELECT count(*) FROM {_schema}.members WHERE corporation_id=$1 AND character_id<>$2",corp.Id,corp.CeoId))
                    if ((long)(await count.ExecuteScalarAsync(token))! >= corp.MemberLimit) throw new CorporationError("CORPORATION_FULL");
                var character = applicant ?? throw new CorporationError("CHARACTER_NOT_FOUND");
                await CanLeaveAsync(connection,tx,character,token);
                previousMember = await MemberAsync(connection,tx,character.Id,token);
                await MoveAsync(connection,tx,character,corp.Id,corp.AllianceId,now,false,token);
                newMember = await MemberAsync(connection,tx,character.Id,token);
                await using var others = Command(connection,tx,$"UPDATE {_schema}.applications SET status=7,archived=true,updated_ms=$2 WHERE character_id=$1 AND id<>$3 AND NOT archived",character.Id,now,applicationId);
                await others.ExecuteNonQueryAsync(token);
            }
            var terminal = status is 2 or 3 or 4 or 7;
            await using (var update = Command(connection,tx,$"UPDATE {_schema}.applications SET text=$2,status=$3,response=$4,updated_ms=$5,archived=$6 WHERE id=$1",applicationId,text,status,response,now,terminal))
                await update.ExecuteNonQueryAsync(token);
            var updated = application with { Text = text, Status = status, Response = response, UpdatedMs = now, Archived = terminal };
            if (_events is not null && status is 2 or 3 or 4 or 6 or 7)
                await _events.PublishAsync(connection, tx, ApplicationTopic, new ApplicationChange(updated, actor),
                    $"application:{applicationId}", token);
            return new ApplicationOutcome(updated, true, previousMember, newMember);
        },token);

    private async Task CanLeaveAsync(NpgsqlConnection connection,NpgsqlTransaction tx,Character character,CancellationToken token)
    {
        var member = await MemberAsync(connection,tx,character.Id,token);
        var old = await GetAsync(connection,tx,character.CorporationId,true,token);
        if (old is not null && !old.IsNpc && (member is null || member.CorporationId != old.Id))
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        if (member is not null && (member.Masks != new RoleMasks() || member.TitleMask != 0) && old?.CeoId != character.Id)
            throw new CorporationError("CORPORATION_ROLES_MUST_BE_DROPPED");
        if (old is not null && !old.IsNpc && old.CeoId == character.Id)
            throw new CorporationError("CEO_MUST_RESIGN");
    }

    public Task LeaveAsync(long characterId,long npcCorporation,CancellationToken token = default) =>
        WriteAsync(async (connection,tx) =>
        {
            var character = await _characters.LockAndGetAsync(connection,tx,characterId,token) ?? throw new CorporationError("CHARACTER_NOT_FOUND");
            var target = await GetAsync(connection,tx,npcCorporation,true,token);
            if (target is null || !target.IsNpc || target.Deleted) throw new CorporationError("NPC_CORPORATION_REQUIRED");
            if (character.CorporationId == target.Id) return 0;
            var now = _now();
            await CanLeaveAsync(connection,tx,character,token);
            await MoveAsync(connection,tx,character,target.Id,null,now,false,token);
            return 0;
        },token);

    public Task KickAsync(long actor,long target,long npcCorporation,CancellationToken token = default) =>
        RequestMemberKickAsync(actor, target, npcCorporation, static () => false, token);

    public Task ResignAsync(long actor,long successor,CancellationToken token = default) =>
        WriteAsync(async (connection,tx) =>
        {
            var character = await _characters.LockAndGetAsync(connection,tx,actor,token) ?? throw new CorporationError("CHARACTER_NOT_FOUND");
            var corp = await RequireRoleAsync(connection,tx,character.CorporationId,actor,CorporationRoles.Director,token);
            var nextCharacter = await _characters.LockAndGetAsync(connection,tx,successor,token);
            var next = await MemberAsync(connection,tx,successor,token);
            if (corp.CeoId != actor || successor == actor || nextCharacter?.CorporationId != corp.Id || next?.CorporationId != corp.Id)
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            await using var update = Command(connection,tx,$"""
                WITH leadership AS (UPDATE {_schema}.corporations SET ceo_id=$2 WHERE id=$1 AND ceo_id=$3 RETURNING id)
                UPDATE {_schema}.members
                SET roles=CASE WHEN character_id=$2 THEN roles | $4 ELSE roles & ~$4 END
                WHERE corporation_id IN(SELECT id FROM leadership) AND character_id IN($2,$3)
                """,corp.Id,successor,actor,CorporationRoles.Director);
            var affected = await update.ExecuteNonQueryAsync(token);
            if (affected != 2) throw new CorporationError("CORPORATION_ACCESS_DENIED");
            await RecordCeoTransitionAsync(connection,tx,corp.Id,actor,successor,_now(),token);
            if (_events is not null)
                await _events.PublishAsync(connection, tx, CeoChangedTopic, new CeoChange(corp.Id, actor), $"corp:{corp.Id}", token);
            return 0;
        },token);

    private async Task RecordCeoTransitionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long corporation, long formerCeo, long newCeo, long changedMs, CancellationToken token)
    {
        await using var command = Command(connection,transaction,$"""
            INSERT INTO {_schema}.ceo_transitions(corporation_id,former_ceo_id,new_ceo_id,changed_ms)
            VALUES ($1,$2,$3,$4)
            """,corporation,formerCeo,newCeo,changedMs);
        await command.ExecuteNonQueryAsync(token);
    }
}
