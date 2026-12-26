using System.Data;
using Eve.Inventory;
using Npgsql;

namespace Eve.Corporations;

public sealed record FreelanceTerms(byte[] Configuration, long[] Systems, int Capacity, long? MinAge, long? MaxAge,
    decimal BaseFee, decimal BroadcastFee, long[] Offices, long? AccessList = null)
{
    public const int MaxParticipants = 100_000;
    public const int MaxAgeDays = 1_000_000;
    public const int MaxSystems = 20;
    public const int MaxListings = 20;
    public const int MaxDurationSeconds = 365 * 86400;
    public const int DailyFee = 75_000;
    public const int DailyBroadcast = 100_000;
}

public enum Participation { None, Committed, Kicked, Resigned }
public sealed record FreelanceParticipant(long Character, Participation State, long Progress, long Unclaimed);
public sealed record FreelanceView(CorporationProject Project, FreelanceParticipant Mine, long Committed, long Total, long Contributors);
public sealed record FreelanceDelivery(Item? Item, long PreviousQuantity,
    (long Personal, long Total, long Contributors, ProjectState State)? ReplayProgress = null);
public enum FreelanceList { Details, ManagerDetails, Broadcast, Corporation, Managed, Inactive, Committed, Unredeemed }

public sealed partial class CorporationStore
{
    public Func<NpgsqlConnection, NpgsqlTransaction, Eve.Characters.Character, long, bool, CancellationToken, Task<bool>>? ProjectAccessAsync { get; set; }

    public Func<NpgsqlConnection, NpgsqlTransaction, long, CancellationToken, Task<bool>>? DeliveryLocationPoweredAsync { get; set; }

    private async Task<decimal> CheckFreelanceAsync(NpgsqlConnection c, NpgsqlTransaction tx, long owner, ProjectDraft draft,
        FreelanceTerms terms, long now, CancellationToken ct)
    {
        if (draft.Manual || draft.DueMs is not { } deadline || deadline - now > FreelanceTerms.MaxDurationSeconds * 1000L ||
            terms.Capacity is < 1 or > FreelanceTerms.MaxParticipants || terms.MinAge is < 0 or > FreelanceTerms.MaxAgeDays ||
            terms.MaxAge is < 0 or > FreelanceTerms.MaxAgeDays || terms.MinAge > terms.MaxAge ||
            terms.Systems.Length > FreelanceTerms.MaxSystems || terms.Systems.Distinct().Count() != terms.Systems.Length)
            throw new ProjectError(400, "invalid freelance terms");
        var days = ((deadline - now) / 1000 + 86399) / 86400;
        if (terms.BaseFee != days * FreelanceTerms.DailyFee ||
            terms.BroadcastFee != days * FreelanceTerms.DailyBroadcast * terms.Systems.Length)
            throw new ProjectError(400, "outdated project cost");
        foreach (var station in terms.Offices.Order())
        {
            await using var rental = Command(c, tx, $"SELECT station_id FROM {_schema}.office_rentals WHERE corporation_id=$1 AND station_id=$2 AND active FOR SHARE", owner, station);
            if (await rental.ExecuteScalarAsync(ct) is null) throw new ProjectError(400, "invalid delivery location");
            if (DeliveryLocationPoweredAsync is { } powered && !await powered(c, tx, station, ct))
                throw new ProjectError(400, "delivery location offline");
        }
        // Serialize competing publishers across corporations, always in system order.
        foreach (var system in terms.Systems.Order())
        {
            await using var office = Command(c, tx, $"""
                SELECT station_id FROM {_schema}.office_rentals
                WHERE corporation_id=$1 AND solar_system_id=$2 AND active FOR SHARE
                """, owner, system);
            if (await office.ExecuteScalarAsync(ct) is null) throw new ProjectError(400, "invalid broadcast location");
            await using var gate = Command(c, tx, "SELECT pg_advisory_xact_lock(7351,$1)", checked((int)system));
            await gate.ExecuteNonQueryAsync(ct);
            await using var count = Command(c, tx, $"""
                SELECT count(*) FROM {_schema}.project_broadcasts b JOIN {_schema}.projects p ON p.id=b.project_id
                WHERE b.system_id=$1 AND p.state=1 AND p.due_ms>$2
                """, system, now);
            if ((long)(await count.ExecuteScalarAsync(ct))! >= FreelanceTerms.MaxListings)
                throw new ProjectError(400, "broadcast capacity");
        }
        return terms.BaseFee + terms.BroadcastFee;
    }

