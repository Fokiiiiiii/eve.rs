using System.Data;
using System.Text;
using System.Text.Json;
using Eve.Characters;
using Eve.Data;
using Eve.Skills;
using Eve.Wallet;
using Npgsql;

namespace Eve.Corporations;

public sealed partial class CorporationStore
{
    public sealed record MedalGraphic(long Part, string Graphic, long Color);
    public sealed record Medal(long Id, long CorporationId, long CreatorId, string Title, string Description,
        long CreatedMs, long Status, bool IsDeleted, IReadOnlyList<MedalGraphic> Graphics, long RecipientCount);
    public sealed record MedalAward(long MedalId, long CharacterId, long IssuerId, string Reason, long CreatedMs, long Status);
    public sealed record ReceivedMedal(Medal Medal, MedalAward Award);

    public long ClockMs => _now();

    private const decimal MedalCreationFee = 5_000_000m;
    private const decimal MedalAwardFee = 5_000_000m;
    private const int MedalFeeBankOwner = 2;

    public sealed class MedalFeeError(string message, decimal cost, decimal? balance = null) : Exception(message)
    {
        public decimal Cost { get; } = cost;
        public decimal? Balance { get; } = balance;
    }

    public async Task<(long Id, bool Created)> CreateMedalAsync(long corporationId, long creatorId, string title,
        string description, IReadOnlyList<MedalGraphic> graphics, bool confirmed, CancellationToken token = default)
    {
        var data = JsonSerializer.Serialize(new
        {
            status = 3,
            graphics = graphics.Select(g => new { part = g.Part, graphic = g.Graphic, color = g.Color })
        });
        WalletSettlement? settlement = null;
        var result = await WriteAsync(async (connection, tx) =>
        {
            settlement = null;
            // Check for a replay after taking the corporation lock so a racing creation is visible.
            await using (var owner = Command(connection, tx,
                $"SELECT id FROM {_schema}.corporations WHERE id=$1 AND NOT deleted AND NOT is_npc FOR NO KEY UPDATE",
                corporationId))
                if (await owner.ExecuteScalarAsync(token) is null)
                    throw new CorporationError("CORPORATION_ACCESS_DENIED");

            await using (var existing = Command(connection, tx, $"""
                SELECT id FROM {_schema}.medals
                WHERE corporation_id=$1 AND creator_id=$2 AND title=$3 AND description=$4 AND data=$5::jsonb
                ORDER BY id LIMIT 1
                """, corporationId, creatorId, title, description, data))
                if (await existing.ExecuteScalarAsync(token) is long existingId)
                    return (Id: existingId, Created: false);

            if (!confirmed)
                throw new MedalFeeError("ConfirmCreatingMedal", MedalCreationFee);

            var now = _now();
            await using var command = Command(connection, tx,
                $"INSERT INTO {_schema}.medals(corporation_id,creator_id,title,description,data,created_ms) VALUES($1,$2,$3,$4,$5::jsonb,$6) RETURNING id",
                corporationId, creatorId, title, description, data, now);
            var id = (long)(await command.ExecuteScalarAsync(token))!;
            settlement = await ChargeMedalFeeAsync(connection, tx, corporationId, id, MedalCreationFee, 87,
                "Medal creation fee", $"medal-create:{id}", now, token);
            return (Id: id, Created: true);
        }, token, IsolationLevel.ReadCommitted);
        _wallets.AnnounceSettlements(settlement);
        return result;
    }

    public async Task<bool> SetMedalStatusesAsync(long characterId, IReadOnlyList<(long MedalId, long Status)> statuses,
        CancellationToken token = default)
    {
        if (characterId <= 0 || statuses.Any(status => status.MedalId <= 0 || status.Status is < 1 or > 3))
            throw new CorporationError("CORPORATION_ACCESS_DENIED");
        if (statuses.Count == 0) return false;
        var changes = new Dictionary<long, long>();
        foreach (var (medalId, status) in statuses)
            if (changes.GetValueOrDefault(medalId) != 1)
                changes[medalId] = status;
        var ids = changes.Keys.ToArray();
        var values = ids.Select(id => (int)changes[id]).ToArray();
        return await WriteAsync(async (connection, tx) =>
        {
            // Deleted awards still establish ownership for retries, but their status is final.
            await using var command = Command(connection, tx, $"""
                WITH requested AS (SELECT * FROM unnest($2::bigint[], $3::integer[]) AS r(medal_id, status)),
                updated AS (
                    UPDATE {_schema}.medal_awards a SET status = r.status FROM requested r
                    WHERE a.character_id = $1 AND a.medal_id = r.medal_id AND a.status <> 1 AND a.status <> r.status
                    RETURNING a.medal_id
                )
                SELECT EXISTS(SELECT 1 FROM requested r WHERE NOT EXISTS (
                    SELECT 1 FROM {_schema}.medal_awards a WHERE a.character_id = $1 AND a.medal_id = r.medal_id)),
                    EXISTS(SELECT 1 FROM updated)
                """, characterId, ids, values);
            await using var reader = await command.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            if (reader.GetBoolean(0))
                throw new CorporationError("CORPORATION_ACCESS_DENIED");
            return reader.GetBoolean(1);
        }, token);
    }

