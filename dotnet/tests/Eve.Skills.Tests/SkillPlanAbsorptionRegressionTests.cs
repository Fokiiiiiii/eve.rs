namespace Eve.Skills.Tests;

public sealed class SkillPlanAbsorptionRegressionTests
{
    private static SkillType Skill(int id, bool published = true, params SkillRequirement[] requirements) =>
        new(id, $"Synthetic {id}", 1, "local", published, 1, Requirements: requirements);

    private static SkillCatalog Catalog(params SkillType[] skills) =>
        new(skills, new Dictionary<int, IReadOnlyList<StartingSkill>>());

    private static (int SkillTypeId, int Level)[] Plan(SkillCatalog catalog, params SkillPlanRequirement[] requirements) =>
        SkillPlanCanonical.Canonicalize(requirements, catalog)
            .Select(r => (r.SkillTypeId, r.Level)).ToArray();

    [Fact]
    public void A_shared_prerequisite_keeps_the_highest_level_from_all_paths_and_root_order()
    {
        var catalog = Catalog(
            Skill(100, true, new SkillRequirement(200, 2), new SkillRequirement(201, 1)),
            Skill(200, true, new SkillRequirement(300, 1)),
            Skill(201, true, new SkillRequirement(300, 4)),
            Skill(300, true, new SkillRequirement(400, 2)),
            Skill(400));

        var actual = Plan(catalog, new SkillPlanRequirement(100, 2), new SkillPlanRequirement(200, 3), new SkillPlanRequirement(100, 5));

        Assert.Equal(new[]
        {
            (400, 1), (400, 2),
            (300, 1), (300, 2), (300, 3), (300, 4),
            (200, 1), (200, 2), (200, 3),
            (201, 1),
            (100, 1), (100, 2), (100, 3), (100, 4), (100, 5)
        }, actual);
    }

    [Fact]
    public void A_repeated_layered_graph_keeps_every_level_in_prerequisite_order()
    {
        const int depth = 16;
        var skills = new List<SkillType>(depth * 2);
        for (var layer = 0; layer < depth; layer++)
        {
            for (var branch = 0; branch < 2; branch++)
            {
                var id = 2 * layer + branch + 1;
                var requirements = layer == depth - 1
                    ? Array.Empty<SkillRequirement>()
                    : new[] { new SkillRequirement(2 * layer + 3, 1 + branch), new SkillRequirement(2 * layer + 4, 2 + branch) };
                skills.Add(Skill(id, true, requirements));
            }
        }

        var catalog = Catalog(skills.ToArray());
        var actual = Plan(catalog, new SkillPlanRequirement(1, 1), new SkillPlanRequirement(2, 3), new SkillPlanRequirement(1, 5));

        var expected = new List<(int, int)>();
        for (var layer = depth - 1; layer >= 0; layer--)
        {
            for (var level = 1; level <= (layer == 0 ? 5 : 2); level++)
                expected.Add((2 * layer + 1, level));
            for (var level = 1; level <= 3; level++)
                expected.Add((2 * layer + 2, level));
        }

        Assert.Equal(expected.ToArray(), actual);
        Assert.Equal(new[] { (depth * 2, 1) }, Plan(catalog, new SkillPlanRequirement(depth * 2, 1)));
    }

    [Fact]
    public void Cycles_finish_once_with_stable_order_and_do_not_absorb_unpublished_or_missing_skills()
    {
        var catalog = Catalog(
            Skill(1, true, new SkillRequirement(2, 2), new SkillRequirement(3, 1), new SkillRequirement(4, 5)),
            Skill(2, true, new SkillRequirement(1, 4), new SkillRequirement(3, 2), new SkillRequirement(99, 3)),
            Skill(3, true, new SkillRequirement(2, 1), new SkillRequirement(3, 2)),
            Skill(4, false, new SkillRequirement(5, 5)),
            Skill(5));

        var actual = Plan(catalog, new SkillPlanRequirement(1, 1), new SkillPlanRequirement(3, 1), new SkillPlanRequirement(4, 5), new SkillPlanRequirement(99, 3), new SkillPlanRequirement(5, 0));

        Assert.Equal(new[] { (3, 1), (3, 2), (2, 1), (2, 2), (1, 1), (1, 2), (1, 3), (1, 4) }, actual);
    }

    [Fact]
    public void Empty_and_single_skill_plans_keep_existing_clamp_and_per_call_state()
    {
        var catalog = Catalog(Skill(1), Skill(2, false));

        Assert.Empty(Plan(catalog));
        Assert.Empty(Plan(catalog, new SkillPlanRequirement(1, 0), new SkillPlanRequirement(-1, 5), new SkillPlanRequirement(2, 5), new SkillPlanRequirement(99, 5)));
        Assert.Equal(new[] { (1, 1), (1, 2), (1, 3), (1, 4), (1, 5) },
            Plan(catalog, new SkillPlanRequirement(1, 2), new SkillPlanRequirement(1, int.MaxValue), new SkillPlanRequirement(1, 1)));
        Assert.Equal(new[] { (1, 1) }, Plan(catalog, new SkillPlanRequirement(1, 1)));
    }
}
