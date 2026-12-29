using Eve.Scheduler;
using Eve.Marshal;
using Eve.Skills;

namespace Eve.Services.Skills;

/// <summary>Tells a client how its character and its ship came out after its skills changed (the dogma side of a skill changing).</summary>
public interface ICharacterDogmaSync
{
    /// <summary>The character's skills went from <paramref name="before"/> to what they are now: the ship's attributes that changed, the character's attributes and its brain.</summary>
    Task SkillsChangedAsync(ClientSession session, long characterId, IReadOnlyList<CharacterSkill> before,
        CancellationToken cancellationToken = default, bool trainingAlreadySettled = false);

    /// <summary>The character's learning attributes changed (an implant or a booster): its attributes and its brain are told, nothing about the ships.</summary>
    Task CharacterChangedAsync(ClientSession session, long characterId, CancellationToken cancellationToken = default);

    /// <summary>The levels its expert systems grant changed (installed, removed or lapsed): the ship's attributes that changed, from the grants it had.</summary>
    Task ExpertGrantsChangedAsync(ClientSession session, long characterId, IReadOnlyList<CharacterSkill> trainedSkills, IReadOnlyDictionary<int, int> grantsBefore, CancellationToken cancellationToken = default);
}

/// <summary>
/// Turns what happens to a character's training into what the client is told, in the order the reference tells it, and wakes the character's
/// queue when its running line is due so the client hears about a level as it finishes.
/// </summary>
public sealed class TrainingAnnouncer(CharacterTraining training, SkillCatalog catalog, CharacterSessions sessions, ICharacterDogmaSync? dogma, Func<long> nowUnixMs, bool schedule = true, LocalTimers? localTimers = null)
{
    /// <summary>How long after a line is due the queue is settled (the clock and the timer may not agree to the millisecond).</summary>
    private const int GraceMs = 100;

    private readonly LocalTimers _timers = localTimers ?? new();

    public ExpertSystems? ExpertSystems { get; init; }

    internal async Task<PyValue> SkillEntriesAsync(long characterId, IEnumerable<CharacterSkill> skills, int? inTraining = null,
        bool metadata = true, CancellationToken cancellationToken = default)
    {
        var grants = ExpertSystems is null ? null : await ExpertSystems.GrantsAsync(characterId, cancellationToken);
        return SkillWire.EntryDictionary(characterId, catalog, skills, inTraining, metadata, grants);
    }

    private static string TimerKey(long characterId) => $"skills.training:{characterId}";

    private long NowFileTime => Py.FileTimeFromUnixMs(nowUnixMs());

    /// <summary>Starts listening to the clock: a level that finishes is told to the client that plays the character.</summary>
    public void Attach() => training.Settled += OnSettledAsync;

    /// <summary>A queue that finished levels: the skills, what the ship gained, the queue that is left.</summary>
    public async Task OnSettledAsync(TrainingUpdate update)
    {
        try
        {
            if (sessions.Of(update.CharacterId) is not { } session)
                return;

            if (update.FreeSkillPoints is { } remaining)
            {
                // This is an SP mutation, not a queue level finishing. The client
                // scatters its own skill events from OnServerSkillsChanged.
                var changed = update.ChangedSkills ?? [];
                if (changed.Count == 0) return;
                SkillNotifications.ServerSkillsChanged(session,
                    await SkillEntriesAsync(update.CharacterId, changed, metadata: false), null, NowFileTime);
                SkillNotifications.QueueSaved(session, update.View.Queue);
                session.SendNotification("OnFreeSkillPointsChanged", "charid", new PyInt(remaining));
                await SyncDogmaAsync(session, update);
                if (update.WasRunning && !update.View.State.Running)
                    SkillNotifications.QueuePaused(session);
                return;
            }

            if (update.Finished.Count == 0) return;
            var skills = await SkillEntriesAsync(update.CharacterId, update.Finished);
            SkillNotifications.ServerSkillsChanged(session, skills, null, NowFileTime);
            await SyncDogmaAsync(session, update, trainingAlreadySettled: true);
            SkillNotifications.QueueSaved(session, update.View.Queue);
            if (!update.View.State.Running)
                SkillNotifications.QueuePaused(session);
        }
        finally
        {
            Reschedule(update.CharacterId, update.AccountId, update.View);
        }
    }


    /// <summary>Committed skill point changes that did not come from training a level.</summary>
    public Task AnnouncePurchasedAsync(ClientSession session, long characterId,
        IReadOnlyList<CharacterSkill> before, IReadOnlyList<CharacterSkill> granted) =>
        AnnounceSkillsChangedAsync(session, characterId, before, granted);

