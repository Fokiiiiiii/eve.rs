using System.Text.Json;
using Eve.Host;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Wallet;
using Eve.Wallet;

namespace Eve.Corporations.Tests;

public class CorporationTests
{
    private static NewCorporation Request(string name = "Orbital Works",string ticker = "ORBIT") =>
        new(name,ticker,"A corporation.","https://example.invalid",0.05m,Settings:JsonSerializer.SerializeToElement(new { shape1 = 1,color1 = 2 }));

    [PgFact]
    public async Task Corporation_member_limits_use_the_CEO_skills_at_founding_and_explicit_update()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Skill Limit Founder");
        await rig.SetSkillAsync(founder,Rig.CorporationManagementSkillId,5);
        await rig.SetSkillAsync(founder,Rig.MegacorpManagementSkillId,5);
        await rig.SetSkillAsync(founder,Rig.EmpireControlSkillId,5);
        await rig.SetSkillAsync(founder,Rig.SovereigntySkillId,5);

        var corp = await rig.Store.CreateAsync(founder,Request(),"skill-limit");
        Assert.Equal(12600,corp.MemberLimit);

        await rig.SetSkillAsync(founder,Rig.SovereigntySkillId,2);
        Assert.Equal((12600,6600),await rig.Store.UpdateMemberLimitAsync(founder,corp.Id));
        await rig.SetSkillAsync(founder,Rig.MegacorpManagementSkillId,1);
        await rig.SetSkillAsync(founder,Rig.EmpireControlSkillId,0);
        await rig.SetSkillAsync(founder,Rig.SovereigntySkillId,0);
        Assert.Equal((6600,200),await rig.Store.UpdateMemberLimitAsync(founder,corp.Id));
        await rig.SetSkillAsync(founder,Rig.CorporationManagementSkillId,4);
        await rig.SetSkillAsync(founder,Rig.MegacorpManagementSkillId,5);
        await rig.SetSkillAsync(founder,Rig.EmpireControlSkillId,5);
        await rig.SetSkillAsync(founder,Rig.SovereigntySkillId,5);
        Assert.Equal((200,80),await rig.Store.UpdateMemberLimitAsync(founder,corp.Id));
        Assert.Equal(80,(await rig.ReopenStore().GetAsync(corp.Id))!.MemberLimit);

