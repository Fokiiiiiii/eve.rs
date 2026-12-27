using Eve.Characters;
using Npgsql;

namespace Eve.Corporations;

public sealed partial class CorporationStore
{
    public const string MemberKickedTopic = "corporation.member.kicked";
    public sealed record MemberKicked(long CorporationId, long CharacterId);

    public Task<Member?> RequestMemberKickAsync(long actor, long target, long npcCorporation, Func<bool> mustWait,
        CancellationToken token = default) =>
        WriteAsync<Member?>(async (connection, tx) =>
        {
            var character = await _characters.LockAndGetAsync(connection, tx, target, token)
                ?? throw new CorporationError("CHARACTER_NOT_FOUND");
            var corp = await RequireRoleAsync(connection, tx, character.CorporationId, actor, CorporationRoles.Director, token);
            if (corp.CeoId == target)
                throw new CorporationError("CEO_MUST_RESIGN");
            var npc = await GetAsync(connection, tx, npcCorporation, true, token);
            if (npc is not { IsNpc: true, Deleted: false })
                throw new CorporationError("NPC_CORPORATION_REQUIRED");

            await CanLeaveAsync(connection, tx, character, token);
            var member = await MemberAsync(connection, tx, target, token);
            if (member?.CorporationId != corp.Id)
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            if (member.StasisUntilMs > _now())
                throw new CorporationError("CORPORATION_ROLE_STASIS");

            if (!mustWait())
            {
                await MoveAsync(connection, tx, character, npc.Id, null, _now(), false, token);
                if (_events is not null)
                    await _events.PublishAsync(connection, tx, MemberKickedTopic, new MemberKicked(corp.Id, target), $"corp:{corp.Id}", token);
                return member;
            }

            await using var pending = Command(connection, tx, $"""
                INSERT INTO {_schema}.pending_auto_kicks (character_id, corporation_id, requested_by, npc_corporation_id)
                VALUES ($1, $2, $3, $4) ON CONFLICT (character_id) DO NOTHING
                """, target, corp.Id, actor, npc.Id);
            await pending.ExecuteNonQueryAsync(token);
            return null;
        }, token);

    public async Task<IReadOnlyList<(long CharacterId, long RequestedBy)>> PendingAutoKicksAsync(
        long? corporationId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        var where = corporationId.HasValue ? "WHERE corporation_id = $1" : "";
        await using var command = Command(connection, null, $"""
            SELECT character_id, requested_by FROM {_schema}.pending_auto_kicks {where} ORDER BY character_id
            """, corporationId.HasValue ? [corporationId.Value] : []);
        var pending = new List<(long, long)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            pending.Add((reader.GetInt64(0), reader.GetInt64(1)));
        return pending;
    }

    public Task<Member?> ApplyPendingMemberKickAsync(long target, Func<bool> ready, CancellationToken token = default) =>
        WriteAsync<Member?>(async (connection, tx) =>
        {
            var character = await _characters.LockAndGetAsync(connection, tx, target, token);
            if (character is null || !ready())
                return null;

            long corporationId;
            long npcId;
            await using (var command = Command(connection, tx, $"""
                SELECT corporation_id, npc_corporation_id FROM {_schema}.pending_auto_kicks WHERE character_id = $1 FOR UPDATE
                """, target))
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                if (!await reader.ReadAsync(token))
                    return null;
                corporationId = reader.GetInt64(0);
                npcId = reader.GetInt64(1);
            }

            var member = await MemberAsync(connection, tx, target, token);
            var corp = await GetAsync(connection, tx, corporationId, true, token);
            if (character.CorporationId != corporationId || member?.CorporationId != corporationId ||
                corp is null || corp.Deleted || corp.CeoId == target)
            {
                await ClearPendingMemberKickAsync(connection, tx, target, token);
                return null;
            }

            if (member.Masks != new RoleMasks() || member.TitleMask != 0 || member.StasisUntilMs > _now())
                return null;
            if (await GetAsync(connection, tx, npcId, true, token) is not { IsNpc: true, Deleted: false })
                return null;

            await MoveAsync(connection, tx, character, npcId, null, _now(), false, token);
            if (_events is not null)
                await _events.PublishAsync(connection, tx, MemberKickedTopic, new MemberKicked(corporationId, target), $"corp:{corporationId}", token);
            return member;
        }, token);

    private async Task ClearPendingMemberKickAsync(NpgsqlConnection connection, NpgsqlTransaction tx, long character, CancellationToken token)
    {
        await using var command = Command(connection, tx,
            $"DELETE FROM {_schema}.pending_auto_kicks WHERE character_id = $1", character);
        await command.ExecuteNonQueryAsync(token);
    }
}
