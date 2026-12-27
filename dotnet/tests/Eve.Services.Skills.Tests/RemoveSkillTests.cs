using Eve.Marshal;
using Eve.Services.Slash;
using Eve.Skills;

namespace Eve.Services.Skills.Tests;

/// <summary><c>/removeskill &lt;target&gt; &lt;skill|all&gt;</c> of the game master: the skill rows go, the words are the reference's.</summary>
public class RemoveSkillTests
{
    private static SkillCommands CommandsOf(Rig rig) => new(Rig.Catalog, rig.Characters, rig.Training, rig.Announcer, _ => null);

    [PgFact]
    public async Task A_skill_is_removed_and_the_pilot_is_told_and_a_second_removal_says_so()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        var commands = CommandsOf(rig);
        var (session, sink) = Rig.Session(character);
        await commands.GiveAsync(session, "me Gunnery 5", default);
        await commands.GiveAsync(session, "me Small Hybrid Turret 3", default);
        var told = sink.Sent.Count;

        Assert.Equal($"Removed Gunnery(3300) from character({character}).", await commands.RemoveAsync(session, "me Gunnery", default));
        Assert.Equal([new CharacterSkill(3301, 3, 8000)], await rig.Store.ForCharacterAsync(character));
        Assert.True(sink.Sent.Count > told);
        Assert.Equal($"character({character}) does not have Gunnery(3300).", await commands.RemoveAsync(session, "me 3300", default));
    }

    [PgFact]
    public async Task Removing_a_prerequisite_keeps_independent_training_and_preserves_points_of_the_displaced_skill()
    {
        var catalog = new SkillCatalog(
            [
                new SkillType(3300, "Gunnery", 255, "Gunnery", true, 1),
                new SkillType(3301, "Small Hybrid Turret", 255, "Gunnery", true, 1, Requirements: [new(3300, 1)]),
                new SkillType(3315, "Repair Systems", 1210, "Armor", true, 1, Requirements: [new(3301, 1)]),
                new SkillType(3402, "Science", 270, "Science", true, 1),
            ],
            new Dictionary<int, IReadOnlyList<StartingSkill>>());
        await using var rig = await Rig.CreateAsync(
            settings: new TrainingSettings { Attribute = (_, _) => 20 }, fixtureCatalog: catalog);
        var character = rig.CharacterId;
        var (session, sink) = Rig.Session(character);
        var commands = new SkillCommands(catalog, rig.Characters, rig.Training, rig.Announcer, _ => null);
        await rig.GrantAsync(character, (3300, 1, 250), (3301, 0, 0), (3315, 0, 0), (3402, 1, 300));
        Assert.IsType<QueueSaved>(await rig.Training.SaveQueueAsync(character, 34,
            [new(3301, 1), new(3300, 2), new(3315, 1), new(3301, 2), new(3402, 2)], true, [character]));
        rig.Wait(TimeSpan.FromMinutes(1));
        var before = await rig.Training.ViewAsync(character, 34);
        var displaced = Assert.Single(before.Skills, skill => skill.TypeId == 3301);
        Assert.True(displaced.SkillPoints > 0);

        await commands.RemoveAsync(session, "me 3300", default);

        var after = await rig.Training.ViewAsync(character, 34);
        Assert.True(after.State.Running);
        Assert.Equal(new QueueEntry(3402, 2), Assert.Single(after.State.Entries));
        Assert.Equal((long?)rig.Training.Now, after.State.ActiveStart);
        Assert.Equal([displaced, new CharacterSkill(3315, 0, 0), new CharacterSkill(3402, 1, 300)],
            await rig.Store.ForCharacterAsync(character));
        var notes = Notes.Of(sink);
        Assert.DoesNotContain(notes, note => note.Name == "OnSkillQueuePausedServer");
        var saved = Assert.Single(notes, note => note.Name == "OnNewSkillQueueSaved");
        var line = Assert.Single(Assert.IsType<PyList>(Assert.Single(saved.Args)).Items);
        Assert.Equal(3402, Notes.Number(Notes.Fields(line)["trainingTypeID"]));
    }

    [PgFact]
    public async Task All_removes_every_skill_row_and_what_cannot_be_done_is_answered_in_the_words_of_the_reference()
    {
        await using var rig = await Rig.CreateAsync();
        var character = rig.CharacterId;
        var commands = CommandsOf(rig);
        var (session, _) = Rig.Session(character);
        var (nobody, _) = Rig.Session(null);
        await commands.GiveAsync(session, "me all 4", default);
        var before = (await rig.Store.ForCharacterAsync(character)).Count;

        Assert.Equal($"Removed all skills from character({character}). Deleted {before} skill records.", await commands.RemoveAsync(session, "me all", default));
        Assert.Empty(await rig.Store.ForCharacterAsync(character));
        Assert.Equal($"character({character}) already has no skills.", await commands.RemoveAsync(session, "me all", default));
        Assert.Equal("Usage: /removeskill <target> <skill name|typeID|all>", await commands.RemoveAsync(session, "me", default));
        Assert.Equal("Select a character before using /removeskill me.", await commands.RemoveAsync(nobody, "me Gunnery", default));
        Assert.Equal("Character not found: Someone. Use me, a character ID, or an exact character name.", await commands.RemoveAsync(session, "Someone Gunnery", default));
        Assert.Equal("Skill not found: Piloting.", await commands.RemoveAsync(session, "me Piloting", default));
    }
}
