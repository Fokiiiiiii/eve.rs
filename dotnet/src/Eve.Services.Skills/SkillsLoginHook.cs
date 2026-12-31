using Eve.Characters;
using Eve.Marshal;
using Eve.Skills;

namespace Eve.Services.Skills;

/// <summary>
/// After a character is chosen the reference sends one unchanged skill of the character in <c>OnServerSkillsChanged</c>.
/// The client answers it by refreshing its whole skill cache before applying the change, so that one notification is
/// what makes it load its skills. Training is settled first. Completions since the last logoff are then reported
/// in one summary, and later levels reach the session as they finish.
/// </summary>
public sealed class SkillsLoginHook(CharacterTraining training, SkillCatalog catalog, PgCharacterStore characters,
    CharacterSessions sessions, TrainingAnnouncer announcer, Func<long> nowUnixMs) : ICharacterEntryHook
{
    public async ValueTask OnCharacterEnteredAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        var account = session.UserId ?? 0;
        var view = await training.ViewAsync(characterId, account, cancellationToken);
        if (!session.DeferUntilNotificationCommit(() => sessions.Enter(characterId, session)))
            sessions.Enter(characterId, session);
        announcer.Reschedule(characterId, account, view);
        if (view.Skills.FirstOrDefault(s => catalog.Get(s.TypeId) is not null) is not { } first)
        {
            return;
        }
        session.SendNotification(
            "OnServerSkillsChanged",
            "charid",
            await announcer.SkillEntriesAsync(characterId, [SkillWire.AtQueueStart(first, view.Current)], view.InTraining,
                cancellationToken: cancellationToken),
            PyNone.Instance,
            new PyLong(Py.FileTimeFromUnixMs(nowUnixMs())));

        if ((await characters.GetAsync(characterId, cancellationToken))?.LastLogoffAt is not { } logoff)
            return;

        var since = logoff.UtcDateTime.ToFileTimeUtc();
        var owned = view.Skills.Select(skill => skill.TypeId).ToHashSet();
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        var history = await training.HistoryAsync(characterId, cancellationToken);
        foreach (var completed in history
            .Where(entry => entry.LogDate > since && entry.Level > 0 &&
                entry.EventType is (SkillEvents.TrainingComplete or SkillEvents.QueueTrainingCompleted))
            .GroupBy(entry => entry.TypeId)
            .OrderBy(group => group.Key))
        {
            if (!owned.Contains(completed.Key) || catalog.Get(completed.Key) is not { } type)
                continue;

            entries.Add(new(new PyInt(type.TypeId), Py.KeyVal(
                ("currentLevel", new PyInt(completed.Min(entry => entry.Level) - 1)),
                ("skillRank", new PyInt(type.Rank)),
                ("skillLevel", new PyInt(completed.Max(entry => entry.Level))))));
        }

        if (entries.Count > 0)
            session.SendNotification("OnLogonSkillsTrained", "charid", new PyDict(entries), PyBool.True);
    }

    public ValueTask OnCharacterLoggedOffAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        sessions.Leave(characterId, session);
        return ValueTask.CompletedTask;
    }
}