    public async Task<IReadOnlyList<Medal>> MedalsAsync(long corporationId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null,
            $"SELECT m.id,m.corporation_id,m.creator_id,m.title,m.description,m.created_ms,m.data,COUNT(a.character_id)::bigint " +
            $"FROM {_schema}.medals m LEFT JOIN {_schema}.medal_awards a ON a.medal_id=m.id " +
            "WHERE m.corporation_id=$1 GROUP BY m.id ORDER BY m.id", corporationId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var medals = new List<Medal>();
        while (await reader.ReadAsync(token)) medals.Add(ReadMedal(reader));
        return medals;
    }

    public async Task<bool> HasMedalAwardAsync(long characterId, long medalId, CancellationToken token = default)
    {
        if (characterId <= 0 || medalId <= 0) return false;
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null,
            $"SELECT EXISTS(SELECT 1 FROM {_schema}.medal_awards WHERE character_id=$1 AND medal_id=$2)",
            characterId, medalId);
        return (bool)(await command.ExecuteScalarAsync(token) ?? false);
    }

    public async Task<Medal?> MedalAsync(long medalId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null,
            $"SELECT m.id,m.corporation_id,m.creator_id,m.title,m.description,m.created_ms,m.data,COUNT(a.character_id)::bigint " +
            $"FROM {_schema}.medals m LEFT JOIN {_schema}.medal_awards a ON a.medal_id=m.id " +
            "WHERE m.id=$1 GROUP BY m.id", medalId);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadMedal(reader) : null;
    }

    public async Task<IReadOnlyList<MedalAward>> MedalRecipientsAsync(long corporationId, long medalId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null,
            $"SELECT a.medal_id,a.character_id,a.issuer_id,a.reason,a.created_ms,a.status " +
            $"FROM {_schema}.medal_awards a JOIN {_schema}.medals m ON m.id=a.medal_id " +
            "WHERE m.corporation_id=$1 AND m.id=$2 ORDER BY a.created_ms,a.award_id",
            corporationId, medalId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var recipients = new List<MedalAward>();
        while (await reader.ReadAsync(token))
            recipients.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3),
                reader.GetInt64(4), reader.GetInt64(5)));
        return recipients;
    }

    public async Task<IReadOnlyList<ReceivedMedal>> MedalsReceivedAsync(long characterId, CancellationToken token = default)
    {
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var command = Command(connection, null,
            $"SELECT m.id,m.corporation_id,m.creator_id,m.title,m.description,m.created_ms,m.data,0::bigint," +
            "a.medal_id,a.character_id,a.issuer_id,a.reason,a.created_ms,a.status " +
            $"FROM {_schema}.medal_awards a JOIN {_schema}.medals m ON m.id=a.medal_id " +
            "WHERE a.character_id=$1 ORDER BY m.id,a.created_ms,a.award_id", characterId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var received = new List<ReceivedMedal>();
        while (await reader.ReadAsync(token))
            received.Add(new(ReadMedal(reader), new(reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10),
                reader.GetString(11), reader.GetInt64(12), reader.GetInt64(13))));
        return received;
    }

    public const string MedalAwardedTopic = "corporation.medal.awarded";
    public sealed record MedalAwarded(long CorporationId, long CharacterId, long MedalId, long IssuerId);

    public async Task<IReadOnlyList<long>> AwardMedalAsync(long corporationId, long medalId,
        IReadOnlyList<long> characterIds, long issuerId, string reason, bool confirmed, CancellationToken token = default)
    {
        WalletSettlement? settlement = null;
        var awarded = await WriteAsync(async (connection, tx) =>
        {
            settlement = null;
            // Serialize eligibility checks and issuance for the same medal.
            await using (var medal = Command(connection, tx, $"""
                SELECT id FROM {_schema}.medals WHERE id=$1 AND corporation_id=$2
                    AND COALESCE(data->>'isDeleted','false') <> 'true' FOR NO KEY UPDATE
                """, medalId, corporationId))
                if (await medal.ExecuteScalarAsync(token) is null)
                    throw new CorporationError("CORPORATION_ACCESS_DENIED");

            var recipients = new List<long>();
            await using (var select = Command(connection, tx, $"""
                SELECT m.character_id, EXISTS (
                    SELECT 1 FROM {_schema}.medal_awards a
                    WHERE a.medal_id=$1 AND a.character_id=m.character_id AND a.status<>1
                )
                FROM {_schema}.members m WHERE m.corporation_id=$2 AND m.character_id=ANY($3::bigint[])
                ORDER BY m.character_id FOR SHARE OF m
                """, medalId, corporationId, characterIds.ToArray()))
            await using (var reader = await select.ExecuteReaderAsync(token))
            {
                var members = 0;
                while (await reader.ReadAsync(token))
                {
                    members++;
                    if (!reader.GetBoolean(1))
                        recipients.Add(reader.GetInt64(0));
                }
                if (members != characterIds.Count)
                    throw new CorporationError("CORPORATION_ACCESS_DENIED");
            }

            if (recipients.Count == 0)
                return recipients;
            var cost = MedalAwardFee * recipients.Count;
            if (!confirmed)
                throw new MedalFeeError("ConfirmGivingMedal", cost);

            var now = _now();
            await using var command = Command(connection, tx, $"""
                INSERT INTO {_schema}.medal_awards(medal_id,character_id,issuer_id,reason,created_ms)
                SELECT $1, character_id, $3, $4, $5 FROM unnest($2::bigint[]) AS r(character_id)
                RETURNING award_id
                """, medalId, recipients.ToArray(), issuerId, reason, now);
            long firstAwardId = long.MaxValue;
            await using (var reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                    firstAwardId = Math.Min(firstAwardId, reader.GetInt64(0));

            settlement = await ChargeMedalFeeAsync(connection, tx, corporationId, medalId, cost, 88,
                "Medal award fee", $"medal-award:{firstAwardId}", now, token);
            if (_events is not null)
                foreach (var recipient in recipients)
                    await _events.PublishAsync(connection, tx, MedalAwardedTopic,
                        new MedalAwarded(corporationId, recipient, medalId, issuerId), $"medal:{medalId}", token);
            return recipients;
        }, token, IsolationLevel.ReadCommitted);
        _wallets.AnnounceSettlements(settlement);
        return awarded;
    }

    private async Task<WalletSettlement> ChargeMedalFeeAsync(NpgsqlConnection connection, NpgsqlTransaction tx,
        long corporationId, long medalId, decimal cost, int refType, string reason, string operationKey,
        long now, CancellationToken token)
    {
        try
        {
            return await _wallets.AdjustAsync(connection, tx, new WalletAccount(corporationId, 1000),
                -cost, MedalFeeBankOwner, refType, reason, now, operationKey, "corporation medal", token, referenceId: medalId);
        }
        catch (InsufficientFundsException error)
        {
            throw new MedalFeeError("NotEnoughMoney", cost, error.AvailableBalance ?? 0m);
        }
    }

    private static Medal ReadMedal(NpgsqlDataReader reader)
    {
        var data = ReadMedalData(reader.GetString(6));
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3),
            reader.GetString(4), reader.GetInt64(5), data.Status, data.IsDeleted, data.Graphics, reader.GetInt64(7));
    }

    private static (long Status, bool IsDeleted, IReadOnlyList<MedalGraphic> Graphics) ReadMedalData(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return (3, false, []);
        var status = root.TryGetProperty("status", out var statusValue) && statusValue.TryGetInt64(out var parsedStatus) ? parsedStatus : 3;
        var isDeleted = root.TryGetProperty("isDeleted", out var deletedValue) && deletedValue.ValueKind == JsonValueKind.True;
        var graphics = new List<MedalGraphic>();
        if (root.TryGetProperty("graphics", out var values) && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Object) continue;
                var part = value.TryGetProperty("part", out var partValue) && partValue.TryGetInt64(out var parsedPart) ? parsedPart : 0;
                var graphic = value.TryGetProperty("graphic", out var graphicValue)
                    ? graphicValue.ValueKind == JsonValueKind.String ? graphicValue.GetString() ?? "" : graphicValue.ToString()
                    : "";
                var color = value.TryGetProperty("color", out var colorValue) && colorValue.TryGetInt64(out var parsedColor) ? parsedColor : 0;
                graphics.Add(new(part, graphic, color));
            }
        }
        return (status, isDeleted, graphics);
    }

private const int CorporationMemberCashGrantRefTypeId = 10;
private const int VoteRunForCeo = 0;
}