    private async Task<bool> CommittedAsync(NpgsqlConnection c, NpgsqlTransaction tx, Guid id, long actor, long at, CancellationToken ct)
    {
        await using var check = Command(c, tx, $"""
            SELECT state=1 AND changed_ms<=$3 FROM {_schema}.project_participants WHERE project_id=$1 AND character_id=$2
            """, id, actor, at);
        return await check.ExecuteScalarAsync(ct) is true;
    }

    private async Task<int> CommitLimitAsync(NpgsqlConnection c, NpgsqlTransaction tx, long actor, CancellationToken ct)
    {
        var level = await _skills.LevelAsync(c, tx, actor, 91017, ct);
        return 3 + level + Math.Max(0, level - 2);
    }

    public Task<int> CommitLimitAsync(long actor, CancellationToken ct) =>
        WriteAsync((c, tx) => CommitLimitAsync(c, tx, actor, ct), ct, IsolationLevel.ReadCommitted);

    public Task ChangeParticipationAsync(long actor, Guid id, Participation state, long participant, CancellationToken ct) =>
        WriteAsync(async (c, tx) =>
        {
            var kick = state == Participation.Kicked;
            if (state is not (Participation.Committed or Participation.Kicked or Participation.Resigned) ||
                participant <= 0 || !kick && participant != actor) throw new ProjectError(400, "invalid participant");
            var owner = kick ? (await ProjectManagerAsync(c, tx, actor, ct)).Owner : 0;
            // A character lock serializes commitments to different projects. The project lock protects its last slot.
            var character = await _characters.LockAndGetAsync(c, tx, participant, ct) ?? throw MissingProject();
            var project = await LockProjectAsync(c, tx, id, ct);
            if (project?.Draft.Freelance is not { } terms || kick && project.CorporationId != owner) throw MissingProject();
            var now = _now();
            if (project.State != ProjectState.Active || project.Draft.DueMs <= now) throw new ProjectError(409, "GOAL_NOT_ACTIVE");
            await using var read = Command(c, tx, $"SELECT state FROM {_schema}.project_participants WHERE project_id=$1 AND character_id=$2", id, participant);
            var prior = (Participation)((int?)await read.ExecuteScalarAsync(ct) ?? 0);
            if (prior == state) return false;
            if (prior == Participation.Kicked || state != Participation.Committed && prior != Participation.Committed)
                throw new ProjectError(409, "invalid participation");
            if (state == Participation.Committed)
            {
                if (terms.AccessList is { } acl && (ProjectAccessAsync is not { } access || !await access(c, tx, character, acl, false, ct)))
                    throw new ProjectError(403, "restricted");
                var age = Math.Max(0, now - character.CreatedAt.ToUnixTimeMilliseconds()) / 86400000;
                if (age < terms.MinAge || age > terms.MaxAge) throw new ProjectError(403, "invalid age") { Restriction = terms };
                await using var slots = Command(c, tx, $"SELECT count(*) FROM {_schema}.project_participants WHERE project_id=$1 AND state=1", id);
                if ((long)(await slots.ExecuteScalarAsync(ct))! >= terms.Capacity) throw new ProjectError(409, "participant capacity");
                await using var jobs = Command(c, tx, $"""
                    SELECT count(*) FROM {_schema}.project_participants a JOIN {_schema}.projects p ON a.project_id=p.id
                    WHERE a.character_id=$1 AND a.state=1 AND p.state=1 AND p.due_ms>$2
                    """, actor, now);
                if ((long)(await jobs.ExecuteScalarAsync(ct))! >= await CommitLimitAsync(c, tx, actor, ct))
                    throw new ProjectError(409, "commit capacity");
            }
            await using var update = Command(c, tx, $"""
                INSERT INTO {_schema}.project_participants VALUES ($1,$2,$3,$4)
                ON CONFLICT (project_id,character_id) DO UPDATE SET state=excluded.state,changed_ms=excluded.changed_ms
                """, id, participant, (int)state, now);
            await update.ExecuteNonQueryAsync(ct);
            await ChangedAsync(c, tx, new(project, participant, Participation: (int)state), ct);
            return true;
        }, ct, IsolationLevel.ReadCommitted);

