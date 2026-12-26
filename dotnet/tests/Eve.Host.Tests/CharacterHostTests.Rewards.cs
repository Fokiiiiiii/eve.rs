using Eve.Agents;
using Eve.Dungeons.Incursions;
using Eve.FactionWarfare;
using Eve.Macho;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Services.Space.Homefront;
using Eve.Universe;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [PgFact]
    public async Task Fixed_mission_points_match_the_offer_journal_and_single_committed_wallet_credit()
    {
        await using var rig = await CharacterHostRig.CreateAsync(simSocket: "tcp:127.0.0.1:1");
        var pilot = await rig.CreateCharacterAsync();
        await rig.FundAsync(pilot, 1000);
        var sde = new SdeReader(rig.Source);
        var agent = (await sde.ReadAsync("npcCharacters", [StoryAgent])).Single().Doc;
        var catalog = await MissionStaticCatalog.LoadAsync(new SdeReader(rig.Source, MissionStaticCatalog.DefaultSchema));
        var mission = catalog.Missions.First(row => row.Kill is { DungeonId: not null, ObjectiveTypeId: null }
            && row.Courier is null && catalog.Level(row.MissionId).Level == 1 && !catalog.IsEpicArcStep(row.MissionId));
        using var export = new RewardExport();
        export.Write("missions", $$"""
            {"_key":{{mission.MissionId}},"fixedLpRewardAlpha":47,"fixedLpRewardOmega":113}
            """);
        var original = Environment.GetEnvironmentVariable(ClientStaticData.DirectoryVariable);
        try
        {
            Environment.SetEnvironmentVariable(ClientStaticData.DirectoryVariable, export.DirectoryPath);
            await rig.RestartAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(ClientStaticData.DirectoryVariable, original);
        }

        var sink = new RecordingPacketSink();
        var session = new ClientSession { CharacterId = pilot, UserId = 1, Sink = sink };
        session.Set("charid", new PyLong(pilot));
        session.Set("stationid", new PyLong(agent.GetProperty("locationID").GetInt64()));
        rig.Sessions.Enter(pilot, session);
        var agents = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("agentMgr"));
        async Task<PyValue> Bound(string method, params PyValue[] args) =>
            Assert.IsType<PyTuple>(await CallAsync(agents, "MachoBindObject", session, new PyInt(StoryAgent),
                Py.Tuple(new PyStr(method), Py.Tuple(args), PyNone.Instance))).Items[1];
        var store = new AgentMissionStore(rig.Source, rig.AgentsSchema);
        var now = DateTimeOffset.UtcNow;
        await store.OfferAsync(pilot, StoryAgent, new AgentMissionContent(mission.MissionId, mission.NameId,
            mission.NameEn, "encounter", false), now, "fixed:offer");
        Assert.Equal(113, Assert.IsType<PyInt>(Field(await Bound("GetMissionObjectiveInfo"), "loyaltyPoints")).Value);
        await Bound("DoAction", new PyInt(AgentDialogueToken.Accept));
        Assert.NotNull(await store.MarkObjectiveCompletedAsync(pilot, StoryAgent, DateTimeOffset.UtcNow, "fixed:objective"));
        var journal = await Bound("GetMissionJournalInfo");
        Assert.Equal(113, Assert.IsType<PyInt>(Field(Field(journal, "objectives"), "loyaltyPoints")).Value);
        await Bound("DoAction", new PyInt(AgentDialogueToken.CompleteReady));
        await Bound("DoAction", new PyInt(AgentDialogueToken.CompleteReady));
        Assert.Equal(AgentMissionState.Completed, (await store.ReadAsync(pilot, StoryAgent))!.State);
        Assert.Single(Notifications(sink), item => item.Name == "OnLPChange");
        Assert.Equal(113, await WalletPointsAsync(rig, pilot, agent.GetProperty("corporationID").GetInt64()));
        Assert.Equal(1, await ScalarAsync(rig,
            $"SELECT count(*) FROM {rig.WalletSchema}.lp_journal WHERE holder_id = {pilot} AND reason = 'agent_mission' AND delta = 113"));
    }

    [PgFact]
    public async Task Militia_kill_rewards_enlisted_enemy_attackers_once_and_delivers_the_kill_notice()
    {
        const long friendly = FwFactions.MinmatarRepublic, enemy = FwFactions.AmarrEmpire;
        var system = checked((int)FwWarzones.SystemsOf(FwWarzones.AmarrMinmatar)[0]);
        var original = Environment.GetEnvironmentVariable("EVE_FW_KILL_LP");
        await using var rig = await CreateAsync();
        async Task<CharacterHostRig> CreateAsync()
        {
            try
            {
                Environment.SetEnvironmentVariable("EVE_FW_KILL_LP", "101");
                return await CharacterHostRig.CreateAsync();
            }
            finally
            {
                Environment.SetEnvironmentVariable("EVE_FW_KILL_LP", original);
            }
        }
        var first = await rig.CreateCharacterAsync();
        var second = await rig.CreateCharacterAsync();
        var neutral = await rig.CreateCharacterAsync();
        var victim = await rig.CreateCharacterAsync();
        var sink = new RecordingPacketSink();
        rig.Sessions.Enter(first, new ClientSession { CharacterId = first, Sink = sink });
        var issuer = FwFactions.MilitiaCorporationOf(friendly);
        var kill = new ShipKillmailEvent(victim, 0, 0, 0, 2_700_000_001, 587, system, rig.NowUnixMs, 100, 501,
            [new(first, 0, 0, 0, 501, 587, 1, 20, null, 4, friendly),
             new(second, 0, 0, 0, 502, 587, 2, 50, null, 3, friendly),
             new(second, 0, 0, 0, 502, 587, 3, 10, null, 2, friendly),
             new(neutral, 0, 0, 0, 503, 587, 4, 20, null, 1, 0)], [], VictimWarFactionId: enemy);
        await rig.Events.PublishAsync(ShipKillmailEvent.Topic, kill with { ShipId = kill.ShipId + 1, VictimWarFactionId = friendly });
        await rig.Events.PublishAsync(ShipKillmailEvent.Topic, kill with { ShipId = kill.ShipId + 2, VictimWarFactionId = 0 });
        await rig.Events.PublishAsync(ShipKillmailEvent.Topic, kill with { ShipId = kill.ShipId + 3, SelfDestructed = true });
        await rig.Events.PublishAsync(ShipKillmailEvent.Topic, kill with { ShipId = kill.ShipId + 4, ShipTypeId = Eve.Ships.CharacterShips.CapsuleTypeId });
        await rig.Events.PublishAsync(ShipKillmailEvent.Topic, kill);
        await rig.Events.PublishAsync(ShipKillmailEvent.Topic, kill);
        await rig.Events.PumpAsync();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && !Notifications(sink).Any(item => item.Name == "OnLPChange"))
            await Task.Delay(50);
        Assert.Single(Notifications(sink), item => item.Name == "OnLPChange");
        await rig.RestartAsync();
        Assert.Equal(51, await WalletPointsAsync(rig, first, issuer));
        Assert.Equal(50, await WalletPointsAsync(rig, second, issuer));
        Assert.Equal(0, await WalletPointsAsync(rig, neutral, issuer));
        Assert.Equal(2, await ScalarAsync(rig,
            $"SELECT count(*) FROM {rig.WalletSchema}.lp_journal WHERE reason = 'fw_player_kill' AND issuer_corp_id = {issuer}"));
        var notice = Assert.Single(await NoticesAsync(rig, first), item => (int?)item["typeID"] == 105);
        Assert.Equal(victim, (long?)notice["data"]?["charRefID"]);
        Assert.Equal(issuer, (long?)notice["data"]?["corpID"]);
        Assert.Equal(51, (long?)notice["data"]?["amount"]);
        Assert.Equal(system, (int?)notice["data"]?["locationID"]);
    }

    [PgFact]
    public async Task Registered_site_rewards_use_native_thresholds_and_commit_one_journal_entry_per_pilot()
    {
        var catalog = HomefrontCatalog.Load();
        var operation = catalog.Operations.First(row => !row.Universal && row.Family == HomefrontRules.DreadAssault);
        var group = IncursionRewardRules.GroupOf(IncursionSiteRole.Vanguard);
        using var export = new RewardExport();
        export.Write("grouprewards", $$"""
            {"_key":{{group.Id}},"tables":[{"securityCriteria":1,"rewardType":2,"delayed":0,"entries":[{"playerCount":2,"quantity":735}]},{"securityCriteria":0,"rewardType":1,"delayed":1,"entries":[{"playerCount":2,"quantity":83}]}]}
            {"_key":{{operation.RewardTable}},"tables":[{"securityCriteria":0,"rewardType":2,"delayed":0,"entries":[{"playerCount":1,"quantity":55},{"playerCount":2,"quantity":741}]}]}
            """);
        var original = Environment.GetEnvironmentVariable(ClientStaticData.DirectoryVariable);
        async Task<CharacterHostRig> CreateAsync()
        {
            try
            {
                Environment.SetEnvironmentVariable(ClientStaticData.DirectoryVariable, export.DirectoryPath);
                return await CharacterHostRig.CreateAsync(simSocket: "tcp:127.0.0.1:1");
            }
            finally
            {
                Environment.SetEnvironmentVariable(ClientStaticData.DirectoryVariable, original);
            }
        }
        await using var rig = await CreateAsync();
        var first = await rig.CreateCharacterAsync();
        var second = await rig.CreateCharacterAsync();
        long[] pilots = [first, second];
        var state = new HomefrontState { DungeonId = operation.DungeonId, SolarSystemId = 30000142 };
        foreach (var pilot in pilots)
        {
            await rig.FundAsync(pilot, 1000);
            state.Work[pilot] = new HomefrontWork { QualifiedAtMs = 1 };
        }
        var homefront = Assert.IsType<HomefrontDirector>(rig.Space.HomefrontRepairInstance!.Target);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var committed = await homefront.PayAllAsync(connection, transaction, 800001, state, operation, pilots, default);
            await transaction.CommitAsync();
            foreach (var announce in committed) announce();
        }
        Assert.Equal(741, state.Payout!.Each);

        const long instanceId = 810001;
        var crew = System.Text.Json.JsonSerializer.Serialize(pilots.Select(id => new IncursionCrewMember(id, 5, false, false)));
        await using (var setup = rig.Source.CreateCommand($"""
            INSERT INTO {rig.SpaceSchema}.incursions (id, band, constellation_id, staging_system_id, systems, phase,
                phase_since_ms, phase_due_ms, influence, started_ms)
            VALUES (820001, 'highsec', 20000020, 30000142, ARRAY[30000142], 'established', 1, 9999999999999, 1, 1);
            INSERT INTO {rig.SpaceSchema}.incursion_sites (incursion_id, site_index, dungeon_id, origin_x, origin_y, origin_z,
                instance_id, role, solar_system_id, crew)
            VALUES (820001, 0, 1, 0, 0, 0, {instanceId}, 'vanguard', 30000142, @crew::jsonb);
            INSERT INTO {rig.SpaceSchema}.incursion_contributions (instance_id, character_id, fleet_id, damage, assisted)
            VALUES ({instanceId}, {first}, 5, 20, false), ({instanceId}, {second}, 5, 0, true);
            """))
        {
            setup.Parameters.AddWithValue("crew", crew);
            await setup.ExecuteNonQueryAsync();
        }
        await rig.Events.PublishAsync("content.dungeon.completed", new { instanceId });
        await rig.Events.PublishAsync("content.dungeon.completed", new { instanceId });
        await rig.Events.PumpAsync();
        var service = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("rewardMgr"));
        foreach (var pilot in pilots)
        {
            var session = new ClientSession { CharacterId = pilot };
            var log = Assert.Single(Assert.IsType<PyList>(await CallAsync(service, "GetRewardLPLogs", session)).Items);
            Assert.Equal(2, Assert.IsType<PyInt>(Field(log, "numberOfPlayers")).Value);
            Assert.Equal(83, Assert.IsType<PyInt>(Field(log, "lpAmountAddedToPool")).Value);
            foreach (var amount in new[] { 735, 741 })
                Assert.Equal(1, await ScalarAsync(rig, $"""
                    SELECT count(*) FROM {rig.WalletSchema}.journal
                    WHERE owner_id = {pilot} AND ref_type_id = 99 AND amount = {amount} AND reason LIKE 'DESC: %'
                    """));
        }
    }

    private static async Task<long> WalletPointsAsync(CharacterHostRig rig, long pilot, long issuer)
    {
        var session = new ClientSession { CharacterId = pilot };
        session.Set("charid", new PyLong(pilot));
        var service = Assert.IsAssignableFrom<IService>(rig.Registry.Lookup("LPSvc"));
        var balances = await CallAsync(service, "GetAllMyCharacterWalletLPBalances", session);
        return Assert.IsType<PyList>(Field(balances, "lines")).Items.Cast<PyTuple>()
            .Where(row => Assert.IsType<PyInt>(row.Items[0]).Value == issuer)
            .Select(row => Assert.IsType<PyInt>(row.Items[1]).Value).SingleOrDefault();
    }
}
