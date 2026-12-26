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
    public async Task Freelance_slots_delivery_replay_and_settlement_survive_reopening()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Issuer", 20_000_000m);
        var owner = await rig.Store.CreateAsync(founder, new("Public Works", "PUBWK", "", "", 0), "found");
        var pilot = await rig.CharacterAsync("Participant");
        var other = await rig.CharacterAsync("Applicant");
        const long station = 60000001;
        const long system = 30000001;
        long stack;
        long container;
        long officeHangar;
        await using (var c = await rig.Source.OpenConnectionAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            await rig.Transactions.TransferAsync(c, tx, new(founder), new(owner.Id), 1_000_000, 10, "Funding", rig.Now, "fund", "test");
            var office = await rig.OfficeStore.RentAsync(c, tx, owner.Id, 110001, new(station, 1531, 1000044, system, 1), 10000, rig.Now);
            officeHangar = office.HangarLocationId;
            container = await rig.Items.CreateAsync(c, tx, new(3293, pilot, station, Eve.Inventory.ItemFlags.Hangar, 1, Singleton: true));
            stack = await rig.Items.CreateAsync(c, tx, new(34, pilot, container, Eve.Inventory.ItemFlags.InSpace, 12));
            await tx.CommitAsync();
        }
        var schema = rig.CorporationSchema + "_jobs";
        await DurableScheduler.MigrateAsync(rig.Source, schema);
        try
        {
            await using var scheduler = new DurableScheduler(rig.Source, () => rig.Now, schema: schema);
            var terms = new FreelanceTerms([1], [system], 1, null, null, 75000, 100000, [station]);
            var draft = new ProjectDraft("Materials", "", 10, 1, [1], 2.25m, rig.Now + 3600000, 6, Freelance: terms);
            var key = Guid.NewGuid();
            Task<CorporationProject> Create() => rig.Store.CreateProjectAsync(founder, key, draft, scheduler, default);
            var pair = await Task.WhenAll(Create(), Create());
            var id = pair[0].Id;
            Assert.Equal(id, pair[1].Id);
            Assert.Equal(824977.5m, await rig.Transactions.AccountBalanceAsync(new(owner.Id)));
            Assert.Empty(await rig.Store.ListProjectsAsync(founder, false, default));
            var broadcast = Assert.Single(await rig.Store.FreelanceAsync(pilot, FreelanceList.Broadcast, default, systems: [system]));
            Assert.Equal(id, broadcast.Project.Id);
            Assert.Equal(broadcast.Project.Id, Assert.Single(await rig.Store.FreelanceAsync(
                pilot, FreelanceList.Details, default, [broadcast.Project.Id])).Project.Id);
            Assert.Empty(await rig.Store.FreelanceAsync(pilot, FreelanceList.Broadcast, default, systems: [system + 1]));
            await Assert.ThrowsAsync<ProjectError>(() => rig.Store.EditProjectAsync(founder, id, ProjectEdit.Close, 0, 0, default));
            var receipt = Guid.NewGuid();
            Task<FreelanceDelivery> Deliver() =>
                rig.ReopenStore().DeliverFreelanceAsync(rig.Items, pilot, receipt, id, station, stack, 6, container,
                    Eve.Inventory.ItemFlags.InSpace, (_, type) => Task.FromResult(type == 34), default);
            await Assert.ThrowsAsync<ProjectError>(() => Deliver());
            Task Join(long actor) => rig.Store.ChangeParticipationAsync(actor, id, Participation.Committed, actor, default);
            await Task.WhenAll(Join(pilot), Join(pilot));
            await Assert.ThrowsAsync<ProjectError>(() => Join(other));
            var results = await Task.WhenAll(Deliver(), Deliver());
            var delivery = Assert.Single(results, result => result.ReplayProgress is null);
            var replay = Assert.Single(results, result => result.ReplayProgress is not null);
            Assert.Equal((6L, 6L, 1L, ProjectState.Active), replay.ReplayProgress!.Value);
            Assert.Equal(delivery.Item, replay.Item);
            Assert.Equal(12L, replay.PreviousQuantity);
            var refreshedStack = Assert.IsType<Eve.Inventory.Item>(replay.Item);
            Assert.Equal((stack, pilot, Eve.Inventory.ItemFlags.InSpace, 6L),
                (refreshedStack.Id, refreshedStack.OwnerId, refreshedStack.Flag, refreshedStack.Quantity));
            var deposited = Assert.Single(await rig.Items.InContainerAsync(officeHangar), item => item.OwnerId == owner.Id);
            Assert.NotEqual(stack, deposited.Id);
            Assert.Equal((owner.Id, Eve.Inventory.ItemFlags.Deliveries, 6L),
                (deposited.OwnerId, deposited.Flag, deposited.Quantity));
            Assert.Equal(6, (await rig.Items.GetAsync(stack))!.Quantity);
            await using (var c = await rig.Source.OpenConnectionAsync())
            await using (var tx = await c.BeginTransactionAsync())
            {
                await rig.Items.MoveStackAsync(c, tx, refreshedStack, 1, pilot, station, Eve.Inventory.ItemFlags.Hangar);
                await tx.CommitAsync();
            }
            Assert.Equal(5L, (await Deliver()).Item!.Quantity);
            Assert.Equal(6, await rig.ReopenStore().DeliveryStatusAsync(pilot, receipt, default));
            var reopened = rig.ReopenStore();
            var view = Assert.Single(await reopened.FreelanceAsync(pilot, FreelanceList.Committed, default));
            Assert.Equal((6L, 6L, 1L), (view.Project.Progress, view.Mine.Unclaimed, view.Contributors));
            await reopened.ChangeParticipationAsync(founder, id, Participation.Kicked, pilot, default);
            await Assert.ThrowsAsync<ProjectError>(() => Join(pilot));
            await Join(other);
            await reopened.ChangeParticipationAsync(other, id, Participation.Resigned, other, default);
            var balance = await rig.Transactions.AccountBalanceAsync(new(pilot));
            await Task.WhenAll(reopened.RedeemProjectsAsync(pilot, id, default, freelance: true),
                rig.Store.RedeemProjectsAsync(pilot, id, default, freelance: true),
                rig.Store.EditProjectAsync(founder, id, ProjectEdit.Close, 0, 0, default, freelance: true));
            Assert.Equal(balance + 13.5m, await rig.Transactions.AccountBalanceAsync(new(pilot)));
            Assert.Equal(824986.5m, await rig.Transactions.AccountBalanceAsync(new(owner.Id)));
            Assert.Empty(await reopened.FreelanceAsync(pilot, FreelanceList.Unredeemed, default));
            Assert.Empty(await reopened.FreelanceAsync(founder, FreelanceList.Managed, default));
            Assert.Empty(await reopened.FreelanceAsync(other, FreelanceList.Corporation, default, corporation: owner.Id));
            Assert.Empty(await reopened.FreelanceAsync(other, FreelanceList.Broadcast, default, systems: [system]));
            Assert.Empty(await reopened.FreelanceAsync(pilot, FreelanceList.Committed, default));
            var closed = Assert.Single(await reopened.FreelanceAsync(founder, FreelanceList.Inactive, default));
            Assert.Equal((id, ProjectState.Closed, 6L), (closed.Project.Id, closed.Project.State, closed.Project.Progress));
            Assert.Equal(ProjectState.Closed, Assert.Single(await reopened.FreelanceAsync(other, FreelanceList.Details, default, [id])).Project.State);
            var goal = await reopened.CreateProjectAsync(founder, Guid.NewGuid(),
                draft with { MemberLimit = null, Freelance = terms with { Capacity = 2, Offices = [] } }, scheduler, default);
            await Task.WhenAll(new[] { pilot, other }.Select(actor =>
                reopened.ChangeParticipationAsync(actor, goal.Id, Participation.Committed, actor, default)));
            async Task Contribute(long actor)
            {
                await using var c = await rig.Source.OpenConnectionAsync();
                await using var tx = await c.BeginTransactionAsync();
                await reopened.ContributeAsync(c, tx, actor, rig.Now, _ => 7, null, default);
                await tx.CommitAsync();
            }
            await Task.WhenAll(Contribute(pilot), Contribute(other));
            var finished = Assert.Single(await reopened.FreelanceAsync(pilot, FreelanceList.Details, default, [goal.Id]));
            Assert.Equal((ProjectState.Completed, 10L), (finished.Project.State, finished.Project.Progress));
            Assert.Equal(10, (await reopened.ParticipantsAsync(founder, goal.Id, default)).Sum(p => p.Progress));
            var timed = await reopened.CreateProjectAsync(founder, Guid.NewGuid(), draft, scheduler, default);
            rig.Now += 3600001;
            await using var restarted = new DurableScheduler(rig.Source, () => rig.Now, schema: schema);
            reopened.RegisterProjectExpiry(restarted);
            await restarted.RunDueAsync();
            Assert.Equal(ProjectState.Expired, Assert.Single(await reopened.FreelanceAsync(pilot, FreelanceList.Details, default, [timed.Id])).Project.State);
            Assert.Empty(await reopened.FreelanceAsync(pilot, FreelanceList.Broadcast, default, systems: [system]));
            Assert.Empty(await reopened.FreelanceAsync(founder, FreelanceList.Managed, default));
            Assert.Equal(474964m, await rig.Transactions.AccountBalanceAsync(new(owner.Id)));
        }
        finally
        {
            await using var drop = rig.Source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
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
            await using (var locker = await rig.Source.OpenConnectionAsync())
            await using (var projectLock = await locker.BeginTransactionAsync())
            await using (var deliveryConnection = await rig.Source.OpenConnectionAsync())
            await using (var delivery = await deliveryConnection.BeginTransactionAsync())
            {
                await using var hold = new Npgsql.NpgsqlCommand(
                    $"SELECT 1 FROM {rig.CorporationSchema}.projects WHERE id=$1 FOR UPDATE", locker, projectLock);
                hold.Parameters.AddWithValue(timed.Id);
                await hold.ExecuteScalarAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var pending = store.DeliverProjectItemsAsync(deliveryConnection, delivery, member, corporation.Id,
                    1, _ => 1, deadline.Token);
                await using var waiting = rig.Source.CreateCommand(
                    "SELECT EXISTS (SELECT FROM pg_stat_activity WHERE $1 = ANY(pg_blocking_pids(pid)))");
                waiting.Parameters.AddWithValue(locker.ProcessID);
                while (await waiting.ExecuteScalarAsync(deadline.Token) is not true)
                    await Task.Delay(20, deadline.Token);
                rig.Now = timed.Draft.DueMs!.Value;
                await projectLock.RollbackAsync();

                Assert.Equal(0, await pending);
                await delivery.CommitAsync();
            }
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
