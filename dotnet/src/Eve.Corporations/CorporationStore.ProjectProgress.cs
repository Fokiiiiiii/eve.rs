using System.Data;
using Eve.Scheduler;
using Eve.Wallet;
using Npgsql;

namespace Eve.Corporations;

public sealed partial class CorporationStore
{
    private async Task<CorporationProject?> LockProjectAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        await using var command = Command(c, tx, $"SELECT {ProjectColumns} FROM {_schema}.projects p WHERE id=$1 FOR UPDATE", id);
        return (await ProjectsAsync(command, ct)).SingleOrDefault();
    }

    public void RegisterProjectExpiry(DurableScheduler scheduler) =>
        scheduler.Register(ProjectExpiry, async (job, ct) =>
        {
            var project = await LockProjectAsync(job.Connection, job.Transaction, job.Payload<Guid>(), ct);
            if (project is not { State: ProjectState.Active, Draft.DueMs: { } due } || due > job.NowMs) return;
            var refund = await EndProjectAsync(job.Connection, job.Transaction, project, ProjectState.Expired, 0, due, ct);
            job.AfterCommit(_ =>
            {
                _wallets.AnnounceSettlements(refund);
                return Task.CompletedTask;
            });
        });

    // The locked project owns the outstanding reservation. Every earned unit remains payable after closure.
    private async Task<WalletSettlement?> EndProjectAsync(NpgsqlConnection c, NpgsqlTransaction tx, CorporationProject project,
        ProjectState state, long actor, long at, CancellationToken ct)
    {
        WalletSettlement? refund = null;
        var amount = (project.Draft.Target - project.Progress) * project.Draft.UnitIsk;
        if (project.State == ProjectState.Active && amount > 0)
            refund = await _wallets.AdjustAsync(c, tx, new(project.CorporationId, project.AccountKey), amount, project.CreatorId,
                ProjectPayouts, "Project refund", _now(), $"project:{project.Id}:refund", "project refund", ct);
        await using var update = Command(c, tx, $"UPDATE {_schema}.projects SET state=$2,finished_ms=$3 WHERE id=$1", project.Id, (int)state, at);
        await update.ExecuteNonQueryAsync(ct);
        await ChangedAsync(c, tx, new(project with { State = state, FinishedMs = at }, actor), ct);
        return refund;
    }

    public async Task EditProjectAsync(long actor, Guid id, ProjectEdit edit, long expected, long next, CancellationToken ct, bool freelance = false)
    {
        var refund = await WriteAsync<WalletSettlement?>(async (c, tx) =>
        {
            var (owner, _) = await ProjectManagerAsync(c, tx, actor, ct);
            var project = await LockProjectAsync(c, tx, id, ct);
            if (project is null || project.CorporationId != owner || (project.Draft.Freelance is not null) != freelance ||
                freelance && edit != ProjectEdit.Close || project.State == ProjectState.Deleted) throw MissingProject();
            var now = _now();
            if (edit == ProjectEdit.Delete)
            {
                if (project.Progress != 0) throw new ProjectError(403, "GOAL_HAS_PROGRESS_OR_REWARDS");
                return await EndProjectAsync(c, tx, project, ProjectState.Deleted, actor, now, ct);
            }
            if (project.State != ProjectState.Active || project.Draft.DueMs <= now) throw new ProjectError(409, "GOAL_NOT_ACTIVE");
            if (edit == ProjectEdit.Close) return await EndProjectAsync(c, tx, project, ProjectState.Closed, actor, now, ct);
            if (!project.Draft.Manual) throw new ProjectError(403, "GOAL_NOT_MANUAL");
            if (expected != project.Progress || next <= expected || next > project.Draft.Target)
                throw new ProjectError(409, "invalid current or new progress");
            await CreditAsync(c, tx, project, actor, next - expected, now, null, ct);
            return null;
        }, ct, IsolationLevel.ReadCommitted);
        _wallets.AnnounceSettlements(refund);
    }

    public async Task<IReadOnlyList<(long Character, byte[] Configuration)>> ActiveProjectMethodsAsync(long[] characters)
    {
        await using var command = _source.CreateCommand($"""
            SELECT m.character_id,p.configuration FROM {_schema}.members m
            JOIN {_schema}.projects p ON p.corporation_id=m.corporation_id
            WHERE m.character_id=ANY($1) AND p.freelance IS NULL AND p.state=1 AND NOT p.manual AND (p.due_ms IS NULL OR p.due_ms>$2)
            UNION ALL
            SELECT a.character_id,p.configuration FROM {_schema}.project_participants a JOIN {_schema}.projects p ON p.id=a.project_id
            WHERE a.character_id=ANY($1) AND a.state=1 AND p.state=1 AND p.due_ms>$2
            """);
        command.Parameters.AddWithValue(characters);
        command.Parameters.AddWithValue(_now());
        var methods = new List<(long, byte[])>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) methods.Add((reader.GetInt64(0), reader.GetFieldValue<byte[]>(1)));
        return methods;
    }

    public async Task ContributeAsync(NpgsqlConnection c, NpgsqlTransaction tx, long actor, long occurredMs,
        Func<ProjectDraft, long> amountFor, string? signature, CancellationToken ct)
    {
        await using var command = Command(c, tx, $"""
            SELECT {ProjectColumns} FROM {_schema}.projects p
            WHERE ((p.freelance IS NULL AND p.corporation_id IN
                        (SELECT corporation_id FROM {_schema}.members WHERE character_id=$1 AND started_ms<=$2))
                OR p.id IN (SELECT project_id FROM {_schema}.project_participants WHERE character_id=$1 AND state=1 AND changed_ms<=$2))
              AND p.created_ms<=$2 AND p.state=1 AND NOT p.manual
              AND (p.due_ms IS NULL OR p.due_ms>$2)
            ORDER BY p.id FOR UPDATE OF p
            """, actor, occurredMs);
        foreach (var project in await ProjectsAsync(command, ct))
        {
            var amount = amountFor(project.Draft);
            if (amount > 0 && project.Draft.Freelance is not null &&
                !await CommittedAsync(c, tx, project.Id, actor, occurredMs, ct)) continue;
            if (amount > 0) await CreditAsync(c, tx, project, actor, amount, occurredMs, signature, ct);
        }
    }

    // A physical delivery is split oldest first. The inventory caller rolls back the whole move if any units remain.
    public async Task<long> DeliverProjectItemsAsync(NpgsqlConnection c, NpgsqlTransaction tx, long actor, long corporation,
        long quantity, Func<ProjectDraft, long> amountFor, CancellationToken ct)
    {
        var now = _now();
        await using var command = Command(c, tx, $"""
            SELECT {ProjectColumns} FROM {_schema}.projects p JOIN {_schema}.members m ON m.corporation_id=p.corporation_id
            WHERE p.freelance IS NULL AND p.corporation_id=$1 AND m.character_id=$2 AND p.state=1 AND NOT p.manual
              AND (p.due_ms IS NULL OR p.due_ms>$3)
            ORDER BY p.id FOR UPDATE OF p FOR SHARE OF m
            """, corporation, actor, now);
        var projects = await ProjectsAsync(command, ct);
        now = _now();
        var remaining = quantity;
        foreach (var project in projects.OrderBy(p => p.CreatedMs))
        {
            if (remaining == 0) break;
            if (!(project.Draft.DueMs <= now) && amountFor(project.Draft) > 0)
                remaining -= await CreditAsync(c, tx, project, actor, remaining, now, null, ct);
        }
        return quantity - remaining;
    }

    private async Task<long> CreditAsync(NpgsqlConnection c, NpgsqlTransaction tx, CorporationProject project, long actor,
        long amount, long at, string? signature, CancellationToken ct)
    {
        await using var read = Command(c, tx, $"SELECT progress FROM {_schema}.project_contributors WHERE project_id=$1 AND character_id=$2", project.Id, actor);
        var personal = (long?)await read.ExecuteScalarAsync(ct) ?? 0;
        var delta = project.Draft.Credit(project.Progress, personal, amount);
        if (project.Draft.Manual && delta != amount) throw new ProjectError(400, "participation limit exceeded");
        if (delta == 0) return 0;
        if (signature is not null)
        {
            await using var seen = Command(c, tx, $"INSERT INTO {_schema}.project_signatures VALUES ($1,$2,$3) ON CONFLICT DO NOTHING", project.Id, actor, signature);
            if (await seen.ExecuteNonQueryAsync(ct) == 0) return 0;
        }
        await using var upsert = Command(c, tx, $"""
            INSERT INTO {_schema}.project_contributors AS c(project_id,character_id,progress,contributed_ms)
            VALUES ($1,$2,$3,$4) ON CONFLICT (project_id,character_id)
            DO UPDATE SET progress=c.progress+EXCLUDED.progress,contributed_ms=greatest(c.contributed_ms,EXCLUDED.contributed_ms)
            """, project.Id, actor, delta, at);
        await upsert.ExecuteNonQueryAsync(ct);
        var progress = project.Progress + delta;
        var completed = progress == project.Draft.Target;
        var updated = project with { Progress = progress, State = completed ? ProjectState.Completed : ProjectState.Active, FinishedMs = completed ? at : null };
        await using var update = Command(c, tx, $"UPDATE {_schema}.projects SET progress=$2,state=$3,finished_ms=$4 WHERE id=$1",
            project.Id, progress, (int)updated.State, updated.FinishedMs);
        await update.ExecuteNonQueryAsync(ct);
        await ChangedAsync(c, tx, new(updated, actor, delta, Personal: personal + delta), ct);
        return delta;
    }

    public async Task RedeemProjectsAsync(long actor, Guid? id, CancellationToken ct, Guid? request = null, bool freelance = false)
    {
        var settlements = await WriteAsync(async (c, tx) =>
        {
            var paid = new List<WalletSettlement>();
            if (request is { } key)
            {
                await using var receipt = Command(c, tx, $"""
                    INSERT INTO {_schema}.project_redemptions VALUES ($1,$2,$3) ON CONFLICT DO NOTHING
                    """, actor, key, id);
                if (await receipt.ExecuteNonQueryAsync(ct) == 0)
                {
                    await using var prior = Command(c, tx, $"""
                        SELECT project_id IS NOT DISTINCT FROM $3::uuid FROM {_schema}.project_redemptions
                        WHERE character_id=$1 AND request_id=$2
                        """, actor, key, id);
                    if (await prior.ExecuteScalarAsync(ct) is not true) throw new ProjectError(409, "conflicting redemption request");
                    return paid;
                }
            }
            await using var select = Command(c, tx, $"""
                SELECT {ProjectColumns} FROM {_schema}.projects p
                JOIN {_schema}.project_contributors c ON c.project_id=p.id AND c.character_id=$1
                WHERE ($2::uuid IS NULL AND c.progress>c.redeemed AND p.unit_isk>0 OR p.id=$2) AND p.state<>5 AND (p.freelance IS NOT NULL)=$3
                ORDER BY p.id FOR UPDATE OF p
                """, actor, id, freelance);
            var projects = await ProjectsAsync(select, ct);
            if (id.HasValue && projects.Count == 0) throw MissingProject();
            foreach (var project in projects)
            {
                if (project.Draft.UnitIsk == 0) continue;
                // Re-read after waiting for the project lock. The previous claimant may have advanced the watermark.
                await using var claim = Command(c, tx, $"""
                    SELECT progress,redeemed FROM {_schema}.project_contributors WHERE project_id=$1 AND character_id=$2 FOR UPDATE
                    """, project.Id, actor);
                long progress, units;
                await using (var reader = await claim.ExecuteReaderAsync(ct))
                {
                    if (!await reader.ReadAsync(ct)) throw MissingProject();
                    progress = reader.GetInt64(0);
                    units = progress - reader.GetInt64(1);
                }
                if (units == 0) continue;
                paid.Add(await _wallets.AdjustAsync(c, tx, new(actor), units * project.Draft.UnitIsk, project.CorporationId,
                    ProjectPayouts, "Project payout", _now(), $"project:{project.Id}:claim:{actor}:{progress}", "project payout", ct));
                await using var update = Command(c, tx, $"UPDATE {_schema}.project_contributors SET redeemed=progress WHERE project_id=$1 AND character_id=$2",
                    project.Id, actor);
                await update.ExecuteNonQueryAsync(ct);
                await ChangedAsync(c, tx, new(project, actor, Redeemed: units), ct);
            }
            return paid;
        }, ct, IsolationLevel.ReadCommitted);
        _wallets.AnnounceSettlements([.. settlements]);
    }
}