    public Task<IReadOnlyList<FreelanceView>> FreelanceAsync(long actor, FreelanceList list, CancellationToken ct,
        Guid[]? ids = null, long[]? systems = null, long corporation = 0) =>
        WriteAsync<IReadOnlyList<FreelanceView>>(async (c, tx) =>
        {
            if (list is FreelanceList.Managed or FreelanceList.Inactive or FreelanceList.ManagerDetails)
                corporation = (await ProjectManagerAsync(c, tx, actor, ct)).Owner;
            var args = new List<object> { actor };
            string Bind(object value)
            {
                args.Add(value);
                return "$" + args.Count;
            }
            var filter = list switch
            {
                FreelanceList.ManagerDetails => $"p.corporation_id={Bind(corporation)} AND p.id=ANY({Bind(ids ?? [])}::uuid[])",
                FreelanceList.Details => $"p.id=ANY({Bind(ids ?? [])}::uuid[])",
                FreelanceList.Broadcast => $"p.id IN (SELECT project_id FROM {_schema}.project_broadcasts WHERE system_id=ANY({Bind(systems ?? [])}::bigint[]))",
                FreelanceList.Committed => "a.state=1",
                FreelanceList.Unredeemed => "d.progress>d.redeemed AND p.unit_isk>0",
                _ => $"p.corporation_id={Bind(corporation)}",
            };
            if (list == FreelanceList.Inactive) filter += " AND p.state IN (2,3,4)";
            else if (list is not (FreelanceList.Details or FreelanceList.ManagerDetails or FreelanceList.Unredeemed)) filter += $" AND p.state=1 AND p.due_ms>{Bind(_now())}";
            await using var cmd = Command(c, tx, $"""
                SELECT {ProjectColumns},coalesce(a.state,0),coalesce(d.progress,0),coalesce(d.redeemed,0),
                    (SELECT count(*) FROM {_schema}.project_participants WHERE project_id=p.id AND state=1),
                    (SELECT count(*) FROM {_schema}.project_participants WHERE project_id=p.id),
                    (SELECT count(*) FROM {_schema}.project_contributors WHERE project_id=p.id)
                FROM {_schema}.projects p
                LEFT JOIN {_schema}.project_participants a ON a.project_id=p.id AND a.character_id=$1
                LEFT JOIN {_schema}.project_contributors d ON d.project_id=p.id AND d.character_id=$1
                WHERE p.freelance IS NOT NULL AND {filter}
                ORDER BY coalesce(p.finished_ms,p.created_ms) DESC,p.id
                """, [.. args]);
            var rows = new List<FreelanceView>();
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var project = ReadProject(reader);
                var progress = reader.GetInt64(21);
                var mine = new FreelanceParticipant(actor, (Participation)reader.GetInt32(20), progress,
                    project.Draft.UnitIsk > 0 ? progress - reader.GetInt64(22) : 0);
                rows.Add(new(project, mine, reader.GetInt64(23), reader.GetInt64(24), reader.GetInt64(25)));
            }
            await reader.CloseAsync();
            if (list is FreelanceList.Details or FreelanceList.Broadcast or FreelanceList.Corporation &&
                rows.Any(r => r.Project.Draft.Freelance!.AccessList.HasValue))
            {
                var pilot = await _characters.LockAndGetAsync(c, tx, actor, ct) ?? throw MissingProject();
                var allowed = new HashSet<long>();
                foreach (var group in rows.Select(r => r.Project.Draft.Freelance!.AccessList).OfType<long>().Distinct())
                    if (ProjectAccessAsync is { } access && await access(c, tx, pilot, group, false, ct)) allowed.Add(group);
                rows.RemoveAll(r => r.Project.Draft.Freelance!.AccessList is { } acl && !allowed.Contains(acl)
                    && r.Project.CorporationId != pilot.CorporationId && r.Mine.State == Participation.None);
            }
            return rows;
        }, ct, IsolationLevel.ReadCommitted);

    public Task<IReadOnlyList<FreelanceParticipant>> ParticipantsAsync(long actor, Guid id, CancellationToken ct) =>
        WriteAsync<IReadOnlyList<FreelanceParticipant>>(async (c, tx) =>
        {
            var owner = (await ProjectManagerAsync(c, tx, actor, ct)).Owner;
            if (await LockProjectAsync(c, tx, id, ct) is not { Draft.Freelance: not null } p || p.CorporationId != owner)
                throw MissingProject();
            await using var command = Command(c, tx, $"""
                SELECT a.character_id,a.state,coalesce(d.progress,0) FROM {_schema}.project_participants a
                LEFT JOIN {_schema}.project_contributors d USING(project_id,character_id)
                WHERE a.project_id=$1 ORDER BY coalesce(d.progress,0) DESC,a.character_id
                """, id);
            var result = new List<FreelanceParticipant>();
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) result.Add(new(reader.GetInt64(0), (Participation)reader.GetInt32(1), reader.GetInt64(2), 0));
            return result;
        }, ct, IsolationLevel.ReadCommitted);

    public async Task<long> DeliveryStatusAsync(long actor, Guid request, CancellationToken ct)
    {
        await using var command = _source.CreateCommand($"SELECT quantity FROM {_schema}.project_deliveries WHERE character_id=$1 AND request_id=$2");
        command.Parameters.AddWithValue(actor);
        command.Parameters.AddWithValue(request);
        return (long?)await command.ExecuteScalarAsync(ct) ?? throw MissingProject();
    }

    public Task<FreelanceDelivery> DeliverFreelanceAsync(PgItemStore items, long actor, Guid request, Guid id,
        long station, long itemId, long quantity, long source, long flag,
        Func<ProjectDraft, int, Task<bool>> matches, CancellationToken ct) =>
        WriteAsync<FreelanceDelivery>(async (c, tx) =>
        {
            var pilot = await _characters.LockAndGetAsync(c, tx, actor, ct) ?? throw MissingProject();
            bool replay;
            int? itemType = null;
            long? beforeQuantity = null;
            await using (var prior = Command(c, tx, $"""
                SELECT project_id=$3 AND item_id=$4 AND quantity=$5 AND station_id=$6 AND source_id=$7 AND source_flag=$8,
                    item_type_id, previous_quantity
                FROM {_schema}.project_deliveries
                WHERE character_id=$1 AND request_id=$2
                """, actor, request, id, itemId, quantity, station, source, flag))
            await using (var reader = await prior.ExecuteReaderAsync(ct))
            {
                replay = await reader.ReadAsync(ct);
                if (replay)
                {
                    if (!reader.GetBoolean(0)) throw new ProjectError(409, "conflicting delivery");
                    itemType = reader.IsDBNull(1) ? null : reader.GetInt32(1);
                    beforeQuantity = reader.IsDBNull(2) ? null : reader.GetInt64(2);
                }
            }
            if (replay)
            {
                var current = await items.LockAndGetAsync(c, tx, itemId, ct);
                itemType ??= current?.TypeId;
                // Refresh the source stack without exposing a subsequent owner's item or restoring a stale quantity.
                var after = current?.OwnerId == actor ? current : itemType is { } type
                    ? new Item(itemId, type, actor, source, (int)flag, 0, false, null) : null;
                await using var progress = Command(c, tx, $"""
                    SELECT d.progress, p.progress, (SELECT count(*) FROM {_schema}.project_contributors WHERE project_id=$1), p.state
                    FROM {_schema}.projects p
                    JOIN {_schema}.project_contributors d ON d.project_id=p.id AND d.character_id=$2
                    WHERE p.id=$1
                    """, id, actor);
                await using var stats = await progress.ExecuteReaderAsync(ct);
                if (!await stats.ReadAsync(ct)) throw MissingProject();
                var previous = beforeQuantity ?? (Math.Min(after?.Quantity ?? 0, long.MaxValue - quantity) + quantity);
                return new(after, previous, (stats.GetInt64(0), stats.GetInt64(1), stats.GetInt64(2), (ProjectState)stats.GetInt32(3)));
            }
            var project = await LockProjectAsync(c, tx, id, ct);
            var now = _now();
            if (project?.Draft.Freelance is not { } terms) throw MissingProject();
            if (project.State != ProjectState.Active || project.Draft.DueMs <= now || terms.Offices.Length == 0)
                throw new ProjectError(409, "project does not allow item delivery");
            if (!await CommittedAsync(c, tx, id, actor, now, ct)) throw new ProjectError(403, "not committed");
            if (station <= 0 || (pilot.StructureId ?? pilot.StationId) != station) throw new ProjectError(400, "not docked");
            if (!terms.Offices.Contains(station)) throw new ProjectError(400, "invalid delivery location");
            var office = await new CorporationOfficeStore(_source, _schema).GetAsync(c, tx, project.CorporationId, station, true, ct)
                ?? throw new ProjectError(400, "invalid delivery location");
            if (DeliveryLocationPoweredAsync is { } powered && !await powered(c, tx, station, ct))
                throw new ProjectError(400, "delivery location offline");
            var item = await items.LockAndGetAsync(c, tx, itemId, ct) ?? throw new ProjectError(404, "missing item");
            if (item.OwnerId != actor) throw new ProjectError(403, "not owned");
            if (item.LocationId != source || item.Flag != flag || !IsDeliverySourceFlag(item.Flag))
                throw new ProjectError(400, "invalid item location");
            var seen = new HashSet<long> { itemId };
            for (var location = source; location != station; )
            {
                if (!seen.Add(location) || await items.LockAndGetAsync(c, tx, location, ct) is not { } parent ||
                    parent.OwnerId != actor || parent.BlueprintLocked || parent.Flag == ItemFlags.RaffleEscrow)
                    throw new ProjectError(400, "invalid item location");
                location = parent.LocationId;
            }
            if (item.Id == pilot.ShipId || item.Singleton || item.BlueprintLocked || item.BlueprintCopy || !await matches(project.Draft, item.TypeId) ||
                (await items.InContainerAsync(c, tx, itemId, ct)).Count != 0) throw new ProjectError(400, "invalid item type");
            if (quantity <= 0 || quantity > item.Quantity || await CreditAsync(c, tx, project, actor, quantity, now, null, ct) != quantity)
                throw new ProjectError(400, "invalid delivery quantity");
            var delivered = await items.MoveStackAsync(c, tx, item, quantity, project.CorporationId,
                office.HangarLocationId, ItemFlags.Deliveries, ct);
            await using var receipt = Command(c, tx, $"""
                INSERT INTO {_schema}.project_deliveries
                    (character_id, request_id, project_id, item_id, quantity, station_id, source_id, source_flag, item_type_id, previous_quantity)
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
                """, actor, request, id, itemId, quantity, station, source, flag, item.TypeId, item.Quantity);
            await receipt.ExecuteNonQueryAsync(ct);
            return new(item.Id == delivered.Id ? delivered : item with { Quantity = item.Quantity - quantity }, item.Quantity);
        }, ct, IsolationLevel.ReadCommitted);

    // DropboxContainer accepts these inventorycommon flags for items at the current dockable.
    private static bool IsDeliverySourceFlag(int flag) => flag is ItemFlags.InSpace or ItemFlags.Hangar or ItemFlags.Cargo
        or 64 or 90 or (>= 133 and <= 136) or 143 or 148 or 149 or 154 or 155 or 173 or 174 or 176 or 177 or 181 or 182
        or 183 or 185 or 188;

    public async Task<(long[] Managers, long[] Viewers)> FreelanceNoticeAudienceAsync(NpgsqlConnection c, NpgsqlTransaction tx,
        CorporationProject project, long[] online, long[] readers, CancellationToken ct)
    {
        if (online.Length == 0) return ([], []);
        var viewers = new HashSet<long>();
        await using (var command = Command(c, tx, $"""
            SELECT character_id FROM {_schema}.project_participants WHERE project_id=$1 AND character_id=ANY($2)
            """, project.Id, online))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) viewers.Add(reader.GetInt64(0));

        var members = new List<Member>();
        var managers = new List<long>();
        if (await GetAsync(c, tx, project.CorporationId, false, ct) is { IsNpc: false, Deleted: false } owner)
        {
            await using (var command = Command(c, tx, $"""
                SELECT {MemberColumns} FROM {_schema}.members WHERE corporation_id=$1 AND character_id=ANY($2)
                """, owner.Id, online))
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) members.Add(ReadMember(reader));

            if (members.Count > 0)
            {
                var titles = await TitlesAsync(c, tx, owner.Id, ct);
                foreach (var member in members)
                    if (CorporationRoles.CanManageProjects(CorporationRoles.Session(owner, member, null, titles).AtAll))
                        managers.Add(member.CharacterId);
            }
        }

        if (project.Draft.Freelance!.AccessList is not { } acl)
        {
            viewers.UnionWith(readers);
        }
        else
        {
            viewers.UnionWith(members.Select(member => member.CharacterId).Intersect(readers));
            if (ProjectAccessAsync is { } access)
            {
                var others = readers.Except(viewers).ToArray();
                if (others.Length > 0)
                    foreach (var viewer in await _characters.GetManyAsync(others, ct))
                        if (await access(c, tx, viewer, acl, false, ct)) viewers.Add(viewer.Id);
            }
        }
        return ([.. managers], [.. viewers]);
    }
}
