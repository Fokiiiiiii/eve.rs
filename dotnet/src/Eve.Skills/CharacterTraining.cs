using Npgsql;

namespace Eve.Skills;

/// <summary>What sets how fast characters train: the server's speed, what an account's subscription makes of it, and the character's attributes.</summary>
public sealed class TrainingSettings
{
    /// <summary>The value of a learning attribute a new character has before implants or boosters.</summary>
    public static double BaseAttribute(int attributeId) => attributeId == 164 ? 19 : 20;

    /// <summary>The server's multiplier on every character's points a minute (1 is the game's own speed).</summary>
    public double Speed { get; init; } = 1;

    /// <summary>Whether an account trains at full speed (a lapsed subscription trains at half).</summary>
    public Func<long, bool> HasOmega { get; init; } = _ => true;

    /// <summary>The account's clone training state at a FILETIME, when entitlement has a known expiry.</summary>
    public Func<long, long, bool>? HasOmegaAt { get; init; }

    /// <summary>The account's persisted entitlement frames, so a later purchase cannot rewrite earlier training rates.</summary>
    public Func<long, IReadOnlyList<TrainingEntitlementFrame>>? OmegaTrainingHistory { get; init; }

    /// <summary>The value of a learning attribute of a character (charisma, intelligence, memory, perception, willpower).</summary>
    public Func<long, int, double> Attribute { get; init; } = (_, attributeId) => BaseAttribute(attributeId);

    /// <summary>How many extra training queues an account has running (Multiple Character Training): each lets one more of its characters train.</summary>
    public Func<long, int> AdditionalTrainingSlots { get; init; } = _ => 0;

    /// <summary>What the implants and active boosters of a character add to one of its learning attributes (dogma's modifiers); the rate adds it to the base.</summary>
    public Func<long, int, double> LearningBonus { get; init; } = (_, _) => 0;

    /// <summary>The learning bonus at a FILETIME, including the current implant and booster state at that time.</summary>
    public Func<long, int, long, double>? LearningBonusAt { get; init; }

    /// <summary>FILETIMEs when this character's learning bonuses or account's clone speed can change.</summary>
    public Func<long, long, long, long, IReadOnlyList<long>> RateBoundaries { get; init; } = (_, _, _, _) => [];

    /// <summary>Brings the learning bonus of a character up to date. Every call that reads a rate runs it first, so a bonus is never read stale.</summary>
    public Func<long, CancellationToken, Task> RefreshLearningBonus { get; init; } = (_, _) => Task.CompletedTask;

    /// <summary>Refreshes implants and boosters as they were at a supplied FILETIME; used to settle at an expiry boundary.</summary>
    public Func<long, long, CancellationToken, Task>? RefreshLearningBonusAt { get; init; }
}

/// <summary>The queue and skills of a character as they are at a moment: the running skill has the points it has gained by then.</summary>
public sealed record TrainingView(QueueState State, IReadOnlyList<ProjectedEntry> Queue, IReadOnlyList<CharacterSkill> Skills, long TotalPoints)
{
    /// <summary>The line that trains now, or null when nothing runs.</summary>
    public ProjectedEntry? Current => State.Running ? Queue.FirstOrDefault() : null;

    /// <summary>The type of the skill in training, or null.</summary>
    public int? InTraining => Current?.TypeId;
}

/// <summary>
/// What a change to a character's training did: the skills before it (for what the ship's numbers were), the levels that finished, the skill
/// whose points were carried when its training stopped or gave way, and the queue as it stands now.
/// </summary>
public sealed record TrainingUpdate(long CharacterId, long AccountId, IReadOnlyList<CharacterSkill> SkillsBefore, IReadOnlyList<CharacterSkill> Finished, CharacterSkill? Rebased, bool RebaseChanged, TrainingView View, IReadOnlyList<CharacterSkill>? ChangedSkills = null, long? FreeSkillPoints = null, bool WasRunning = false);

/// <summary>A game-master skill change and the queue state that was reconciled with it.</summary>
public sealed record SkillMutationUpdate(long CharacterId, long AccountId, IReadOnlyList<CharacterSkill> Before, IReadOnlyList<CharacterSkill> ChangedSkills, IReadOnlyList<CharacterSkill> RemovedSkills, TrainingView View, bool QueueChanged, bool QueueCleared);

/// <summary>What became of a queue that was offered.</summary>
public abstract record SaveOutcome;

/// <summary>The queue was refused.</summary>
public sealed record QueueRefused(QueueError Error, int? SkillTypeId = null) : SaveOutcome;

/// <summary>The account is already training as many characters as its queues allow (one, and one more per running extra queue).</summary>
public sealed record TrainingBusy(int Training) : SaveOutcome;

/// <summary>The queue was kept; <paramref name="Paused"/> when it was kept without running.</summary>
public sealed record QueueSaved(TrainingUpdate Update, bool Paused) : SaveOutcome;

