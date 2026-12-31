using Eve.Corporations;
using Eve.Characters;
using Eve.Data;
using Eve.Events;
using Eve.Inventory;
using Eve.Market;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Core;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Xunit;

namespace Eve.Host.Tests;

/// <summary>
/// The industry install, completion and cancel path over PostgreSQL and the pinned SDE (blueprint 681 makes
/// product 165 from 86 units of material 38; the adjusted price of 38 is seeded at 10 ISK).
/// </summary>
public sealed class IndustryJobPersistenceTests
{
    private const int Blueprint = 681;
    private const int Material = 38;
    private const int Product = 165;
    private const int ManufacturingTimeSeconds = 600;

    [PgFact]
    public async Task Structure_tax_is_credited_once_to_the_facility_owner_on_install_and_replay()
    {
        await using var rig = await IndustryRig.CreateAsync(solarSystemId: 30000142);
        var founder = await rig.Owner(10_000_000m);
        var corporation = await rig.Corporation(founder);
        var owner = await rig.Owner();
        rig.Structure = true;
        rig.FacilityOwnerId = corporation;
        rig.ServiceTaxRates = new Dictionary<int, decimal> { [Eve.Structures.StructureServiceIds.ManufacturingBasic] = 0.10m };
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var payerBefore = await rig.Balance(owner);
        var recipientBefore = await rig.Balance(corporation);
        var job = await rig.Install(owner, blueprint, IndustryRules.Manufacturing, operationId: "facility-tax-replay");
        await rig.RestartAndRunDueAsync();
        Assert.Equal(job, await rig.Install(owner, blueprint, IndustryRules.Manufacturing, operationId: "facility-tax-replay"));
        Assert.Equal(recipientBefore + 86m, await rig.Balance(corporation));
        Assert.Equal(payerBefore - 120m, await rig.Balance(owner));
    }