        var member = await rig.CharacterAsync("Non CEO Skill Limit Member");
        var application = await rig.Store.ApplyAsync(member,corp.Id,"");
        await rig.Store.RespondAsync(founder,application,6,"","");
        await rig.Store.RespondAsync(member,application,2,"","");
        var denied = await Assert.ThrowsAsync<CorporationError>(() => rig.Store.UpdateMemberLimitAsync(member,corp.Id));
        Assert.Equal("CORPORATION_ACCESS_DENIED",denied.Code);
    }

    [PgFact]
    public async Task Corporation_founding_requires_Corporation_Management_I()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Unskilled Founder");
        await rig.SetSkillAsync(founder,Rig.CorporationManagementSkillId,0);

        var error = await Assert.ThrowsAsync<CorporationError>(() =>
            rig.Store.CreateAsync(founder,Request(),"unskilled-founding"));
        Assert.Equal("CORPORATION_MANAGEMENT_SKILL_REQUIRED",error.Code);
        Assert.Equal(5000000m,(await rig.Wallets.GetAsync(founder))!.Isk);
        Assert.Equal(1000044,(await rig.Characters.GetAsync(founder))!.CorporationId);
    }

    [PgFact]
    public async Task Founding_and_replaying_it_charge_once_and_keep_affiliation_and_history_consistent()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Founder One");
        var corp = await rig.Store.CreateAsync(founder,Request(),"found-once");
        Assert.Equal(98000000,corp.Id);
        Assert.Equal(founder,corp.CeoId);
        Assert.Equal(corp.Id,(await rig.Characters.GetAsync(founder))!.CorporationId);
        Assert.Contains(corp.Id, (await rig.Store.AllAsync()).Select(candidate => candidate.Id));
        Assert.Equal(CorporationRoles.Director,(await rig.Store.MemberAsync(founder))!.Masks.Roles);
        Assert.Equal(3400200m,(await rig.Wallets.GetAsync(founder))!.Isk);
        Assert.Equal(0m,(await rig.Wallets.GetAsync(corp.Id))!.Isk);
        Assert.Equal(JsonSerializer.Serialize(corp),JsonSerializer.Serialize(await rig.Store.GetAsync(corp.Id)));
        Assert.Equal(corp.Id,(await rig.Store.CreateAsync(founder,Request(),"found-once")).Id);
        var foundingFee = Assert.Single(await rig.Transactions.JournalAsync(founder), entry => entry.RefTypeId == 39);
        Assert.Equal(39, foundingFee.RefTypeId);
        Assert.Equal(founder, foundingFee.CounterpartyId);
        Assert.Equal((long?)founder, foundingFee.ReferenceId);
        var history = await rig.Store.EmploymentAsync(founder);
        Assert.Equal(2,history.Count);
        Assert.Single(history,e => e.EndedMs is null);
        Assert.Equal(corp.Id,history.Single(e => e.EndedMs is null).CorporationId);
        Assert.Equal(1000044,history.Single(e => e.EndedMs is not null).CorporationId);
        Assert.All(history,e => Assert.True(e.EndedMs is null || e.EndedMs >= e.StartedMs));
    }

    [PgFact]
    public async Task Faction_warfare_policy_updates_keep_other_corporation_settings()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("FW Policy Founder");
        var corporation = await rig.Store.CreateAsync(founder, Request("FW Policy", "FWP"), "fw-policy");
        await rig.Store.UpdateSettingsAsync(founder, corporation.Id, "{\"fw\":{\"existing\":true}}");
        Assert.Null(Eve.Services.Corporations.CorporationWire.AllowedEnlistmentFactions((await rig.Store.GetAsync(corporation.Id))!));

        Assert.True(await rig.Store.SetFactionWarfareAllowedEnlistmentFactionsAsync(founder, corporation.Id, [500001, 500002]));
        var settings = (await rig.Store.GetAsync(corporation.Id))!.Settings;
        Assert.True(settings.GetProperty("fw").GetProperty("existing").GetBoolean());
        Assert.Equal([500001L, 500002L], settings.GetProperty("fw").GetProperty("allowedEnlistmentFactions").EnumerateArray().Select(value => value.GetInt64()));
        Assert.True(await rig.Store.SetFactionWarfareAllowedEnlistmentFactionsAsync(founder, corporation.Id, []));
        var cleared = Eve.Services.Corporations.CorporationWire.AllowedEnlistmentFactions((await rig.Store.GetAsync(corporation.Id))!);
        Assert.NotNull(cleared);
        Assert.Empty(cleared);
    }

    [PgFact]
    public async Task Non_directors_cannot_change_corporation_faction_warfare_policy()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("FW Policy Director");
        var corporation = await rig.Store.CreateAsync(founder, Request("FW Authorization", "FWA"), "fw-policy-authorization");
        var outsider = await rig.CharacterAsync("FW Policy Outsider");

        var error = await Assert.ThrowsAsync<CorporationError>(() =>
            rig.Store.SetFactionWarfareAllowedEnlistmentFactionsAsync(outsider, corporation.Id, [500001]));

        Assert.Equal("CORPORATION_ACCESS_DENIED", error.Code);
        Assert.False((await rig.Store.GetAsync(corporation.Id))!.Settings.TryGetProperty("fw", out _));
    }

    [PgFact]
    public async Task Character_login_restores_direct_war_faction_then_corporation_faction()
    {
        await using var rig = await Rig.CreateAsync();
        var characterId = await rig.CharacterAsync("FW Login Pilot");
        var corporation = await rig.Store.CreateAsync(characterId, Request("FW Login", "FWL"), "fw-login");
        await rig.Store.UpdateSettingsAsync(characterId, corporation.Id, "{\"factionID\":500002}");
        var hook = new Eve.Services.Corporations.CorporationLoginHook(rig.Store, rig.Characters);

        Assert.True(await rig.Characters.SetFactionWarfareStateAsync(characterId, 500003, 0));
        var joined = await hook.GetSessionAttributesAsync(new Eve.Services.ClientSession(), characterId, CancellationToken.None);
        Assert.Equal(new Eve.Marshal.PyInt(500003), Assert.Single(joined, entry => entry.Name == "warfactionid").Value);

        var refreshed = await new Eve.Services.Corporations.CorporationLoginHook(
            rig.Store, rig.Characters, (_, _) => ValueTask.FromResult<long?>(500004))
            .GetSessionAttributesAsync(new Eve.Services.ClientSession(), characterId, CancellationToken.None);
        Assert.Equal(new Eve.Marshal.PyInt(500004), Assert.Single(refreshed, entry => entry.Name == "warfactionid").Value);

        Assert.True(await rig.Characters.SetFactionWarfareStateAsync(characterId, null, 0));
        var removed = await hook.GetSessionAttributesAsync(new Eve.Services.ClientSession(), characterId, CancellationToken.None);
        Assert.Equal(new Eve.Marshal.PyInt(500002), Assert.Single(removed, entry => entry.Name == "warfactionid").Value);
    }

    [PgFact]
    public async Task Insufficient_funds_leave_no_corporation_membership_or_fee()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Poor Founder",100m);
        await Assert.ThrowsAsync<InsufficientFundsException>(() => rig.Store.CreateAsync(founder,Request(),"poor"));
        Assert.Equal(1000044,(await rig.Characters.GetAsync(founder))!.CorporationId);
        Assert.Equal(100m,(await rig.Wallets.GetAsync(founder))!.Isk);
        Assert.Null(await rig.Store.MemberAsync(founder));
        Assert.Empty(await rig.Store.EmploymentAsync(founder));
        Assert.Null(await rig.Store.GetAsync(98000000));
        Assert.Empty(await rig.Transactions.JournalAsync(founder));
    }

    [PgFact]
    public async Task Concurrent_claims_of_one_name_cannot_both_charge_and_create_it()
    {
        await using var rig = await Rig.CreateAsync();
        var a = await rig.CharacterAsync("Founder A");
        var b = await rig.CharacterAsync("Founder B");
        async Task<bool> Found(long id,string ticker)
        {
            try { await rig.Store.CreateAsync(id,Request("Shared Name",ticker),"found-" + id); return true; }
            catch (CorporationError error) when (error.Code == "CORPORATION_NAME_TAKEN") { return false; }
        }
        Assert.Equal(1,(await Task.WhenAll(Found(a,"AAAAA"),Found(b,"BBBBB"))).Count(x => x));
        Assert.Equal(8400200m,(await rig.Wallets.GetAsync(a))!.Isk + (await rig.Wallets.GetAsync(b))!.Isk);
        Assert.Equal(1,(await rig.Transactions.JournalAsync(a)).Count + (await rig.Transactions.JournalAsync(b)).Count);
    }

    [PgFact]
    public async Task Reusing_a_founding_key_with_other_terms_is_rejected_without_a_second_fee()
    {
        await using var rig = await Rig.CreateAsync();
        var founder = await rig.CharacterAsync("Founder One");
        await rig.Store.CreateAsync(founder,Request(),"fixed-key");
        var error = await Assert.ThrowsAsync<CorporationError>(() => rig.Store.CreateAsync(founder,Request("Other Name","OTHER"),"fixed-key"));
        Assert.Equal("FOUNDING_OPERATION_CONFLICT",error.Code);
        Assert.Equal(3400200m,(await rig.Wallets.GetAsync(founder))!.Isk);
        Assert.Single(await rig.Transactions.JournalAsync(founder));
    }

    [Fact]
    public void Directors_and_titles_have_the_references_effective_and_grantable_masks()
    {
        var corp = new Corporation(98000000,"Corp","CORP",1,1,null,10,100,0,0,"","",20,false,false,0,JsonSerializer.SerializeToElement(new {}));
        var ceo = new Member(1,corp.Id,0,"",new RoleMasks(1),20,0,false,1000);
        var roles = CorporationRoles.Session(corp,ceo,10,[]);
        Assert.Equal(CorporationRoles.All,roles.CorpRole);
        Assert.Equal(CorporationRoles.Administrative,roles.AtAll);
        Assert.Equal(CorporationRoles.Locational,roles.AtHq);
        Assert.Equal(CorporationRoles.Administrative,CorporationRoles.GrantableFor(corp,ceo,corp.Id,[]).GrantableRoles);
        var director = ceo with { CharacterId = 2 };
        Assert.Equal(CorporationRoles.Grantable,CorporationRoles.GrantableFor(corp,director,corp.Id,[]).GrantableRoles);
        var member = ceo with { CharacterId = 3,Masks = new RoleMasks(256,256,8192),TitleMask = 1 };
        var titled = CorporationRoles.Session(corp,member,10,[new CorporationTitle(1,"Personnel",new RoleMasks(128))]);
        Assert.Equal(256 | 128 | 8192,titled.CorpRole);
        Assert.Equal(256 | 128,titled.AtAll);
        Assert.Equal(256 | 128,CorporationRoles.Session(corp,member,30,[new CorporationTitle(1,"Personnel",new RoleMasks(128))]).CorpRole);
        Assert.Equal(0,CorporationRoles.Session(corp,member with { Masks = new RoleMasks(16) },10,[]).AtAll);
        Assert.Equal(new RoleMasks(),CorporationRoles.GrantableFor(corp,member,123,[]));
        Assert.Equal(8589934592,CorporationRoles.WalletTakeRole(1006));
        Assert.Equal(0,CorporationRoles.WalletTakeRole(1007));
        Assert.True(CorporationRoles.CanTakeWalletDivision(roles,1000));
        var accountant = roles with { AtAll = CorporationRoles.Accountant };
        Assert.False(CorporationRoles.CanTakeWalletDivision(accountant,1000));
        Assert.True(CorporationRoles.CanTakeWalletDivision(
            accountant with { AtAll = accountant.AtAll | CorporationRoles.WalletTakeRole(1002) },1002));
        Assert.False(CorporationRoles.CanTakeWalletDivision(accountant,1007));
    }

    [Fact]
    public void Corporate_hangar_query_and_take_roles_map_by_division_and_location()
    {
        var corporation = new Corporation(
            98000000, "Corp", "CORP", 1, 1, null, 10, 100, 0, 0, "", "", 20, false, false, 0,
            JsonSerializer.SerializeToElement(new { }));
        var masks = new RoleMasks(
            AtHq: 1L << 20,
            AtBase: 1L << 14,
            AtOther: 1L << 22);
        var member = new Member(3, corporation.Id, 0, "", masks, 30, 0, false, 1000);

        var hq = CorporationRoles.Session(corporation, member, corporation.StationId, []);
        Assert.True(CorporationRoles.HasHangarAccess(hq, corporation.StationId, 115, take: false));
        Assert.False(CorporationRoles.HasHangarAccess(hq, corporation.StationId, 115, take: true));
        Assert.False(CorporationRoles.HasHangarAccess(hq, corporation.StationId, 116, take: true));

        var baseRoles = CorporationRoles.Session(corporation, member, member.BaseId, []);
        Assert.True(CorporationRoles.HasHangarAccess(baseRoles, member.BaseId!.Value, 116, take: true));
        Assert.False(CorporationRoles.HasHangarAccess(baseRoles, member.BaseId.Value, 116, take: false));

        var other = CorporationRoles.Session(corporation, member, 999_999, []);
        Assert.True(CorporationRoles.HasHangarAccess(other, 999_999, 117, take: false));
        Assert.False(CorporationRoles.HasHangarAccess(other, 999_999, 117, take: true));
        Assert.False(CorporationRoles.HasHangarAccess(other, 999_999, 114, take: false));
        Assert.False(CorporationRoles.HasHangarAccess(null, corporation.StationId, 115, take: false));
    }

    [Fact]
    public void Ceo_and_director_reach_the_corporation_delivery_hangar_and_plain_members_do_not()
    {
        var corporation = new Corporation(
            98000000, "Corp", "CORP", 1, 1, null, 10, 100, 0, 0, "", "", 20, false, false, 0,
            JsonSerializer.SerializeToElement(new { }));
        var ceo = new Member(1, corporation.Id, 0, "", new RoleMasks(), 30, 0, false, 1000);
        var director = new Member(2, corporation.Id, 0, "", new RoleMasks(CorporationRoles.Director), 30, 0, false, 1000);
        var plain = new Member(3, corporation.Id, 0, "", new RoleMasks(), 30, 0, false, 1000);
        var corporationWithCeo = corporation with { CeoId = 1 };

        foreach (var member in new[] { ceo, director })
        {
            var roles = CorporationRoles.Session(corporationWithCeo, member, 60000001, []);
            Assert.True(CorporationRoles.HasHangarAccess(roles, 60000001, 62, take: true));
            Assert.True(CorporationRoles.HasHangarAccess(roles, 60000001, 62, take: false));
        }
        var plainRoles = CorporationRoles.Session(corporationWithCeo, plain, 60000001, []);
        Assert.False(CorporationRoles.HasHangarAccess(plainRoles, 60000001, 62, take: true));
        Assert.False(CorporationRoles.HasHangarAccess(plainRoles, 60000001, 62, take: false));
    }

    [PgFact]
    public async Task Corporation_membership_projects_affiliation_without_an_alliance_zero_sentinel()
    {
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var schedulerSchema = "corp_aff_sched_" + suffix;
        var eventsSchema = "corp_aff_events_" + suffix;
        var relationsSchema = "corp_aff_relations_" + suffix;
        try
        {
            await Eve.Scheduler.DurableScheduler.MigrateAsync(rig.Source, schedulerSchema);
            await Eve.Events.EventBus.MigrateAsync(rig.Source, eventsSchema);
            await Eve.Relations.RelationStore.MigrateAsync(rig.Source, relationsSchema);
            var scheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(rig.Source, scheduler, schema: eventsSchema);
            var relations = new Eve.Relations.RelationStore(rig.Source, scheduler, events, relationsSchema);
            var founder = await rig.CharacterAsync("Affiliation Founder");
            var notifications = new List<long>();
            var worker = new Eve.Services.Corporations.AllianceApplicationDueWorker(
                rig.Store, rig.Characters, scheduler, relations, events,
                (characterId, _) => { notifications.Add(characterId); return Task.CompletedTask; });
            rig.Store.AllianceAffiliationWriter = worker.WriteAffiliationAsync;
            await worker.RegisterAsync();
            await events.PumpAsync(); // initialize the subscriber cursor before publishing membership changes
            notifications.Clear();

            var corporation = await rig.Store.CreateAsync(founder, Request(), "affiliation-foundation");

            var membership = Assert.Single(await relations.FromAsync(Eve.Relations.RelationKinds.CorporationMember.Name, founder));
            Assert.Equal(corporation.Id, membership.Object);
            Assert.Empty(await relations.FromAsync(Eve.Relations.RelationKinds.AllianceMember.Name, corporation.Id));
            await events.PumpAsync();
            Assert.Equal([founder], notifications);
            await events.PumpAsync();
            Assert.Single(notifications);
        }
        finally
        {
            foreach (var schema in new[] { schedulerSchema, eventsSchema, relationsSchema })
            {
                await using var command = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Accepted_application_and_leaving_move_the_corporation_membership_relation_at_runtime()
    {
        // the Host wires the membership writer in AllianceApplicationDueWorker.RegisterAsync; the relation is what the sessions read
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var schedulerSchema = "corp_join_sched_" + suffix;
        var eventsSchema = "corp_join_events_" + suffix;
        var relationsSchema = "corp_join_relations_" + suffix;
        try
        {
            await Eve.Scheduler.DurableScheduler.MigrateAsync(rig.Source, schedulerSchema);
            await Eve.Events.EventBus.MigrateAsync(rig.Source, eventsSchema);
            await Eve.Relations.RelationStore.MigrateAsync(rig.Source, relationsSchema);
            var scheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(rig.Source, scheduler, schema: eventsSchema);
            var relations = new Eve.Relations.RelationStore(rig.Source, scheduler, events, relationsSchema);
            var worker = new Eve.Services.Corporations.AllianceApplicationDueWorker(
                rig.Store, rig.Characters, scheduler, relations, events, (_, _) => Task.CompletedTask);
            rig.Store.AllianceAffiliationWriter = worker.WriteAffiliationAsync;
            await worker.RegisterAsync();
            await rig.Store.SeedNpcAsync(new SdeReader(rig.Source));
            var npc = (await rig.Store.GetAsync(1000044))!;
            var founder = await rig.CharacterAsync("Relation Founder");
            var member = await rig.CharacterAsync("Relation Member");
            var corporation = await rig.Store.CreateAsync(founder, new("Relation Works", "RELW", "", "", 0.05m), "relation-foundation");

            var application = await rig.Store.ApplyAsync(member, corporation.Id, "Join");
            await rig.Store.RespondAsync(founder, application, 6, "Join", "");
            await rig.Store.RespondAsync(member, application, 2, "Join", "");

            var joined = Assert.Single(await relations.FromAsync(Eve.Relations.RelationKinds.CorporationMember.Name, member));
            Assert.Equal(corporation.Id, joined.Object);
            await rig.Store.LeaveAsync(member, npc.Id);
            var left = Assert.Single(await relations.FromAsync(Eve.Relations.RelationKinds.CorporationMember.Name, member));
            Assert.Equal(npc.Id, left.Object);
        }
        finally
        {
            foreach (var schema in new[] { schedulerSchema, eventsSchema, relationsSchema })
            {
                await using var command = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
    }

    [PgFact]
    public async Task Character_affiliation_scan_returns_bounded_npc_and_player_pages()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.SeedNpcCorporationAsync(1000044);
        var npcCharacter = await rig.CharacterAsync("NPC Page Member");
        var founder = await rig.CharacterAsync("Player Page Member");
        var corporation = await rig.Store.CreateAsync(founder, Request(), "affiliation-page");

        var npcPage = await rig.Characters.AffiliationsAfterAsync(0, 1);
        var npc = Assert.Single(npcPage);
        Assert.Equal(npcCharacter, npc.CharacterId);
        Assert.Equal(1000044, npc.CorporationId);

        var playerPage = await rig.Characters.AffiliationsAfterAsync(npc.CharacterId, 1);
        var player = Assert.Single(playerPage);
        Assert.Equal(founder, player.CharacterId);
        Assert.Equal(corporation.Id, player.CorporationId);
        Assert.Empty(await rig.Characters.AffiliationsAfterAsync(player.CharacterId, 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            rig.Characters.AffiliationsAfterAsync(0, Eve.Characters.PgCharacterStore.CorporationAffiliationPageSize + 1));
    }

    [PgFact]
    public async Task Corporation_membership_and_relation_outbox_roll_back_together()
    {
        await using var rig = await Rig.CreateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var schedulerSchema = "corp_rollback_sched_" + suffix;
        var eventsSchema = "corp_rollback_events_" + suffix;
        var relationsSchema = "corp_rollback_relations_" + suffix;
        try
        {
            await Eve.Scheduler.DurableScheduler.MigrateAsync(rig.Source, schedulerSchema);
            await Eve.Events.EventBus.MigrateAsync(rig.Source, eventsSchema);
            await Eve.Relations.RelationStore.MigrateAsync(rig.Source, relationsSchema);
            var scheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: schedulerSchema);
            var events = new Eve.Events.EventBus(rig.Source, scheduler, schema: eventsSchema);
            var relations = new Eve.Relations.RelationStore(rig.Source, scheduler, events, relationsSchema);
            var notifications = new List<long>();
            var worker = new Eve.Services.Corporations.AllianceApplicationDueWorker(
                rig.Store, rig.Characters, scheduler, relations, events,
                (characterId, _) => { notifications.Add(characterId); return Task.CompletedTask; });
            rig.Store.AllianceAffiliationWriter = worker.WriteAffiliationAsync;
            await worker.RegisterAsync();
            await events.PumpAsync();

            var founder = await rig.CharacterAsync("Rollback Founder");
            rig.Store.CorporationMemberAffiliationWriter = async (connection, transaction, characterId, corporationId, token) =>
            {
                await relations.SetAsync((Npgsql.NpgsqlConnection)connection, (Npgsql.NpgsqlTransaction)transaction,
                    Eve.Relations.RelationKinds.CorporationMember.Name, characterId, corporationId, 1,
                    "corporation membership", cancellationToken: token);
                throw new InvalidOperationException("forced failure after relation write");
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                rig.Store.CreateAsync(founder, Request(), "rollback-affiliation"));

            Assert.Equal(1000044, (await rig.Characters.GetAsync(founder))!.CorporationId);
            Assert.Equal(5000000m, (await rig.Wallets.GetAsync(founder))!.Isk);
            Assert.Empty(await relations.FromAsync(Eve.Relations.RelationKinds.CorporationMember.Name, founder));
            await events.PumpAsync();
            Assert.Empty(notifications);
        }
        finally
        {
            foreach (var schema in new[] { schedulerSchema, eventsSchema, relationsSchema })
            {
                await using var command = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
                await command.ExecuteNonQueryAsync();
            }
        }
    }
}

public sealed class CorporationOfficeTests
{
    private static readonly CorporationOfficeStation Station = new(60000001, 1529, 1000125, 30000142, 0.9, 24);

    [Fact]
    public void HangarLocationId_uses_the_dockable_location_for_station_and_structure_offices()
    {
        var stationOffice = new CorporationOffice(1, 2, 3, Station.Id, Station.SolarSystemId, 0m, 0, 0);
        var structureOffice = stationOffice with { StationId = 1_990_400_001 };

        Assert.Equal(Station.Id, stationOffice.HangarLocationId);
        Assert.Equal(1_990_400_001, structureOffice.HangarLocationId);
    }

    [Fact]
    public void HoldsLocation_accepts_current_and_legacy_hangar_roots()
    {
        var office = new CorporationOffice(10, 20, 30, Station.Id, Station.SolarSystemId, 0m, 0, 0);

        Assert.True(office.HoldsLocation(Station.Id));
        Assert.True(office.HoldsLocation(office.OfficeId));
        Assert.True(office.HoldsLocation(office.OfficeFolderId));
        Assert.False(office.HoldsLocation(Station.Id + 1));
    }

    [PgFact]
    public async Task RentOffice_uses_current_price_for_stale_quote_and_charges_once()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        await SetOfficeRoleAsync(rig, actor, CorporationRoles.RentOffice);
        var service = CreateService(rig);
        var quote = await QuoteAsync(service, actor, corporation.Id);
        Assert.Equal(CorporationOfficeStore.NpcStationOfficeRentalCostIsk, quote);
        Assert.Equal(new Eve.Marshal.PyInt(Eve.Macho.MachoMessage.ProxyNodeId),
            service.MachoResolveObject(Call("MachoResolveObject", actor, corporation.Id, new Eve.Marshal.PyLong(Station.Id))));
        var bound = Assert.IsType<Eve.Marshal.PyTuple>(await service.MachoBindObject(Call("MachoBindObject", actor, corporation.Id,
            new Eve.Marshal.PyLong(Station.Id), Eve.Services.Py.Tuple(new Eve.Marshal.PyStr("GetMyCorporationsOffices"), Eve.Services.Py.Tuple(), Eve.Marshal.PyNone.Instance))));
        Assert.IsType<Eve.Marshal.PySubStruct>(bound.Items[0]);
        Assert.Equal(await service.GetMyCorporationsOffices(Call("GetMyCorporationsOffices", actor, corporation.Id)), bound.Items[1]);
        var before = (await rig.Wallets.GetAsync(corporation.Id))!.Isk;
        var clientQuote = quote + 1m;
        var call = Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyLong((long)clientQuote));

        await service.RentOffice(call);
        await service.RentOffice(call);

        var offices = await rig.OfficeStore.ForCorporationAsync(corporation.Id);
        var office = Assert.Single(offices);
        Assert.Equal(quote, office.RentIsk);
        Assert.Equal(CorporationOfficeStore.OfficeFolderTypeId, (await rig.Items.GetAsync(office.OfficeFolderId))!.TypeId);
        Assert.Equal(rig.Now + CorporationOfficeStore.RentalCycleMs, office.ExpiresAtMs);
        Assert.Equal(before - quote, (await rig.Wallets.GetAsync(corporation.Id))!.Isk);
        var rentDebit = Assert.Single(await rig.Transactions.JournalAsync(corporation.Id), entry => entry.RefTypeId == 13);
        var rentCredit = Assert.Single(await rig.Transactions.JournalAsync(Station.OwnerId), entry => entry.RefTypeId == 13);
        Assert.Equal(Station.OwnerId, rentDebit.CounterpartyId);
        Assert.Equal(corporation.Id, rentCredit.CounterpartyId);
        Assert.Equal((long?)Station.Id, rentDebit.ReferenceId);
        Assert.Equal((long?)Station.Id, rentCredit.ReferenceId);

        await using var bill = rig.Source.CreateCommand(
            $"SELECT amount_isk,due_at_ms,status FROM {rig.CorporationSchema}.office_rent_bills WHERE corporation_id=$1");
        bill.Parameters.Add(new Npgsql.NpgsqlParameter { Value = corporation.Id });
        await using var reader = await bill.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(quote, reader.GetDecimal(0));
        Assert.Equal(rig.Now + CorporationOfficeStore.RentalCycleMs, reader.GetInt64(1));
        Assert.Equal((short)0, reader.GetInt16(2));
        Assert.False(await reader.ReadAsync());
    }

    [PgFact]
    public async Task Rent_office_requires_the_station_service_role()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        await SetOfficeRoleAsync(rig, actor, 0);
        var service = CreateService(rig);
        var quote = await QuoteAsync(service, actor, corporation.Id);
        var before = (await rig.Wallets.GetAsync(corporation.Id))!.Isk;

        var error = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(async () =>
        {
            await service.RentOffice(Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyReal((double)quote)));
        });

        Assert.True(error.Error.IsUserError);
        Assert.Equal("CrpAccessDenied", error.Error.UserErrorMessage);
        Assert.Empty(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        Assert.Equal(before, (await rig.Wallets.GetAsync(corporation.Id))!.Isk);
    }

    [PgFact]
    public async Task Office_rent_insufficient_balance_is_a_NotEnoughMoney_user_error()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        await SetOfficeRoleAsync(rig, actor, CorporationRoles.RentOffice);
        var service = CreateService(rig);
        var quote = await QuoteAsync(service, actor, corporation.Id);
        var available = (await rig.Wallets.GetAsync(corporation.Id))!.Isk;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Transactions.TransferAsync(connection, transaction, corporation.Id, actor, available,
                1, "Return office test funding", rig.Now, $"office-test-insufficient:{corporation.Id}");
            await transaction.CommitAsync();
        }
        var before = (await rig.Wallets.GetAsync(corporation.Id))!.Isk;
        Assert.Equal(0m, before);

        var error = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(async () =>
        {
            await service.RentOffice(
                Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyLong((long)quote)));
        });

        Assert.True(error.Error.IsUserError);
        Assert.Equal("NotEnoughMoney", error.Error.UserErrorMessage);
        Assert.Empty(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        Assert.Equal(before, (await rig.Wallets.GetAsync(corporation.Id))!.Isk);
    }

    [PgFact]
    public async Task Station_office_limit_is_enforced_and_empty_count_matches()
    {
        await using var rig = await Rig.CreateAsync();
        await rig.OfficeStore.WriteAsync(async (connection, transaction) =>
        {
            await rig.OfficeStore.LockStationAsync(connection, transaction, Station.Id);
            for (var i = 0; i < Station.OfficeCapacity; i++)
            {
                var corporationId = 80_000_000L + i;
                var officeFolderId = await rig.Items.CreateAsync(connection, transaction,
                    new Eve.Inventory.NewItem(CorporationOfficeStore.OfficeFolderTypeId, corporationId, Station.Id,
                        Eve.Inventory.ItemFlags.Hangar, Singleton: true));
                await rig.OfficeStore.RentAsync(connection, transaction, corporationId, officeFolderId, Station,
                    CorporationOfficeStore.MinimumRentIsk, rig.Now);
            }
            return 0;
        });

        var (actor, corporation) = await CreateCorporationAsync(rig);
        await SetOfficeRoleAsync(rig, actor, CorporationRoles.RentOffice);
        var service = CreateService(rig);
        var empty = await service.GetEmptyOfficeCount(Call("GetEmptyOfficeCount", actor, corporation.Id));

        Assert.Equal(0L, Assert.IsType<Eve.Marshal.PyInt>(empty).Value);
        var error = await Assert.ThrowsAsync<CorporationError>(async () =>
        {
            await service.RentOffice(Call("RentOffice", actor, corporation.Id,
                new Eve.Marshal.PyReal((double)CorporationOfficeStore.MinimumRentIsk)));
        });
        Assert.Equal("OFFICE_SLOTS_FULL", error.Code);
    }

    [PgFact]
    public async Task Unrent_impounds_corp_hangars_and_rerent_restores_them_without_release_fee()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        var service = CreateService(rig);
        var quote = await QuoteAsync(service, actor, corporation.Id);
        await service.RentOffice(Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyReal((double)quote)));
        var originalOffice = Assert.Single(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        Assert.NotNull(await rig.Items.GetAsync(originalOffice.OfficeFolderId));
        var itemId = await CreateItemAsync(rig, corporation.Id, Station.Id, Eve.Inventory.ItemFlags.CorpSAG3);

        await service.UnrentOffice(Call("UnrentOffice", actor, corporation.Id));
        Assert.Null(await rig.Items.GetAsync(originalOffice.OfficeFolderId));

        Assert.Equal(CorporationOfficeStore.ImpoundedFlag, (await rig.Items.GetAsync(itemId))!.Flag);
        Assert.Empty(await rig.OfficeStore.ForCorporationAsync(corporation.Id));

        var nextQuote = await QuoteAsync(service, actor, corporation.Id);
        await service.RentOffice(Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyReal((double)nextQuote)));
        Assert.Equal(Eve.Inventory.ItemFlags.CorpSAG1, (await rig.Items.GetAsync(itemId))!.Flag);
        var activeOffice = Assert.Single(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        Assert.NotEqual(originalOffice.OfficeFolderId, activeOffice.OfficeFolderId);
        Assert.NotNull(await rig.Items.GetAsync(activeOffice.OfficeFolderId));
    }

    [PgFact]
    public async Task Impound_release_uses_current_fee_when_client_quote_is_stale()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        var service = CreateService(rig);
        var itemId = await CreateItemAsync(rig, corporation.Id, Station.Id, CorporationOfficeStore.ImpoundedFlag);
        var expectedFee = decimal.Round((await QuoteAsync(service, actor, corporation.Id)) / 2m, 2,
            MidpointRounding.AwayFromZero);
        var quote = await service.GetImpoundReleasePrice(Call("GetImpoundReleasePrice", actor, corporation.Id));
        Assert.Equal(expectedFee, (decimal)Assert.IsType<Eve.Marshal.PyReal>(quote).Value);
        var clientQuote = expectedFee + 1m;
        var before = (await rig.Wallets.GetAsync(corporation.Id))!.Isk;
        var ownerBefore = (await rig.Wallets.GetAsync(Station.OwnerId))?.Isk ?? 0m;

        await service.GetItemsFromImpound(Call("GetItemsFromImpound", actor, corporation.Id,
            new Eve.Marshal.PyReal((double)clientQuote)));

        Assert.Equal(before - expectedFee, (await rig.Wallets.GetAsync(corporation.Id))!.Isk);
        Assert.Equal(ownerBefore + expectedFee, (await rig.Wallets.GetAsync(Station.OwnerId))!.Isk);
        Assert.Equal(Eve.Inventory.ItemFlags.CorpSAG1, (await rig.Items.GetAsync(itemId))!.Flag);
    }

    [PgFact]
    public async Task Station_rent_is_credited_to_the_station_owner_and_the_office_is_due_later()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        await SetOfficeRoleAsync(rig, actor, CorporationRoles.RentOffice);
        var service = CreateService(rig);
        var quote = await QuoteAsync(service, actor, corporation.Id);
        var ownerBefore = (await rig.Wallets.GetAsync(Station.OwnerId))?.Isk ?? 0m;

        await service.RentOffice(Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyReal((double)quote)));

        Assert.Equal(ownerBefore + quote, (await rig.Wallets.GetAsync(Station.OwnerId))!.Isk);
        var office = Assert.Single(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        await using var bill = rig.Source.CreateCommand(
            $"SELECT creditor_id FROM {rig.CorporationSchema}.office_rent_bills WHERE office_id=$1 AND status=0");
        bill.Parameters.Add(new Npgsql.NpgsqlParameter { Value = office.OfficeId });
        Assert.Equal(Station.OwnerId, await bill.ExecuteScalarAsync());
    }

    [PgFact]
    public async Task Impound_status_and_release_price_require_current_corporation_membership()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        await SetOfficeRoleAsync(rig, actor, CorporationRoles.RentOffice);
        var service = CreateService(rig);
        var quote = await QuoteAsync(service, actor, corporation.Id);
        await service.RentOffice(Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyReal((double)quote)));
        var office = Assert.Single(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        await CreateItemAsync(rig, corporation.Id, Station.Id, Eve.Inventory.ItemFlags.CorpSAG1);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await Eve.Services.Corporations.StationOfficeImpound.ImpoundAsync(
                rig.Items, rig.OfficeStore, connection, transaction, office, rig.Now, CancellationToken.None);
            await transaction.CommitAsync();
        }

        Assert.Equal(Eve.Marshal.PyBool.True,
            await service.HasCorpImpoundedItems(Call("HasCorpImpoundedItems", actor, corporation.Id)));
        Assert.True(((Eve.Marshal.PyReal)await service.GetImpoundReleasePrice(
            Call("GetImpoundReleasePrice", actor, corporation.Id))).Value > 0);

        await using (var revoke = rig.Source.CreateCommand(
            $"DELETE FROM {rig.CorporationSchema}.members WHERE character_id=$1"))
        {
            revoke.Parameters.Add(new Npgsql.NpgsqlParameter { Value = actor });
            Assert.Equal(1, await revoke.ExecuteNonQueryAsync());
        }

        Assert.Equal(Eve.Marshal.PyBool.False,
            await service.HasCorpImpoundedItems(Call("HasCorpImpoundedItems", actor, corporation.Id)));
        Assert.Equal(new Eve.Marshal.PyInt(0),
            await service.GetImpoundReleasePrice(Call("GetImpoundReleasePrice", actor, corporation.Id)));
    }

    [PgFact]
    public async Task Unpaid_station_office_is_impounded_with_its_hangar_items_and_ends()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        await SetOfficeRoleAsync(rig, actor, CorporationRoles.RentOffice);
        var service = CreateService(rig);
        var quote = await QuoteAsync(service, actor, corporation.Id);
        await service.RentOffice(Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyReal((double)quote)));
        var office = Assert.Single(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        var stationItemId = await CreateItemAsync(rig, corporation.Id, office.HangarLocationId, Eve.Inventory.ItemFlags.CorpSAG1);
        var officeItemId = await CreateItemAsync(rig, corporation.Id, office.OfficeId, Eve.Inventory.ItemFlags.CorpSAG2);
        var folderItemId = await CreateItemAsync(rig, corporation.Id, office.OfficeFolderId, Eve.Inventory.ItemFlags.CorpSAG3);

        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Eve.Services.Corporations.StationOfficeImpound.ImpoundAsync(rig.Items, rig.OfficeStore, connection, transaction, office, rig.Now, CancellationToken.None);
        await transaction.CommitAsync();

        foreach (var itemId in new[] { stationItemId, officeItemId, folderItemId })
        {
            var impounded = (await rig.Items.GetAsync(itemId))!;
            Assert.Equal((Station.Id, CorporationOfficeStore.ImpoundedFlag), (impounded.LocationId, impounded.Flag));
        }
        Assert.Empty(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        Assert.Null(await rig.Items.GetAsync(office.OfficeFolderId));
    }

    [PgFact]
    public async Task A_locked_blueprint_does_not_keep_an_unpaid_office_open()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        await SetOfficeRoleAsync(rig, actor, CorporationRoles.RentOffice);
        var service = CreateService(rig);
        var quote = await QuoteAsync(service, actor, corporation.Id);
        await service.RentOffice(Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyReal((double)quote)));
        var office = Assert.Single(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        var itemId = await CreateItemAsync(rig, corporation.Id, office.HangarLocationId, Eve.Inventory.ItemFlags.CorpSAG1);
        await using (var lockItem = rig.Source.CreateCommand($"UPDATE {rig.InventorySchema}.items SET blueprint_locked=true WHERE id={itemId}"))
            Assert.Equal(1, await lockItem.ExecuteNonQueryAsync());
        var relocated = new List<(long ItemId, int Flag, bool KeepsLock)>();
        rig.Items.LockedItemRelocated = (_, _, item, _, flag, keepsLock, _) =>
        {
            relocated.Add((item.Id, flag, keepsLock));
            return Task.CompletedTask;
        };

        // a Director's own un-rent respects the lock; the unpaid office goes
        await Assert.ThrowsAsync<Eve.Inventory.ItemLockedException>(() => ImpoundAsync(askedByCorporation: true));
        Assert.Single(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        await ImpoundAsync(askedByCorporation: false);

        var impounded = (await rig.Items.GetAsync(itemId))!;
        Assert.Equal((CorporationOfficeStore.ImpoundedFlag, true), (impounded.Flag, impounded.BlueprintLocked));
        Assert.Equal([(itemId, CorporationOfficeStore.ImpoundedFlag, true)], relocated);
        Assert.Empty(await rig.OfficeStore.ForCorporationAsync(corporation.Id));

        async Task ImpoundAsync(bool askedByCorporation)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await Eve.Services.Corporations.StationOfficeImpound.ImpoundAsync(rig.Items, rig.OfficeStore, connection, transaction, office,
                rig.Now, CancellationToken.None, askedByCorporation);
            await transaction.CommitAsync();
        }
    }

    [PgFact]
    public async Task Director_can_trash_impounded_assets_at_the_bound_station()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        var service = CreateService(rig);
        var itemId = await CreateItemAsync(rig, corporation.Id, Station.Id, CorporationOfficeStore.ImpoundedFlag);

        await service.TrashImpoundedOffice(Call("TrashImpoundedOffice", actor, corporation.Id));

        Assert.Null(await rig.Items.GetAsync(itemId));
    }

    [PgFact]
    public async Task Office_list_reads_stop_after_the_session_member_leaves()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        await SetOfficeRoleAsync(rig, actor, CorporationRoles.RentOffice);
        var service = CreateService(rig);
        var quote = await QuoteAsync(service, actor, corporation.Id);
        await service.RentOffice(Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyReal((double)quote)));

        var beforeLeave = Assert.IsType<Eve.Marshal.PyList>(
            await service.GetMyCorporationsOffices(Call("GetMyCorporationsOffices", actor, corporation.Id)));
        Assert.Single(beforeLeave.Items);

        await using (var revoke = rig.Source.CreateCommand(
            $"DELETE FROM {rig.CorporationSchema}.members WHERE character_id=$1"))
        {
            revoke.Parameters.Add(new Npgsql.NpgsqlParameter { Value = actor });
            Assert.Equal(1, await revoke.ExecuteNonQueryAsync());
        }

        var afterLeave = Assert.IsType<Eve.Marshal.PyList>(
            await service.GetMyCorporationsOffices(Call("GetMyCorporationsOffices", actor, corporation.Id)));
        Assert.Empty(afterLeave.Items);
    }

    [PgFact]
    public async Task Office_manager_exports_reference_reads_and_empty_results()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        Eve.Services.IService service = CreateService(rig);
        foreach (var method in new[] { "GetCorporationsWithOffices", "PrimeOfficeItem", "GetEmptyOfficeCount",
            "HasCorpImpoundedItems", "GetImpoundReleasePrice", "TrashImpoundedOffice" })
            Assert.True(service.HasMethod(method), method);
        var corporations = await service.CallAsync(Call("GetCorporationsWithOffices", actor, corporation.Id));
        Assert.Equal(Eve.Marshal.MarshalCodec.Encode(Eve.Marshal.PyValue.PythonSet([])),
            Eve.Marshal.MarshalCodec.Encode(corporations));
        Assert.Equal(Eve.Marshal.PyNone.Instance, await service.CallAsync(Call("PrimeOfficeItem", actor, corporation.Id)));
        Assert.Equal(new Eve.Marshal.PyInt(Station.OfficeCapacity),
            await service.CallAsync(Call("GetEmptyOfficeCount", actor, corporation.Id)));
        Assert.Equal(Eve.Marshal.PyBool.False, await service.CallAsync(Call("HasCorpImpoundedItems", actor, corporation.Id)));
        Assert.Equal(new Eve.Marshal.PyInt(0), await service.CallAsync(Call("GetImpoundReleasePrice", actor, corporation.Id)));
        Assert.Equal(Eve.Marshal.PyNone.Instance, await service.CallAsync(Call("TrashImpoundedOffice", actor, corporation.Id)));
    }

    [PgFact]
    public async Task A_director_can_unrent_and_trash_remote_office_assets_but_cannot_collect_them_remotely()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        var away = Station with { Id = Station.Id + 1 };
        var service = CreateService(rig, away);
        var quote = await QuoteAsync(service, actor, corporation.Id);
        await service.RentOffice(Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyReal((double)quote)));
        var item = await CreateItemAsync(rig, corporation.Id, Station.Id, Eve.Inventory.ItemFlags.CorpSAG3);
        async Task<Eve.Marshal.PyValue> Remote(string method, long caller, params Eve.Marshal.PyValue[] args)
        {
            var call = Call("MachoBindObject", caller, corporation.Id,
                Eve.Services.Py.Tuple(new Eve.Marshal.PyLong(Station.Id)),
                new Eve.Marshal.PyList([new Eve.Marshal.PyStr(method), new Eve.Marshal.PyList(args), Eve.Marshal.PyNone.Instance]));
            call.Session.Set("stationid", new Eve.Marshal.PyLong(away.Id));
            return ((Eve.Marshal.PyTuple)await ((Eve.Services.IService)service).CallAsync(call)).Items[1];
        }
        var stranger = await rig.CharacterAsync("Remote Stranger");
        var denied = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() => Remote("UnrentOffice", stranger));
        Assert.True(denied.Error.IsUserError);
        Assert.Equal("CrpAccessDenied", denied.Error.UserErrorMessage);
        Assert.Single(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        Assert.Equal(Eve.Marshal.PyNone.Instance, await Remote("UnrentOffice", actor));
        Assert.Empty(await rig.OfficeStore.ForCorporationAsync(corporation.Id));
        Assert.Equal(CorporationOfficeStore.ImpoundedFlag, (await rig.Items.GetAsync(item))!.Flag);
        Assert.Equal(Eve.Marshal.PyBool.True, await Remote("HasCorpImpoundedItems", actor));
        var releasePrice = await Remote("GetImpoundReleasePrice", actor);
        Assert.IsType<Eve.Marshal.PyReal>(releasePrice);
        var remoteCollect = await Assert.ThrowsAsync<CorporationError>(() => Remote("GetItemsFromImpound", actor, releasePrice));
        Assert.Equal("OFFICE_STATION_REQUIRED", remoteCollect.Code);
        Assert.NotNull(await rig.Items.GetAsync(item));
        Assert.Equal(Eve.Marshal.PyNone.Instance, await Remote("TrashImpoundedOffice", actor));
        Assert.Null(await rig.Items.GetAsync(item));
    }

    [PgFact]
    public async Task Bill_manager_lists_saves_settings_and_pays_office_rent_in_the_wallet_transaction()
    {
        await using var rig = await Rig.CreateAsync();
        await using (var migrationCheck = rig.Source.CreateCommand("""
            SELECT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema=$1 AND table_name='characters' AND column_name='direct_faction_id')
            """))
        {
            migrationCheck.Parameters.Add(new Npgsql.NpgsqlParameter { Value = rig.CharacterSchema });
            Assert.True((bool)(await migrationCheck.ExecuteScalarAsync())!);
        }
        var (actor, corporation) = await CreateCorporationAsync(rig);
        await rig.SeedNpcCorporationAsync(Station.OwnerId);
        await SetOfficeRoleAsync(rig, actor, CorporationRoles.RentOffice | CorporationRoles.Accountant |
            CorporationRoles.WalletTakeRole(1000) | CorporationRoles.WalletTakeRole(1002));
        var officeManager = CreateService(rig);
        var quote = await QuoteAsync(officeManager, actor, corporation.Id);
        await officeManager.RentOffice(Call("RentOffice", actor, corporation.Id, new Eve.Marshal.PyReal((double)quote)));

        var billMgr = new Eve.Services.Corporations.BillMgrService(
            rig.Store, rig.OfficeStore, rig.Transactions,
            id => id == Station.Id ? Station.OwnerId : null,
            () => rig.Now);
        Assert.Equal("billMgr", billMgr.Name);
        foreach (var method in new[]
                 {
                     "CharPayBill", "GetAutomaticPaySettings", "GetCorporationBills",
                     "GetCorporationBillsReceivable", "PayCorporationBill", "SendAutomaticPaySettings",
                 })
            Assert.True(billMgr.HasMethod(method), method);

        var currentBill = Assert.Single(await rig.OfficeStore.BillsForCorporationAsync(corporation.Id));
        var expectedBill = Eve.Services.Py.KeyVal(
            ("billID", Eve.Services.Py.Number(currentBill.BillId)),
            ("billTypeID", new Eve.Marshal.PyInt(2)),
            ("amount", Eve.Services.Py.Number((double)currentBill.AmountIsk)),
            ("interest", new Eve.Marshal.PyInt(0)),
            ("debtorID", Eve.Services.Py.Number(corporation.Id)),
            ("creditorID", Eve.Services.Py.Number(Station.OwnerId)),
            ("dueDateTime", new Eve.Marshal.PyLong(Eve.Services.Py.FileTimeFromUnixMs(currentBill.DueAtMs))),
            ("paid", new Eve.Marshal.PyInt(0)),
            ("paidDateTime", Eve.Marshal.PyNone.Instance),
            ("paidByOwnerID", new Eve.Marshal.PyInt(0)),
            ("externalID", new Eve.Marshal.PyInt(26)),
            ("externalID2", Eve.Services.Py.Number(currentBill.StationId)));
        var listedBills = Assert.IsType<Eve.Marshal.PyList>(
            await billMgr.CallAsync(Call("GetCorporationBills", actor, corporation.Id)));
        Assert.Equal(new Eve.Marshal.PyList([expectedBill]), listedBills);

        await Assert.ThrowsAsync<MachoWrappedException>(async () =>
            await billMgr.CallAsync(Call("GetCorporationBillsReceivable", 0, Station.OwnerId)));
        Assert.Single(await rig.OfficeStore.BillsForCreditorAsync(Station.OwnerId,
            id => id == Station.Id ? Station.OwnerId : null));

        var initial = Assert.IsType<Eve.Marshal.PyDict>(
            await billMgr.CallAsync(Call("GetAutomaticPaySettings", actor, corporation.Id)));
        var initialOwner = Assert.Single(initial.Entries);
        Assert.Equal(Eve.Services.Py.Number(corporation.Id), initialOwner.Key);
        Assert.Equal(new Eve.Marshal.PyDict(
        [
            new(new Eve.Marshal.PyStr("divisionID"), new Eve.Marshal.PyInt(1000)),
            new(new Eve.Marshal.PyInt(1), Eve.Marshal.PyBool.False),
            new(new Eve.Marshal.PyInt(2), Eve.Marshal.PyBool.False),
            new(new Eve.Marshal.PyInt(3), Eve.Marshal.PyBool.False),
            new(new Eve.Marshal.PyInt(4), Eve.Marshal.PyBool.False),
            new(new Eve.Marshal.PyInt(5), Eve.Marshal.PyBool.False),
        ]), initialOwner.Value);

        var submitted = new Eve.Marshal.PyDict(
        [
            new(new Eve.Marshal.PyInt(corporation.Id), new Eve.Marshal.PyDict(
            [
                new(new Eve.Marshal.PyStr("divisionID"), new Eve.Marshal.PyInt(1002)),
                new(new Eve.Marshal.PyInt(2), Eve.Marshal.PyBool.True),
            ])),
        ]);
        Assert.Equal(Eve.Marshal.PyNone.Instance,
            await billMgr.CallAsync(Call("SendAutomaticPaySettings", actor, corporation.Id, submitted)));
        var settings = Assert.IsType<Eve.Marshal.PyDict>(
            await billMgr.CallAsync(Call("GetAutomaticPaySettings", actor, corporation.Id)));
        var corporationSettings = Assert.Single(settings.Entries);
        Assert.Equal(Eve.Services.Py.Number(corporation.Id), corporationSettings.Key);
        Assert.Equal(new Eve.Marshal.PyDict(
        [
            new(new Eve.Marshal.PyStr("divisionID"), new Eve.Marshal.PyInt(1002)),
            new(new Eve.Marshal.PyInt(1), Eve.Marshal.PyBool.False),
            new(new Eve.Marshal.PyInt(2), Eve.Marshal.PyBool.True),
            new(new Eve.Marshal.PyInt(3), Eve.Marshal.PyBool.False),
            new(new Eve.Marshal.PyInt(4), Eve.Marshal.PyBool.False),
            new(new Eve.Marshal.PyInt(5), Eve.Marshal.PyBool.False),
        ]), corporationSettings.Value);

        var beforePayment = (await rig.Wallets.GetAsync(corporation.Id))!.Isk;
        var announced = new List<WalletBalanceChange>();
        rig.Transactions.BalanceCommitted += announced.Add;
        var capture = new PacketCapture();
        var session = new ClientSession(capture)
        {
            SessionId = 908,
            ClientId = 909,
            UserId = 910,
            CharacterId = actor,
        };
        session.Set("corpid", new PyLong(corporation.Id));
        session.Set("rolesAtAll", new PyLong(CorporationRoles.Accountant));
        session.Set("corporationID", new PyLong(corporation.Id));
        session.Set("stationid", new PyLong(Station.Id));
        var sessions = new CharacterSessions();
        sessions.Enter(actor, session);
        using var announcer = new WalletAnnouncer(rig.Transactions, sessions);
        var registry = new ServiceRegistry();
        registry.Register(billMgr);
        var dispatcher = new PacketDispatcher(registry);
        var open = new SessionOpen(908, 909, 910, 0, "127.0.0.1", "EN", "GB");
        var request = CallPacket(open, 1, "billMgr", "PayCorporationBill",
            new PyLong(currentBill.BillId), new PyInt(1000));
        Assert.True(await dispatcher.DispatchAsync(MarshalCodec.Decode(MarshalCodec.Encode(request)), session));
        var replies = capture.Sent.Select(packet =>
            Assert.IsType<MachoPacket>(MachoPacket.Decode(packet))).ToArray();
        Assert.Equal(2, replies.Length);
        var expectedNotification = ClientNotification.Build(910, session.NodeId, "OnAccountChange",
            "*corpid&corpAccountKey", new PyValue[]
            {
                new PyStr("cash"), new PyInt(corporation.Id), new PyReal((double)(beforePayment - quote)),
            }, 0);
        Assert.Equal(MarshalCodec.Encode(expectedNotification), MarshalCodec.Encode(capture.Sent[0]));
        Assert.Equal(MachoMessage.CallRsp, replies[1].Type);
        Assert.Equal(PyNone.Instance, CallResult(capture.Sent[1]));
        Assert.Equal(beforePayment - quote, (await rig.Wallets.GetAsync(corporation.Id))!.Isk);
        var billPayment = Assert.Single(await rig.Transactions.JournalAsync(corporation.Id),
            entry => entry.OperationKey.StartsWith($"office-rent-bill:{currentBill.BillId}:payment", StringComparison.Ordinal));
        var billCredit = Assert.Single(await rig.Transactions.JournalAsync(Station.OwnerId),
            entry => entry.OperationKey.StartsWith($"office-rent-bill:{currentBill.BillId}:credit", StringComparison.Ordinal));
        Assert.Equal(Station.OwnerId, billPayment.CounterpartyId);
        Assert.Equal(corporation.Id, billCredit.CounterpartyId);
        Assert.Equal((long?)Station.Id, billPayment.ReferenceId);
        Assert.Equal((long?)Station.Id, billCredit.ReferenceId);
        Assert.Equal(new WalletBalanceChange(corporation.Id, 1000, beforePayment - quote), announced[0]);
        Assert.Equal(new WalletBalanceChange(Station.OwnerId, 1000,
            (await rig.Wallets.GetAsync(Station.OwnerId))!.Isk), announced[1]);
        Assert.Equal(2, announced.Count);
        var receivable = Assert.IsType<Eve.Marshal.PyList>(
            await billMgr.CallAsync(Call("GetCorporationBillsReceivable", actor, corporation.Id)));
        Assert.Empty(receivable.Items);
        var nextBill = Assert.Single(await rig.OfficeStore.BillsForCorporationAsync(corporation.Id));
        Assert.Equal(rig.Now + 2 * Eve.Corporations.CorporationOfficeStore.RentalCycleMs, nextBill.DueAtMs);
    }

    private static Eve.Services.Corporations.OfficeManagerService CreateService(Rig rig, CorporationOfficeStation? otherStation = null) =>
        new(rig.OfficeStore, rig.Store, rig.Characters, rig.Items, rig.Transactions,
            id => id == Station.Id ? Station : otherStation?.Id == id ? otherStation : null, () => rig.Now);

    private static Eve.Services.ServiceCall Call(string method, long actor, long corporationId,
        params Eve.Marshal.PyValue[] args)
    {
        var session = new Eve.Services.ClientSession { CharacterId = actor };
        session.Set("corpid", new Eve.Marshal.PyLong(corporationId));
        session.Set("corporationID", new Eve.Marshal.PyLong(corporationId));
        session.Set("stationid", new Eve.Marshal.PyLong(Station.Id));
        return new Eve.Services.ServiceCall { Method = method, Args = args, Session = session };
    }

    private static async Task<decimal> QuoteAsync(Eve.Services.Corporations.OfficeManagerService service,
        long actor, long corporationId)
    {
        var result = await service.GetPriceQuote(Call("GetPriceQuote", actor, corporationId,
            new Eve.Marshal.PyLong(corporationId)));
        return decimal.Round((decimal)Assert.IsType<Eve.Marshal.PyLong>(result).Value, 2);
    }

    [PgFact]
    public async Task Office_price_quotes_refuse_a_client_selected_foreign_corporation()
    {
        await using var rig = await Rig.CreateAsync();
        var (actor, corporation) = await CreateCorporationAsync(rig);
        var service = CreateService(rig);

        var error = await Assert.ThrowsAsync<Eve.Services.MachoWrappedException>(() => service.GetPriceQuote(
            Call("GetPriceQuote", actor, corporation.Id, new Eve.Marshal.PyLong(corporation.Id + 1))).AsTask());

        Assert.True(error.Error.IsUserError);
        Assert.Equal("CrpAccessDenied", error.Error.UserErrorMessage);
    }

    private static async Task<(long Actor, Corporation Corporation)> CreateCorporationAsync(Rig rig)
    {
        var actor = await rig.CharacterAsync("Office Manager CEO");
        var corporation = await rig.Store.CreateAsync(actor,
            new NewCorporation("Office Operations", "OFFOP", "Office test.", "https://example.invalid", 0.05m,
                Settings: JsonSerializer.SerializeToElement(new { shape1 = 1, color1 = 2 })),
            "office-test-founding");
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Transactions.TransferAsync(connection, transaction, actor, corporation.Id, 2_000_000m,
            1, "Office test funding", rig.Now, $"office-test-funding:{corporation.Id}");
        await transaction.CommitAsync();
        return (actor, corporation);
    }

    private static async Task SetOfficeRoleAsync(Rig rig, long characterId, long roleMask)
    {
        await using (var roles = rig.Source.CreateCommand(
            $"UPDATE {rig.CorporationSchema}.members SET roles=$2 WHERE character_id=$1"))
        {
            roles.Parameters.Add(new Npgsql.NpgsqlParameter { Value = characterId });
            roles.Parameters.Add(new Npgsql.NpgsqlParameter { Value = roleMask });
            Assert.Equal(1, await roles.ExecuteNonQueryAsync());
        }
        await using var suspended = rig.Source.CreateCommand(
            $"UPDATE {rig.CorporationSchema}.corporations SET ceo_roles_suspended=true WHERE ceo_id=$1");
        suspended.Parameters.Add(new Npgsql.NpgsqlParameter { Value = characterId });
        Assert.Equal(1, await suspended.ExecuteNonQueryAsync());
    }

    private static async Task<long> CreateItemAsync(Rig rig, long corporationId, long stationId, int flag)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var id = await rig.Items.CreateAsync(connection, transaction,
            new Eve.Inventory.NewItem(34, corporationId, stationId, flag, Singleton: true));
        await transaction.CommitAsync();
        return id;
    }

    private static PyValue? CallResult(PyValue response)
    {
        var state = ((PyTuple)((PyObject)response).Args).Items;
        var payload = (PyTuple)state[4];
        return payload.Items[0] is PySubStream { Decoded: { } inner } ? inner : payload.Items[0];
    }

    private static PyValue CallPacket(SessionOpen open, long callId, string service, string method, params PyValue[] args)
    {
        var body = new PyTuple([new PyInt(1), new PyStr(method), new PyTuple(args), PyNone.Instance]);
        var payload = new PyTuple([new PyTuple([new PyInt(0), new PySubStream(body)])]);
        var source = new PyTuple([new PyInt(2), new PyLong((long)open.ClientId), new PyInt(callId), PyNone.Instance]);
        var destination = new PyTuple([new PyInt(8), new PyStr(service), PyNone.Instance]);
        return new PyObject(new PyStr("carbon.common.script.net.machoNetPacket.CallReq"),
            new PyTuple([new PyInt(MachoMessage.CallReq), source, destination, new PyInt(open.UserId), payload,
                PyNone.Instance, .. Enumerable.Repeat<PyValue>(PyNone.Instance, 8)]));
    }

    private sealed class PacketCapture : IPacketSink
    {
        public List<PyValue> Sent { get; } = [];
        public void Send(PyValue packet) => Sent.Add(packet);
    }
}
