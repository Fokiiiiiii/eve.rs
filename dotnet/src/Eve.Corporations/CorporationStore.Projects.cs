using System.Data;
using System.Text.Json;
using Eve.Scheduler;
using Eve.Wallet;
using Npgsql;

namespace Eve.Corporations;

public enum ProjectState { Active = 1, Closed, Completed, Expired, Deleted }
public enum ProjectEdit { SetProgress, Close, Delete }

public sealed class ProjectError(uint status, string message) : Exception(message)
{
    public uint Status { get; } = status;
    public FreelanceTerms? Restriction { get; init; }
    public const string Reserve = "unable to reserve backing asset for the rewards specified";
}

public sealed record ProjectDraft(string Name, string Description, long Target, int Career, byte[] Configuration,
    decimal UnitIsk, long? DueMs, long? MemberLimit, long? ContributionLimit = null, double? Multiplier = null, bool Manual = false, FreelanceTerms? Freelance = null)
{
    public long Credit(long progress, long personal, long amount) =>
        Math.Max(0, Math.Min(Math.Min(Target - progress, (MemberLimit ?? Target) - personal), Math.Min(amount, ContributionLimit ?? Target)));
}

public sealed record CorporationProject(Guid Id, long CorporationId, long CreatorId, long CreatedMs, ProjectDraft Draft,
    long Progress, ProjectState State, long? FinishedMs, int AccountKey);

public sealed record ProjectContributor(Guid ProjectId, long CharacterId, long Progress, long Redeemed, bool Paid, long AtMs)
{
    public long Unclaimed => Paid ? Progress - Redeemed : 0;
}

public sealed record ProjectChange(CorporationProject Project, long Actor, long Delta = 0, long Redeemed = 0, int Participation = 0, long Personal = 0,
    long Committed = 0, long Participants = 0, long Contributors = 0)
{
    public const string Topic = "corporation.project.changed";
}

public sealed partial class CorporationStore
{
    public const int ProjectCapacity = 100;
    private const string ProjectExpiry = "corporation.project.expire";
    private const int ProjectPayouts = 170;
    private const string ProjectColumns = """
        p.id,p.corporation_id,p.creator_id,p.created_ms,p.name,p.description,p.target,p.career,p.configuration,
        p.unit_isk,p.due_ms,p.member_limit,p.contribution_limit,p.multiplier,p.progress,p.state,p.finished_ms,p.account_key,p.manual,p.freelance
        """;

    private static CorporationProject ReadProject(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
            new(r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetInt32(7), r.GetFieldValue<byte[]>(8), r.GetDecimal(9),
                r.IsDBNull(10) ? null : r.GetInt64(10), r.IsDBNull(11) ? null : r.GetInt64(11),
                r.IsDBNull(12) ? null : r.GetInt64(12), r.IsDBNull(13) ? null : r.GetDouble(13), r.GetBoolean(18),
                r.IsDBNull(19) ? null : JsonSerializer.Deserialize<FreelanceTerms>(r.GetString(19))),
            r.GetInt64(14), (ProjectState)r.GetInt32(15), r.IsDBNull(16) ? null : r.GetInt64(16), r.GetInt32(17));