    [PgFact]
    public async Task Batch_delivery_keeps_earlier_success_when_a_later_facility_is_offline()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        await rig.Grant(owner, (3387, 1));
        var firstBlueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        var secondBlueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 172);
        var first = await rig.Install(owner, firstBlueprint, IndustryRules.Manufacturing);
        var second = await rig.Install(owner, secondBlueprint, IndustryRules.Manufacturing);
        rig.OfflineFacilityId = rig.Station.Id + 1;
        await using (var command = rig.Source.CreateCommand($"UPDATE {rig.IndustrySchema}.jobs SET facility_id=$2 WHERE job_id=$1"))
        {
            command.Parameters.AddWithValue(second);
            command.Parameters.AddWithValue(rig.OfflineFacilityId.Value);
            await command.ExecuteNonQueryAsync();
        }
        rig.Now += (ManufacturingTimeSeconds + 1) * 1000L;
        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.CompleteMany(owner, first, second));
        Assert.Equal(IndustryReadyJobs.StatusDelivered, (await rig.JobRow(first)).Status);
        Assert.Equal(IndustryReadyJobs.StatusInstalled, (await rig.JobRow(second)).Status);
        Assert.False((await rig.Blueprint(firstBlueprint)).BlueprintLocked);
        Assert.True((await rig.Blueprint(secondBlueprint)).BlueprintLocked);
        Assert.Single(await rig.Items(owner, Product));
        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.CompleteMany(owner, first, second));
        Assert.Single(await rig.Items(owner, Product));
    }

    [PgFact]
    public async Task Install_publishes_partial_and_removed_material_changes_once_for_a_replayed_request()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        var consumed = await rig.Give(owner, Material, 50);
        var partial = await rig.Give(owner, Material, 60);
        var changes = new List<IndustryJobChangedEvent>();
        rig.Events.Subscribe("industry.install.inventory-test", [IndustryJobEvents.Changed], (context, _) =>
        {
            changes.Add(context.Event.Payload<IndustryJobChangedEvent>()!);
            return Task.CompletedTask;
        });
        await rig.Events.PumpAsync();

        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing,
            operationId: "install-material-notice");
        var replayedJobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing,
            operationId: "install-material-notice");

        Assert.Equal(jobId, replayedJobId);
        Assert.Empty(changes);
        Assert.Equal(24L, await rig.ItemQuantity(partial));
        Assert.Null(await rig.ItemStore.GetAsync(consumed));
        Assert.Equal(1, (await rig.Events.PumpAsync()).Delivered);

        var change = Assert.Single(changes);
        Assert.Equal(jobId, change.JobId);
        Assert.Equal(rig.Station.Id, change.FacilityId);
        var inventoryChanges = Assert.IsType<IndustryJobInventoryChange[]>(change.InventoryChanges);
        var removed = Assert.Single(inventoryChanges, item => item.After.ItemId == consumed);
        Assert.Equal((0L, 0L, 0, 0L),
            (removed.After.OwnerId, removed.After.LocationId, removed.After.Flag, removed.After.Quantity));
        Assert.Equal((owner, rig.Station.Id, ItemFlags.Hangar, 50L),
            (removed.Before!.OwnerId, removed.Before.LocationId, removed.Before.Flag, removed.Before.Quantity));
        var updated = Assert.Single(inventoryChanges, item => item.After.ItemId == partial);
        Assert.Equal(24L, updated.After.Quantity);
        Assert.Equal(60L, updated.Before!.Quantity);
    }

    [PgFact]
    public async Task Refused_install_publishes_no_inventory_change_event()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 85);
        var changes = new List<IndustryJobChangedEvent>();
        rig.Events.Subscribe("industry.install.refusal-test", [IndustryJobEvents.Changed], (context, _) =>
        {
            changes.Add(context.Event.Payload<IndustryJobChangedEvent>()!);
            return Task.CompletedTask;
        });
        await rig.Events.PumpAsync();

        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.Install(owner, blueprint, IndustryRules.Manufacturing));

        Assert.Equal(85, await rig.Quantity(owner, Material));
        Assert.Equal(0, await rig.JobCount());
        Assert.Equal(0, (await rig.Events.PumpAsync()).Delivered);
        Assert.Empty(changes);
    }

    [PgFact]
    public async Task Cancel_publishes_one_blueprint_refresh_and_repeating_it_publishes_nothing()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var changes = new List<IndustryJobChangedEvent>();
        rig.Events.Subscribe("industry.cancel.blueprint-test", [IndustryJobEvents.Changed], (context, _) =>
        {
            changes.Add(context.Event.Payload<IndustryJobChangedEvent>()!);
            return Task.CompletedTask;
        });
        await rig.Events.PumpAsync();

        var job = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);
        await rig.Events.PumpAsync();
        await rig.Cancel(owner, job);
        Assert.Equal(1, (await rig.Events.PumpAsync()).Delivered);
        await rig.Cancel(owner, job);

        Assert.Equal(0, (await rig.Events.PumpAsync()).Delivered);
        Assert.Equal(2, changes.Count);
        var cancelled = changes.Single(change => change.Status == 102);
        Assert.True(cancelled.BlueprintsChanged);
        Assert.Null(cancelled.InventoryChanges);
        Assert.False((await rig.Blueprint(blueprint)).BlueprintLocked);
    }

    [Theory]
    [InlineData(30000142, 0)]
    [InlineData(30100032, 43)]
    public async Task Industry_security_tax_debits_only_in_safe_security(int system, int securityTax)
    {
        await using var rig = await IndustryRig.CreateAsync(solarSystemId: system);
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var before = await rig.Balance(owner);

        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing,
            quote: new(null, 86, ManufacturingTimeSeconds, null));

        var baseCharge = IndustryRules.Total(IndustryRules.CostParts(860, 0, 0.10, false, IndustryRules.Manufacturing));
        Assert.Equal(baseCharge + securityTax, (await rig.JobRow(jobId)).Cost);
        Assert.Equal(before - baseCharge - securityTax, await rig.Balance(owner));
    }

    [PgFact]
    public async Task Command_carrier_install_uses_the_capital_service_tax()
    {
        const int typeId = 94073;
        await using var rig = await IndustryRig.CreateAsync(solarSystemId: 30000142);
        rig.Structure = true;
        rig.ServiceTaxRates = new Dictionary<int, decimal>
        {
            [Eve.Structures.StructureServiceIds.ManufacturingBasic] = 0.01m,
            [Eve.Structures.StructureServiceIds.ManufacturingCapital] = 0.20m,
        };
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, typeId, 1, blueprint: true);
        var recipe = Assert.Single(await rig.Sde.ReadAsync("blueprints", [typeId])).Doc
            .GetProperty("activities").GetProperty("manufacturing");
        foreach (var material in recipe.GetProperty("materials").EnumerateArray())
            await rig.Give(owner, material.GetProperty("typeID").GetInt32(), material.GetProperty("quantity").GetInt64());
        await rig.Grant(owner, recipe.GetProperty("skills").EnumerateArray().Select(skill =>
            (skill.GetProperty("typeID").GetInt32(), skill.GetProperty("level").GetInt32())).ToArray());
        await rig.SetAdjustedPrice(3828, 10);
        var before = await rig.Balance(owner);

        var job = await rig.Install(owner, blueprint, IndustryRules.Manufacturing, blueprintType: typeId,
            quote: new(null, 4000, 0, null));

        var cost = IndustryRules.Total(IndustryRules.CostParts(20_000, 0, 0.20, false, IndustryRules.Manufacturing));
        Assert.Equal(cost, (await rig.JobRow(job)).Cost);
        Assert.Equal(before - cost, await rig.Balance(owner));
    }

    [Fact]
    public async Task Job_reads_filter_owner_installer_and_completed_rows_in_storage()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner(10_000_000m);
        var other = await rig.Owner();
        var corporation = await rig.Corporation(owner);
        await rig.Fund(corporation, 1_000_000m);
        var completed = await InstallPersonalJob(owner);
        var unrelated = await InstallPersonalJob(other);
        rig.Now += (ManufacturingTimeSeconds + 1) * 1000L;
        await rig.Complete(owner, completed);
        var blueprint = await rig.Give(corporation, Blueprint, 1, blueprint: true);
        await rig.Give(corporation, Material, 86);
        var active = await rig.InstallForCorporation(owner, corporation, blueprint, IndustryRules.Manufacturing);

        await Check(new(IndustryJobReadKind.ByOwner, owner, false), []);
        await Check(new(IndustryJobReadKind.ByOwner, owner), [completed]);
        await Check(new(IndustryJobReadKind.ByOwner, other), [unrelated]);
        await Check(new(IndustryJobReadKind.ByOwner, corporation, false), [active]);
        await Check(new(IndustryJobReadKind.ByInstaller, owner, false), [active]);
        await Check(new(IndustryJobReadKind.ById, completed), [completed]);

        async Task<long> InstallPersonalJob(long pilot)
        {
            var personalBlueprint = await rig.Give(pilot, Blueprint, 1, blueprint: true);
            await rig.Give(pilot, Material, 86);
            return await rig.Install(pilot, personalBlueprint, IndustryRules.Manufacturing);
        }

        async Task Check(IndustryJobQuery query, long[] expected)
        {
            var actual = await rig.ReadJobIds(query);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task A_stale_tax_quote_leaves_the_wallet_materials_and_blueprint_untouched()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var balance = await rig.Balance(owner);

        var quote = new IndustryJobQuote(null, 85, ManufacturingTimeSeconds, new Dictionary<int, long> { [Material] = 86 });
        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.Install(owner, blueprint, IndustryRules.Manufacturing, quote: quote));
        Assert.Equal(IndustryJobValidationCode.MismatchTax, error.ValidationCode);
        Assert.Equal(balance, await rig.Balance(owner));
        Assert.Equal(86, await rig.Quantity(owner, Material));
        Assert.False((await rig.Blueprint(blueprint)).BlueprintLocked);
        Assert.Equal(0, await rig.JobCount());
        Assert.True(await rig.Install(owner, blueprint, IndustryRules.Manufacturing, quote: quote with { Tax = 86 }) > 0);
    }

    [Fact]
    public async Task Personal_station_jobs_reject_locations_outside_the_facility_without_side_effects()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var localBlueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        var remoteBlueprint = await rig.Give(owner, Blueprint, 1, blueprint: true, remote: true);
        await rig.Give(owner, Material, 86);
        await rig.Give(owner, Material, 86, remote: true);
        var balance = await rig.Balance(owner);

        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.Install(owner, localBlueprint, IndustryRules.Manufacturing, remoteOutput: true));
        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.Install(owner, localBlueprint, IndustryRules.Manufacturing, remoteInput: true));
        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.Install(owner, remoteBlueprint, IndustryRules.Manufacturing, remoteBlueprint: true));
        Assert.Equal(balance, await rig.Balance(owner));
        Assert.Equal(86, await rig.Quantity(owner, Material));
        Assert.Equal(86, await rig.Quantity(owner, Material, remote: true));
        Assert.Equal(0, await rig.JobCount());
        Assert.False((await rig.Blueprint(localBlueprint)).BlueprintLocked);
        Assert.False((await rig.Blueprint(remoteBlueprint)).BlueprintLocked);
        Assert.True(await rig.Install(owner, localBlueprint, IndustryRules.Manufacturing) > 0);
    }

    [Fact]
    public async Task Manufacturing_charges_consumes_locks_and_delivers_the_product_after_completion()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var balanceBefore = await rig.Balance(owner);

        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);

        var high = await rig.HighSecurity();
        var expected = IndustryRules.Total(IndustryRules.CostParts(86 * 10.0, 0, 0.10, high, IndustryRules.Manufacturing));
        var (status, cost, seconds) = await rig.JobRow(jobId);
        Assert.Equal(1, status);
        Assert.Equal(expected, cost);
        Assert.Equal(ManufacturingTimeSeconds, seconds);
        Assert.Equal(balanceBefore - expected, await rig.Balance(owner));
        Assert.Equal(0, await rig.Quantity(owner, Material));
        Assert.True((await rig.Blueprint(blueprint)).BlueprintLocked);

        rig.Now += (ManufacturingTimeSeconds + 1) * 1000L;
        await rig.Complete(owner, jobId);

        Assert.Equal(101, (await rig.JobRow(jobId)).Status);
        Assert.Equal(1, await rig.Quantity(owner, Product));
        Assert.False((await rig.Blueprint(blueprint)).BlueprintLocked);
    }

    [Fact]
    public async Task Manufacturing_consumes_the_last_run_of_a_blueprint_copy()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var copy = await rig.Give(owner, Blueprint, 1, blueprint: true, copy: true, runs: 1);
        await rig.Give(owner, Material, 86);
        var jobId = await rig.Install(owner, copy, IndustryRules.Manufacturing, copy: true);

        rig.Now += ((await rig.JobRow(jobId)).Seconds + 1) * 1000L;
        await rig.Complete(owner, jobId);

        Assert.Equal(101, (await rig.JobRow(jobId)).Status);
        Assert.Equal(1, await rig.Quantity(owner, Product));
        Assert.Empty(await rig.Items(owner, Blueprint));
    }

    [Fact]
    public async Task Delivered_jobs_do_not_block_deleting_their_blueprint()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);
        var error = await Assert.ThrowsAsync<Eve.Inventory.ItemLockedException>(() => rig.DeleteItem(blueprint));
        Assert.Equal("ITEM_LOCKED", error.Message);

        rig.Now += ((await rig.JobRow(jobId)).Seconds + 1) * 1000L;
        await rig.Scheduler.RunDueAsync();
        Assert.Equal(IndustryReadyJobs.StatusReady, (await rig.JobRow(jobId)).Status);
        error = await Assert.ThrowsAsync<Eve.Inventory.ItemLockedException>(() => rig.DeleteItem(blueprint));
        Assert.Equal("ITEM_LOCKED", error.Message);
        await rig.Complete(owner, jobId);
        Assert.False((await rig.Blueprint(blueprint)).BlueprintLocked);
        await rig.DeleteItem(blueprint);

        Assert.Empty(await rig.Items(owner, Blueprint));
        Assert.Equal(101, (await rig.JobRow(jobId)).Status);
        Assert.Equal((blueprint, 1L), await rig.JobResult(jobId));
    }

    [Fact]
    public async Task Alpha_clone_install_applies_the_client_clone_cost_modifier()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var before = await rig.Balance(owner);

        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing, alphaClone: true);

        var high = await rig.HighSecurity();
        var expected = IndustryRules.Total(IndustryRules.CostParts(86 * 10.0, 0, 0.10, high,
            IndustryRules.Manufacturing, alphaClone: true));
        Assert.Equal(expected, (await rig.JobRow(jobId)).Cost);
        Assert.Equal(before - expected, await rig.Balance(owner));
    }

    [Fact]
    public async Task Material_research_raises_material_efficiency_and_time_research_adds_two_per_run()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);

        var me = await rig.Install(owner, blueprint, IndustryRules.ResearchMaterial);
        rig.Now += 1_000_000;
        await rig.Complete(owner, me);
        var afterMe = await rig.Blueprint(blueprint);
        Assert.Equal(1, afterMe.MaterialEfficiency);
        Assert.Equal(0, afterMe.TimeEfficiency);

        var te = await rig.Install(owner, blueprint, IndustryRules.ResearchTime);
        rig.Now += 1_000_000;
        await rig.Complete(owner, te);
        var afterTe = await rig.Blueprint(blueprint);
        Assert.Equal(1, afterTe.MaterialEfficiency);
        Assert.Equal(2, afterTe.TimeEfficiency);
    }

    [PgFact]
    public async Task An_unknown_selected_product_type_remains_refused()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.Install(owner, blueprint, IndustryRules.Manufacturing, productTypeId: int.MaxValue));

        Assert.Equal(IndustryJobValidationCode.InvalidProduct, error.ValidationCode);
    }

    [Fact]
    public async Task Cancel_marks_the_job_cancelled_unlocks_the_blueprint_and_keeps_the_materials_consumed()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);
        var paid = await rig.Balance(owner);

        await rig.Cancel(owner, jobId);
        await rig.Cancel(owner, jobId);

        Assert.Equal(paid, await rig.Balance(owner));
        var entry = Assert.Single(await rig.JournalAsync(owner), row => row.ReferenceId == jobId);
        Assert.Equal(-(decimal)(await rig.JobRow(jobId)).Cost, entry.Amount);
        Assert.Equal(56, entry.RefTypeId);
        Assert.Equal(owner, entry.CounterpartyId);
        Assert.Equal("Industry job installation", entry.Reason);
        Assert.False((await rig.Blueprint(blueprint)).BlueprintLocked);
        await rig.DeleteItem(blueprint);

        Assert.Equal(102, (await rig.JobRow(jobId)).Status);
        Assert.Equal((blueprint, 0L), await rig.JobResult(jobId));
        Assert.Empty(await rig.Items(owner, Blueprint));
        Assert.Equal(0, await rig.Quantity(owner, Material));
    }

    [PgFact]
    public async Task Research_assembles_one_packaged_original_and_keeps_the_remaining_stack()
    {
        await using var rig = await IndustryRig.CreateAsync();
        foreach (var quantity in new[] { 1, 3 })
            await CheckStackAsync(quantity);

        async Task CheckStackAsync(int quantity)
        {
            var owner = await rig.Owner();
            var stackId = await rig.Give(owner, Blueprint, quantity);

            var jobId = await rig.Install(owner, stackId, IndustryRules.ResearchMaterial);
            var (installedId, _) = await rig.JobResult(jobId);
            Assert.Equal(quantity == 1, installedId == stackId);
            Assert.True((await rig.Blueprint(installedId)).BlueprintLocked);

            rig.Now += 1_000_000;
            await rig.Complete(owner, jobId);
            var researched = await rig.Blueprint(installedId);
            Assert.True(researched.Singleton);
            Assert.False(researched.BlueprintLocked);
            Assert.Equal(1, researched.MaterialEfficiency);
            if (quantity > 1)
            {
                var remaining = await rig.Blueprint(stackId);
                Assert.False(remaining.Singleton);
                Assert.Equal(quantity - 1, remaining.Quantity);
                Assert.Equal(0, remaining.MaterialEfficiency);
            }
        }
    }

    [Fact]
    public async Task An_assembled_item_is_never_consumed_as_material()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 85);
        var assembled = await rig.CreateItem(new NewItem(Material, owner, rig.Station.Id, ItemFlags.Hangar, 1, true));

        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Install(owner, blueprint, IndustryRules.Manufacturing));
        Assert.Equal(0, await rig.JobCount());

        await rig.Give(owner, Material, 1);
        await rig.Install(owner, blueprint, IndustryRules.Manufacturing);

        Assert.Equal((assembled, true), await rig.Items(owner, Material) is [var left] ? (left.Id, left.Singleton) : default);
    }

    [Theory]
    [InlineData(5_000)] // 5,000 runs of 10 minutes: the last one starts after more than 30 days
    [InlineData(1_000_001)]
    [InlineData(int.MaxValue)]
    public async Task Jobs_longer_than_the_client_allows_are_refused_without_side_effects(int runs)
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner(1_000_000_000_000m);
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 200_000_000_000);
        var balanceBefore = await rig.Balance(owner);

        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Install(owner, blueprint, IndustryRules.Manufacturing, runs: runs));

        Assert.Equal(0, await rig.JobCount());
        Assert.False((await rig.Blueprint(blueprint)).BlueprintLocked);
        Assert.Equal(balanceBefore, await rig.Balance(owner));
        Assert.Equal(200_000_000_000, await rig.Quantity(owner, Material));
    }

    [Fact]
    public async Task Insufficient_materials_refuse_the_install_without_charging_or_locking()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 85);
        var balanceBefore = await rig.Balance(owner);

        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Install(owner, blueprint, IndustryRules.Manufacturing));

        Assert.Equal(0, await rig.JobCount());
        Assert.False((await rig.Blueprint(blueprint)).BlueprintLocked);
        Assert.Equal(balanceBefore, await rig.Balance(owner));
        Assert.Equal(85, await rig.Quantity(owner, Material));
    }

    [Fact]
    public async Task A_second_manufacturing_job_is_refused_while_the_only_slot_is_busy()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var first = await rig.Give(owner, Blueprint, 1, blueprint: true);
        var second = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 172);
        await rig.Install(owner, first, IndustryRules.Manufacturing);

        await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Install(owner, second, IndustryRules.Manufacturing));
        Assert.Equal(1, await rig.JobCount());
    }

    [Fact]
    public async Task Reinstalling_a_blueprint_that_is_already_in_a_job_returns_blueprint_installed()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        await rig.Install(owner, blueprint, IndustryRules.Manufacturing, operationId: "blueprint-install-first");

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.Install(owner, blueprint, IndustryRules.Manufacturing, operationId: "blueprint-install-second"));

        Assert.Equal("IndustryValidationError", error.MessageKey);
        Assert.Equal(IndustryJobValidationCode.BlueprintInstalled, error.ValidationCode);
        Assert.Equal(1, await rig.JobCount());
    }

    [Fact]
    public async Task A_blueprint_at_another_facility_returns_blueprint_wrong_facility()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true, remote: true);
        await rig.Give(owner, Material, 86);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.Install(owner, blueprint, IndustryRules.Manufacturing, remoteBlueprint: true));

        Assert.Equal("IndustryValidationError", error.MessageKey);
        Assert.Equal(IndustryJobValidationCode.BlueprintWrongFacility, error.ValidationCode);
    }

    [Fact]
    public async Task A_blueprint_in_a_container_in_the_facility_hangar_can_be_installed()
    {
        await using var rig = await IndustryRig.CreateAsync(resolveIndustryLocations: true);
        var owner = await rig.Owner();
        var containerType = (await rig.Sde.ReadContainingAsync("types", "{\"groupID\":12}")).First();
        var containerFlag = IndustryRules.ContainerContentsFlag(containerType.Doc.GetProperty("groupID").GetInt32())
            ?? throw new InvalidOperationException("The SDE container group has no contents flag.");
        var container = await rig.CreateItem(new NewItem(
            checked((int)containerType.Key), owner, rig.Station.Id, ItemFlags.Hangar, 1, true));
        var blueprint = await rig.CreateItem(new NewItem(
            Blueprint, owner, container, containerFlag, 1, true));
        await rig.Give(owner, Material, 86);
        rig.IndustryLocations =
        [
            new IndustryJobLocation(rig.Station.Id, ItemFlags.Hangar,
                OwnerId: owner, CanView: true, CanTake: true),
            new IndustryJobLocation(rig.Station.Id, ItemFlags.Hangar, InventoryLocationId: container,
                OwnerId: owner, CanView: true, CanTake: true, InventoryFlagId: containerFlag),
        ];

        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);

        Assert.Equal(1, await rig.JobCount());
        Assert.Equal(IndustryReadyJobs.StatusInstalled, (await rig.JobRow(jobId)).Status);
    }

    [Fact]
    public async Task Completing_a_job_before_its_end_returns_industry_job_not_ready()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Complete(owner, jobId));

        Assert.Equal("IndustryJobNotReady", error.MessageKey);
    }

    [Fact]
    public async Task Completing_a_ready_status_job_before_its_end_returns_industry_job_not_ready()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);
        await rig.SetStatus(jobId, IndustryReadyJobs.StatusReady);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Complete(owner, jobId));

        Assert.Equal("IndustryJobNotReady", error.MessageKey);
    }

    [Fact]
    public async Task Completing_a_missing_or_another_pilots_job_returns_client_access_errors()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var other = await rig.Owner();
        var missingError = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Complete(owner, long.MaxValue));
        Assert.Equal("IndustryJobNotFound", missingError.MessageKey);

        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);

        var accessError = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Complete(other, jobId));

        Assert.Equal("IndustryJobAccessDenied", accessError.MessageKey);
    }

    [Fact]
    public async Task Completing_a_cancelled_job_returns_industry_job_already_completed()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);
        await rig.Cancel(owner, jobId);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Complete(owner, jobId));

        Assert.Equal("IndustryJobAlreadyCompleted", error.MessageKey);
    }

    [Fact]
    public async Task Completing_an_already_delivered_job_checks_access_before_returning_its_status()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);
        rig.Now += (ManufacturingTimeSeconds + 1) * 1000L;
        await rig.Complete(owner, jobId);

        var other = await rig.Owner();
        var denied = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Complete(other, jobId));
        Assert.Equal("IndustryJobAccessDenied", denied.MessageKey);
        var completed = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Complete(owner, jobId));
        Assert.Equal("IndustryJobAlreadyCompleted", completed.MessageKey);
    }

    [Fact]
    public async Task Cancelling_an_already_delivered_job_reports_that_it_cannot_be_cancelled()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);
        rig.Now += (ManufacturingTimeSeconds + 1) * 1000L;
        await rig.Complete(owner, jobId);

        await AssertCancellationRefusalAsync(rig, owner, jobId);
        Assert.Equal(IndustryReadyJobs.StatusDelivered, (await rig.JobRow(jobId)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_elapsed_job_remains_deliverable_when_cancelled_from_a_stale_view(bool schedulerRan)
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);
        rig.Now += (ManufacturingTimeSeconds + 1) * 1000L;
        if (schedulerRan)
            await rig.RestartAndRunDueAsync();

        await AssertCancellationRefusalAsync(rig, owner, jobId);
        Assert.Equal(schedulerRan ? IndustryReadyJobs.StatusReady : IndustryReadyJobs.StatusInstalled,
            (await rig.JobRow(jobId)).Status);

        await rig.Complete(owner, jobId);
        Assert.Equal(IndustryReadyJobs.StatusDelivered, (await rig.JobRow(jobId)).Status);
        Assert.NotEmpty(await rig.Items(owner, Product));
    }

    private static async Task AssertCancellationRefusalAsync(IndustryRig rig, long owner, long jobId)
    {
        var error = await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Cancel(owner, jobId));
        Assert.Equal("CustomNotify", error.Error.UserErrorMessage);
        var header = Assert.IsType<PyTuple>(Assert.IsType<PyObjectEx>(error.Error.Payload).Header);
        var values = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(header.Items[1]).Items[1]);
        Assert.Equal(new PyStr("That industry job can no longer be cancelled."), Assert.Single(values.Entries).Value);
    }

    [Fact]
    public async Task A_structure_rig_and_role_bonuses_scale_the_materials_and_the_time_of_its_jobs()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        rig.Structure = true;
        rig.Activities = new HashSet<int> { IndustryRules.Manufacturing };
        rig.Bonuses =
        [
            // A rig on the product's group (Clone, group 23): material -2 %, time -20 %.
            new IndustryBonus(IndustryBonusKind.Material, IndustryRules.Manufacturing, 0.98, IndustryBonuses.SourceRig, GroupId: 23, RigTypeId: 1),
            new IndustryBonus(IndustryBonusKind.Time, IndustryRules.Manufacturing, 0.8, IndustryBonuses.SourceRig, GroupId: 23, RigTypeId: 1),
            // A role bonus of an engineering complex: time -15 %, on every product.
            new IndustryBonus(IndustryBonusKind.Time, IndustryRules.Manufacturing, 0.85, IndustryBonuses.SourceHull),
            // A rig on another group (Cruiser, 26): it does not apply to this product.
            new IndustryBonus(IndustryBonusKind.Material, IndustryRules.Manufacturing, 0.5, IndustryBonuses.SourceRig, GroupId: 26, RigTypeId: 2),
        ];

        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);

        // 86 x 0.98 = 84.28, rounded up to 85 consumed; 600 s x 0.85 x 0.8 = 408 s.
        var (status, _, seconds) = await rig.JobRow(jobId);
        Assert.Equal(1, status);
        Assert.Equal(408, seconds);
        Assert.Equal(1, await rig.Quantity(owner, Material));
    }

    [Fact]
    public async Task A_rig_for_another_product_group_changes_neither_the_materials_nor_the_time()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        await rig.Give(owner, Material, 86);
        rig.Structure = true;
        rig.Activities = new HashSet<int> { IndustryRules.Manufacturing };
        rig.Bonuses =
        [
            new IndustryBonus(IndustryBonusKind.Material, IndustryRules.Manufacturing, 0.5, IndustryBonuses.SourceRig, GroupId: 26, RigTypeId: 2),
            new IndustryBonus(IndustryBonusKind.Time, IndustryRules.Manufacturing, 0.5, IndustryBonuses.SourceRig, GroupId: 26, RigTypeId: 2),
        ];

        var jobId = await rig.Install(owner, blueprint, IndustryRules.Manufacturing);

        var (_, _, seconds) = await rig.JobRow(jobId);
        Assert.Equal(ManufacturingTimeSeconds, seconds);
        Assert.Equal(0, await rig.Quantity(owner, Material));
    }
}

