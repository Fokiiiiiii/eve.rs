using Eve.Services.Core;
using Xunit;

namespace Eve.Host.Tests;

/// <summary>
/// A corporation's industry job over PostgreSQL: the client's rules for a corporation owner (industry/job.py) are a Factory Manager,
/// the manufacturing role for a manufacturing job or the science role for any other, and the wallet division's take role.
/// </summary>
public sealed class IndustryCorporationPersistenceTests
{
    private const int Blueprint = 681;
    private const int Material = 38;
    private const int Product = 165;
    private const int ManufacturingTimeSeconds = 600;
    private const int PersonalHangar = 4;
    private const long FactoryManager = 1024;
    private const long FactoryManufacturing = 1L << 50;
    private const long WalletDivisionOne = 1L << 27;

    [Theory]
    [InlineData(false, 102)]
    [InlineData(true, 101)]
    public async Task Corporation_job_change_identifies_the_installer_when_another_member_acts(bool deliver, int status)
    {
        await using var rig = await IndustryRig.CreateAsync();
        var director = await rig.Owner(Eve.Corporations.CorporationStore.CorporationFoundingCost);
        var corporation = await rig.Corporation(director);
        var installer = await rig.Member(corporation, FactoryManager | FactoryManufacturing | WalletDivisionOne);
        await rig.Fund(corporation, 1_000_000m);
        var blueprint = await rig.Give(corporation, Blueprint, 1, blueprint: true);
        await rig.Give(corporation, Material, 86);
        var notices = new List<IndustryJobChangedEvent>();
        rig.Events.Subscribe("test.industry.job.installer", [IndustryJobEvents.Changed], (context, _) =>
        {
            notices.Add(context.Event.Payload<IndustryJobChangedEvent>()!);
            return Task.CompletedTask;
        }, Eve.Events.StartAt.Beginning);
        var job = await rig.InstallForCorporation(installer, corporation, blueprint, IndustryRules.Manufacturing);
        rig.Now += (ManufacturingTimeSeconds + 1) * 1000L;

        if (deliver)
            await rig.Complete(director, job, corporation);
        else
            await rig.Cancel(director, job, corporation);

        await rig.Events.PumpAsync();
        Assert.Collection(notices,
            installed => Assert.Equal((job, 1, installer), (installed.JobId, installed.Status, installed.InstallerId)),
            finished => Assert.Equal((job, status, installer), (finished.JobId, finished.Status, finished.InstallerId)));
        await using var completedBy = rig.Source.CreateCommand(
            $"SELECT completed_character_id FROM {rig.IndustrySchema}.jobs WHERE job_id = $1");
        completedBy.Parameters.Add(new Npgsql.NpgsqlParameter { Value = job });
        Assert.Equal(director, Assert.IsType<long>(await completedBy.ExecuteScalarAsync()));
    }

    [PgFact]
    public async Task Losing_factory_manager_leaves_the_corporation_job_intact_for_an_authorized_member()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var director = await rig.Owner(10_000_000m);
        var corporation = await rig.Corporation(director);
        var installer = await rig.Member(corporation, FactoryManager | FactoryManufacturing | WalletDivisionOne);
        await rig.Fund(corporation, 1_000_000m);
        var blueprint = await rig.Give(corporation, Blueprint, 1, blueprint: true);
        await rig.Give(corporation, Material, 86);
        var job = await rig.InstallForCorporation(installer, corporation, blueprint, IndustryRules.Manufacturing);
        await using (var roles = rig.Source.CreateCommand($"UPDATE {rig.CorporationSchema}.members SET roles = $1 WHERE character_id = $2"))
        {
            roles.Parameters.AddWithValue(FactoryManufacturing | WalletDivisionOne);
            roles.Parameters.AddWithValue(installer);
            Assert.Equal(1, await roles.ExecuteNonQueryAsync());
        }

