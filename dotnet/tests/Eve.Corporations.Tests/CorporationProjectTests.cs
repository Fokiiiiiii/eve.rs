using Eve.Scheduler;
using Eve.Wallet;

namespace Eve.Corporations.Tests;

public sealed class CorporationProjectTests
{
    [Fact]
    public void Participation_and_target_both_limit_the_last_contribution()
    {
        var draft = new ProjectDraft("Production", "", 12, 2, [1], 1.25m, null, 7);
        Assert.Equal(2, draft.Credit(8, 5, 20));
        Assert.Equal(1, draft.Credit(11, 0, 20));
        Assert.Equal(0, draft.Credit(10, 7, 2));
        Assert.False(CorporationRoles.CanManageProjects(CorporationRoles.Accountant));
        Assert.True(CorporationRoles.CanManageProjects(CorporationRoles.ProjectManager));
        Assert.True(CorporationRoles.CanManageProjects(CorporationRoles.Director));
    }

    [PgFact]
    public async Task Reserve_contribute_reopen_claim_twice_and_close_conserve_the_division_and_member_balances()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Project Founder");
        var corporation = await rig.Store.CreateAsync(founder, new("Project Works", "PWORK", "", "", 0), "found");
        var member = await rig.CharacterAsync("Project Member");
        var application = await rig.Store.ApplyAsync(member, corporation.Id, "");
        await rig.Store.RespondAsync(founder, application, 6, "", "");
        await rig.Store.RespondAsync(member, application, 2, "", "");
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await rig.Transactions.TransferAsync(connection, tx, new(founder), new(corporation.Id), 100, 10,
                "Funding", rig.Now, "fund", "test");
            await tx.CommitAsync();
        }

        var schema = rig.CorporationSchema + "_jobs";
        await DurableScheduler.MigrateAsync(rig.Source, schema);
        try
        {
            await using var scheduler = new DurableScheduler(rig.Source, () => rig.Now, schema: schema);
            var draft = new ProjectDraft("Salvage wrecks", "", 10, 1, [130, 1, 6, 10, 4, 10, 2, 8, 1], 2.25m, null, 4);
            var key = Guid.NewGuid();
            Task<CorporationProject> Create(long actor) => rig.Store.CreateProjectAsync(actor, key, draft, scheduler, default);
            await Assert.ThrowsAsync<ProjectError>(() => Create(member));
            var insufficient = await Assert.ThrowsAsync<ProjectError>(() => rig.Store.CreateProjectAsync(founder,
                Guid.NewGuid(), draft with { UnitIsk = 11 }, scheduler, default));
            Assert.Equal(ProjectError.Reserve, insufficient.Message);
            Assert.Empty(await rig.Store.ListProjectsAsync(founder, false, default));
            var created = await Task.WhenAll(Create(founder), Create(founder));
            var id = created[0].Id;
            Assert.Equal(id, created[1].Id);
            Assert.Equal(77.5m, await rig.Transactions.AccountBalanceAsync(new(corporation.Id)));
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var tx = await connection.BeginTransactionAsync())
            {
                await rig.Store.ContributeAsync(connection, tx, member, rig.Now, _ => 6, null, default);
                await tx.CommitAsync();
            }
            await Assert.ThrowsAsync<ProjectError>(() => rig.Store.EditProjectAsync(founder, id, ProjectEdit.SetProgress, 4, 10, default));
            var store = rig.ReopenStore();
            var summary = Assert.Single(await store.ProjectContributorsAsync(member, id, true, default));
            Assert.Equal(4, summary.Progress);
            Assert.Equal(4, summary.Unclaimed);
            await Assert.ThrowsAsync<ProjectError>(() => store.EditProjectAsync(member, id, ProjectEdit.Close, 0, 0, default));
            await Assert.ThrowsAsync<ProjectError>(() => store.EditProjectAsync(founder, id, ProjectEdit.Delete, 0, 0, default));
            var before = await rig.Transactions.AccountBalanceAsync(new(member));
            await Task.WhenAll(store.RedeemProjectsAsync(member, id, default), rig.Store.RedeemProjectsAsync(member, id, default),
                store.EditProjectAsync(founder, id, ProjectEdit.Close, 0, 0, default));
            await rig.ReopenStore().RedeemProjectsAsync(member, id, default);
            Assert.Equal(before + 9, await rig.Transactions.AccountBalanceAsync(new(member)));
            Assert.Equal(91m, await rig.Transactions.AccountBalanceAsync(new(corporation.Id)));
            var manual = await store.CreateProjectAsync(founder, Guid.NewGuid(),
                draft with { Configuration = [10, 0], Manual = true, UnitIsk = 0, MemberLimit = null }, scheduler, default);
            await store.EditProjectAsync(founder, manual.Id, ProjectEdit.SetProgress, 0, 3, default);
            await Assert.ThrowsAsync<ProjectError>(() => store.EditProjectAsync(founder, manual.Id, ProjectEdit.SetProgress, 0, 10, default));
            await store.EditProjectAsync(founder, manual.Id, ProjectEdit.SetProgress, 3, 10, default);
            Assert.Equal(ProjectState.Completed, (await rig.ReopenStore().ProjectAsync(member, manual.Id, default)).State);
            var removed = await store.CreateProjectAsync(founder, Guid.NewGuid(), draft, scheduler, default);
            await store.EditProjectAsync(founder, removed.Id, ProjectEdit.Delete, 0, 0, default);
            await Assert.ThrowsAsync<ProjectError>(() => store.ProjectAsync(member, removed.Id, default));
            Assert.Equal(91m, await rig.Transactions.AccountBalanceAsync(new(corporation.Id)));
            var timed = await store.CreateProjectAsync(founder, Guid.NewGuid(), draft with { DueMs = rig.Now + 900000 }, scheduler, default);
            rig.Now += 900001;
            await using var restarted = new DurableScheduler(rig.Source, () => rig.Now, schema: schema);
            rig.ReopenStore().RegisterProjectExpiry(restarted);
            await restarted.RunDueAsync();
            Assert.Equal(ProjectState.Expired, (await store.ProjectAsync(member, timed.Id, default)).State);
            Assert.Equal(91m, await rig.Transactions.AccountBalanceAsync(new(corporation.Id)));
        }
        finally
        {
            await using var drop = rig.Source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
