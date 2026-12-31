using Eve.Inventory;
using Eve.Services.Core;
using Xunit;

namespace Eve.Host.Tests;

/// <summary>
/// Copying, invention and reactions over PostgreSQL and the pinned SDE: the install quote, the outputs at delivery, and the
/// facility rule for reactions. Blueprint 681 copies at 480 s per licensed run; 683 (a copy with 10 runs) invents 39581 from
/// Talocan skills (11442, 11454, 21790 at level 1) with the Esoteric Accelerant (21574: probability x1.2, +1 run, ME +2, TE +10);
/// 45732 is a reaction (360 s, Reactions 1) that makes 20 of 16672 from 100 of 16657 and 100 of 16661.
/// </summary>
public sealed class IndustryActivityPersistenceTests
{
    private const int Blueprint = 681;
    private const int CopyTime = 480;
    private const int InventionBlueprint = 683;
    private const int InventionProduct = 39581;
    private const int Accelerant = 21574;
    private const int ReactionBlueprint = 45732;
    private const int ReactionProduct = 16672;

    [PgFact]
    public async Task Six_SDE_recipes_match_independent_job_quotes_with_skills_hulls_and_rigs()
    {
        const int missileBlueprint = 811;
        await using var engineering = await IndustryRig.CreateAsync(solarSystemId: 30000142, costIndex: 0.05m);
        engineering.Structure = true;
        await engineering.SetAdjustedPrices([34, 35, 36, 582, 11550, 11478, 11399, 11558, 3828, 11533, 11534, 11540, 11552, 11544]);

        // SDE 3396210: Raitaru 35825 (2600, 2601, 2602) and the matching T1 rigs.
        var hull = IndustryBonuses.HullBonuses(new Dictionary<int, double> { [2600] = 0.99, [2601] = 0.97, [2602] = 0.85 });
        engineering.Bonuses =
        [
            .. hull,
            new(IndustryBonusKind.Time, IndustryRules.Manufacturing, 0.80, IndustryBonuses.SourceRig, CategoryId: 8, RigTypeId: 37150),
            new(IndustryBonusKind.Material, IndustryRules.Manufacturing, 0.98, IndustryBonuses.SourceRig, CategoryId: 8, RigTypeId: 37158),
            new(IndustryBonusKind.Time, IndustryRules.Copying, 0.80, IndustryBonuses.SourceRig, RigTypeId: 43893),
            new(IndustryBonusKind.Time, IndustryRules.ResearchMaterial, 0.80, IndustryBonuses.SourceRig, RigTypeId: 43883),
            new(IndustryBonusKind.Time, IndustryRules.ResearchTime, 0.80, IndustryBonuses.SourceRig, RigTypeId: 43889),
            new(IndustryBonusKind.Time, IndustryRules.Invention, 0.80, IndustryBonuses.SourceRig, RigTypeId: 43880),
        ];

        // At 10 ISK per material, the missile blueprint's value is (69 + 43 + 2) × 10.
        // Two runs use ME 5, the hull and the material rig. Industry III, Advanced Industry II, TE 10, hull and rig give 303.74784 seconds.
        // Base 2,280 gives index 111, facility tax 228 and SCC 91.
        await CheckAsync(engineering, missileBlueprint, IndustryRules.Manufacturing, 304, 111, 228, 430,
            new Dictionary<int, long> { [34] = 128, [35] = 80, [36] = 4 }, [(3380, 3), (3388, 2)], runs: 2, me: 5, te: 10);

        // 480 seconds for two licensed runs, scaled by Science III, Advanced Industry II, hull and rig.
        // Base 1,140 × 0.02 × 2 = 45.6, with index 2, tax 5 and SCC 2.
        await CheckAsync(engineering, missileBlueprint, IndustryRules.Copying, 261, 2, 5, 9,
            new Dictionary<int, long>(), [(3402, 3), (3388, 2)], licensedRuns: 2);

        // The next ME level and the next TE step both use 105 × 29/21 seconds before bonuses.
        // Base 1,140 × 0.02 × 29/21 gives index 2, tax 3 and the reduced SCC 1.
        await CheckAsync(engineering, missileBlueprint, IndustryRules.ResearchMaterial, 79, 2, 3, 6,
            new Dictionary<int, long>(), [(3409, 3), (3388, 2)], me: 1);
        await CheckAsync(engineering, missileBlueprint, IndustryRules.ResearchTime, 79, 2, 3, 6,
            new Dictionary<int, long>(), [(3403, 3), (3388, 2)], te: 2);

        // Invention uses 63,900 seconds and two of each datacore. The output blueprint's 776 manufacturing units
        // give base 7,760 × 0.02 = 155.2, with index 8, tax 16 and SCC 6.
        await CheckAsync(engineering, InventionBlueprint, IndustryRules.Invention, 40845, 8, 16, 30,
            new Dictionary<int, long> { [20416] = 2, [25887] = 2 },
            [(11442, 1), (11454, 1), (21790, 1), (3388, 2)], product: InventionProduct);

        await using var refinery = await IndustryRig.CreateAsync(solarSystemId: 30002813, costIndex: 0.05m);
        refinery.Structure = true;
        await refinery.SetAdjustedPrices([16657, 16661]);
        refinery.Bonuses =
        [
            .. IndustryBonuses.HullBonuses(new Dictionary<int, double> { [2721] = 0.75 }),
            new(IndustryBonusKind.Time, IndustryRules.Reaction, 0.80, IndustryBonuses.SourceRig, GroupId: 429, RigTypeId: 46484),
            new(IndustryBonusKind.Material, IndustryRules.Reaction, 0.98, IndustryBonuses.SourceRig, GroupId: 429, RigTypeId: 46486),
        ];
        // Tatara 35836 and the low-security composite rigs. Reactions III gives 360 × 0.88 × 0.75 × 0.8 seconds.
        // Base 2,000 gives index 100, tax 200 and SCC 80.
        await CheckAsync(refinery, ReactionBlueprint, IndustryRules.Reaction, 190, 100, 200, 380,
            new Dictionary<int, long> { [16657] = 98, [16661] = 98 }, [(45746, 3)], product: ReactionProduct);

        static async Task CheckAsync(IndustryRig rig, int type, int activity, int seconds, long indexedCost, long tax, long total,
            Dictionary<int, long> materials, (int TypeId, int Level)[] skills,
            int runs = 1, int licensedRuns = 1, int me = 0, int te = 0, int? product = null)
        {
            var owner = await rig.Owner();
            await rig.Grant(owner, skills);
            var copy = activity == IndustryRules.Invention;
            var blueprint = await rig.Give(owner, type, 1, blueprint: true, copy: copy, runs: copy ? 2 : -1, me: me, te: te);
            foreach (var (id, quantity) in materials)
                await rig.Give(owner, id, quantity + 1);

            var balance = await rig.Balance(owner);
            var job = await rig.Install(owner, blueprint, activity, blueprintType: type, copy: copy, runs: runs,
                licensedRuns: licensedRuns, productTypeId: product, quote: new(indexedCost, tax, seconds, materials));
            var row = await rig.JobRow(job);
            Assert.Equal(seconds, row.Seconds);
            Assert.Equal(total, row.Cost);
            Assert.Equal(balance - total, await rig.Balance(owner));
            foreach (var id in materials.Keys)
                Assert.Equal(1, await rig.Quantity(owner, id));
        }
    }

