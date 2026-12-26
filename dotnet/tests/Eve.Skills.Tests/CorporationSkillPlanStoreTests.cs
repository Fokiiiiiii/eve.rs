using Eve.Skills;

namespace Eve.Skills.Tests;

public sealed class CorporationSkillPlanStoreTests
{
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
