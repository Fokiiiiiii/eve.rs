using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Agents;
using Eve.FactionWarfare;
using Eve.GameStore;
using Eve.Marshal;
using Eve.Relations;
using Eve.Scheduler;
using Eve.Services;
using Npgsql;

namespace Eve.Host.Tests;

public sealed partial class CharacterHostTests
{
    [PgFact]
    public async Task Corporation_enlistment_inbox_distinguishes_requests_withdrawals_and_effective_changes()
    {
        await using var rig = await CharacterHostRig.CreateAsync(nowUnixMs: 1_799_956_000_000);
        var (director, offline, outsider) = await SeedTransitionAudienceAsync(rig);
        var service = rig.Registry.Lookup("facWarMgr")!;
        var session = TransitionSession(director);
        const long faction = FwFactions.AmarrEmpire;
        async Task Invoke(string method, params PyValue[] args) =>
            _ = await service.CallAsync(new ServiceCall { Method = method, Args = args, Session = session });

        await Invoke("JoinFactionAsCorporation", new PyInt(faction));
        await Invoke("JoinFactionAsCorporation", new PyInt(faction)); // same pending request
        await Invoke("WithdrawJoinFactionAsCorporation");
        await AssertNoticesAsync([81, 83]);

        await Invoke("JoinFactionAsCorporation", new PyInt(faction));
        rig.AdvanceTo(FwRules.NextDowntimeMs(rig.NowUnixMs));
        await Invoke("GetCorporationWarFactionID", new PyInt(CharacterHostRigCorporation));
        await Invoke("GetCorporationWarFactionID", new PyInt(CharacterHostRigCorporation));
        await AssertNoticesAsync([58, 81, 81, 83]);

        await Invoke("LeaveFactionAsCorporation");
        await Invoke("WithdrawLeaveFactionAsCorporation");
        await AssertNoticesAsync([58, 81, 81, 82, 83, 84]);

        await Invoke("LeaveFactionAsCorporation");
        rig.AdvanceTo(FwRules.NextDowntimeMs(rig.NowUnixMs));
        await Invoke("GetCorporationWarFactionID", new PyInt(CharacterHostRigCorporation));
        await Invoke("GetCorporationWarFactionID", new PyInt(CharacterHostRigCorporation));
        await AssertNoticesAsync([58, 59, 81, 81, 82, 82, 83, 84]);

        async Task AssertNoticesAsync(int[] types)
        {
            foreach (var recipient in new[] { director, offline })
            {
                var rows = await WaitForTransitionInboxAsync(rig, recipient,
                    [58, 59, 81, 82, 83, 84], types.Length);
                Assert.Equal(types, rows.Select(row => row["typeID"]!.GetValue<int>()).Order());
                foreach (var row in rows)
                {
                    var data = Assert.IsType<JsonObject>(row["data"]);
                    Assert.Equal(2, data.Count);
                    Assert.Equal(CharacterHostRigCorporation, data["corpID"]!.GetValue<long>());
                    Assert.Equal(faction, data["factionID"]!.GetValue<long>());
                }
            }
            Assert.Empty(await ReadTransitionInboxAsync(rig, outsider, [58, 59, 81, 82, 83, 84]));
        }
    }

    [PgFact]
    public async Task Friendly_fire_inbox_delivers_each_started_and_completed_timer_once_to_corporation_members()
    {
        await using var rig = await CharacterHostRig.CreateAsync(nowUnixMs: 1_799_956_000_000);
        var (director, offline, outsider) = await SeedTransitionAudienceAsync(rig);
        var registry = rig.Registry.Lookup("corpRegistry")!;
        var session = TransitionSession(director);
        foreach (var enable in new[] { false, true })
        {
            var finish = rig.NowUnixMs + (long)TimeSpan.FromDays(1).TotalMilliseconds;
            var startType = enable ? 143 : 144;
            var endType = enable ? 145 : 146;
            var call = new ServiceCall
            {
                Method = "RegisterNewAggressionSettings", Args = [enable ? PyBool.True : PyBool.False], Session = session,
            };
            await registry.CallAsync(call);
            await registry.CallAsync(call);

            foreach (var recipient in new[] { director, offline })
            {
                var start = Assert.Single(await WaitForTransitionInboxAsync(rig, recipient, [startType], 1));
                var data = Assert.IsType<JsonObject>(start["data"]);
                Assert.Equal(3, data.Count);
                Assert.Equal(CharacterHostRigCorporation, data["corpID"]!.GetValue<long>());
                Assert.Equal(director, data["charID"]!.GetValue<long>());
                Assert.Equal(Py.FileTimeFromUnixMs(finish).ToString(CultureInfo.InvariantCulture),
                    data["timeFinished"]!["value"]!.GetValue<string>());
                Assert.Empty(await ReadTransitionInboxAsync(rig, recipient, [endType]));
            }
            rig.AdvanceTo(finish);
            await rig.Scheduler.RunDueAsync();
            foreach (var recipient in new[] { director, offline })
            {
                var end = Assert.Single(await WaitForTransitionInboxAsync(rig, recipient, [endType], 1));
                var data = Assert.IsType<JsonObject>(end["data"]);
                Assert.Single(data);
                Assert.Equal(CharacterHostRigCorporation, data["corpID"]!.GetValue<long>());
            }
            Assert.Empty(await ReadTransitionInboxAsync(rig, outsider, [startType, endType]));
        }
    }

