using System.Text.Json;
using Eve.Dogma;
using Eve.Inventory;
using Eve.Planets;
using Eve.Scheduler;
using Eve.Services;
using Eve.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Services.Planets;

public sealed partial class PlanetMgrService
{
    private const int OfficeReady = 0, OfficeReinforced = 1, OfficeExposed = 2;
    private const int PlayerOfficeShield = 210, PlayerOfficeReinforced = 211, PlayerOfficeExposed = 212;
    private const string OfficeCombatDeadlineJob = "planet.customs.combat_deadline";
    private const string OfficeCombatProjectionJob = "planet.customs.combat_projection";
    private const long FileTimeEpoch = 116_444_736_000_000_000L;

    private sealed record OfficeCombat(int Stage, long StartMs, long DueMs, SimStructureCheckpoint? Checkpoint, long DestroyedMs);
    private sealed record OfficeCombatJob(long OfficeId, int SystemId);
    private readonly Dictionary<long, Task> _officeDamage = [];
    private Func<NpgsqlConnection, NpgsqlTransaction, long, CancellationToken, Task<Item?>>? _removeOffice;

    public void EnableCustomsCombat(Func<NpgsqlConnection, NpgsqlTransaction, long, CancellationToken, Task<Item?>> removeOffice)
    {
        if (simulation is null)
            return;
        if (Interlocked.CompareExchange(ref _removeOffice, removeOffice, null) is not null)
            throw new InvalidOperationException("Customs office combat is already registered.");
        simulation.Received += OnOfficeDamage;
    }