    public async Task AnnounceSkillsChangedAsync(ClientSession session, long characterId,
        IReadOnlyList<CharacterSkill> before, IReadOnlyList<CharacterSkill> changedSkills)
    {
        if (changedSkills.Count == 0) return;
        var changed = await SkillEntriesAsync(characterId, changedSkills);
        SkillNotifications.ServerSkillsChanged(session, changed, null, NowFileTime);
        if (dogma is not null)
            await dogma.SkillsChangedAsync(session, characterId, before);
    }

    /// <summary>Publishes a game-master skill change to the target and reschedules its reconciled queue.</summary>
    public async Task AnnounceAdminMutationAsync(ClientSession? session, SkillMutationUpdate update)
    {
        Reschedule(update.CharacterId, update.AccountId, update.View);
        if (session is null)
        {
            return;
        }

        var changed = update.ChangedSkills;
        var removed = update.RemovedSkills;
        var fileTime = NowFileTime;
        if (changed.Count > 0)
        {
            SkillNotifications.ServerSkillsChanged(session,
                await SkillEntriesAsync(update.CharacterId, changed), null, fileTime);
        }
        if (removed.Count > 0)
        {
            SkillNotifications.ServerSkillsRemoved(session,
                SkillWire.EntryDictionary(update.CharacterId, catalog,
                    removed.Select(skill => skill with { Level = 0, SkillPoints = -1 })), fileTime);
        }

        // OnServerSkillsChanged / OnServerSkillsRemoved make the client scatter
        // its local skill events; do not send those event names over the wire.
        var scattered = changed.Concat(removed.Select(skill => skill with { Level = 0, SkillPoints = 0 })).ToList();

        if (scattered.Count > 0 || update.QueueChanged)
        {
            SkillNotifications.QueueSaved(session, update.View.Queue);
            if (!update.View.State.Running)
            {
                SkillNotifications.QueuePaused(session);
            }
        }
        if (scattered.Count > 0 && dogma is not null)
        {
            await dogma.SkillsChangedAsync(session, update.CharacterId, update.Before);
        }
    }

