using Eve.Macho;
using Eve.Marshal;
using Eve.Skills;
using Npgsql;

namespace Eve.Services.Skills.Tests;

public sealed class SkillQueueContractTests
{
    [Fact]
    public void Queue_horizon_allows_a_skill_to_finish_after_the_cutoff()
    {
        const int typeId = 3300;
        const int nextTypeId = 3301;
        const long now = 1000;
        var catalog = Rig.Catalog;
        var skills = new Dictionary<int, CharacterSkill>
        {
            [typeId] = new(typeId, 0, 0),
            [nextTypeId] = new(nextTypeId, 0, 0),
        };
        double PointsPerMinute(SkillType _) => 100d * Training.TicksPerMinute / Training.MaxQueueTicks;
        QueueEntry first = new(typeId, 1);
        QueueEntry second = new(nextTypeId, 1);

        Assert.True(Training.Project(new QueueState([first], true, now), skills, catalog, PointsPerMinute, now)
            .EndTime > now + Training.MaxQueueTicks);
        Assert.Null(Training.Validate([first], skills, catalog, PointsPerMinute, now));
        Assert.Equal(QueueError.TooLong, Training.Validate([first, second], skills, catalog, PointsPerMinute, now));
    }

    [Fact]
    public void Queue_checks_prerequisites_for_an_untrained_skill_and_allows_resuming_a_partly_trained_skill()
    {
        const int prerequisite = 3300;
        const int skill = 3301;
        var catalog = new SkillCatalog([
            new SkillType(prerequisite, "Gunnery", 255, "Gunnery", true, 1),
            new SkillType(skill, "Small Hybrid Turret", 255, "Gunnery", true, 1, Requirements: [new(prerequisite, 1)]),
        ], new Dictionary<int, IReadOnlyList<StartingSkill>>());
        var skills = new Dictionary<int, CharacterSkill> { [skill] = new(skill, 0, 0) };
        QueueEntry[] entries = [new(skill, 1)];
        double PointsPerMinute(SkillType _) => 30;

        Assert.Equal(QueueError.BeforeRequirements, Training.Validate(entries, skills, catalog, PointsPerMinute, 1000));
        skills[skill] = new CharacterSkill(skill, 0, 1);
        Assert.Null(Training.Validate(entries, skills, catalog, PointsPerMinute, 1000));
    }

    [Fact]
    public async Task Save_abort_and_level_completion_keep_the_reference_notification_order()
    {
        await using var source = new NpgsqlDataSourceBuilder("Host=127.0.0.1;Database=unused;Username=unused").Build();
        var catalog = Rig.Catalog;
        var skills = new PgSkillStore(source, "skill_contract");
        var training = new CharacterTraining(source, catalog, skills, new PgTrainingStore(source, "skill_contract"), new TrainingSettings(), () => Rig.ClockMs);
        var sessions = new CharacterSessions();
        var announcer = new TrainingAnnouncer(training, catalog, sessions, null, () => Rig.ClockMs, schedule: false);
        var (session, sink) = Rig.Session(140_000_038);
        sessions.Enter(140_000_038, session);
        var line = new ProjectedEntry(0, 3300, 1, 0, 250, null, null, 30);
        var queued = new TrainingView(new QueueState([new QueueEntry(3300, 1)], false, null), [line], [], 0);
        var paused = new TrainingUpdate(140_000_038, 34, [], [], null, false, queued);

        await announcer.AnnounceSavedAsync(session, new QueueSaved(paused, Paused: true));
        Assert.Equal(
            ["OnNewSkillQueueSaved", "OnSkillQueuePausedServer"],
            Notes.Of(sink).Select(note => note.Name));

        Notes.Of(sink);
        await announcer.AnnounceStoppedAsync(session, paused);
        Assert.Equal(
            ["OnSkillQueuePausedServer", "OnMultipleCharactersTrainingUpdated"],
            Notes.Of(sink).Select(note => note.Name));

        Notes.Of(sink);
        var finished = new TrainingUpdate(
            140_000_038, 34, [new CharacterSkill(3300, 0, 0)], [new CharacterSkill(3300, 1, 250)], null, false,
            new TrainingView(QueueState.Empty, [], [new CharacterSkill(3300, 1, 250)], 250));
        await announcer.OnSettledAsync(finished);
        Assert.Equal(
            ["OnServerSkillsChanged", "OnNewSkillQueueSaved", "OnSkillQueuePausedServer"],
            Notes.Of(sink).Select(note => note.Name));
    }
}