/// <summary>Every system and activity has the same index (the configured fallback, with nothing stored).</summary>
internal sealed class FixedCostIndexes(decimal rate) : IIndustryCostIndexSource
{
    public decimal Fallback => rate;

    public ValueTask<decimal> GetAsync(long solarSystemId, int activityId, CancellationToken cancellationToken) => ValueTask.FromResult(rate);

    public ValueTask<IReadOnlyDictionary<long, decimal>> GetActivityAsync(int activityId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyDictionary<long, decimal>>(new Dictionary<long, decimal>());
}

internal sealed class IndustryRig : IAsyncDisposable
{
    private const int BlueprintType = 681;
    private const int Material = 38;
    private readonly string[] _schemas;
    private readonly NpgsqlDataSource _source;
    private readonly Eve.Universe.Station _station;
    private readonly PgItemStore _items;
    private readonly WalletTransactions _wallets;
    private readonly PgWalletStore _walletStore;
    private readonly PgCharacterStore _characters;
    private readonly PgSkillStore _skills;
    private readonly SdeReader _sde;
    private readonly AdjustedPriceStore _prices;
    private readonly PersistenceIndustryJobOperations _operations;
    private readonly CorporationStore _corporations;
    private readonly CorporationOfficeStore _offices;

    private IndustryRig(
        NpgsqlDataSource source, SdeReader sde, StationCatalog stations, int? solarSystemId,
        bool resolveIndustryLocations, ExpertSystemCatalog? expertCatalog, Eve.Dogma.DogmaStatic? dogma, decimal costIndex)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        _schemas = ["ij_mk_" + id, "ij_ch_" + id, "ij_wa_" + id, "ij_in_" + id, "ij_sk_" + id,
                    "ij_co_" + id, "ij_sc_" + id, "ij_ev_" + id, "ij_id_" + id];
        _source = source;
        _sde = sde;
        _station = stations.All.First(station => solarSystemId is null || station.SolarSystemId == solarSystemId);
        _characters = new PgCharacterStore(source, _schemas[1]);
        _walletStore = new PgWalletStore(source, _schemas[2]);
        _wallets = new WalletTransactions(source, _schemas[2]);
        _items = new PgItemStore(source, _schemas[3]);
        _skills = new PgSkillStore(source, _schemas[4]);
        ExpertStore = new PgExpertSystemStore(source, _schemas[4]);
        var corporations = new CorporationStore(source, _characters, _walletStore, _wallets, _skills, () => Now, _schemas[5]);
        _corporations = corporations;
        _offices = new CorporationOfficeStore(source, _schemas[5]);
        var scheduler = new DurableScheduler(source, () => Now, null, _schemas[6]);
        var events = Events = new EventBus(source, scheduler, null, _schemas[7]);
        Scheduler = scheduler;
        ReadyJobs = new IndustryReadyJobs(source, _schemas[8], events, scheduler, () => Now);
        ReadyJobs.Register();
        _prices = new AdjustedPriceStore(source, _schemas[0]);
        var station = _station;
        Func<long, long, long, CancellationToken, ValueTask<IReadOnlyList<IndustryJobLocation>>>? locationResolver =
            resolveIndustryLocations
                ? (_, _, _, _) => ValueTask.FromResult(IndustryLocations)
                : null;
        _operations = new PersistenceIndustryJobOperations(
            source, _schemas[8], _items, _wallets, _skills, sde,
            new AdjustedPriceCache(_prices, null, () => Now), corporations, events, stations,
            (facilityId, stationId, systemId, characterId, token) => ValueTask.FromResult<PersistenceIndustryJobOperations.IndustryFacility?>(
                new PersistenceIndustryJobOperations.IndustryFacility(
                    facilityId, station.SolarSystemId, Structure ? FacilityOwnerId ?? station.OwnerId : station.OwnerId, 0.10m, 1d,
                    facilityId != OfflineFacilityId, null,
                    Structure ? null : new HashSet<int> { 14, 15 }, Structure ? Activities : null,
                     Structure ? Bonuses : null, Structure ? ServiceTaxRates : null)),
            new FixedCostIndexes(costIndex),
            (characterId, token) => ValueTask.FromResult<long?>(InstallerSystem ?? station.SolarSystemId),
            ReadyJobs,
            () => Now,
             resolveIndustryLocations: locationResolver,
             expertSystems: expertCatalog is null ? null : new ExpertSystems(expertCatalog, ExpertStore, () => Now),
             dogma: dogma);
    }