    /// <summary>Tells the client the committed item change, consumed uses and new free SP balance in that order.</summary>
    public void AnnounceInjectedPoints(ClientSession session, ItemRow before, ItemRow after, long remaining, long nonDiminishingUses)
    {
        var differences = new List<KeyValuePair<PyValue, PyValue>>();
        if (after.LocationId != before.LocationId)
            differences.Add(new(new PyInt(3), InventoryWire.Id(before.LocationId)));
        if (after.Quantity != before.Quantity)
            differences.Add(new(new PyInt(9), InventoryWire.Id(before.Quantity)));
        if (differences.Count == 0) return;
        session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(after),
            new PyDict(differences), PyNone.Instance);
        if (nonDiminishingUses > 0)
            session.SendNotification("OnNonDiminishingInjectionsUsed", "charid", new PyInt(nonDiminishingUses));
        session.SendNotification("OnFreeSkillPointsChanged", "charid", new PyInt(remaining));
    }

    /// <summary>A queue was saved: the skill that gave way (when it changed), and the queue state for this character.</summary>
    public async Task AnnounceSavedAsync(ClientSession session, QueueSaved saved)
    {
        var update = saved.Update;
        Reschedule(update.CharacterId, update.AccountId, update.View);
        if (update.Rebased is { } rebased && update.RebaseChanged)
        {
            SkillNotifications.ServerSkillsChanged(session, await SkillEntriesAsync(update.CharacterId, [rebased], metadata: false), null, NowFileTime);
            await SyncDogmaAsync(session, update);
        }
        SkillNotifications.QueueSaved(session, update.View.Queue);
        if (saved.Paused)
        {
            SkillNotifications.QueuePaused(session);
        }
    }

    /// <summary>
    /// The learning attributes of a character changed (an implant plugged in or destroyed, a booster taken): the client is told the character's attributes
    /// and brain, then the running skill (rebased at the old rate) and the queue, as the reference orders it. A character not logged in is told nothing.
    /// </summary>
    public Task AnnounceLearningChangedAsync(long characterId, TrainingUpdate? update) =>
        AnnounceLearningChangedAsync(characterId, update, includeQueueBaseline: false);

    internal async Task AnnounceLearningChangedAsync(long characterId, TrainingUpdate? update, bool includeQueueBaseline)
    {
        if (sessions.Of(characterId) is not { } session)
        {
            return;
        }
        if (dogma is not null)
        {
            await dogma.CharacterChangedAsync(session, characterId);
        }
        if (update is not null)
        {
            // the queue is worked out again now: the change to the attributes is in force (the view the update carries was taken before it)
            var current = update with { View = await training.ViewAsync(characterId, update.AccountId) };
            if (includeQueueBaseline)
            {
                var line = current.View.Current;
                var baseline = current.View.Skills.FirstOrDefault(skill => skill.TypeId == line?.TypeId);
                current = current with
                {
                    Rebased = baseline is null ? null : SkillWire.AtQueueStart(baseline, line),
                    RebaseChanged = baseline is not null,
                };
            }
            await AnnounceRemappedAsync(session, current, withDogma: false);
        }
    }

    public async Task AnnounceRemappedAsync(ClientSession session, TrainingUpdate update, bool withDogma = true)
    {
        Reschedule(update.CharacterId, update.AccountId, update.View);
        if (update.Finished.Count > 0)
        {
            var finished = await SkillEntriesAsync(update.CharacterId, update.Finished);
            SkillNotifications.ServerSkillsChanged(session, finished, null, NowFileTime);
        }
        if (update.Rebased is { } rebased && update.RebaseChanged)
        {
            var changed = await SkillEntriesAsync(update.CharacterId, [rebased], metadata: false);
            SkillNotifications.ServerSkillsChanged(session, changed, null, NowFileTime);
        }
        if (withDogma && (update.Finished.Count > 0 || update.RebaseChanged))
            await SyncDogmaAsync(session, update);
        SkillNotifications.QueueSaved(session, update.View.Queue);
        if (!update.View.State.Running)
            SkillNotifications.QueuePaused(session);
        TellTheAccount(session, update.AccountId);
    }

    /// <summary>Training was stopped: the skill keeps the points it gained, and the client hears that the queue is paused.</summary>
    public async Task AnnounceStoppedAsync(ClientSession session, TrainingUpdate update, bool refreshAccount = true)
    {
        Reschedule(update.CharacterId, update.AccountId, update.View);
        if (update.Finished.Count > 0)
        {
            var finished = await SkillEntriesAsync(update.CharacterId, update.Finished);
            SkillNotifications.ServerSkillsChanged(session, finished, null, NowFileTime);
            SkillNotifications.QueueSaved(session, update.View.Queue);
        }
        if (update.Rebased is { } rebased)
        {
            SkillNotifications.ServerSkillsChanged(session, await SkillEntriesAsync(update.CharacterId, [rebased], metadata: false), "OnSkillQueuePausedServer", NowFileTime);
        }
        else
        {
            SkillNotifications.QueuePaused(session);
        }
        if (update.Rebased is not null || update.Finished.Count > 0)
            await SyncDogmaAsync(session, update, trainingAlreadySettled: true);
        if (refreshAccount)
            TellTheAccount(session, update.AccountId);
    }

    private async Task SyncDogmaAsync(ClientSession session, TrainingUpdate update, bool trainingAlreadySettled = false)
    {
        if (dogma is not null)
        {
            await dogma.SkillsChangedAsync(session, update.CharacterId, update.SkillsBefore, trainingAlreadySettled: trainingAlreadySettled);
        }
    }

    /// <summary>The account's extra queues changed without a request of one of its characters (a slot ran out): every client of the account is told.</summary>
    public void AnnounceExtraSlotsChanged(long accountId)
    {
        foreach (var session in sessions.OfUser(accountId))
        {
            SkillNotifications.MultipleCharactersTrainingUpdated(session);
        }
    }

    private void TellTheAccount(ClientSession caller, long accountId)
    {
        SkillNotifications.MultipleCharactersTrainingUpdated(caller);
        foreach (var other in sessions.OfUser(accountId).Where(s => !ReferenceEquals(s, caller)))
        {
            SkillNotifications.MultipleCharactersTrainingUpdated(other);
        }
    }

    /// <summary>Arms (or clears) the timer that settles the queue when its running line is due (a <see cref="LocalTimers"/> timer: what runs in this process for a logged-in character only).</summary>
    public void Reschedule(long characterId, long accountId, TrainingView view)
    {
        if (!schedule)
        {
            return;
        }
        if (view.Current?.End is not { } end)
        {
            _timers.Cancel(TimerKey(characterId));
            return;
        }
        var dueMs = Math.Clamp(((end - Py.FileTimeFromUnixMs(nowUnixMs())) / 10_000) + GraceMs, GraceMs, int.MaxValue - 1);
        _timers.Set(TimerKey(characterId), TimeSpan.FromMilliseconds(dueMs), () => FireAsync(characterId, accountId));
    }

    private async Task FireAsync(long characterId, long accountId)
    {
        try
        {
            if (await training.SettleAsync(characterId, accountId, maxFinished: 1) is null)
            {
                Reschedule(characterId, accountId, await training.ViewAsync(characterId, accountId)); // not due yet after all
            }
        }
        catch (Exception)
        {
            // A delayed retry must not replace a new deadline set by a concurrent queue edit.
            var key = TimerKey(characterId);
            if (sessions.Of(characterId) is not null && !_timers.IsSet(key))
                _timers.Set(key + ":retry", TimeSpan.FromSeconds(5), () =>
                    sessions.Of(characterId) is not null && !_timers.IsSet(key)
                        ? FireAsync(characterId, accountId) : Task.CompletedTask);
            throw; // LocalTimers logs the failure; the retry reads the authoritative queue again.
        }
    }
}