    [PgFact]
    public async Task Manufacturing_uses_expert_system_time_and_extra_slots_until_expiry()
    {
        const int missileBlueprint = 811;
        await using var rig = await IndustryRig.CreateAsync(expertSystems: true);
        var owner = await rig.Owner();
        await rig.Grant(owner, (3380, 1));
        await rig.Give(owner, 34, 69 * 3);
        await rig.Give(owner, 35, 43 * 3);
        await rig.Give(owner, 36, 2 * 3);
        var expiresAt = rig.Now + 60_000;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.ExpertStore.UpsertAsync(connection, transaction,
                new Eve.Skills.ExpertSystemEntry(owner, 81121, rig.Now, expiresAt, null, "test", rig.Now));
            await transaction.CommitAsync();
        }

        var first = await InstallAsync(252);
        var second = await InstallAsync(252);
        rig.Now = expiresAt;
        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => InstallAsync(288));
        Assert.Equal(IndustryJobValidationCode.SlotsFull, error.ValidationCode);

        await rig.Cancel(owner, first);
        await rig.Cancel(owner, second);
        await InstallAsync(288);

        async Task<long> InstallAsync(int seconds)
        {
            var blueprint = await rig.Give(owner, missileBlueprint, 1, blueprint: true);
            var job = await rig.Install(owner, blueprint, IndustryRules.Manufacturing, blueprintType: missileBlueprint,
                quote: new(null, 0, seconds, null));
            Assert.Equal(seconds, (await rig.JobRow(job)).Seconds);
            return job;
        }
    }

    [PgFact]
    public async Task Copying_uses_the_installed_implant_for_the_quote_and_deadline()
    {
        const int missileBlueprint = 811;
        const int scienceImplant = 27184;
        await using var rig = await IndustryRig.CreateAsync(loadDogma: true);
        var owner = await rig.Owner();
        await rig.Grant(owner, (3402, 5));
        var blueprint = await rig.Give(owner, missileBlueprint, 1, blueprint: true);
        await rig.Give(owner, scienceImplant, 1);
        var withoutImplant = await InstallAsync(180);
        await rig.Cancel(owner, withoutImplant);
        await rig.CreateItem(new NewItem(scienceImplant, owner, owner, Eve.Ships.PilotAugmentations.ImplantFlag, Singleton: true));
        await InstallAsync(171);

        async Task<long> InstallAsync(int seconds)
        {
            var job = await rig.Install(owner, blueprint, IndustryRules.Copying, blueprintType: missileBlueprint,
                quote: new(null, 0, seconds, null));
            Assert.Equal(seconds, (await rig.JobRow(job)).Seconds);
            Assert.Equal(rig.Now + seconds * 1000L,
                (await rig.Scheduler.FindAsync(IndustryReadyJobs.ReadyKind, IndustryReadyJobs.KeyFor(job)))?.RunAtMs);
            return job;
        }
    }

    [PgFact]
    public async Task Invention_counts_a_trained_zero_requirement_skill_in_the_saved_probability()
    {
        const int blueprint = 17651;
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var copy = await rig.Give(owner, blueprint, 1, blueprint: true, copy: true, runs: 2);
        await rig.Give(owner, 20412, 2);
        await rig.Give(owner, 20414, 2);
        await rig.Grant(owner, (11441, 4), (11455, 4));
        var untrained = await InstallAsync();
        Assert.Equal(0.38, await rig.Probability(untrained), 9);
        await rig.Cancel(owner, untrained);

        await rig.Grant(owner, (23121, 4));
        Assert.Equal(0.41, await rig.Probability(await InstallAsync()), 9);

        Task<long> InstallAsync() => rig.Install(owner, copy, IndustryRules.Invention, blueprintType: blueprint,
            copy: true, productTypeId: 41327);
    }

    [PgFact]
    public async Task Science_time_rounds_after_applying_the_character_and_then_the_facility()
    {
        await using var rig = await IndustryRig.CreateAsync();
        rig.Structure = true;
        var owner = await rig.Owner();
        await rig.Grant(owner, (3402, 5), (3388, 5));
        await CheckAsync(IndustryRules.Copying, 811, 0.85, 6502, licensedRuns: 50);

        owner = await rig.Owner();
        await rig.Grant(owner, (3403, 3), (3409, 3));
        await CheckAsync(IndustryRules.ResearchMaterial, 688, 0.7, 3748);
        await CheckAsync(IndustryRules.ResearchTime, 688, 0.7, 3748);

        async Task CheckAsync(int activity, int blueprintType, double roleBonus, int expected, int licensedRuns = 1)
        {
            rig.Bonuses = [new IndustryBonus(IndustryBonusKind.Time, activity, roleBonus, IndustryBonuses.SourceHull)];
            var blueprint = await rig.Give(owner, blueprintType, 1, blueprint: true);
            var job = await rig.Install(owner, blueprint, activity, blueprintType: blueprintType, licensedRuns: licensedRuns,
                quote: new(null, 0, expected, null));
            Assert.Equal(expected, (await rig.JobRow(job)).Seconds);
            await rig.Cancel(owner, job);
        }
    }

    [PgFact]
    public async Task Manufacturing_accepts_the_client_material_quote_at_the_rounding_boundary()
    {
        const int missileBlueprint = 805;
        await using var rig = await IndustryRig.CreateAsync();
        rig.Structure = true;
        rig.Bonuses = [new IndustryBonus(IndustryBonusKind.Material, IndustryRules.Manufacturing, 0.99, IndustryBonuses.SourceHull)];
        var owner = await rig.Owner();
        await rig.Grant(owner, (3380, 1));
        var blueprint = await rig.Give(owner, missileBlueprint, 1, blueprint: true, me: 5);
        var materials = new Dictionary<int, long> { [34] = 8662, [35] = 3325, [39] = 19 };
        foreach (var (type, quantity) in materials)
            await rig.Give(owner, type, quantity);

        await rig.Install(owner, blueprint, IndustryRules.Manufacturing, blueprintType: missileBlueprint,
            runs: 5, quote: new(null, 0, 0, materials));

        foreach (var type in materials.Keys)
            Assert.Equal(0, await rig.Quantity(owner, type));
    }

    [PgFact]
    public async Task Installation_wallet_journal_uses_the_activity_reference_and_job_id()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var pricedTypes = new HashSet<int> { 38, 16657, 16661 };
        foreach (var (typeId, activityName) in new[]
        {
            (Blueprint, "manufacturing"),
            (InventionProduct, "manufacturing"),
            (ReactionBlueprint, "reaction"),
        })
        {
            var data = Assert.Single(await rig.Sde.ReadAsync("blueprints", [typeId])).Doc;
            foreach (var material in data.GetProperty("activities").GetProperty(activityName)
                         .GetProperty("materials").EnumerateArray())
                pricedTypes.Add(material.GetProperty("typeID").GetInt32());
        }
        await rig.SetAdjustedPrices(pricedTypes);

        var manufacturingOwner = await rig.Owner();
        var manufacturingBlueprint = await rig.Give(manufacturingOwner, Blueprint, 1, blueprint: true);
        await rig.Give(manufacturingOwner, 38, 86);
        var manufacturingJob = await rig.Install(manufacturingOwner, manufacturingBlueprint, IndustryRules.Manufacturing);
        await AssertWalletReference(manufacturingOwner, manufacturingJob, 56);

        var timeResearchOwner = await rig.Owner();
        var timeResearchBlueprint = await rig.Give(timeResearchOwner, Blueprint, 1, blueprint: true);
        await rig.Grant(timeResearchOwner, (3388, 1));
        var timeResearchJob = await rig.Install(timeResearchOwner, timeResearchBlueprint, IndustryRules.ResearchTime);
        await AssertWalletReference(timeResearchOwner, timeResearchJob, 58);

        var materialResearchOwner = await rig.Owner();
        var materialResearchBlueprint = await rig.Give(materialResearchOwner, Blueprint, 1, blueprint: true);
        await rig.Grant(materialResearchOwner, (3388, 1));
        var materialResearchJob = await rig.Install(materialResearchOwner, materialResearchBlueprint, IndustryRules.ResearchMaterial);
        await AssertWalletReference(materialResearchOwner, materialResearchJob, 59);

        var copyingOwner = await rig.Owner();
        var copyingBlueprint = await rig.Give(copyingOwner, Blueprint, 1, blueprint: true);
        await rig.Grant(copyingOwner, (3388, 1));
        var copyingJob = await rig.Install(copyingOwner, copyingBlueprint, IndustryRules.Copying);
        await AssertWalletReference(copyingOwner, copyingJob, 60);

        var inventionOwner = await rig.Owner();
        var inventionBlueprint = await rig.Give(inventionOwner, InventionBlueprint, 1, blueprint: true, copy: true, runs: 1);
        await rig.Give(inventionOwner, 20416, 2);
        await rig.Give(inventionOwner, 25887, 2);
        await rig.Grant(inventionOwner, (3388, 1), (11442, 1), (11454, 1), (21790, 1));
        var inventionJob = await rig.Install(inventionOwner, inventionBlueprint, IndustryRules.Invention,
            blueprintType: InventionBlueprint, copy: true, productTypeId: InventionProduct);
        await AssertWalletReference(inventionOwner, inventionJob, 57);

        rig.Structure = true;
        var reactionOwner = await rig.Owner();
        var reactionBlueprint = await rig.Give(reactionOwner, ReactionBlueprint, 1, blueprint: true);
        await rig.Give(reactionOwner, 16657, 100);
        await rig.Give(reactionOwner, 16661, 100);
        await rig.Grant(reactionOwner, (45746, 1));
        var reactionJob = await rig.Install(reactionOwner, reactionBlueprint, IndustryRules.Reaction,
            blueprintType: ReactionBlueprint);
        await AssertWalletReference(reactionOwner, reactionJob, 135);

        async Task AssertWalletReference(long ownerId, long jobId, int refTypeId)
        {
            var entry = Assert.Single(await rig.JournalAsync(ownerId), item => item.ReferenceId == jobId);
            Assert.Equal(refTypeId, entry.RefTypeId);
            Assert.Equal(jobId, entry.ReferenceId);
            Assert.Null(entry.ReferenceType);
            Assert.Equal(ownerId, entry.CounterpartyId);
        }
    }

    [Theory]
    [InlineData(IndustryRules.Copying, 466)]
    [InlineData(IndustryRules.ResearchMaterial, 204)]
    [InlineData(IndustryRules.ResearchTime, 204)]
    [InlineData(IndustryRules.Invention, 61983)]
    public async Task Advanced_Industry_science_quote_matches_the_saved_deadline(int activity, int quotedSeconds)
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var invention = activity == IndustryRules.Invention;
        var type = invention ? InventionBlueprint : Blueprint;
        var blueprint = await rig.Give(owner, type, 1, blueprint: true, copy: invention, runs: 1);
        await rig.Grant(owner, (3388, 1));
        if (invention)
        {
            await rig.Give(owner, 20416, 2);
            await rig.Give(owner, 25887, 2);
            await rig.Grant(owner, (11442, 1), (11454, 1), (21790, 1));
        }

        var jobId = await rig.Install(owner, blueprint, activity, blueprintType: type, copy: invention,
            productTypeId: invention ? InventionProduct : null, quote: new(null, 0, quotedSeconds, null));

        Assert.Equal(quotedSeconds, (await rig.JobRow(jobId)).Seconds);
        var ready = await rig.Scheduler.FindAsync(IndustryReadyJobs.ReadyKind, IndustryReadyJobs.KeyFor(jobId));
        Assert.NotNull(ready);
        Assert.Equal(rig.Now + quotedSeconds * 1000L, ready.RunAtMs);
    }

    [PgFact]
    public async Task Invention_completion_removes_a_consumed_blueprint_copy_from_the_inventory_event()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var copy = await rig.Give(owner, InventionBlueprint, 1, blueprint: true, copy: true, runs: 1);
        await rig.Give(owner, 20416, 2);
        await rig.Give(owner, 25887, 2);
        await rig.Grant(owner, (11442, 1), (11454, 1), (21790, 1));
        var changes = new List<IndustryJobChangedEvent>();
        rig.Events.Subscribe("industry.copy.inventory-test", [IndustryJobEvents.Changed], (context, _) =>
        {
            changes.Add(context.Event.Payload<IndustryJobChangedEvent>()!);
            return Task.CompletedTask;
        });
        await rig.Events.PumpAsync();

        var job = await rig.Install(owner, copy, IndustryRules.Invention,
            blueprintType: InventionBlueprint, copy: true, productTypeId: InventionProduct);
        await rig.Events.PumpAsync();
        await rig.SetInventionRollSeed(job, 1);
        rig.Now += ((await rig.JobRow(job)).Seconds + 1) * 1000L;
        await rig.Complete(owner, job);
        await rig.Events.PumpAsync();

        var completed = Assert.Single(changes, change =>
            change.JobId == job && change.Status == IndustryReadyJobs.StatusDelivered);
        Assert.True(completed.BlueprintsChanged);
        Assert.Single(completed.OutputItemIds!);
        var completionInventoryChanges = Assert.IsType<IndustryJobInventoryChange[]>(completed.InventoryChanges);
        var removed = Assert.Single(completionInventoryChanges, item => item.After.ItemId == copy);
        Assert.Equal((0L, 0L, 0, 0L),
            (removed.After.OwnerId, removed.After.LocationId, removed.After.Flag, removed.After.Quantity));
        Assert.Equal((owner, rig.Station.Id, ItemFlags.Hangar, -2L),
            (removed.Before!.OwnerId, removed.Before.LocationId, removed.Before.Flag, removed.Before.Quantity));
        Assert.Null(await rig.ItemStore.GetAsync(copy));
    }

    [PgFact]
    public async Task Time_and_material_research_completion_publish_blueprint_refreshes()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var changes = new List<IndustryJobChangedEvent>();
        rig.Events.Subscribe("industry.research.blueprint-test", [IndustryJobEvents.Changed], (context, _) =>
        {
            changes.Add(context.Event.Payload<IndustryJobChangedEvent>()!);
            return Task.CompletedTask;
        });
        await rig.Events.PumpAsync();

        foreach (var activity in new[] { IndustryRules.ResearchTime, IndustryRules.ResearchMaterial })
        {
            var owner = await rig.Owner();
            var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
            await rig.Grant(owner, (3388, 1));
            var job = await rig.Install(owner, blueprint, activity);
            await rig.Events.PumpAsync();
            rig.Now += ((await rig.JobRow(job)).Seconds + 1) * 1000L;

            await rig.Complete(owner, job);
            await rig.Events.PumpAsync();

            var completed = Assert.Single(changes, change =>
                change.JobId == job && change.Status == IndustryReadyJobs.StatusDelivered);
            Assert.True(completed.BlueprintsChanged);
            Assert.Empty(completed.InventoryChanges!);
            var researched = await rig.Blueprint(blueprint);
            if (activity == IndustryRules.ResearchMaterial)
                Assert.True(researched.MaterialEfficiency > 0);
            else
                Assert.True(researched.TimeEfficiency > 0);
        }
    }

    [PgFact]
    public async Task Copying_charges_the_licensed_runs_and_delivers_one_copy_per_run_with_the_source_efficiencies()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var original = await rig.Give(owner, Blueprint, 1, blueprint: true, me: 4, te: 6);
        var changes = new List<IndustryJobChangedEvent>();
        rig.Events.Subscribe("industry.copy.delivery-test", [IndustryJobEvents.Changed], (context, _) =>
        {
            changes.Add(context.Event.Payload<IndustryJobChangedEvent>()!);
            return Task.CompletedTask;
        });
        await rig.Events.PumpAsync();
        var balanceBefore = await rig.Balance(owner);

        var jobId = await rig.Install(owner, original, IndustryRules.Copying, runs: 3, licensedRuns: 10);
        await rig.Events.PumpAsync();

        var high = await rig.HighSecurity();
        var expected = IndustryRules.Total(IndustryRules.CostParts(860 * IndustryRules.CostPercentage * 10 * 3, 0, 0.10, high, IndustryRules.Copying));
        var (status, cost, seconds) = await rig.JobRow(jobId);
        Assert.Equal(1, status);
        Assert.Equal(expected, cost);
        Assert.Equal(CopyTime * 10 * 3, seconds);
        Assert.Equal(balanceBefore - expected, await rig.Balance(owner));

        rig.Now += (CopyTime * 10 * 3 + 1) * 1000L;
        await rig.Complete(owner, jobId);
        await rig.Events.PumpAsync();

        var copies = (await rig.Items(owner, Blueprint)).Where(item => item.BlueprintCopy).ToList();
        Assert.Equal(3, copies.Count);
        Assert.All(copies, copy =>
        {
            Assert.Equal(10, copy.BlueprintRuns);
            Assert.Equal(4, copy.MaterialEfficiency);
            Assert.Equal(6, copy.TimeEfficiency);
        });
        Assert.False((await rig.Blueprint(original)).BlueprintLocked);
        var completed = Assert.Single(changes, change =>
            change.JobId == jobId && change.Status == IndustryReadyJobs.StatusDelivered);
        Assert.True(completed.BlueprintsChanged);
        Assert.Equal(3, completed.OutputItemIds!.Length);
    }

    [Fact]
    public async Task Copying_refuses_more_licensed_runs_than_the_blueprint_allows()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var original = await rig.Give(owner, Blueprint, 1, blueprint: true);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.Install(owner, original, IndustryRules.Copying, licensedRuns: 301));
        Assert.Equal(IndustryJobValidationCode.InvalidLicensedRuns, error.ValidationCode);
        Assert.Equal(0, await rig.JobCount());
    }

    [Fact]
    public async Task Invention_uses_the_decryptor_and_skills_and_delivers_the_outcome_of_the_seeded_rolls()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var copy = await rig.Give(owner, InventionBlueprint, 1, blueprint: true, copy: true, runs: 10);
        await rig.Give(owner, 20416, 8);
        await rig.Give(owner, 25887, 8);
        await rig.Give(owner, Accelerant, 4);
        await rig.Grant(owner, (11442, 1), (11454, 1), (21790, 1));

        var jobId = await rig.Install(owner, copy, IndustryRules.Invention, blueprintType: InventionBlueprint, copy: true,
            runs: 4, licensedRuns: 1, productTypeId: InventionProduct, optionalTypeId: Accelerant);

        // mean product probability 0.3 x (1 + 2 skills x 1/30 + Caldari Encryption Methods at 1/40, on the lower list) x decryptor 1.2 = 0.393
        var probability = await rig.Probability(jobId);
        Assert.Equal(0.393, probability, 9);
        var snapshot = System.Text.Json.Nodes.JsonNode.Parse(await rig.SnapshotJson(jobId))!;
        Assert.Equal(2, (int)snapshot["invention"]!["runs"]!);
        Assert.Equal(4, (int)snapshot["invention"]!["me"]!);
        Assert.Equal(14, (int)snapshot["invention"]!["te"]!);

        rig.Now += (63900L * 4 + 1) * 1000L;
        await rig.Complete(owner, jobId);

        var seed = BitConverter.ToInt32(Convert.FromBase64String((string)snapshot["rollSeed"]!), 0);
        var successes = IndustryRules.SuccessfulAttempts(4, probability, seed);
        var outputs = (await rig.Items(owner, InventionProduct)).Where(item => item.BlueprintCopy).ToList();
        Assert.Equal(successes, outputs.Count);
        Assert.All(outputs, output =>
        {
            Assert.Equal(2, output.BlueprintRuns);
            Assert.Equal(4, output.MaterialEfficiency);
            Assert.Equal(14, output.TimeEfficiency);
        });
        var remaining = (await rig.Items(owner, InventionBlueprint)).Single(item => item.BlueprintCopy);
        Assert.Equal(6, remaining.BlueprintRuns);
        Assert.Equal(0, await rig.Quantity(owner, Accelerant));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public async Task Invention_consumes_a_one_run_copy_on_success_and_failure(int seed, int expectedSuccesses)
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var copy = await rig.Give(owner, InventionBlueprint, 1, blueprint: true, copy: true, runs: 1);
        await rig.Give(owner, 20416, 2);
        await rig.Give(owner, 25887, 2);
        await rig.Grant(owner, (11442, 1), (11454, 1), (21790, 1));
        var jobId = await rig.Install(owner, copy, IndustryRules.Invention, blueprintType: InventionBlueprint, copy: true,
            productTypeId: InventionProduct);
        await rig.SetInventionRollSeed(jobId, seed);

        rig.Now += ((await rig.JobRow(jobId)).Seconds + 1) * 1000L;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(IndustryReadyJobs.StatusReady, (await rig.JobRow(jobId)).Status);
        await rig.Complete(owner, jobId);

        Assert.Equal(101, (await rig.JobRow(jobId)).Status);
        Assert.Equal((copy, (long)expectedSuccesses), await rig.JobResult(jobId));
        Assert.Empty(await rig.Items(owner, InventionBlueprint));
        var outputs = await rig.Items(owner, InventionProduct);
        if (expectedSuccesses == 0)
            Assert.Empty(outputs);
        else
            Assert.True(Assert.Single(outputs).BlueprintCopy);
    }

    [Fact]
    public async Task Time_research_takes_the_research_skill_bonus_per_level()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var original = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Grant(owner, (3403, 2));

        var jobId = await rig.Install(owner, original, IndustryRules.ResearchTime);

        // the time-efficiency research base is 210 s; the Research skill takes 5 percent per level: 210 x 0.9 = 189
        var (_, _, seconds) = await rig.JobRow(jobId);
        Assert.Equal(189, seconds);
    }

    [Fact]
    public async Task A_facility_beyond_the_distance_skill_is_refused_and_the_skill_extends_the_range()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var original = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, 38, 86);
        rig.InstallerSystem = await rig.NeighbourSystem();

        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Install(owner, original, IndustryRules.Manufacturing));
        Assert.Equal(0, await rig.JobCount());

        await rig.Grant(owner, (24268, 1));
        var jobId = await rig.Install(owner, original, IndustryRules.Manufacturing);
        Assert.Equal(1, (await rig.JobRow(jobId)).Status);
    }

    [Fact]
    public async Task Invention_refuses_an_original_blueprint()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var original = await rig.Give(owner, InventionBlueprint, 1, blueprint: true);
        await rig.Grant(owner, (11442, 1), (11454, 1), (21790, 1));

        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Install(owner, original, IndustryRules.Invention,
            blueprintType: InventionBlueprint, copy: false, productTypeId: InventionProduct));
    }

    [PgFact]
    public async Task Relic_invention_reserves_one_relic_per_attempt_and_delivers_the_selected_blueprint()
    {
        const int relic = 30187;
        const int product = 45706;
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var stack = await rig.Give(owner, relic, 3);
        await rig.Give(owner, 20114, 6);
        await rig.Give(owner, 20420, 6);
        await rig.Grant(owner, (3408, 1), (11449, 1), (30788, 1));
        var changes = new List<IndustryJobChangedEvent>();
        rig.Events.Subscribe("industry.relic.inventory-test", [IndustryJobEvents.Changed], (context, _) =>
        {
            changes.Add(context.Event.Payload<IndustryJobChangedEvent>()!);
            return Task.CompletedTask;
        });
        await rig.Events.PumpAsync();

        var job = await rig.Install(owner, stack, IndustryRules.Invention, blueprintType: relic, runs: 2,
            productTypeId: product, quote: new(null, 0, 3600 * 2, null));
        await rig.Events.PumpAsync();

        var (reserved, _) = await rig.JobResult(job);
        Assert.NotEqual(stack, reserved);
        Assert.Equal(1, (await rig.Blueprint(stack)).Quantity);
        Assert.True((await rig.Blueprint(reserved)).BlueprintLocked);
        Assert.Equal(2, (await rig.Blueprint(reserved)).Quantity);
        var installed = Assert.Single(changes);
        Assert.True(installed.BlueprintsChanged);
        var installedInventoryChanges = Assert.IsType<IndustryJobInventoryChange[]>(installed.InventoryChanges);
        var originalStack = Assert.Single(installedInventoryChanges, item => item.After.ItemId == stack);
        Assert.Equal(1L, originalStack.After.Quantity);
        Assert.Equal(3L, originalStack.Before!.Quantity);
        var reservedStack = Assert.Single(installedInventoryChanges, item => item.After.ItemId == reserved);
        Assert.Null(reservedStack.Before);
        Assert.Equal(2L, reservedStack.After.Quantity);
        Assert.Equal(0, await rig.Quantity(owner, 20114));
        Assert.Equal(0, await rig.Quantity(owner, 20420));
        await rig.SetInventionRollSeed(job, 1);
        var expected = IndustryRules.SuccessfulAttempts(2, await rig.Probability(job), 1);
        Assert.True(expected > 0);
        rig.Now += 7200_000L;

        await rig.Complete(owner, job);
        await rig.Events.PumpAsync();

        Assert.Equal((reserved, (long)expected), await rig.JobResult(job));
        Assert.Equal(1, (await rig.Blueprint(stack)).Quantity);
        Assert.Null(await rig.ItemStore.GetAsync(reserved));
        var results = await rig.Items(owner, product);
        Assert.Equal(expected, results.Count);
        Assert.All(results, item =>
        {
            Assert.True(item.BlueprintCopy);
            Assert.Equal(20, item.BlueprintRuns);
        });
        var completed = Assert.Single(changes, change => change.Status == IndustryReadyJobs.StatusDelivered);
        Assert.True(completed.BlueprintsChanged);
        var completedInventoryChanges = Assert.IsType<IndustryJobInventoryChange[]>(completed.InventoryChanges);
        var removedReserved = Assert.Single(completedInventoryChanges, item => item.After.ItemId == reserved);
        Assert.Equal((0L, 0L, 0, 0L),
            (removedReserved.After.OwnerId, removedReserved.After.LocationId, removedReserved.After.Flag, removedReserved.After.Quantity));
        Assert.Equal((owner, rig.Station.Id, ItemFlags.Hangar, 2L),
            (removedReserved.Before!.OwnerId, removedReserved.Before.LocationId,
                removedReserved.Before.Flag, removedReserved.Before.Quantity));
    }

    [Fact]
    public async Task A_reaction_is_refused_at_an_npc_station_and_runs_in_a_structure_for_the_formula_quote()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var formula = await rig.Give(owner, ReactionBlueprint, 1, blueprint: true);
        await rig.Give(owner, 16657, 100);
        await rig.Give(owner, 16661, 100);
        await rig.Grant(owner, (45746, 1));

        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Install(owner, formula, IndustryRules.Reaction, blueprintType: ReactionBlueprint));
        Assert.Equal(0, await rig.JobCount());

        rig.Structure = true;
        var jobId = await rig.Install(owner, formula, IndustryRules.Reaction, blueprintType: ReactionBlueprint);

        // item value 100 x 2 + 100 x 3 = 500 per run; the Reactions skill takes 4 percent of 360 s per level: 345.6, rounded to 346
        var high = await rig.HighSecurity();
        var expected = IndustryRules.Total(IndustryRules.CostParts(500, 0, 0.10, high, IndustryRules.Reaction));
        var (status, cost, seconds) = await rig.JobRow(jobId);
        Assert.Equal(1, status);
        Assert.Equal(expected, cost);
        Assert.Equal(346, seconds);
        Assert.Equal(0, await rig.Quantity(owner, 16657));
        Assert.Equal(0, await rig.Quantity(owner, 16661));

        rig.Now += 347_000L;
        await rig.Complete(owner, jobId);

        Assert.Equal(20, await rig.Quantity(owner, ReactionProduct));
        Assert.False((await rig.Blueprint(formula)).BlueprintLocked);
    }

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(1, 1, 3)]
    public async Task Concurrent_reaction_installs_share_the_Dogma_slot_limit(int mass, int advanced, int slots)
    {
        await using var rig = await IndustryRig.CreateAsync();
        rig.Structure = true;
        var owner = await rig.Owner();
        await rig.Grant(owner, (45746, 1), (45748, mass), (45749, advanced));
        await rig.Give(owner, 16657, 100 * (slots + 1));
        await rig.Give(owner, 16661, 100 * (slots + 1));
        var formulas = new List<long>();
        for (var i = 0; i <= slots; i++)
            formulas.Add(await rig.Give(owner, ReactionBlueprint, 1, blueprint: true));

        var results = await Task.WhenAll(formulas.Select(async formula =>
        {
            try
            {
                await rig.Install(owner, formula, IndustryRules.Reaction, blueprintType: ReactionBlueprint);
                return (IndustryJobValidationCode?)null;
            }
            catch (IndustryJobUserErrorException error)
            {
                return error.ValidationCode;
            }
        }));

        Assert.Equal(IndustryJobValidationCode.SlotsFull, Assert.Single(results.OfType<IndustryJobValidationCode>()));
        Assert.Equal(slots, await rig.JobCount());
        Assert.Equal(100, await rig.Quantity(owner, 16657));
    }
}