        var cancel = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Cancel(installer, job, corporation));
        Assert.Equal("IndustryJobAccessDenied", cancel.MessageKey);
        Assert.Equal(1, (await rig.JobRow(job)).Status);
        Assert.True((await rig.Blueprint(blueprint)).BlueprintLocked);

        rig.Now += (ManufacturingTimeSeconds + 1) * 1000L;
        var deliver = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.Complete(installer, job, corporation));
        Assert.Equal("IndustryJobAccessDenied", deliver.MessageKey);
        await rig.Complete(director, job, corporation);
        Assert.Equal(101, (await rig.JobRow(job)).Status);
        Assert.False((await rig.Blueprint(blueprint)).BlueprintLocked);
    }

    [Fact]
    public async Task A_director_installs_a_manufacturing_job_for_the_corporation_from_its_wallet()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var director = await rig.Owner(10_000_000m);
        var corporation = await rig.Corporation(director);
        await rig.Fund(corporation, 1_000_000m);
        var blueprint = await rig.Give(corporation, Blueprint, 1, blueprint: true);
        await rig.Give(corporation, Material, 86);
        var balanceBefore = await rig.Balance(corporation);

        var jobId = await rig.InstallForCorporation(director, corporation, blueprint, IndustryRules.Manufacturing);

        var (status, cost, _) = await rig.JobRow(jobId);
        Assert.Equal(1, status);
        Assert.Equal(balanceBefore - cost, await rig.Balance(corporation));
        Assert.Equal(0, await rig.Quantity(corporation, Material));
        Assert.Equal(corporation, await rig.JobOwner(jobId));
    }

    [Fact]
    public async Task A_member_with_factory_manager_but_no_manufacturing_role_cannot_install_a_manufacturing_job()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var director = await rig.Owner(10_000_000m);
        var corporation = await rig.Corporation(director);
        await rig.Fund(corporation, 1_000_000m);
        var blueprint = await rig.Give(corporation, Blueprint, 1, blueprint: true);
        await rig.Give(corporation, Material, 86);
        var member = await rig.Member(corporation, FactoryManager | WalletDivisionOne);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.InstallForCorporation(member, corporation, blueprint, IndustryRules.Manufacturing));

        Assert.Equal("IndustryValidationError", error.MessageKey);
        Assert.Equal(IndustryJobValidationCode.MissingRole, error.ValidationCode);
        Assert.Equal(0, await rig.JobCount());
        Assert.Equal(86, await rig.Quantity(corporation, Material));
    }

    [Fact]
    public async Task A_member_with_the_manufacturing_role_but_no_science_role_cannot_install_a_research_job()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var director = await rig.Owner(10_000_000m);
        var corporation = await rig.Corporation(director);
        await rig.Fund(corporation, 1_000_000m);
        var blueprint = await rig.Give(corporation, Blueprint, 1, blueprint: true);
        var member = await rig.Member(corporation, FactoryManager | FactoryManufacturing | WalletDivisionOne);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.InstallForCorporation(member, corporation, blueprint, IndustryRules.ResearchMaterial));

        Assert.Equal("IndustryValidationError", error.MessageKey);
        Assert.Equal(IndustryJobValidationCode.MissingRole, error.ValidationCode);
        Assert.Equal(0, await rig.JobCount());
        Assert.False((await rig.Blueprint(blueprint)).BlueprintLocked);
    }

    [Fact]
    public async Task A_member_without_the_wallet_division_take_role_cannot_pay_from_the_corporation_wallet()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var director = await rig.Owner(10_000_000m);
        var corporation = await rig.Corporation(director);
        await rig.Fund(corporation, 1_000_000m);
        var blueprint = await rig.Give(corporation, Blueprint, 1, blueprint: true);
        await rig.Give(corporation, Material, 86);
        var member = await rig.Member(corporation, FactoryManager | FactoryManufacturing);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.InstallForCorporation(member, corporation, blueprint, IndustryRules.Manufacturing));

        Assert.Equal("IndustryValidationError", error.MessageKey);
        Assert.Equal(IndustryJobValidationCode.AccountAccess, error.ValidationCode);
        Assert.Equal(0, await rig.JobCount());
    }

    [Theory]
    [InlineData(62)]   // the deliveries of the facility (the client's flagCorpDeliveries)
    [InlineData(117)]  // corporation hangar division 3
    public async Task A_corporations_product_goes_to_the_chosen_deliveries_or_hangar_division(int flag)
    {
        await using var rig = await IndustryRig.CreateAsync();
        var director = await rig.Owner(10_000_000m);
        var corporation = await rig.Corporation(director);
        await rig.Fund(corporation, 1_000_000m);
        var blueprint = await rig.Give(corporation, Blueprint, 1, blueprint: true);
        await rig.Give(corporation, Material, 86);
        var jobId = await rig.InstallForCorporation(director, corporation, blueprint, IndustryRules.Manufacturing, outputFlag: flag);

        rig.Now += (ManufacturingTimeSeconds + 1) * 1000L;
        await rig.Complete(director, jobId);

        Assert.Equal(1, await rig.QuantityAt(corporation, Product, flag));
        Assert.Equal(0, await rig.QuantityAt(corporation, Product, PersonalHangar));
    }

    [Fact]
    public async Task A_corporation_job_cannot_send_its_outputs_to_a_personal_hangar()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var director = await rig.Owner(10_000_000m);
        var corporation = await rig.Corporation(director);
        await rig.Fund(corporation, 1_000_000m);
        var blueprint = await rig.Give(corporation, Blueprint, 1, blueprint: true);
        await rig.Give(corporation, Material, 86);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.InstallForCorporation(director, corporation, blueprint, IndustryRules.Manufacturing, outputFlag: PersonalHangar));

        Assert.Equal("IndustryValidationError", error.MessageKey);
        Assert.Equal(IndustryJobValidationCode.InvalidOutputLocation, error.ValidationCode);
        Assert.Equal(0, await rig.JobCount());
    }

    [PgFact]
    public async Task A_personal_job_cannot_be_paid_from_the_corporate_wallet()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var corporation = await rig.Corporation(await rig.Owner(10_000_000m));
        var member = await rig.Member(corporation, WalletDivisionOne);
        var blueprint = await rig.Give(member, Blueprint, 1, blueprint: true);
        await rig.Give(member, Material, 86);
        await rig.Fund(corporation, 1_000_000m);
        var balance = await rig.Balance(corporation);

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() => rig.InstallForCorporation(member, corporation, blueprint,
            IndustryRules.Manufacturing, outputFlag: PersonalHangar, resolveOwnerFromBlueprint: true));

        Assert.Equal("IndustryValidationError", error.MessageKey);
        Assert.Equal(IndustryJobValidationCode.AccountAccess, error.ValidationCode);
        Assert.Equal(balance, await rig.Balance(corporation));
        Assert.Equal(0, await rig.JobCount());
    }

    [Fact]
    public async Task A_structure_runs_only_the_activities_its_services_allow()
    {
        await using var rig = await IndustryRig.CreateAsync();
        var owner = await rig.Owner();
        var blueprint = await rig.Give(owner, Blueprint, 1, blueprint: true);
        rig.Structure = true;
        rig.Activities = new HashSet<int> { IndustryRules.Manufacturing };

        var error = await Assert.ThrowsAsync<IndustryJobUserErrorException>(() =>
            rig.Install(owner, blueprint, IndustryRules.ResearchMaterial));

        Assert.Equal(IndustryJobValidationCode.FacilityActivity, error.ValidationCode);
        Assert.Equal(0, await rig.JobCount());
    }
}