    public long Now { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public NpgsqlDataSource Source => _source;
    public PgItemStore ItemStore => _items;
    public SdeReader Sde => _sde;
    public CorporationStore Corporations => _corporations;
    public CorporationOfficeStore Offices => _offices;
    public PgExpertSystemStore ExpertStore { get; }
    public Station Station => _station;
    public string CorporationSchema => _schemas[5];
    public IReadOnlyList<IndustryJobLocation> IndustryLocations { get; set; } = [];

    /// <summary>The durable scheduler the readiness jobs wait in (the rig's host, before any restart).</summary>
    public DurableScheduler Scheduler { get; }
    public EventBus Events { get; }
    public string IndustrySchema => _schemas[8];
    public string SchedulerSchema => _schemas[6];
    public IReadOnlyDictionary<int, decimal>? ServiceTaxRates { get; set; }

    /// <summary>The readiness jobs of the rig's host.</summary>
    public IndustryReadyJobs ReadyJobs { get; }

    /// <summary>A restart of the host: a new scheduler and readiness service over the same schemas, which runs what is due.</summary>
    public async Task<int> RestartAndRunDueAsync()
    {
        var scheduler = new DurableScheduler(_source, () => Now, null, _schemas[6]);
        new IndustryReadyJobs(_source, _schemas[8], new EventBus(_source, scheduler, null, _schemas[7]), scheduler, () => Now).Register();
        return await scheduler.RunDueAsync();
    }

    /// <summary>When true the facility is an industry structure (no NPC station services); otherwise the NPC station with its Factory and Laboratory.</summary>
    public bool Structure { get; set; }
    public long? FacilityOwnerId { get; set; }
    public long? OfflineFacilityId { get; set; }

    /// <summary>The activities of a structure (what its online services run); null means every activity.</summary>
    public IReadOnlySet<int>? Activities { get; set; }

    /// <summary>The rig and role bonuses of the structure (used when Structure is set).</summary>
    public IReadOnlyList<IndustryBonus>? Bonuses { get; set; }

    /// <summary>The installer's current solar system; null means the station's own system (zero jumps).</summary>
    public long? InstallerSystem { get; set; }

    /// <summary>A system one stargate jump from the station's system.</summary>
    public async Task<long> NeighbourSystem()
    {
        var gates = await _sde.ReadContainingAsync("mapStargates", $"{{\"solarSystemID\": {_station.SolarSystemId}}}");
        return gates[0].Doc.GetProperty("destination").GetProperty("solarSystemID").GetInt64();
    }

    public static async Task<IndustryRig> CreateAsync(
        bool includeOffices = false, int? solarSystemId = null, bool resolveIndustryLocations = false,
        bool expertSystems = false, bool loadDogma = false, decimal costIndex = 0m)
    {
        var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        IndustryRig? rig = null;
        try
        {
            var sde = HostTestDatabase.Catalogs.Reader(source);
            var stations = await HostTestDatabase.StationsAsync(sde);
            rig = new IndustryRig(source, sde, stations, solarSystemId, resolveIndustryLocations,
                expertSystems ? await ExpertSystemCatalog.LoadAsync(sde) : null,
                loadDogma ? await Eve.Dogma.DogmaStatic.LoadAsync(sde) : null, costIndex);
            await MarketStore.MigrateAsync(source, rig._schemas[0]);
            await PgCharacterStore.MigrateAsync(source, rig._schemas[1]);
            await PgWalletStore.MigrateAsync(source, rig._schemas[2]);
            await PgItemStore.MigrateAsync(source, rig._schemas[3]);
            await PgSkillStore.MigrateAsync(source, rig._schemas[4]);
            await CorporationStore.MigrateAsync(source, rig._schemas[5]);
            if (includeOffices)
                await CorporationOfficeStore.MigrateAsync(source, rig._schemas[5]);
            await DurableScheduler.MigrateAsync(source, rig._schemas[6]);
            await EventBus.MigrateAsync(source, rig._schemas[7]);
            await Migrations.ApplyAsync(source, rig._schemas[8],
                [IndustryJobsSchema.Jobs(rig._schemas[3]), IndustryJobsSchema.BlueprintHistory(rig._schemas[3]),
                    IndustryJobsSchema.DeliveredStatus(), IndustryJobsSchema.StructureService()]);
            await rig._prices.ReplaceAsync([new AdjustedPriceRow(Material, 10.0, 10.0), new AdjustedPriceRow(16657, 2.0, 2.0), new AdjustedPriceRow(16661, 3.0, 3.0)], rig.Now);
            return rig;
        }
        catch
        {
            if (rig is null)
                await source.DisposeAsync();
            else
                await rig.DisposeAsync();
            throw;
        }
    }

    public Task SetAdjustedPrice(int typeId, double price) =>
        _prices.ReplaceAsync([new AdjustedPriceRow(typeId, price, price)], Now);

    public Task SetAdjustedPrices(IEnumerable<int> typeIds) =>
        _prices.ReplaceAsync(typeIds.Distinct().Select(typeId => new AdjustedPriceRow(typeId, 10d, 10d)).ToArray(), Now);

    public async Task<long> Owner(decimal isk = 1_000_000m)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var id = await _characters.InsertAsync(c, tx, new NewCharacter(1, "Industrialist " + Guid.NewGuid().ToString("N")[..8], 0, 1, 1, 1, 11, 1376, 1000044, null,
            _station.Id, _station.SolarSystemId, _station.ConstellationId, _station.RegionId, null, null));
        await _walletStore.OpenAsync(c, tx, id, isk, 0);
        await tx.CommitAsync();
        return id;
    }

