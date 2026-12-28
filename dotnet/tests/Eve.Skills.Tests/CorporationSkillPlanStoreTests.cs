using Eve.Skills;

namespace Eve.Skills.Tests;

public sealed class CorporationSkillPlanStoreTests
{
    [PgFact]
    public async Task Deleting_a_corporation_plan_clears_it_for_every_member_tracking_it()
    {
        await using var schema = await PgSchema.CreateAsync();
        const long corporationId = 98_000_001;
        const long first = 90000001;
        const long second = 90000002;
        const long outsider = 90000003;
        var personal = new PgSkillPlanStore(schema.Source, schema.Name);
        var corporation = new PgSkillPlanStore(schema.Source, schema.Name, corporationPlans: true);
        var tracked = await corporation.CreateAsync(corporationId, "Doctrine", "", [new(3300, 1)]);
        var other = await personal.CreateAsync(outsider, "Personal", "", [new(3300, 1)]);
        await personal.SetActiveAsync(outsider, other);
        await Assert.ThrowsAsync<SkillPlanException>(() => personal.SetActiveAsync(outsider, tracked, corporationId: corporationId + 1));
        await personal.SetActiveAsync(first, tracked, corporationId: corporationId);
        await personal.SetActiveAsync(second, tracked, corporationId: corporationId);
        Assert.Equal(tracked, await personal.ActiveAsync(first));
        Assert.Equal(tracked, await personal.ActiveAsync(second));

        await corporation.DeleteAsync(corporationId, tracked);
        var reopened = new PgSkillPlanStore(schema.Source, schema.Name);
        Assert.Equal(Guid.Empty, await reopened.ActiveAsync(first));
        Assert.Equal(Guid.Empty, await reopened.ActiveAsync(second));
        Assert.Equal(other, await reopened.ActiveAsync(outsider));
        Assert.Null(await corporation.GetAsync(corporationId, tracked));
        Assert.Null(await corporation.GetSharedAsync(tracked));
        await Assert.ThrowsAsync<SkillPlanException>(() => reopened.SetActiveAsync(first, tracked, corporationId: corporationId));
    }

    [PgFact]
    public async Task Certified_plan_tracking_survives_reopen_and_can_be_replaced_or_cleared()
    {
        await using var schema = await PgSchema.CreateAsync();
        const long character = 90_000_001;
        const long otherCharacter = 90_000_002;
        var certified = new Guid("00000000-0000-0000-0000-000000000004");
        var unknown = new Guid("00000000-0000-0000-0000-000000000005");
        var store = new PgSkillPlanStore(schema.Source, schema.Name);
        var personal = await store.CreateAsync(character, "Personal", "", []);
        await store.SetActiveAsync(character, personal);

        await store.SetActiveAsync(character, certified, certifiedPlans: new HashSet<Guid> { certified });
        var reopened = new PgSkillPlanStore(schema.Source, schema.Name);
        Assert.Equal(certified, await reopened.ActiveAsync(character));
        Assert.Equal(Guid.Empty, await reopened.ActiveAsync(otherCharacter));
        Assert.Equal([personal], await reopened.ListAsync(character));
        Assert.Null(await reopened.GetAsync(character, certified));
        await Assert.ThrowsAsync<SkillPlanException>(() =>
            reopened.SetActiveAsync(character, unknown, certifiedPlans: new HashSet<Guid> { certified }));
        Assert.Equal(certified, await reopened.ActiveAsync(character));

        await reopened.SetActiveAsync(character, personal);
        Assert.Equal(personal, await store.ActiveAsync(character));
        await reopened.SetActiveAsync(character, certified, certifiedPlans: new HashSet<Guid> { certified });
        await reopened.SetActiveAsync(character, Guid.Empty);
        Assert.Equal(Guid.Empty, await store.ActiveAsync(character));
    }

    [PgFact]
    public async Task Corporation_plans_share_storage_but_keep_ownership_and_milestones_separate()
    {
        await using var schema = await PgSchema.CreateAsync();
        const long owner = 98_000_001;
        var personal = new PgSkillPlanStore(schema.Source, schema.Name);
        var corporation = new PgSkillPlanStore(schema.Source, schema.Name, corporationPlans: true);
        var personalId = await personal.CreateAsync(owner, "Personal", "", []);
        var category = Guid.NewGuid();
        var corpId = await corporation.CreateAsync(owner, " Doctrine ", " Train together ", [new(3300, 1)], categoryId: category);
        var milestone = await corporation.CreateMilestoneAsync(owner, corpId, "Start", null, 3300, 1);

        Assert.Equal([personalId], await personal.ListAsync(owner));
        Assert.Null(await personal.GetSharedAsync(corpId));
        Assert.Null(await corporation.GetSharedAsync(personalId));
        Assert.Null(await corporation.GetAsync(owner + 1, corpId));
        Assert.Empty(await corporation.MilestonesAsync(owner + 1, corpId));
        await Assert.ThrowsAsync<SkillPlanException>(() => corporation.DeleteAsync(owner + 1, corpId));
        await Assert.ThrowsAsync<SkillPlanException>(() => corporation.DeleteMilestoneAsync(owner + 1, milestone));
        await Assert.ThrowsAsync<SkillPlanException>(() => personal.SetActiveAsync(owner, corpId));

        var restarted = new PgSkillPlanStore(schema.Source, schema.Name, corporationPlans: true);
        var summary = Assert.Single(await restarted.SummariesAsync(owner));
        Assert.Equal(corpId, summary.PlanId);
        Assert.Equal("Doctrine", summary.Name);
        Assert.Equal(category, summary.CategoryId);
        Assert.Equal(new SkillPlanRequirement(3300, 1), Assert.Single((await restarted.GetSharedAsync(corpId))!.Requirements));
        await restarted.UpdateAsync(owner, corpId, categoryId: Guid.Empty);
        Assert.Equal(Guid.Empty, (await restarted.GetAsync(owner, corpId))!.CategoryId);
        await restarted.SetMilestoneDescriptionAsync(owner, milestone, "Updated");
        Assert.Equal("Updated", Assert.Single(await restarted.MilestonesAsync(owner, corpId)).Description);

        await restarted.DeleteAsync(owner, corpId);
        Assert.Null(await corporation.GetSharedAsync(corpId));
        Assert.NotNull(await personal.GetAsync(owner, personalId));
    }
}