    private void OnOfficeDamage(SimMessage message)
    {
        if (message is not SimStructureDamaged hit || Customs.PlanetOf(hit.StructureId) is null)
            return;
        var id = hit.StructureId;
        lock (_officeDamage)
        {
            var previous = _officeDamage.GetValueOrDefault(id, Task.CompletedTask);
            var pending = previous.ContinueWith(_ => PersistOfficeDamageAsync(hit), TaskScheduler.Default).Unwrap();
            _officeDamage[id] = pending;
            _ = pending.ContinueWith(done =>
            {
                lock (_officeDamage)
                    if (_officeDamage.GetValueOrDefault(id) == done)
                        _officeDamage.Remove(id);
                if (done.Exception is { } error)
                    Console.Error.WriteLine($"eve-host: customs office {id} damage could not be saved: {error.GetBaseException().Message}");
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private async Task PersistOfficeDamageAsync(SimStructureDamaged hit)
    {
        var delay = 100;
        while (true)
        {
            try
            {
                await ApplyCustomsDamageAsync(hit);
                return;
            }
            catch (Exception error) when (error is NpgsqlException or TimeoutException)
            {
                Console.Error.WriteLine($"eve-host: retrying customs office {hit.StructureId} damage persistence: {error.Message}");
                await Task.Delay(delay);
                delay = Math.Min(delay * 2, 10_000);
            }
        }
    }

    public async Task ApplyCustomsDamageAsync(SimStructureDamaged hit, CancellationToken token = default)
    {
        if (_scheduler is not { } scheduler || _removeOffice is not { } remove || hit.Checkpoint is not { } checkpoint ||
            Customs.PlanetOf(hit.StructureId) is not { } planet)
            return;
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockOrbitalAssignmentAsync(connection, transaction, planet, token);
        var office = await items.LockAndGetAsync(connection, transaction, hit.StructureId, token);
        if (office is not { TypeId: Customs.OfficeTypeId, Flag: ItemFlags.InSpace } ||
            office.LocationId is <= 0 or > int.MaxValue)
            return;
        var previous = await ReadOfficeCombatAsync(connection, transaction, office.Id, token);
        var at = (checkpoint.At - FileTimeEpoch) / 10_000;
        if (previous.DestroyedMs > 0 || previous.Stage == OfficeReinforced ||
            checkpoint.State != OfficeStatus(previous, office.OwnerId).State ||
            at <= 0 || at < previous.StartMs || previous.Checkpoint?.At > checkpoint.At)
            return;

        var job = new OfficeCombatJob(office.Id, checked((int)office.LocationId));
        var next = previous with { Checkpoint = checkpoint };
        var present = false;
        if (IsPlayerOffice(office.OwnerId) && previous.Stage == OfficeReady && hit.Depleted == 1)
        {
            var hour = await OfficeReinforceHourAsync(connection, transaction, office.Id, token);
            var exit = StructureStateMachine.ExitTime(at + StructureTimes.Day, StructureTimes.NoReinforceWeekday,
                hour, StructureTimes.Hour, Random.Shared.NextDouble());
            next = new(OfficeReinforced, at, exit, checkpoint with { State = PlayerOfficeReinforced }, 0);
            present = true;
        }
        else if (hit.Depleted == 3)
        {
            await remove(connection, transaction, office.Id, token);
            if (spaceItems is not null)
                await spaceItems.RemoveAsync(connection, transaction, office.Id, token);
            next = previous with { DestroyedMs = at, DueMs = 0, Checkpoint = null };
            present = true;
        }
        else if (previous.Stage == OfficeExposed)
        {
            next = next with { DueMs = at + StructureTimes.RepairMs };
        }

        await WriteOfficeCombatAsync(connection, transaction, office.Id, office.OwnerId, next, token);
        if (next.DueMs > 0)
            await scheduler.ScheduleAsync(connection, transaction, OfficeJob(OfficeCombatDeadlineJob, job, next.DueMs), token);
        else if (next.DestroyedMs > 0)
            await scheduler.CancelAsync(connection, transaction, OfficeCombatDeadlineJob, OfficeKey(office.Id), token);
        if (present)
            await scheduler.ScheduleAsync(connection, transaction, OfficeJob(OfficeCombatProjectionJob, job, nowMs()), token);
        await transaction.CommitAsync(CancellationToken.None);
        scheduler.Wake();
    }

    private async Task CompleteOfficeCombatDeadlineAsync(JobContext context, CancellationToken token)
    {
        var job = context.Payload<OfficeCombatJob>() ?? throw new InvalidOperationException("Missing customs office deadline.");
        // Release the job row while an earlier hit moves the repair deadline.
        lock (_officeDamage)
        {
            if (_officeDamage.TryGetValue(job.OfficeId, out var pending) && !pending.IsCompleted)
            {
                context.RunAgainAt(context.NowMs + 100, job);
                return;
            }
        }
        var office = await items.LockAndGetAsync(context.Connection, context.Transaction, job.OfficeId, token);
        if (office is not { TypeId: Customs.OfficeTypeId })
            return;
        var state = await ReadOfficeCombatAsync(context.Connection, context.Transaction, job.OfficeId, token);
        if (state.DestroyedMs > 0 || state.DueMs == 0)
            return;
        if (context.NowMs < state.DueMs)
        {
            context.RunAgainAt(state.DueMs, job);
            return;
        }

        var next = state.Stage == OfficeReinforced && state.DueMs + StructureTimes.RepairMs > context.NowMs
            ? new OfficeCombat(OfficeExposed, state.DueMs, state.DueMs + StructureTimes.RepairMs,
                state.Checkpoint is { } saved ? new SimStructureCheckpoint(PlayerOfficeExposed,
                    Py.FileTimeFromUnixMs(state.DueMs), saved.Condition, 0, 0, 0) : null, 0)
            : new OfficeCombat(OfficeReady, state.DueMs, 0, null, 0);
        await WriteOfficeCombatAsync(context.Connection, context.Transaction, office.Id, office.OwnerId, next, token);
        if (next.DueMs > 0)
            context.RunAgainAt(next.DueMs, job);
        await _scheduler!.ScheduleAsync(context.Connection, context.Transaction,
            OfficeJob(OfficeCombatProjectionJob, job, context.NowMs), token);
    }

    private async Task PresentOfficeCombatAsync(JobContext context, CancellationToken token)
    {
        var job = context.Payload<OfficeCombatJob>() ?? throw new InvalidOperationException("Missing customs office projection.");
        if (simulation is null || !simulation.IsConnected)
        {
            context.RunAgainAt(context.NowMs + 5_000, job);
            return;
        }
        var state = await ReadOfficeCombatAsync(context.Connection, context.Transaction, job.OfficeId, token);
        if (state.DestroyedMs > 0)
            simulation.RemoveStructure(job.OfficeId);
        else if (await items.GetAsync(job.OfficeId, token) is { TypeId: Customs.OfficeTypeId } office)
            simulation.SetStructureState(new SimSetStructureState(job.SystemId, office.Id, OfficeStatus(state, office.OwnerId)));
        var body = await simulation.GetSceneBodyAsync(new SimGetSceneBody(SimClient.NextRequestId(), SimSceneKey.SolarSystem(job.SystemId), job.OfficeId), token);
        if (state.DestroyedMs > 0 && body.Error is not ("SCENE_BODY_NOT_FOUND" or "SCENE_NOT_LOADED"))
            context.RunAgainAt(context.NowMs + 1_000, job);
    }

    private async Task<OfficeCombat> ReadOfficeCombatAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long id, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT combat_stage, combat_start_ms, combat_due_ms, combat_checkpoint::text, destroyed_ms
            FROM {store.Schema}.customs_offices WHERE office_id = $1
            """, connection, transaction);
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            return new(OfficeReady, 0, 0, null, 0);
        return new(reader.GetInt16(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? null : JsonSerializer.Deserialize<SimStructureCheckpoint>(reader.GetString(3)), reader.GetInt64(4));
    }

    private async Task WriteOfficeCombatAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long id, long owner, OfficeCombat combat, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {store.Schema}.customs_offices
                (office_id, owner_corporation_id, combat_stage, combat_start_ms, combat_due_ms, combat_checkpoint, destroyed_ms)
            VALUES ($1, $2, $3, $4, $5, $6::jsonb, $7)
            ON CONFLICT (office_id) DO UPDATE SET combat_stage = EXCLUDED.combat_stage,
                combat_start_ms = EXCLUDED.combat_start_ms, combat_due_ms = EXCLUDED.combat_due_ms,
                combat_checkpoint = EXCLUDED.combat_checkpoint, destroyed_ms = EXCLUDED.destroyed_ms
            """, connection, transaction);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(owner);
        command.Parameters.AddWithValue((short)combat.Stage);
        command.Parameters.AddWithValue(combat.StartMs);
        command.Parameters.AddWithValue(combat.DueMs);
        command.Parameters.Add(new NpgsqlParameter
        {
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text,
            Value = combat.Checkpoint is null ? DBNull.Value : JsonSerializer.Serialize(combat.Checkpoint),
        });
        command.Parameters.AddWithValue(combat.DestroyedMs);
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task<int> OfficeReinforceHourAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long id, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT reinforce_hour FROM {store.Schema}.customs_offices WHERE office_id = $1", connection, transaction);
        command.Parameters.AddWithValue(id);
        return Convert.ToInt32(await command.ExecuteScalarAsync(token) ?? 18, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static SimStructureStatus OfficeStatus(OfficeCombat combat, long owner) => new(
        combat.Stage switch
        {
            OfficeReinforced => PlayerOfficeReinforced,
            OfficeExposed => PlayerOfficeExposed,
            _ => IsPlayerOffice(owner) ? PlayerOfficeShield : StructureState.ShieldVulnerable,
        }, UpkeepState.FullPower,
        combat.Stage == OfficeReinforced ? (Py.FileTimeFromUnixMs(combat.StartMs), Py.FileTimeFromUnixMs(combat.DueMs), null) : null, null, null);

    private static SimStructureHealth OfficeHealth(TypeDef type)
    {
        double Attribute(int id, double fallback = 0) => type.Attributes.GetValueOrDefault(id, fallback);
        return new SimStructureHealth(Attribute(263), Attribute(265), Attribute(9),
            [Attribute(271, 1), Attribute(274, 1), Attribute(273, 1), Attribute(272, 1),
             Attribute(267, 1), Attribute(270, 1), Attribute(269, 1), Attribute(268, 1),
             Attribute(113, 1), Attribute(110, 1), Attribute(109, 1), Attribute(111, 1)],
            Attribute(479), [Limit(2034), Limit(2035), Limit(2036)], [double.MaxValue, double.MaxValue, double.MaxValue]);

        double Limit(int id) => Attribute(id) is > 0 and var limit ? limit : double.MaxValue;
    }

    private static bool IsPlayerOffice(long corporation) => corporation >= 98_000_000;
    private static string OfficeKey(long id) => $"customs:{id}";
    private static JobSpec OfficeJob(string kind, OfficeCombatJob job, long at) =>
        new(kind, at) { Key = OfficeKey(job.OfficeId), Payload = job, OnDuplicate = OnDuplicate.Replace };
}