    public async Task<long> Give(long owner, int typeId, long quantity, bool blueprint = false, bool copy = false, int runs = -1, int me = 0, int te = 0, bool remote = false)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var id = blueprint
            ? await _items.CreateAsync(c, tx, new NewItem(typeId, owner, remote ? _station.Id + 1 : _station.Id, ItemFlags.Hangar, 1, true,
                BlueprintCopy: copy, BlueprintRuns: runs, MaterialEfficiency: me, TimeEfficiency: te))
            : await _items.CreateAsync(c, tx, new NewItem(typeId, owner, remote ? _station.Id + 1 : _station.Id, ItemFlags.Hangar, quantity));
        await tx.CommitAsync();
        return id;
    }

    public async Task<long> CreateItem(NewItem item)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await _items.CreateAsync(connection, transaction, item);
        await transaction.CommitAsync();
        return id;
    }

    public async Task<CorporationOffice> RentOffice(long corporationId, long officeFolderId)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var station = new CorporationOfficeStation(_station.Id, _station.TypeId, _station.OwnerId,
            _station.SolarSystemId, 0d);
        var office = await _offices.RentAsync(connection, transaction, corporationId, officeFolderId,
            station, CorporationOfficeStore.MinimumRentIsk, Now, creditorId: _station.OwnerId);
        await transaction.CommitAsync();
        return office;
    }

    public async Task SetCorporationRoles(long characterId, long roles, long rolesAtHq)
    {
        await using (var connection = await _source.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
            $"UPDATE {_schemas[5]}.members SET roles=$2,roles_hq=$3 WHERE character_id=$1", connection))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = characterId });
            command.Parameters.Add(new NpgsqlParameter { Value = roles });
            command.Parameters.Add(new NpgsqlParameter { Value = rolesAtHq });
            if (await command.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("The industry test corporation member was not found.");
        }
        await using var connectionForSuspension = await _source.OpenConnectionAsync();
        await using var suspend = new NpgsqlCommand(
            $"UPDATE {_schemas[5]}.corporations SET ceo_roles_suspended=true WHERE ceo_id=$1", connectionForSuspension);
        suspend.Parameters.Add(new NpgsqlParameter { Value = characterId });
        if (await suspend.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("The industry test corporation CEO was not found.");
    }

    public async Task<long> Install(long owner, long blueprintId, int activityId, int blueprintType = BlueprintType, bool copy = false,
        int runs = 1, int licensedRuns = 1, int? productTypeId = null, int? optionalTypeId = null, bool alphaClone = false, bool remoteInput = false, bool remoteOutput = false, bool remoteBlueprint = false, IndustryJobQuote? quote = null,
        string? operationId = null)
    {
        var job = new IndustryJobInstallSubmission(
            activityId, blueprintId, blueprintType, copy, remoteBlueprint ? _station.Id + 1 : _station.Id, ItemFlags.Hangar,
            _station.Id, owner, _station.SolarSystemId, _station.Id,
            new IndustryJobLocation(remoteInput ? _station.Id + 1 : _station.Id, ItemFlags.Hangar), new IndustryJobLocation(remoteOutput ? _station.Id + 1 : _station.Id, ItemFlags.Hangar),
            runs, licensedRuns, productTypeId, optionalTypeId, null, new IndustryJobWallet(owner, 1000), Quote: quote, IsAlphaClone: alphaClone);
        var request = new IndustryJobInstallRequest(
            new IndustryJobOperationContext(new IndustryJobActor(owner, 0, 0, 1000), operationId ?? "op-" + Guid.NewGuid().ToString("N")), job);
        return await _operations.InstallJobAsync(request, default);
    }

    public async Task SetStatus(long jobId, int status)
    {
        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schemas[8]}.jobs SET status=$2 WHERE job_id=$1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = jobId });
        command.Parameters.Add(new NpgsqlParameter { Value = status });
        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("The industry test job was not found.");
    }

    /// <summary>A corporation founded by a character with Corporation Management I; its wallet is open and empty.</summary>
    public async Task<long> Corporation(long founder)
    {
        var management = (await _sde.ReadTypeSummariesAsync()).Single(type =>
            type.Published && type.Name == "Corporation Management");
        await Grant(founder, (management.TypeId, 1));
        return (await _corporations.CreateAsync(founder,
            new NewCorporation("Industry Corp", "INDC", "", "", 0m), "found-" + Guid.NewGuid().ToString("N"))).Id;
    }

    /// <summary>A character who is a member of the corporation with the given role bits (a non-director member).</summary>
    public async Task<long> Member(long corporation, long roles)
    {
        var character = await Owner();
        await using var c = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {_schemas[5]}.members (character_id, corporation_id, started_ms, roles) VALUES ($1, $2, 0, $3)", c);
        command.Parameters.Add(new NpgsqlParameter { Value = character });
        command.Parameters.Add(new NpgsqlParameter { Value = corporation });
        command.Parameters.Add(new NpgsqlParameter { Value = roles });
        await command.ExecuteNonQueryAsync();
        return character;
    }

    /// <summary>Pays ISK into the corporation's wallet (the account it pays jobs from).</summary>
    public async Task Fund(long corporation, decimal isk)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await _wallets.AdjustAsync(c, tx, corporation, isk, 1000125, 39, "test funding", Now, "fund-" + Guid.NewGuid().ToString("N"));
        await tx.CommitAsync();
    }

    /// <summary>A corporation job installed by a member: the member is the installer, the corporation owns the blueprint and pays.</summary>
    public async Task<long> InstallForCorporation(long member, long corporation, long blueprintId, int activityId, int runs = 1,
        int outputFlag = 115, bool resolveOwnerFromBlueprint = false)
    {
        var job = new IndustryJobInstallSubmission(
            activityId, blueprintId, BlueprintType, false, _station.Id, ItemFlags.Hangar,
            _station.Id, resolveOwnerFromBlueprint ? 0 : corporation, _station.SolarSystemId, _station.Id,
            new IndustryJobLocation(_station.Id, ItemFlags.Hangar), new IndustryJobLocation(_station.Id, outputFlag),
            runs, 1, null, null, null, new IndustryJobWallet(corporation, 1000));
        var request = new IndustryJobInstallRequest(
            new IndustryJobOperationContext(new IndustryJobActor(member, corporation, 0, 1000), "op-" + Guid.NewGuid().ToString("N")), job);
        return await _operations.InstallJobAsync(request, default);
    }

    public Task CompleteMany(long owner, params long[] jobIds)
    {
        var context = new IndustryJobOperationContext(new IndustryJobActor(owner, 0, 0, 1000), "complete-batch");
        return _operations.CompleteManyJobsAsync(new IndustryJobBatch(context,
            jobIds.Select(id => new IndustryJobAction(context, id, _station.SolarSystemId)).ToArray()), default).AsTask();
    }

    public Task Complete(long owner, long jobId, long corporation = 0) =>
        _operations.CompleteJobAsync(new IndustryJobAction(
            new IndustryJobOperationContext(new IndustryJobActor(owner, corporation, 0, 1000), "complete-" + jobId), jobId, _station.SolarSystemId), default).AsTask();

    public Task Cancel(long owner, long jobId, long corporation = 0) =>
        _operations.CancelJobAsync(new IndustryJobAction(
            new IndustryJobOperationContext(new IndustryJobActor(owner, corporation, 0, 1000), "cancel-" + jobId), jobId, _station.SolarSystemId), default).AsTask();

    /// <summary>The items of a type in the station hangar that the owner holds (the outputs and inputs of the jobs).</summary>
    public async Task<List<Item>> Items(long owner, int typeId)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var items = await _items.LockInLocationAsync(c, tx, _station.Id, owner, ItemFlags.Hangar, [typeId]);
        await tx.CommitAsync();
        return items.Where(item => item.TypeId == typeId).ToList();
    }

    /// <summary>Grants skills at the given levels (the skill points are the level's minimum).</summary>
    public async Task Grant(long owner, params (int TypeId, int Level)[] skills)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await _skills.GrantAsync(c, tx, owner, skills.Select(skill => new CharacterSkill(skill.TypeId, skill.Level, 0)).ToArray());
        await tx.CommitAsync();
    }

    /// <summary>The job's stored activity snapshot, as JSON.</summary>
    public async Task<string> SnapshotJson(long jobId)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT activity_snapshot::text FROM {_schemas[8]}.jobs WHERE job_id = $1", c);
        command.Parameters.Add(new NpgsqlParameter { Value = jobId });
        return (string)(await command.ExecuteScalarAsync())!;
    }

    public async Task SetInventionRollSeed(long jobId, int seed)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"""
            UPDATE {_schemas[8]}.jobs
               SET activity_snapshot = jsonb_set(activity_snapshot, ARRAY['rollSeed'], to_jsonb($2::text))
             WHERE job_id = $1
            """, c);
        command.Parameters.Add(new NpgsqlParameter { Value = jobId });
        command.Parameters.Add(new NpgsqlParameter { Value = Convert.ToBase64String(BitConverter.GetBytes(seed)) });
        await command.ExecuteNonQueryAsync();
    }

    public async Task<(long BlueprintId, long SuccessfulRuns)> JobResult(long jobId)
    {
        var jobs = (await _operations.ReadJobsAsync(default))!["jobs"]!;
        var job = jobs[jobId.ToString(System.Globalization.CultureInfo.InvariantCulture)]!;
        return (job["blueprintID"]!.GetValue<long>(), job["successfulRuns"]!.GetValue<long>());
    }

    public async Task<long[]> ReadJobIds(IndustryJobQuery query)
    {
        var table = (await _operations.ReadJobsAsync(query, default))!;
        return table["jobs"]!.AsObject().Select(entry => entry.Value!["jobID"]!.GetValue<long>()).ToArray();
    }

    public async Task DeleteItem(long itemId)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        await _items.DeleteAsync(c, tx, itemId);
        await tx.CommitAsync();
    }

    /// <summary>The job's probability, as stored at install.</summary>
    public async Task<double> Probability(long jobId)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT probability FROM {_schemas[8]}.jobs WHERE job_id = $1", c);
        command.Parameters.Add(new NpgsqlParameter { Value = jobId });
        return (double)(await command.ExecuteScalarAsync())!;
    }

    public async Task<decimal> Balance(long owner) => await _wallets.AccountBalanceAsync(new WalletAccount(owner, 1000)) ?? 0m;

    public Task<IReadOnlyList<JournalEntry>> JournalAsync(long ownerId) => _wallets.JournalAsync(ownerId);

    public async Task<long> ItemQuantity(long itemId) => (await _items.GetAsync(itemId))?.Quantity ?? 0;

    public async Task<bool> HighSecurity()
    {
        var rows = await _sde.ReadAsync("mapSolarSystems", [_station.SolarSystemId]);
        var status = rows[0].Doc.GetProperty("securityStatus").GetDouble();
        return status >= 0.95;
    }

    public async Task<Item> Blueprint(long itemId)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var item = await _items.LockAndGetAsync(c, tx, itemId);
        await tx.CommitAsync();
        return item!;
    }

    /// <summary>The quantity of a type that the owner holds at the station in one flag (a corporation hangar division or deliveries).</summary>
    public async Task<long> QuantityAt(long owner, int typeId, int flag)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var items = await _items.LockInLocationAsync(c, tx, _station.Id, owner, flag, [typeId]);
        await tx.CommitAsync();
        return items.Where(item => item.TypeId == typeId).Sum(item => item.Quantity);
    }

    public async Task<long> Quantity(long owner, int typeId, bool remote = false)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var tx = await c.BeginTransactionAsync();
        var items = await _items.LockInLocationAsync(c, tx, remote ? _station.Id + 1 : _station.Id, owner, ItemFlags.Hangar, [typeId]);
        await tx.CommitAsync();
        return items.Where(item => item.TypeId == typeId).Sum(item => item.Quantity);
    }

    public async Task<(long Status, long Cost, long Seconds)> JobRow(long jobId)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT status, cost_isk, time_in_seconds FROM {_schemas[8]}.jobs WHERE job_id = $1", c);
        command.Parameters.Add(new NpgsqlParameter { Value = jobId });
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return (reader.GetInt32(0), reader.GetInt64(1), reader.GetInt32(2));
    }

    public async Task<long> JobOwner(long jobId)
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT owner_id FROM {_schemas[8]}.jobs WHERE job_id = $1", c);
        command.Parameters.Add(new NpgsqlParameter { Value = jobId });
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async Task<long> JobCount()
    {
        await using var c = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand($"SELECT COUNT(*) FROM {_schemas[8]}.jobs", c);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        await using (_source)
            await HostTestDatabase.DropSchemasAsync(_source, _schemas);
    }
}