/// <summary>
/// A character's skill training: the queue is run by the clock (a skill's points are worked out from when its line began), and what has finished
/// is settled into the character's skills whenever anything asks. A change takes the character's lock and one transaction across the skills and
/// the queue. <see cref="Settled"/> is raised when the clock finished levels, so the client can be told.
/// </summary>
public sealed class CharacterTraining(
    NpgsqlDataSource source, SkillCatalog catalog, PgSkillStore skills, PgTrainingStore store, TrainingSettings settings, Func<long> nowUnixMs)
{
    private const long UnixEpochInFileTime = 116_444_736_000_000_000;
    private const int SlotsPerAccount = 1;

    private sealed class SettleGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References { get; set; }
    }

    private readonly Dictionary<long, SettleGate> settleGates = new();

    public TrainingSettings Settings => settings;

    public Func<NpgsqlConnection, NpgsqlTransaction, long, long, CancellationToken, Task<Func<Task>?>>? ReconcileTrainingSlotsAsync { get; set; }

    /// <summary>Raised after levels finish (and are kept) outside a call of the character's own; a handler that fails does not fail the call that settled.</summary>
    public event Func<TrainingUpdate, Task>? Settled;

    /// <summary>The time now as a FILETIME.</summary>
    public long Now => FileTimeAt(nowUnixMs());

    private static long FileTimeAt(long unixMs) => UnixEpochInFileTime + (unixMs * 10_000);

    private TrainingRateSchedule RatesOf(long characterId, long accountId)
    {
        var speed = settings.Speed > 0 ? settings.Speed : 1d;
        var history = settings.OmegaTrainingHistory?.Invoke(accountId);

        bool HasOmegaAt(long at) => history is { Count: > 0 }
            ? OmegaAt(history, at)
            : settings.HasOmegaAt?.Invoke(accountId, at) ?? settings.HasOmega(accountId);

        return new TrainingRateSchedule(
            (type, at) => Training.PointsPerMinute(type,
                attribute => settings.Attribute(characterId, attribute) +
                    (settings.LearningBonusAt?.Invoke(characterId, attribute, at) ?? settings.LearningBonus(characterId, attribute)),
                (HasOmegaAt(at) ? 1d : 0.5d) * speed),
            (start, end) =>
            {
                var boundaries = settings.RateBoundaries(characterId, accountId, start, end).ToList();
                if (history is { Count: > 0 })
                    boundaries.AddRange(OmegaRateBoundaries(history, start, end));
                return boundaries.Distinct().Order().ToArray();
            });
    }

    private static bool OmegaAt(IReadOnlyList<TrainingEntitlementFrame> history, long atFileTime)
    {
        var low = 0;
        var high = history.Count - 1;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (history[middle].FromFileTime <= atFileTime)
                low = middle;
            else
                high = middle - 1;
        }
        return history[low].ExpiryFileTime > atFileTime;
    }

    private static IReadOnlyList<long> OmegaRateBoundaries(
        IReadOnlyList<TrainingEntitlementFrame> history, long afterFileTime, long throughFileTime)
    {
        var candidates = history.SelectMany(frame => new[] { frame.FromFileTime, frame.ExpiryFileTime })
            .Where(at => at > afterFileTime && at <= throughFileTime)
            .Distinct();
        return candidates.Where(at => OmegaAt(history, at - 1) != OmegaAt(history, at)).Order().ToArray();
    }

    private async Task<Dictionary<int, CharacterSkill>> SkillsOfAsync(long characterId, CancellationToken cancellationToken) =>
        (await skills.ForCharacterAsync(characterId, cancellationToken)).ToDictionary(s => s.TypeId);

    public static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('skills:' || $1::text, 0))", connection, transaction) { Parameters = { new() { Value = characterId } } };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task LockAccountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long accountId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('skills-account:' || $1::text, 0))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = accountId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Locks the account before its queues and samples the operation time after taking the skill lock.</summary>
    public async Task<(long At, Func<Task>? AfterCommit)> LockForTrainingAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long characterId, long accountId, CancellationToken cancellationToken,
        long? atFileTime = null, bool startingQueue = false)
    {
        var reconcile = accountId > 0 ? ReconcileTrainingSlotsAsync : null;
        if (reconcile is not null || startingQueue)
            await LockAccountAsync(connection, transaction, accountId, cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        var at = atFileTime ?? Now;
        return (at, reconcile is null ? null : await reconcile(connection, transaction, accountId, at, cancellationToken));
    }

    /// <summary>The queue and skills as they are at <paramref name="now"/>.</summary>
    public TrainingView BuildView(long characterId, long accountId, QueueState state, IReadOnlyDictionary<int, CharacterSkill> owned, long now)
    {
        var rates = RatesOf(characterId, accountId);
        var projection = Training.Project(state, owned, catalog, rates, now);
        var live = owned.ToDictionary(s => s.Key, s => s.Value);
        if (state.Running && projection.Entries.FirstOrDefault() is { Start: { } start, End: not null } line && catalog.Get(line.TypeId) is { } type)
        {
            var points = Training.PointsAt(line.StartPoints, line.DestinationPoints, start, now, line.PointsPerMinute, line.RateChanges ?? []);
            live[line.TypeId] = new CharacterSkill(line.TypeId, SkillPoints.LevelAt(type.Rank, points), points);
        }
        var list = live.Values.OrderBy(s => s.TypeId).ToList();
        return new TrainingView(state, projection.Entries, list, list.Sum(s => s.SkillPoints));
    }

    /// <summary>What the character's skills and queue are now: what has finished is settled first.</summary>
    public async Task<TrainingView> ViewAsync(long characterId, long accountId, CancellationToken cancellationToken = default)
    {
        await SettleAsync(characterId, accountId, cancellationToken);
        return BuildView(characterId, accountId, await store.LoadAsync(characterId, cancellationToken), await SkillsOfAsync(characterId, cancellationToken), Now);
    }

    /// <summary>Reads the saved queue inside the caller's transaction after it has taken this character's skill lock.</summary>
    public Task<QueueState> LoadQueueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        CancellationToken cancellationToken = default) => store.LoadAsync(connection, transaction, characterId, cancellationToken);

    public Task RecordExtractionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        IEnumerable<(CharacterSkill Skill, long PointsRemoved)> changes, CancellationToken cancellationToken = default)
    {
        var now = Now;
        return store.AppendHistoryAsync(connection, transaction, characterId, changes.Select(change =>
            new HistoryEntry(now, SkillEvents.SkillExtracted, change.Skill.TypeId, change.Skill.SkillPoints,
                change.Skill.Level, change.PointsRemoved)), cancellationToken);
    }

    /// <summary>Projects trained points at the current time while the caller holds the character's skill lock.</summary>
    public async Task<long> ProjectedTotalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        long accountId, CancellationToken cancellationToken, long? atFileTime = null)
    {
        var state = await store.LoadAsync(connection, transaction, characterId, cancellationToken);
        if (!state.Running)
            return await skills.TotalPointsAsync(connection, transaction, characterId, cancellationToken);

        var now = atFileTime ?? Now;
        var rates = await ReadLockedRatesAsync(connection, transaction, characterId, accountId, now, cancellationToken);
        var owned = (await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken))
            .ToDictionary(skill => skill.TypeId);
        var settled = Training.Settle(state, owned, catalog, rates, now);
        return BuildView(characterId, accountId, settled.State, settled.Skills, now).TotalPoints;
    }

    /// <summary>Previews free points for the saved queue (null) or the supplied skill targets.</summary>
    public async Task<IReadOnlyDictionary<int, long>> FreeSkillPointsAppliedAsync(
        long characterId,
        long accountId,
        IReadOnlyList<(int SkillTypeId, int TargetLevel)>? selectedSkills,
        bool isAlphaClone,
        int raceId,
        CancellationToken cancellationToken = default)
    {
        RequireAlphaCloneGrade(isAlphaClone, raceId);
        var view = await ViewAsync(characterId, accountId, cancellationToken);
        var owned = view.Skills.ToDictionary(skill => skill.TypeId);
        if (selectedSkills is null &&
            Training.Validate(view.State.Entries, owned, catalog, RatesOf(characterId, accountId), Now) is not null)
        {
            return new Dictionary<int, long>();
        }
        var targets = selectedSkills ?? view.Queue.Select(entry => (entry.TypeId, entry.ToLevel)).ToList();
        var balance = await skills.FreeSkillPointsAsync(characterId, cancellationToken);
        return PlanFreeSkillPoints(owned, targets, balance, selectedSkills is null ? null : view.InTraining, isAlphaClone, raceId).Applied;
    }

    /// <summary>Applies available points to validated selected targets, or to the saved queue when targets is null.</summary>
    public async Task<(IReadOnlyDictionary<int, long> Applied, long Remaining)> ApplyFreeSkillPointsAsync(
        long characterId,
        long accountId,
        IReadOnlyList<(int SkillTypeId, int TargetLevel)>? selectedSkills,
        bool isAlphaClone,
        int raceId,
        CancellationToken cancellationToken = default)
    {
        RequireAlphaCloneGrade(isAlphaClone, raceId);
        var now = Now;
        await SettleAtFileTimeAsync(characterId, accountId, int.MaxValue, now, now, cancellationToken);
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        var rates = await ReadLockedRatesAsync(connection, transaction, characterId, accountId, now, cancellationToken);
        var state = await store.LoadAsync(connection, transaction, characterId, cancellationToken);
        now = Math.Max(now, state.ActiveStart ?? now);
        var beforeRows = await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken);
        var owned = beforeRows.ToDictionary(skill => skill.TypeId);
        var balance = await skills.LockFreeSkillPointsAsync(connection, transaction, characterId, cancellationToken);
        CharacterSkill? storedHead = null;
        CharacterSkill? runningBaseline = null;
        if (selectedSkills is null && state.Running &&
            Training.Project(state, owned, catalog, rates, now).Entries.FirstOrDefault() is { } line &&
            owned.TryGetValue(line.TypeId, out var running))
        {
            storedHead = running;
            runningBaseline = Training.Rebase(line, running, catalog.Get(line.TypeId)?.Rank ?? 1, now);
            owned[line.TypeId] = runningBaseline;
        }
        if (selectedSkills is null &&
            Training.Validate(state.Entries, owned, catalog, rates, now) is not null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return (new Dictionary<int, long>(), balance);
        }

        var targets = selectedSkills ?? state.Entries.Select(entry => (entry.TypeId, entry.ToLevel)).ToList();
        var inTraining = selectedSkills is not null && state.Running ? state.Entries.FirstOrDefault()?.TypeId : null;
        var plan = PlanFreeSkillPoints(owned, targets, balance, inTraining, isAlphaClone, raceId);
        if (plan.Spent == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return (plan.Applied, balance);
        }

        var appliesToHead = false;
        if (runningBaseline is not null && plan.Applied.ContainsKey(runningBaseline.TypeId))
        {
            appliesToHead = true;
            if (runningBaseline != storedHead)
                await skills.GrantAsync(connection, transaction, characterId, [runningBaseline], cancellationToken, trackRecentChanges: true);
        }

        var remaining = await skills.ApplyFreeSkillPointsAsync(
            connection, transaction, characterId, plan.Before, plan.After, plan.Spent, cancellationToken);
        if (remaining is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return (new Dictionary<int, long>(), balance);
        }

        var updated = new Dictionary<int, CharacterSkill>(owned);
        if (storedHead is not null && !appliesToHead)
            updated[storedHead.TypeId] = storedHead;
        foreach (var skill in plan.After)
        {
            updated[skill.TypeId] = skill;
        }

        var outstanding = state.Entries
            .Where(entry => !updated.TryGetValue(entry.TypeId, out var skill) || skill.Level < entry.ToLevel)
            .ToList();
        var active = state.Running && outstanding.Count > 0;
        var nextState = new QueueState(outstanding, active, active ? (appliesToHead ? now : state.ActiveStart) : null);
        if (nextState != state)
        {
            await store.SaveAsync(connection, transaction, characterId, nextState, cancellationToken);
        }

        await store.AppendHistoryAsync(connection, transaction, characterId,
            [.. plan.After.Select(skill => new HistoryEntry(
                now, SkillEvents.FreeSkillPointsUsed, skill.TypeId, skill.SkillPoints, skill.Level,
                plan.Applied[skill.TypeId]))],
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await RaiseSettledAsync(new TrainingUpdate(
            characterId,
            accountId,
            [.. beforeRows.OrderBy(skill => skill.TypeId)],
            [],
            null,
            false,
            BuildView(characterId, accountId, nextState, updated, Now),
            ChangedSkills: plan.After,
            FreeSkillPoints: remaining.Value,
            WasRunning: state.Running));
        return (plan.Applied, remaining.Value);
    }

    /// <summary>Applies an exact point amount to one skill, capped at the current clone's maximum skill level.</summary>
    public async Task<long?> ApplyFreeSkillPointAmountAsync(
        long characterId,
        long accountId,
        int skillTypeId,
        long requestedPoints,
        bool isAlphaClone,
        int raceId,
        CancellationToken cancellationToken = default)
    {
        RequireAlphaCloneGrade(isAlphaClone, raceId);
        if (requestedPoints <= 0)
        {
            return null;
        }

        await SettleAsync(characterId, accountId, cancellationToken);
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        var state = await store.LoadAsync(connection, transaction, characterId, cancellationToken);
        var beforeRows = await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken);
        var owned = beforeRows.ToDictionary(skill => skill.TypeId);
        var balance = await skills.LockFreeSkillPointsAsync(connection, transaction, characterId, cancellationToken);
        if ((state.Running && state.Entries.FirstOrDefault()?.TypeId == skillTypeId) ||
            !owned.TryGetValue(skillTypeId, out var current) ||
            catalog.Get(skillTypeId) is not { } type ||
            balance < requestedPoints)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var maximumLevel = isAlphaClone ? catalog.AlphaMaxLevel(raceId, skillTypeId) : SkillPoints.MaxLevel;
        var points = Math.Min(requestedPoints, Math.Max(0L, SkillPoints.ForTraining(type.Rank, maximumLevel) - current.SkillPoints));
        if (points == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return balance;
        }

        var total = checked(current.SkillPoints + points);
        var updatedSkill = current with { SkillPoints = total, Level = SkillPoints.LevelAt(type.Rank, total) };
        var remaining = await skills.ApplyFreeSkillPointsAsync(
            connection,
            transaction,
            characterId,
            new Dictionary<int, CharacterSkill> { [skillTypeId] = current },
            [updatedSkill],
            points,
            cancellationToken);
        if (remaining is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        var updated = new Dictionary<int, CharacterSkill>(owned) { [skillTypeId] = updatedSkill };
        var outstanding = state.Entries
            .Where(entry => !updated.TryGetValue(entry.TypeId, out var skill) || skill.Level < entry.ToLevel)
            .ToList();
        var nextState = outstanding.Count == state.Entries.Count
            ? state
            : new QueueState(outstanding, state.Running && outstanding.Count > 0, state.Running && outstanding.Count > 0 ? state.ActiveStart : null);
        if (nextState != state)
        {
            await store.SaveAsync(connection, transaction, characterId, nextState, cancellationToken);
        }

        await store.AppendHistoryAsync(connection, transaction, characterId,
            [new HistoryEntry(Now, SkillEvents.FreeSkillPointsUsed, updatedSkill.TypeId, updatedSkill.SkillPoints, updatedSkill.Level, points)],
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await RaiseSettledAsync(new TrainingUpdate(
            characterId,
            accountId,
            [.. beforeRows.OrderBy(skill => skill.TypeId)],
            [],
            null,
            false,
            BuildView(characterId, accountId, nextState, updated, Now),
            ChangedSkills: [updatedSkill],
            FreeSkillPoints: remaining.Value,
            WasRunning: state.Running));
        return remaining.Value;
    }

    private void RequireAlphaCloneGrade(bool isAlphaClone, int raceId)
    {
        if (isAlphaClone && !catalog.HasAlphaCloneGrade(raceId))
        {
            throw new InvalidDataException($"Pinned SDE Alpha clone-grade data is missing for character race {raceId}.");
        }
    }

    private (Dictionary<int, long> Applied, Dictionary<int, CharacterSkill> Before, List<CharacterSkill> After, long Spent)
        PlanFreeSkillPoints(
            IReadOnlyDictionary<int, CharacterSkill> owned,
            IReadOnlyList<(int SkillTypeId, int TargetLevel)> targets,
            long balance,
            int? inTraining,
            bool isAlphaClone,
            int raceId)
    {
        var current = new Dictionary<int, CharacterSkill>(owned);
        var before = new Dictionary<int, CharacterSkill>();
        var applied = new Dictionary<int, long>();
        var seen = new HashSet<(int SkillTypeId, int TargetLevel)>();
        var remaining = Math.Max(0L, balance);

        foreach (var (skillTypeId, targetLevel) in targets)
        {
            if (!seen.Add((skillTypeId, targetLevel)) ||
                inTraining == skillTypeId ||
                targetLevel is < 1 or > 5 ||
                catalog.Get(skillTypeId) is not { } type ||
                !current.TryGetValue(skillTypeId, out var skill))
            {
                continue;
            }

            var maximumLevel = isAlphaClone ? catalog.AlphaMaxLevel(raceId, skillTypeId) : SkillPoints.MaxLevel;
            if (maximumLevel == 0)
            {
                continue;
            }
            var needed = Math.Max(0L, SkillPoints.ForTraining(type.Rank, Math.Min(targetLevel, maximumLevel)) - skill.SkillPoints);
            var amount = Math.Min(remaining, needed);
            if (amount <= 0)
            {
                continue;
            }

            before.TryAdd(skillTypeId, owned[skillTypeId]);
            var total = checked(skill.SkillPoints + amount);
            current[skillTypeId] = skill with { SkillPoints = total, Level = SkillPoints.LevelAt(type.Rank, total) };
            applied[skillTypeId] = applied.GetValueOrDefault(skillTypeId) + amount;
            remaining -= amount;
            if (remaining == 0)
            {
                break;
            }
        }

        return (applied, before, [.. before.Keys.Order().Select(typeId => current[typeId])], balance - remaining);
    }

    /// <summary>Previews the free points that fit in the saved queue or the selected skill targets.</summary>
    /// <summary>Applies available points to selected targets, or to the saved queue when targets is null.</summary>
    /// <summary>Applies an exact point amount to one owned skill, as requested by the skills service.</summary>
    /// <summary>The history the character's skills have, newest first.</summary>
    public Task<IReadOnlyList<HistoryEntry>> HistoryAsync(long characterId, CancellationToken cancellationToken = default) => store.HistoryAsync(characterId, cancellationToken);

    public Task<IReadOnlyList<HistoryEntry>> HistoryAsync(long characterId, int maxResults, CancellationToken cancellationToken = default) =>
        store.HistoryAsync(characterId, maxResults, cancellationToken);

    /// <summary>Counts completions at the latest completion time in the retained history.</summary>
    public Task<int> LatestCompletionCountAsync(long characterId, CancellationToken cancellationToken = default) =>
        store.LatestCompletionCountAsync(characterId, cancellationToken);

    /// <summary>
    /// Makes what the clock finished real: the levels are in the character's skills, the queue has moved on, and the history says so. Returns
    /// what changed, or null when nothing had. <see cref="Settled"/> is raised for a change.
    /// </summary>
    public Task<TrainingUpdate?> SettleAsync(long characterId, long accountId, CancellationToken cancellationToken = default)
        => SettleAsync(characterId, accountId, int.MaxValue, cancellationToken);

    public Task<TrainingUpdate?> SettleAsync(long characterId, long accountId, int maxFinished, CancellationToken cancellationToken = default)
        => SettleAtFileTimeAsync(characterId, accountId, maxFinished, null, null, cancellationToken);

    // Keep queued callers registered so one character cannot split across gates during eviction.
    private SettleGate AcquireSettleGate(long characterId)
    {
        lock (settleGates)
        {
            if (!settleGates.TryGetValue(characterId, out var gate))
            {
                gate = new SettleGate();
                settleGates.Add(characterId, gate);
            }
            gate.References++;
            return gate;
        }
    }

    private void ReleaseSettleGateReference(long characterId, SettleGate gate)
    {
        lock (settleGates)
        {
            if (--gate.References == 0)
            {
                settleGates.Remove(characterId);
                gate.Semaphore.Dispose();
            }
        }
    }

    private async Task<TrainingUpdate?> SettleAtFileTimeAsync(long characterId, long accountId, int maxFinished, long? atFileTime, long? bonusAtFileTime, CancellationToken cancellationToken)
    {
        var gate = AcquireSettleGate(characterId);
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken);
            try
            {
                var update = await SettleCoreAsync(characterId, accountId, maxFinished, atFileTime, bonusAtFileTime, cancellationToken);
                if (update is not null)
                    await RaiseSettledAsync(update);
                return update;
            }
            finally
            {
                gate.Semaphore.Release();
            }
        }
        finally
        {
            ReleaseSettleGateReference(characterId, gate);
        }
    }

    private async Task<TrainingUpdate?> SettleCoreAsync(long characterId, long accountId, int maxFinished,
        long? atFileTime, long? bonusAtFileTime, CancellationToken cancellationToken)
    {
        if (ReconcileTrainingSlotsAsync is null || accountId <= 0)
        {
            var probeAt = atFileTime ?? Now;
            await skills.NeuralRemapAsync(characterId, cancellationToken);
            await RefreshLearningBonusAsync(characterId, bonusAtFileTime ?? probeAt, cancellationToken);
            var probe = await store.LoadAsync(characterId, cancellationToken);
            if (probe.Entries.Count == 0 || !Training.Settle(probe, await SkillsOfAsync(characterId, cancellationToken),
                    catalog, RatesOf(characterId, accountId), probeAt, maxFinished).QueueChanged)
                return null;
        }

        TrainingUpdate? update = null;
        Func<Task>? afterCommit;
        await using (var connection = await source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            var (now, announce) = await LockForTrainingAsync(connection, transaction, characterId, accountId,
                cancellationToken, atFileTime);
            afterCommit = announce;
            var rates = await ReadLockedRatesAsync(connection, transaction, characterId, accountId, bonusAtFileTime ?? now, cancellationToken);
            var state = await store.LoadAsync(connection, transaction, characterId, cancellationToken);
            var before = (await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken))
                .ToDictionary(skill => skill.TypeId);
            var settled = Training.Settle(state, before, catalog, rates, now, maxFinished);
            if (settled.QueueChanged)
            {
                await PersistSettlementAsync(connection, transaction, characterId, state, settled, cancellationToken);
                update = new TrainingUpdate(characterId, accountId, [.. before.Values.OrderBy(s => s.TypeId)],
                    settled.Finished, null, false, BuildView(characterId, accountId, settled.State, settled.Skills, now));
            }
            await transaction.CommitAsync(cancellationToken);
        }
        if (afterCommit is not null) await afterCommit();
        return update;
    }

    private Task RefreshLearningBonusAsync(long characterId, long atFileTime, CancellationToken cancellationToken) =>
        settings.RefreshLearningBonusAt is { } refreshAt ? refreshAt(characterId, atFileTime, cancellationToken)
            : settings.RefreshLearningBonus(characterId, cancellationToken);

    private async Task<TrainingRateSchedule> ReadLockedRatesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long accountId, long bonusAtFileTime, CancellationToken cancellationToken)
    {
        var remap = await skills.ReadNeuralRemapAsync(connection, transaction, characterId, forUpdate: true, cancellationToken);
        skills.CacheNeuralRemap(characterId, remap);
        await RefreshLearningBonusAsync(characterId, bonusAtFileTime, cancellationToken);
        return RatesOf(characterId, accountId);
    }

    private async Task PersistSettlementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        QueueState previous, Settlement settled, CancellationToken cancellationToken)
    {
        await skills.GrantTrainingCompletionAsync(connection, transaction, characterId, settled.Finished, cancellationToken);
        await store.RemoveHeadAsync(connection, transaction, characterId, previous.Entries.Count - settled.State.Entries.Count, cancellationToken);
        await store.SaveStateAsync(connection, transaction, characterId, settled.State, cancellationToken);
        await store.AppendHistoryAsync(connection, transaction, characterId, settled.History, cancellationToken);
    }

    private async Task RaiseSettledAsync(TrainingUpdate update)
    {
        if (Settled is not { } handlers)
        {
            return;
        }
        foreach (var handler in handlers.GetInvocationList().Cast<Func<TrainingUpdate, Task>>())
        {
            try
            {
                await handler(update);
            }
            catch (Exception)
            {
                // telling the client failed; the skills are kept
            }
        }
    }

    private static bool Same(QueueEntry? left, QueueEntry? right) => left is not null && right is not null && left.TypeId == right.TypeId && left.ToLevel == right.ToLevel;

    /// <summary>Changes a character's skill rows and reconciles its queue under the same character lock and transaction.</summary>
    public async Task<SkillMutationUpdate> ApplyAdminMutationAsync(
        long characterId,
        long accountId,
        IReadOnlyList<CharacterSkill> grants,
        IReadOnlyList<int>? deleteTypes,
        bool deleteUnwanted,
        bool clearQueue,
        CancellationToken cancellationToken = default)
    {
        await SettleAsync(characterId, accountId, cancellationToken);
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);

        var now = Now;
        var previousQueue = await store.LoadAsync(connection, transaction, characterId, cancellationToken);
        var beforeRows = await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken);
        var before = beforeRows.ToDictionary(skill => skill.TypeId);
        var wanted = grants.GroupBy(skill => skill.TypeId).ToDictionary(group => group.Key, group => group.Last());
        var removeIds = deleteTypes?.ToHashSet() ?? [];
        var removed = beforeRows
            .Where(skill => deleteUnwanted ? !wanted.ContainsKey(skill.TypeId) : removeIds.Contains(skill.TypeId))
            .ToList();
        var changed = wanted.Values
            .Where(skill => !before.TryGetValue(skill.TypeId, out var current) || current.Level != skill.Level || current.SkillPoints != skill.SkillPoints)
            .OrderBy(skill => skill.TypeId)
            .ToList();
        var selectiveRemoval = removed.Count > 0 && !deleteUnwanted;
        var lowersSkill = changed.Any(skill =>
            before.TryGetValue(skill.TypeId, out var old) && (skill.Level < old.Level || skill.SkillPoints < old.SkillPoints));

        if (removed.Count > 0)
        {
            await skills.DeleteAsync(connection, transaction, characterId, removed.Select(skill => skill.TypeId).ToList(), cancellationToken);
        }
        if (changed.Count > 0)
        {
            await skills.GrantAsync(connection, transaction, characterId, changed, cancellationToken);
        }

        var owned = new Dictionary<int, CharacterSkill>(before);
        foreach (var skill in removed)
        {
            owned.Remove(skill.TypeId);
        }
        foreach (var skill in changed)
        {
            owned[skill.TypeId] = skill;
        }

        var mustClear = clearQueue || lowersSkill || (removed.Count > 0 && !selectiveRemoval);
        QueueState nextQueue;
        if (mustClear)
        {
            nextQueue = QueueState.Empty;
        }
        else
        {
            var entries = new List<QueueEntry>(previousQueue.Entries.Count);
            var levels = selectiveRemoval ? owned.ToDictionary(pair => pair.Key, pair => pair.Value.Level) : null;
            foreach (var entry in previousQueue.Entries)
            {
                if (entry.TypeId <= 0 || entry.ToLevel is <= 0 or > SkillPoints.MaxLevel ||
                    !owned.TryGetValue(entry.TypeId, out var skill) || skill.Level >= entry.ToLevel)
                    continue;

                if (levels is not null)
                {
                    if (levels[entry.TypeId] != entry.ToLevel - 1 || catalog.Get(entry.TypeId) is not { } type ||
                        type.Needs.Any(need => levels.GetValueOrDefault(need.TypeId) < need.Level))
                        continue;
                    levels[entry.TypeId] = entry.ToLevel;
                }

                entries.Add(entry);
            }

            var active = previousQueue.Active && entries.Count > 0;
            var first = previousQueue.Entries.FirstOrDefault();
            var firstStillRuns = active && first is not null && entries[0] == first;
            if (selectiveRemoval && previousQueue.Running && !firstStillRuns &&
                first is not null && owned.TryGetValue(first.TypeId, out var running) && catalog.Get(first.TypeId) is { } runningType)
            {
                var rates = await ReadLockedRatesAsync(connection, transaction, characterId, accountId, now, cancellationToken);
                var line = Training.Project(previousQueue with { Entries = [first] }, before, catalog, rates, now).Entries[0];
                var rebased = Training.Rebase(line, running, runningType.Rank, now);
                if (rebased != running)
                {
                    await skills.GrantAsync(connection, transaction, characterId, [rebased], cancellationToken, trackRecentChanges: true);
                    owned[rebased.TypeId] = rebased;
                    changed.Add(rebased);
                }
            }

            var currentSkillChanged = firstStillRuns && changed.Any(skill => skill.TypeId == first!.TypeId);
            long? activeStart = active
                ? firstStillRuns && !currentSkillChanged ? previousQueue.ActiveStart ?? now : now
                : null;
            nextQueue = new QueueState(entries, active, activeStart);
        }

        var queueChanged = previousQueue.Active != nextQueue.Active || !previousQueue.Entries.SequenceEqual(nextQueue.Entries);
        if (previousQueue != nextQueue)
        {
            await store.SaveAsync(connection, transaction, characterId, nextQueue, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);

        return new SkillMutationUpdate(
            characterId,
            accountId,
            [.. beforeRows.OrderBy(skill => skill.TypeId)],
            changed,
            [.. removed.OrderBy(skill => skill.TypeId)],
            BuildView(characterId, accountId, nextQueue, owned, now),
            queueChanged,
            mustClear && (previousQueue.Active || previousQueue.Entries.Count > 0));
    }

    /// <summary>
    /// Replaces the character's queue. The first line runs when <paramref name="activate"/> is set and the queue is not empty; a line that was
    /// already running keeps its start. A running skill that gives way (or is paused) keeps the points it had gained.
    /// </summary>
    public async Task<SaveOutcome> SaveQueueAsync(
        long characterId, long accountId, IReadOnlyList<QueueEntry> entries, bool activate, IReadOnlyList<long> accountCharacters,
        CancellationToken cancellationToken = default, bool isAlphaClone = false, int raceId = 0, QueueEditSnapshot? edit = null)
    {
        var updates = new List<TrainingUpdate>();
        Func<Task>? afterCommit;
        SaveOutcome outcome;
        await using (var connection = await source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            var (now, announce) = await LockForTrainingAsync(connection, transaction, characterId, accountId,
                cancellationToken, startingQueue: activate && entries.Count > 0);
            afterCommit = announce;
            outcome = await SaveQueueLockedAsync(connection, transaction, characterId, accountId, entries, activate,
                accountCharacters, isAlphaClone, raceId, edit, updates, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        if (afterCommit is not null) await afterCommit();
        foreach (var update in updates)
            await RaiseSettledAsync(update);
        return outcome;
    }

    private async Task<SaveOutcome> SaveQueueLockedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long accountId, IReadOnlyList<QueueEntry> entries, bool activate, IReadOnlyList<long> accountCharacters,
        bool isAlphaClone, int raceId, QueueEditSnapshot? edit, List<TrainingUpdate> updates, long now, CancellationToken cancellationToken)
    {
        var rates = await ReadLockedRatesAsync(connection, transaction, characterId, accountId, now, cancellationToken);
        var previous = await store.LoadAsync(connection, transaction, characterId, cancellationToken);
        var owned = (await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken))
            .ToDictionary(skill => skill.TypeId);
        if (edit is not null)
        {
            bool WasRemovedAfterRead(QueueEntry entry) => owned.TryGetValue(entry.TypeId, out var skill)
                && skill.Level >= entry.ToLevel && edit.Entries.Contains(entry) && !previous.Entries.Contains(entry);
            if (entries.Any(WasRemovedAfterRead))
            {
                // A timer may have committed a completion before this save acquired the lock.
                var completed = await store.CompletedSinceAsync(connection, transaction, characterId, edit.ReadAt, cancellationToken);
                entries = entries.Where(entry => !completed.Contains(entry) || !WasRemovedAfterRead(entry)).ToArray();
            }
        }
        var settled = Training.Settle(previous, owned, catalog, rates, now);
        if (settled.QueueChanged)
        {
            await PersistSettlementAsync(connection, transaction, characterId, previous, settled, cancellationToken);
            updates.Add(new TrainingUpdate(characterId, accountId, [.. owned.Values.OrderBy(skill => skill.TypeId)],
                settled.Finished, null, false, BuildView(characterId, accountId, settled.State, settled.Skills, now)));
            var completed = settled.History.Select(line => new QueueEntry(line.TypeId, line.Level)).ToHashSet();
            entries = entries.Where(entry => !completed.Contains(entry)).ToArray();
            previous = settled.State;
            owned = settled.Skills.ToDictionary();
        }
        var before = owned.Values.OrderBy(s => s.TypeId).ToList();

        var requestedActive = activate && entries.Count > 0;
        var yields = previous.Running && (!requestedActive || !Same(previous.Entries[0], entries[0]));
        CharacterSkill? rebased = null;
        var rebaseChanged = false;
        var state = previous;
        if (yields && Training.Project(previous, owned, catalog, rates, now).Entries.FirstOrDefault() is { } line && owned.TryGetValue(line.TypeId, out var running))
        {
            rebased = Training.Rebase(line, running, catalog.Get(line.TypeId)?.Rank ?? 1, now);
            rebaseChanged = rebased != running;
            owned[line.TypeId] = rebased;
            state = previous with { ActiveStart = now };
        }

        var freeSkillPoints = isAlphaClone ? await skills.FreeSkillPointsAsync(connection, transaction, characterId, cancellationToken) : 0;
        var validationSkills = owned;
        if (previous.Running && requestedActive && !yields
            && Training.Project(previous, owned, catalog, rates, now).Entries.FirstOrDefault() is { } currentLine
            && owned.TryGetValue(currentLine.TypeId, out var unchanged))
        {
            validationSkills = new Dictionary<int, CharacterSkill>(owned)
            {
                [currentLine.TypeId] = Training.Rebase(currentLine, unchanged, catalog.Get(currentLine.TypeId)?.Rank ?? 1, now),
            };
        }
        if (Training.Validate(entries, validationSkills, catalog, rates, now, freeSkillPoints, isAlphaClone && requestedActive, raceId) is { } error)
        {
            return error == QueueError.PastMaximumLevel
                ? new QueueRefused(error, entries.First(entry => entry.ToLevel > SkillPoints.MaxLevel).TypeId)
                : new QueueRefused(error);
        }
        if (requestedActive && !previous.Running)
        {
            var others = await SettleAccountTrainingAsync(connection, transaction, characterId, accountId,
                accountCharacters, now, updates, cancellationToken);
            if (others >= SlotsPerAccount + settings.AdditionalTrainingSlots(accountId))
            {
                return new TrainingBusy(others);
            }
        }

        var keepsStart = previous.Running && requestedActive && Same(previous.Entries[0], entries[0]) && state.ActiveStart is not null;
        var next = new QueueState(entries, requestedActive, requestedActive ? (keepsStart ? state.ActiveStart : now) : null);
        if (rebased is not null)
            await skills.GrantAsync(connection, transaction, characterId, [rebased], cancellationToken, trackRecentChanges: true);
        await store.SaveAsync(connection, transaction, characterId, next, cancellationToken);
        if (requestedActive && !previous.Running)
        {
            var skill = owned[entries[0].TypeId];
            await store.AppendHistoryAsync(connection, transaction, characterId,
                [new HistoryEntry(now, SkillEvents.TrainingStarted, skill.TypeId, skill.SkillPoints, skill.Level)], cancellationToken);
        }

        var update = new TrainingUpdate(characterId, accountId, before, [], rebased, rebaseChanged, BuildView(characterId, accountId, next, owned, now));
        return new QueueSaved(update, Paused: !requestedActive);
    }

    private async Task<int> SettleAccountTrainingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        long accountId, IReadOnlyList<long> accountCharacters, long now, List<TrainingUpdate> updates, CancellationToken cancellationToken)
    {
        var others = 0;
        foreach (var sibling in await store.RunningCharactersAsync(connection, transaction,
                     accountCharacters.Where(id => id != characterId), cancellationToken))
        {
            await LockAsync(connection, transaction, sibling, cancellationToken);
            var previous = await store.LoadAsync(connection, transaction, sibling, cancellationToken);
            if (!previous.Running)
                continue;
            var rates = await ReadLockedRatesAsync(connection, transaction, sibling, accountId, now, cancellationToken);
            var owned = (await skills.ForCharacterAsync(connection, transaction, sibling, cancellationToken))
                .ToDictionary(skill => skill.TypeId);
            var settled = Training.Settle(previous, owned, catalog, rates, now);
            if (settled.QueueChanged)
            {
                await PersistSettlementAsync(connection, transaction, sibling, previous, settled, cancellationToken);
                updates.Add(new TrainingUpdate(sibling, accountId, [.. owned.Values.OrderBy(skill => skill.TypeId)],
                    settled.Finished, null, false, BuildView(sibling, accountId, settled.State, settled.Skills, now)));
            }
            if (settled.State.Running)
                others++;
        }
        return others;
    }

    public async Task<IReadOnlyList<TrainingUpdate>> PauseOverLimitAsync(long accountId,
        IReadOnlyList<long> accountCharacters, IReadOnlyList<long>? expiries, long through, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAccountAsync(connection, transaction, accountId, cancellationToken);
        var updates = await PauseOverLimitAsync(connection, transaction, accountId, accountCharacters, expiries, through, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return updates;
    }

    /// <summary>Settles expired slots under the account lock, using each expiry as the cutoff for its queues.</summary>
    public async Task<IReadOnlyList<TrainingUpdate>> PauseOverLimitAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long accountId, IReadOnlyList<long> accountCharacters,
        IReadOnlyList<long>? expiries, long through, CancellationToken cancellationToken)
    {
        var running = await store.RunningCharactersAsync(connection, transaction, accountCharacters, cancellationToken);
        if (running.Count <= SlotsPerAccount)
            return [];
        foreach (var characterId in running.Order())
            await LockAsync(connection, transaction, characterId, cancellationToken);

        var updates = new List<TrainingUpdate>();
        var boundaries = expiries is null ? [through] : expiries.Where(at => at <= through).Distinct().Order().ToArray();
        foreach (var at in boundaries)
        {
            var allowed = SlotsPerAccount + (expiries?.Count(end => end > at) ?? settings.AdditionalTrainingSlots(accountId));
            if (running.Count <= allowed)
                continue;
            var candidates = new List<(long CharacterId, long Points, long StopAt)>();
            foreach (var characterId in running)
            {
                var state = await store.LoadAsync(connection, transaction, characterId, cancellationToken);
                if (!state.Running)
                    continue;
                // A queue already advanced past the boundary keeps earlier, committed levels.
                var stopAt = Math.Max(at, state.ActiveStart ?? at);
                var rates = await ReadLockedRatesAsync(connection, transaction, characterId, accountId, stopAt, cancellationToken);
                var owned = (await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken))
                    .ToDictionary(skill => skill.TypeId);
                var settled = Training.Settle(state, owned, catalog, rates, stopAt);
                if (settled.State.Running)
                    candidates.Add((characterId, BuildView(characterId, accountId, settled.State, settled.Skills, stopAt).TotalPoints, stopAt));
            }

            foreach (var candidate in candidates.OrderBy(candidate => candidate.Points).ThenBy(candidate => candidate.CharacterId)
                         .Take(Math.Max(0, candidates.Count - allowed)))
            {
                if (await SettleAndRebaseLockedAsync(connection, transaction, candidate.CharacterId, accountId, candidate.StopAt,
                        pause: true, cancellationToken, recordCancellation: true) is { } update)
                    updates.Add(update);
            }
        }
        return updates;
    }

    public Task<TrainingUpdate?> AbortAsync(long characterId, long accountId, CancellationToken cancellationToken = default) =>
        AbortCoreAsync(characterId, accountId, null, cancellationToken);

    /// <summary>Stops a queue at a historical boundary, keeping the points gained through the stop.</summary>
    public Task<TrainingUpdate?> AbortAtAsync(long characterId, long accountId, long atFileTime,
        CancellationToken cancellationToken = default) => AbortCoreAsync(characterId, accountId, atFileTime, cancellationToken);

    private async Task<TrainingUpdate?> AbortCoreAsync(long characterId, long accountId, long? atFileTime,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var (now, afterCommit) = await LockForTrainingAsync(connection, transaction, characterId, accountId,
            cancellationToken, atFileTime);
        var update = await SettleAndRebaseLockedAsync(connection, transaction, characterId, accountId, now,
            pause: true, cancellationToken, recordCancellation: true);
        await transaction.CommitAsync(cancellationToken);
        if (afterCommit is not null) await afterCommit();
        if (update is { Finished.Count: > 0, Rebased: null })
        {
            await RaiseSettledAsync(update);
            return null;
        }
        return update;
    }

    /// <summary>
    /// Rebases the running skill at the rate it has now and starts its clock from now, so that a change to the learning attributes (an implant or a
    /// booster) applies from now on and not to the time before it. Null when nothing was running.
    /// </summary>
    public async Task<TrainingUpdate?> RebaseRunningAsync(long characterId, long accountId, CancellationToken cancellationToken = default)
    {
        var now = Now;
        return await RebaseRunningAtAsync(characterId, accountId, now, now, cancellationToken);
    }

    /// <summary>Settles and rebases a running line at a rate evaluated at <paramref name="bonusAtFileTime"/>.</summary>
    public async Task<TrainingUpdate?> RebaseRunningAtAsync(long characterId, long accountId, long atFileTime, long bonusAtFileTime, CancellationToken cancellationToken = default)
    {
        await SettleAtFileTimeAsync(characterId, accountId, int.MaxValue, atFileTime, bonusAtFileTime, cancellationToken);

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        var rates = RatesOf(characterId, accountId);
        var now = atFileTime;
        var state = await store.LoadAsync(connection, transaction, characterId, cancellationToken);
        if (!state.Running || state.ActiveStart > now)
        {
            return null;
        }
        var owned = (await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken)).ToDictionary(skill => skill.TypeId);
        var before = owned.Values.OrderBy(skill => skill.TypeId).ToList();
        if (Training.Project(state, owned, catalog, rates, now).Entries.FirstOrDefault() is not { } line || !owned.TryGetValue(line.TypeId, out var running))
        {
            return null;
        }
        var rebased = Training.Rebase(line, running, catalog.Get(line.TypeId)?.Rank ?? 1, now);
        var changed = rebased != running;
        if (changed)
        {
            await skills.GrantAsync(connection, transaction, characterId, [rebased], cancellationToken, trackRecentChanges: true);
            owned[line.TypeId] = rebased;
        }
        var next = state with { ActiveStart = now };
        await store.SaveAsync(connection, transaction, characterId, next, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new TrainingUpdate(characterId, accountId, before, [], rebased, changed, BuildView(characterId, accountId, next, owned, now));
    }

    /// <summary>Preserves old-rate training in the transaction that changes the pilot's implants. The caller holds the skill lock.</summary>
    public Task<TrainingUpdate?> RebaseBeforeLearningChangeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long accountId, CancellationToken cancellationToken, long? atFileTime = null) =>
        SettleAndRebaseLockedAsync(connection, transaction, characterId, accountId, atFileTime ?? Now, pause: false, cancellationToken);

    /// <summary>Preserves training through an injection that reaches the Alpha cap. The caller holds the skill lock.</summary>
    public Task<TrainingUpdate?> PauseAtAlphaCapAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long accountId, long now, CancellationToken cancellationToken) =>
        SettleAndRebaseLockedAsync(connection, transaction, characterId, accountId, now, pause: true, cancellationToken);

    private async Task<TrainingUpdate?> SettleAndRebaseLockedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, long accountId, long now, bool pause, CancellationToken cancellationToken,
        bool recordCancellation = false)
    {
        var previous = await store.LoadAsync(connection, transaction, characterId, cancellationToken);
        if (!previous.Running)
            return null;

        if (recordCancellation && previous.ActiveStart > now)
            return null;
        now = Math.Max(now, previous.ActiveStart ?? now);
        var rates = await ReadLockedRatesAsync(connection, transaction, characterId, accountId, now, cancellationToken);
        var owned = (await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken))
            .ToDictionary(skill => skill.TypeId);
        var before = owned.Values.OrderBy(skill => skill.TypeId).ToArray();
        var settled = Training.Settle(previous, owned, catalog, rates, now);
        if (settled.QueueChanged)
        {
            await PersistSettlementAsync(connection, transaction, characterId, previous, settled, cancellationToken);
            owned = settled.Skills.ToDictionary();
        }
        var state = settled.State;
        CharacterSkill? rebased = null;
        var changed = false;
        if (state.Running)
        {
            if (Training.Project(state, owned, catalog, rates, now).Entries.FirstOrDefault() is { } line
                && owned.TryGetValue(line.TypeId, out var running))
            {
                rebased = Training.Rebase(line, running, catalog.Get(line.TypeId)?.Rank ?? 1, now);
                changed = rebased != running;
                if (changed)
                {
                    owned[line.TypeId] = rebased;
                    await skills.GrantAsync(connection, transaction, characterId, [rebased], cancellationToken, trackRecentChanges: true);
                }
                if (recordCancellation)
                    await store.AppendHistoryAsync(connection, transaction, characterId,
                        [new HistoryEntry(now, SkillEvents.TrainingCancelled, line.TypeId, rebased.SkillPoints, line.ToLevel,
                            Math.Max(0, rebased.SkillPoints - line.StartPoints))], cancellationToken);
            }
            if (pause || rebased is not null)
            {
                state = state with { Active = !pause, ActiveStart = pause ? null : now };
                await store.SaveStateAsync(connection, transaction, characterId, state, cancellationToken);
            }
        }
        return new TrainingUpdate(characterId, accountId, before, settled.Finished, rebased, changed,
            BuildView(characterId, accountId, state, owned, now));
    }

    /// <summary>Applies a neural remap after settling old-rate training and rebases the active queue.</summary>
    public async Task<TrainingUpdate?> RespecAsync(
        long characterId, long accountId, IReadOnlyDictionary<int, int> attributes, CancellationToken cancellationToken = default)
    {
        await SettleAsync(characterId, accountId, cancellationToken);

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, characterId, cancellationToken);
        var currentRemap = await skills.ReadNeuralRemapAsync(connection, transaction, characterId, forUpdate: true, cancellationToken);
        skills.CacheNeuralRemap(characterId, currentRemap);
        if (attributes.All(pair => currentRemap.Attribute(pair.Key) == pair.Value))
        {
            return null;
        }

        var rates = RatesOf(characterId, accountId);
        var now = Now;
        var state = await store.LoadAsync(connection, transaction, characterId, cancellationToken);
        var owned = (await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken))
            .ToDictionary(skill => skill.TypeId);
        var before = owned.Values.OrderBy(skill => skill.TypeId).ToList();
        var settled = Training.Settle(state, owned, catalog, rates, now);
        if (settled.QueueChanged)
        {
            if (settled.Finished.Count > 0)
                await skills.GrantAsync(connection, transaction, characterId, settled.Finished, cancellationToken, trackRecentChanges: true);
            await store.SaveAsync(connection, transaction, characterId, settled.State, cancellationToken);
            if (settled.History.Count > 0)
                await store.AppendHistoryAsync(connection, transaction, characterId, settled.History, cancellationToken);
            state = settled.State;
            owned = settled.Skills.ToDictionary(skill => skill.Key, skill => skill.Value);
        }

        CharacterSkill? rebased = null;
        var rebaseChanged = false;
        if (state.Running && Training.Project(state, owned, catalog, rates, now).Entries.FirstOrDefault() is { } line &&
            owned.TryGetValue(line.TypeId, out var running))
        {
            rebased = Training.Rebase(line, running, catalog.Get(line.TypeId)?.Rank ?? 1, now);
            rebaseChanged = rebased != running;
            if (rebaseChanged)
            {
                owned[line.TypeId] = rebased;
                await skills.GrantAsync(connection, transaction, characterId, [rebased], cancellationToken, trackRecentChanges: true);
            }
            state = state with { ActiveStart = now };
        }

        var updatedRemap = await skills.UpdateNeuralRemapAsync(connection, transaction, characterId, attributes, now, cancellationToken);
        await store.SaveAsync(connection, transaction, characterId, state, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        skills.CacheNeuralRemap(characterId, updatedRemap);

        return new TrainingUpdate(
            characterId, accountId, before, settled.Finished, rebased, rebaseChanged,
            BuildView(characterId, accountId, state, owned, now));
    }

    /// <summary>
    /// Puts a skill at the head of the queue and runs it: the level after the one trained (or <paramref name="level"/> when given). Null when the
    /// type is not a skill.
    /// </summary>
    public async Task<SaveOutcome?> StartAsync(long characterId, long accountId, int typeId, int level, IReadOnlyList<long> accountCharacters, CancellationToken cancellationToken = default, bool isAlphaClone = false, int raceId = 0)
    {
        if (catalog.Get(typeId) is null)
        {
            return null;
        }
        var view = await ViewAsync(characterId, accountId, cancellationToken);
        var target = level > 0
            ? level
            : Math.Clamp((view.Skills.FirstOrDefault(s => s.TypeId == typeId)?.Level ?? 0) + 1, 1, SkillPoints.MaxLevel);
        var next = new List<QueueEntry> { new(typeId, target) };
        next.AddRange(view.Queue.Where(line => line.TypeId != typeId || line.ToLevel != target).Select(line => new QueueEntry(line.TypeId, line.ToLevel)));
        return await SaveQueueAsync(characterId, accountId, next, activate: true, accountCharacters, cancellationToken, isAlphaClone, raceId);
    }
}