    [PgFact]
    public async Task NPC_standing_change_reaches_only_the_affected_character_once_with_numeric_rows()
    {
        await using var rig = await CharacterHostRig.CreateAsync(nowUnixMs: 1_799_956_000_000);
        var pilot = await rig.CreateCharacterAsync();
        var outsider = await rig.CreateCharacterAsync();
        await using var scheduler = new DurableScheduler(rig.Source, () => rig.NowUnixMs, schema: rig.SchedulerSchema);
        var relations = new RelationStore(rig.Source, scheduler, rig.Events, rig.RelationsSchema);
        const long faction = FwFactions.AmarrEmpire;
        await relations.SetAsync(RelationKinds.Standing.Name, faction, pilot, 1.25);
        await relations.SetAsync(RelationKinds.Standing.Name, faction, pilot, 1.25);

        var notice = Assert.Single(await WaitForTransitionInboxAsync(rig, pilot, [3001], 1));
        Assert.Equal(faction, notice["senderID"]!.GetValue<long>());
        var row = Assert.IsType<JsonArray>(Assert.Single(Assert.IsType<JsonArray>(notice["data"])));
        Assert.Equal(5, row.Count);
        Assert.Equal(faction, row[0]!.GetValue<long>());
        Assert.Equal(pilot, row[1]!.GetValue<long>());
        Assert.Equal(0.125, row[2]!.GetValue<double>());
        Assert.Empty(await ReadTransitionInboxAsync(rig, outsider, [3001]));
    }

    [PgFact]
    public async Task Offered_storyline_mission_notifies_only_its_pilot_once()
    {
        await using var rig = await CharacterHostRig.CreateAsync(nowUnixMs: 1_799_956_000_000);
        var pilot = await rig.CreateCharacterAsync();
        var outsider = await rig.CreateCharacterAsync();
        var sde = new Eve.Sde.SdeReader(rig.Source);
        var agents = AgentCatalog.Build(await sde.ReadAsync("npcCharacters"), [], _ => null, _ => false);
        var agent = agents.First(Eve.Services.Core.StorylineOffers.IsStorylineAgent).AgentId;
        var missions = new AgentMissionStore(rig.Source, rig.AgentsSchema, rig.Scheduler, rig.Events);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(rig.NowUnixMs);
        var content = new AgentMissionContent(51, 0, "Storyline offer", "trade", true);
        Assert.NotNull(await missions.OfferAsync(pilot, agent, content, now, "storyline-offer"));
        Assert.Null(await missions.OfferAsync(pilot, agent, content, now, "storyline-offer"));

        var notice = Assert.Single(await WaitForTransitionInboxAsync(rig, pilot, [73], 1));
        Assert.Equal(agent, notice["senderID"]!.GetValue<long>());
        Assert.Empty(Assert.IsType<JsonObject>(notice["data"]));
        Assert.Empty(await ReadTransitionInboxAsync(rig, outsider, [73]));
    }