    private static async Task<List<CorporationProject>> ProjectsAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<CorporationProject>();
        while (await reader.ReadAsync(ct)) result.Add(ReadProject(reader));
        return result;
    }

    private static ProjectError MissingProject() => new(404, "GOAL_NOT_FOUND");

    public async Task<IReadOnlyList<CorporationProject>> ListProjectsAsync(long actor, bool rewards, CancellationToken ct, bool? active = null)
    {
        var filter = rewards
            ? $"p.unit_isk>0 AND EXISTS (SELECT FROM {_schema}.project_contributors c WHERE c.project_id=p.id AND c.character_id=$1 AND c.progress>c.redeemed)"
            : $"p.corporation_id=(SELECT corporation_id FROM {_schema}.members WHERE character_id=$1)";
        if (active.HasValue) filter += active.Value ? " AND p.state=1" : " AND p.state IN (2,3,4)";
        await using var command = _source.CreateCommand($"""
            SELECT {ProjectColumns} FROM {_schema}.projects p WHERE p.freelance IS NULL AND p.state<>5 AND {filter}
            ORDER BY COALESCE(p.finished_ms,p.created_ms) DESC,p.id
            """);
        command.Parameters.AddWithValue(actor);
        return await ProjectsAsync(command, ct);
    }

    public async Task<CorporationProject> ProjectAsync(long actor, Guid id, CancellationToken ct)
    {
        await using var command = _source.CreateCommand($"""
            SELECT {ProjectColumns} FROM {_schema}.projects p WHERE p.id=$1 AND p.freelance IS NULL AND p.state<>5 AND
            (EXISTS (SELECT FROM {_schema}.members WHERE corporation_id=p.corporation_id AND character_id=$2)
             OR EXISTS (SELECT FROM {_schema}.project_contributors WHERE project_id=p.id AND character_id=$2))
            """);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(actor);
        return (await ProjectsAsync(command, ct)).SingleOrDefault() ?? throw MissingProject();
    }

    public async Task<IReadOnlyList<ProjectContributor>> ProjectContributorsAsync(long actor, Guid? id, bool mine, CancellationToken ct)
    {
        var scope = mine ? "c.character_id=$1" :
            $"EXISTS (SELECT FROM {_schema}.members WHERE corporation_id=p.corporation_id AND character_id=$1)";
        await using var command = _source.CreateCommand($"""
            SELECT c.project_id,c.character_id,c.progress,c.redeemed,p.unit_isk>0,c.contributed_ms
            FROM {_schema}.project_contributors c JOIN {_schema}.projects p ON p.id=c.project_id
            WHERE {scope} AND p.freelance IS NULL AND p.state<>5 AND ($2::uuid IS NULL OR p.id=$2)
            ORDER BY c.progress DESC,c.character_id,c.project_id
            """);
        command.Parameters.AddWithValue(actor);
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)id ?? DBNull.Value });
        var result = new List<ProjectContributor>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetBoolean(4), reader.GetInt64(5)));
        return result;
    }

    private async Task<(long Owner, SessionRoles Roles)> ProjectManagerAsync(NpgsqlConnection c, NpgsqlTransaction tx, long actor, CancellationToken ct)
    {
        var character = await _characters.LockAndGetAsync(c, tx, actor, ct);
        if (character is not null && await GetAsync(c, tx, character.CorporationId, true, ct) is { IsNpc: false, Deleted: false } owner &&
            await MemberAsync(c, tx, actor, ct) is { } member && member.CorporationId == owner.Id)
        {
            var roles = CorporationRoles.Session(owner, member, null, await TitlesAsync(c, tx, owner.Id, ct));
            if (CorporationRoles.CanManageProjects(roles.AtAll)) return (owner.Id, roles);
        }
        throw new ProjectError(403, "CANNOT_MANAGE_GOALS");
    }

    private async Task ChangedAsync(NpgsqlConnection c, NpgsqlTransaction tx, ProjectChange change, CancellationToken ct)
    {
        if (_events is null) return;
        if (change.Project.Draft.Freelance is not null && change.Redeemed == 0)
        {
            await using var stats = Command(c, tx, $"""
                SELECT count(*) FILTER (WHERE state=1),count(*),
                    (SELECT count(*) FROM {_schema}.project_contributors WHERE project_id=$1)
                FROM {_schema}.project_participants WHERE project_id=$1
                """, change.Project.Id);
            await using var reader = await stats.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            change = change with { Committed = reader.GetInt64(0), Participants = reader.GetInt64(1), Contributors = reader.GetInt64(2) };
        }
        await _events.PublishAsync(c, tx, ProjectChange.Topic, change, cancellationToken: ct);
    }

    public async Task<CorporationProject> CreateProjectAsync(long actor, Guid request, ProjectDraft draft, DurableScheduler scheduler, CancellationToken ct)
    {
        var result = await WriteAsync(async (c, tx) =>
        {
            var (owner, roles) = await ProjectManagerAsync(c, tx, actor, ct);
            await using var replay = Command(c, tx, $"""
                SELECT {ProjectColumns} FROM {_schema}.projects p WHERE corporation_id=$1 AND creator_id=$2 AND request_id=$3
                """, owner, actor, request);
            if ((await ProjectsAsync(replay, ct)).SingleOrDefault() is { } existing)
            {
                if (existing.Draft != (draft with { Configuration = existing.Draft.Configuration, Freelance = existing.Draft.Freelance }) ||
                    JsonSerializer.Serialize(existing.Draft.Freelance) != JsonSerializer.Serialize(draft.Freelance) ||
                    !existing.Draft.Configuration.SequenceEqual(draft.Configuration)) throw new ProjectError(409, "conflicting project request");
                return (Project: existing, Settlement: (WalletSettlement?)null);
            }
            var now = _now();
            if (draft.Target <= 0 || draft.Name.Length is < 5 or > 60 || draft.Description.Length > 1000 ||
                draft.Name != draft.Name.Trim() || draft.Name.Contains("  ", StringComparison.Ordinal) || draft.Name.Any(char.IsControl) ||
                draft.Career is < 0 or > 4 || draft.MemberLimit is <= 0 || draft.MemberLimit > draft.Target ||
                draft.ContributionLimit is <= 0 || draft.ContributionLimit > draft.Target || request == Guid.Empty)
                throw new ProjectError(400, "invalid project");
            if (draft.DueMs is { } due && (due < now + 900000 ||
                due >= new DateTimeOffset(DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime.Date.AddYears(1).AddDays(1)).ToUnixTimeMilliseconds()))
                throw new ProjectError(400, "invalid expiration time");
            await using var count = Command(c, tx, $"SELECT count(*) FROM {_schema}.projects WHERE corporation_id=$1 AND state=1 AND (freelance IS NOT NULL)=$3 AND (due_ms IS NULL OR due_ms>$2)", owner, now, draft.Freelance is not null);
            if ((long)(await count.ExecuteScalarAsync(ct))! >= ProjectCapacity)
                throw new ProjectError(400, "at capacity of active goals");
            if (draft.Freelance?.AccessList is { } group && (ProjectAccessAsync is not { } access ||
                await _characters.LockAndGetAsync(c, tx, actor, ct) is not { } pilot || !await access(c, tx, pilot, group, true, ct)))
                throw new ProjectError(403, "cannot manage ACL");
            var fee = draft.Freelance is { } terms ? await CheckFreelanceAsync(c, tx, owner, draft, terms, now, ct) : 0;
            var project = new CorporationProject(Guid.NewGuid(), owner, actor, now, draft, 0, ProjectState.Active, null, roles.AccountKey);
            WalletSettlement? funding = null;
            if (draft.UnitIsk != 0 || fee > 0)
            {
                if (!CorporationRoles.CanTakeWalletDivision(roles, roles.AccountKey)) throw new ProjectError(403, ProjectError.Reserve);
                if (draft.UnitIsk < 0 || decimal.Round(draft.UnitIsk, 2) != draft.UnitIsk || draft.UnitIsk > WalletLimits.MaximumIsk / draft.Target)
                    throw new ProjectError(400, ProjectError.Reserve);
                try
                {
                    funding = await _wallets.AdjustAsync(c, tx, new(owner, roles.AccountKey), -draft.UnitIsk * draft.Target - fee, actor,
                        ProjectPayouts, "Project reservation", now, $"project:{project.Id}:reserve", "project reserve", ct);
                }
                catch (InsufficientFundsException) { throw new ProjectError(400, ProjectError.Reserve); }
            }
            await using var insert = Command(c, tx, $"""
                INSERT INTO {_schema}.projects
                    (id,corporation_id,creator_id,request_id,created_ms,due_ms,name,description,career,configuration,target,
                     member_limit,contribution_limit,multiplier,account_key,unit_isk,manual,freelance)
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18::jsonb)
                """, project.Id, owner, actor, request, now, draft.DueMs, draft.Name, draft.Description, draft.Career, draft.Configuration,
                draft.Target, draft.MemberLimit, draft.ContributionLimit, draft.Multiplier, roles.AccountKey, draft.UnitIsk, draft.Manual,
                draft.Freelance is null ? null : JsonSerializer.Serialize(draft.Freelance));
            await insert.ExecuteNonQueryAsync(ct);
            if (draft.Freelance is { Systems.Length: > 0 } listing)
            {
                await using var broadcast = Command(c, tx, $"INSERT INTO {_schema}.project_broadcasts SELECT $1,unnest($2::bigint[])", project.Id, listing.Systems);
                await broadcast.ExecuteNonQueryAsync(ct);
            }
            if (draft.DueMs is { } at)
                await scheduler.ScheduleAsync(c, tx, new JobSpec(ProjectExpiry, at) { Key = project.Id.ToString(), Payload = project.Id }, ct);
            await ChangedAsync(c, tx, new(project, actor), ct);
            return (Project: project, Settlement: funding);
        }, ct, IsolationLevel.ReadCommitted);
        _wallets.AnnounceSettlements(result.Settlement);
        return result.Project;
    }
}