    [PgFact]
    public async Task War_declaration_variants_reach_only_the_defender_and_keep_the_client_data()
    {
        await using var rig = await CharacterHostRig.CreateAsync(nowUnixMs: 1_799_956_000_000);
        const long alliance = 99_000_001;
        const long structureId = 1_040_000_000_001;
        var (director, offline, outsider) = await SeedTransitionAudienceAsync(rig);
        await rig.AddStructureAsync(structureId);
        await using (var seed = rig.Source.CreateCommand($"""
            INSERT INTO {rig.CorporationsSchema}.owner_names(owner_id,name_key,ticker_key)
            VALUES ($1,'war-test-alliance','wta')
            """))
        {
            seed.Parameters.AddWithValue(alliance);
            await seed.ExecuteNonQueryAsync();
        }
        await using (var seed = rig.Source.CreateCommand($"""
            INSERT INTO {rig.CorporationsSchema}.alliances
                (id,name,short_name,description,url,executor_corporation_id,creator_corporation_id,creator_character_id,created_ms,founding_key)
            VALUES ($1,'War Test Alliance','WTA','','',$2,$2,$3,1,'war-test-alliance')
            """))
        {
            seed.Parameters.AddWithValue(alliance);
            seed.Parameters.AddWithValue(CharacterHostRigCorporation);
            seed.Parameters.AddWithValue(director);
            await seed.ExecuteNonQueryAsync();
        }
        await using (var seed = rig.Source.CreateCommand($"""
            INSERT INTO {rig.CorporationsSchema}.alliance_members(alliance_id,corporation_id,started_ms,chosen_executor_id)
            VALUES ($1,$2,1,$2)
            """))
        {
            seed.Parameters.AddWithValue(alliance);
            seed.Parameters.AddWithValue(CharacterHostRigCorporation);
            await seed.ExecuteNonQueryAsync();
        }

        await using var scheduler = new DurableScheduler(rig.Source, () => rig.NowUnixMs, schema: rig.SchedulerSchema);
        var relations = new RelationStore(rig.Source, scheduler, rig.Events, rig.RelationsSchema);
        var declared = Py.FileTimeFromUnixMs(rig.NowUnixMs);
        var started = declared + TimeSpan.TicksPerDay;
        foreach (var (type, defender, isMutual) in new[]
        {
            (5, alliance, true), (27, CharacterHostRigCorporation, true),
            (224, CharacterHostRigCorporation, false), (225, alliance, false),
        })
        {
            var attacker = 98_200_000L + type;
            var attrs = new
            {
                timeDeclared = declared.ToString(CultureInfo.InvariantCulture),
                timeStarted = started.ToString(CultureInfo.InvariantCulture),
                warHQID = isMutual ? (long?)null : structureId,
            };
            var reason = isMutual ? "mutual invitation accepted" : "declared";
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await relations.SetAsync(connection, transaction, RelationKinds.War.Name, attacker, defender, 1, reason, attrs);
                await relations.SetAsync(connection, transaction, RelationKinds.War.Name, attacker, defender, 1, reason, attrs);
                await transaction.CommitAsync();
            }
            foreach (var recipient in new[] { director, offline })
            {
                var notice = Assert.Single(await WaitForTransitionInboxAsync(rig, recipient, [type], 1));
                var data = Assert.IsType<JsonObject>(notice["data"]);
                Assert.Equal(attacker, data["declaredByID"]!.GetValue<long>());
                Assert.Equal(defender, data["againstID"]!.GetValue<long>());
                Assert.Equal(0, data["cost"]!.GetValue<int>());
                Assert.Equal(0, data["hostileState"]!.GetValue<int>());
                if (!isMutual)
                {
                    Assert.Equal(structureId, data["warHQ_IdType"]![0]!.GetValue<long>());
                    Assert.Equal(24, data["delayHours"]!.GetValue<long>());
                    Assert.Equal(declared.ToString(CultureInfo.InvariantCulture), data["timeDeclared"]!["value"]!.GetValue<string>());
                }
            }
            Assert.Empty(await ReadTransitionInboxAsync(rig, outsider, [type]));
        }
    }

    private static async Task<(long Director, long Member, long Outsider)> SeedTransitionAudienceAsync(CharacterHostRig rig)
    {
        var director = await rig.CreateCharacterAsync();
        var member = await rig.CreateCharacterAsync();
        var outsider = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(director);
        await rig.AddCorporationMemberAsync(member);
        await using var command = rig.Source.CreateCommand(
            $"UPDATE {rig.CorporationsSchema}.corporations SET ceo_id = $1 WHERE id = $2");
        command.Parameters.AddWithValue(director);
        command.Parameters.AddWithValue(CharacterHostRigCorporation);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        return (director, member, outsider);
    }

    private static ClientSession TransitionSession(long character)
    {
        var session = new ClientSession(new RecordingPacketSink()) { CharacterId = character, UserId = 1 };
        session.Set("charid", new PyInt(character));
        session.Set("corpid", new PyInt(CharacterHostRigCorporation));
        session.Set("corprole", new PyLong(1));
        return session;
    }

    private static async Task<JsonObject[]> WaitForTransitionInboxAsync(CharacterHostRig rig, long recipient, int[] types, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            await rig.Events.PumpAsync(timeout.Token);
            var rows = await ReadTransitionInboxAsync(rig, recipient, types);
            if (rows.Length >= count)
                return rows;
            await Task.Delay(50, timeout.Token);
        }
    }

    private static async Task<JsonObject[]> ReadTransitionInboxAsync(CharacterHostRig rig, long recipient, int[] types)
    {
        await using var store = new PersistenceStore(rig.Source, rig.GameStoreSchema);
        var box = await store.ReadGroupEntityAsync("notifications", "boxes", recipient.ToString(CultureInfo.InvariantCulture));
        return box?["byID"] is JsonObject records
            ? records.Select(row => row.Value).OfType<JsonObject>()
                .Where(row => types.Contains(row["typeID"]!.GetValue<int>())).ToArray()
            : [];
    }
}
