using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Core;
using Xunit;

namespace Eve.Services.Core.Tests;

public sealed class MissionSeasonTests
{
    private sealed class Sink : IPacketSink
    {
        public List<string> Notices { get; } = [];
        public PyValue? Localization { get; private set; }

        public void Send(PyValue packet)
        {
            var state = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args);
            var address = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(state.Items[2]).Args);
            Notices.Add(JsSemantics.StringValue(address.Items[1])!);
            if (Notices[^1] == "OnUpdateLocalizationTextCache")
            {
                var body = (PyBuffer)((PyTuple)((PyTuple)state.Items[4]).Items[0]).Items[1];
                var inner = (PyTuple)MarshalCodec.Decode(body.Value.ToArray());
                Localization = Assert.Single(((PyTuple)((PyTuple)inner.Items[1]).Items[1]).Items);
            }
        }
    }

    private sealed class Store : IMissionSeasonStore
    {
        public MissionSeason? State { get; set; }

        public Task<MissionSeason?> ReadAsync(long character, long start, long end, CancellationToken token) =>
            Task.FromResult(State);

        public Task<MissionSeason?> SelectAsync(long character, MissionSeason choice, CancellationToken token)
        {
            State ??= choice;
            return Task.FromResult(State.SeasonId == choice.SeasonId ? State : null);
        }

        public Task<SeasonClaim?> ClaimAsync(long character, long account, MissionSeason run, long id,
            bool goal, long now, CancellationToken token)
        {
            var next = goal ? run.ClaimGoal(id) : run.ClaimChallenge(id, now);
            if (next is null) return Task.FromResult<SeasonClaim?>(null);
            State = next;
            return Task.FromResult<SeasonClaim?>(new SeasonClaim(run, next, next != run && (goal || run.Step.Reward is not null)));
        }
    }

    [Fact]
    public async Task Selection_progress_claim_and_reconnect_follow_the_client_notification_order()
    {
        // seasonservice.py:172-198,215,251,308,323,364-365,554-565.
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                [{"season_id":900129,"template_id":900128,"title":11,"news":12,"start_time":10,"end_time":100,
                  "max_active_challenges":8,"max_seasonal_points":1500},
                 {"season_id":900130,"template_id":900128,"title":21,"news":22,"start_time":10,"end_time":100,
                  "max_active_challenges":8,"max_seasonal_points":1500}]
                """);
            var store = new Store();
            var sink = new Sink();
            var session = new ClientSession(sink) { CharacterId = 42, UserId = 7 };
            var service = new SeasonManagerService(seasonFile: path, store: store, clock: () => 50);
            ValueTask<PyValue> Call(string method, params PyValue[] args) =>
                ((IService)service).CallAsync(new ServiceCall { Session = session, Method = method, Args = args });
            static PyValue Field(PyObject value, string key) => Assert.IsType<PyDict>(value.Args).Entries
                .Single(entry => entry.Key is PyStr text && text.Value == key).Value;
            Assert.Equal(2, Assert.IsType<PyList>(await Call("get_season_data_for_character")).Items.Count);
            Assert.Same(PyNone.Instance, await Call("select_season", new PyLong(900130)));
            Assert.Same(PyBool.False, await Call("select_season", new PyInt(900129)));
            Assert.Equal(new[] { "OnUpdateLocalizationTextCache", "OnSeasonSelected" }, sink.Notices);
            var text = Assert.IsType<PyDict>(Assert.IsType<PyTuple>(sink.Localization).Items[0]);
            var japanese = Assert.IsType<PyDict>(text.Entries.Single(pair => JsSemantics.StringValue(pair.Key) == "ja").Value);
            Assert.Contains(japanese.Entries, pair => pair.Key is PyInt { Value: 1900150001 } &&
                JsSemantics.StringValue(pair.Value)!.Contains("3 Gallente Security Missions", StringComparison.Ordinal));
            Assert.Same(PyNone.Instance, await Call("process_client_event", new PyStr("missionCompleted")));
            Assert.Equal(0, store.State!.Count);
            var first = new PyInt(93000000);
            Assert.Same(PyBool.False, await Call("challenge_is_dormant", first));
            Assert.Same(PyBool.False, await Call("claim_challenge_rewards", first));
            var challenges = Assert.IsType<PyDict>(await Call("fill_up_and_return_challenges_for_character"));
            Assert.Equal(2, challenges.Entries.Count);
            var challenge = Assert.IsType<PyObjectEx>(challenges.Entries.Single(entry => entry.Key.Equals(first)).Value);
            Assert.IsType<PyObjectEx>(await Call("get_challenge", new PyInt(91000000)));
            Assert.Equal(ObjectExKind.Ex2, challenge.Kind);
            Assert.Equal(challenge, await Call("get_challenge", first));
            var decoded = Assert.IsType<PyObjectEx>(MarshalCodec.Decode(MarshalCodec.Encode(challenge)));
            var header = Assert.IsType<PyTuple>(decoded.Header);
            Assert.Equal(new PyToken("seasons.common.challenge.Challenge"), Assert.Single(Assert.IsType<PyTuple>(header.Items[0]).Items));
            var fields = Assert.IsType<PyDict>(header.Items[1]);
            PyValue ReadField(string key) => fields.Entries.Single(entry => JsSemantics.StringValue(entry.Key) == key).Value;
            Assert.Equal(first, ReadField("challenge_id"));
            Assert.Equal(new PyInt(3), ReadField("max_progress"));
            Assert.Equal("missionCompleted", JsSemantics.StringValue(ReadField("event_type")));
            Assert.Equal(new PyInt(92391), ReadField("reward_type"));
            sink.Notices.Clear();
            for (var i = 1; i <= 3; i++)
            {
                store.State = store.State!.Complete(50 + i)!;
                service.PublishCompletion(session, 42, store.State);
                service.PublishCompletion(session, 42, store.State);
            }
            Assert.Equal(new[] { "OnChallengeProgressUpdate", "OnChallengeProgressUpdate", "OnChallengeProgressUpdate",
                "OnChallengeRewardsGranted" }, sink.Notices);
            sink.Notices.Clear();
            Assert.Same(PyBool.True, await Call("claim_challenge_rewards", first, new PyStr("Challenge Card")));
            Assert.Same(PyBool.False, await Call("claim_challenge_rewards", first));
            Assert.Equal(new[] { "OnSeasonalPointsUpdated", "OnChallengeCompleted", "OnChallengeExpired",
                "OnRedeemingQueueUpdated", "OnSeasonalGoalCompleted" }, sink.Notices);
            sink.Notices.Clear();
            Assert.Same(PyBool.True, await Call("claim_goal_reward", new PyInt(0)));
            Assert.Same(PyBool.True, await Call("claim_goal_reward", new PyInt(0)));
            Assert.Equal(new[] { "OnRedeemingQueueUpdated" }, sink.Notices);

            session = new ClientSession(sink) { CharacterId = 42, UserId = 7 };
            service = new SeasonManagerService(seasonFile: path, store: store, clock: () => 60);
            Assert.Equal(new PyInt(900130), Field(Assert.IsType<PyObject>(await Call("get_season_data_for_character")), "season_id"));
            var progress = Assert.IsType<PyObject>(await Call("get_character_progress_by_character_id"));
            Assert.Equal(new PyInt(50), Field(progress, "seasonal_points"));
            Assert.Equal(new long[] { 91000000, 93000001 }, Assert.IsType<PyDict>(Field(progress, "challenges")).Entries
                .Select(entry => Assert.IsType<PyInt>(entry.Key).Value).Order());
            Assert.Same(PyBool.True, await Call("challenge_is_dormant", first));
            Assert.Same(PyNone.Instance, await Call("get_challenge", first));

            sink.Notices.Clear();
            store.State = store.State!.Mine(60, 500004, 1228, 200000, 0.15m)!;
            service.PublishMining(session, 42, store.State);
            service.PublishMining(session, 42, store.State);
            Assert.Same(PyBool.True, await Call("claim_challenge_rewards", new PyInt(91000000)));
            Assert.Equal(new[] { "OnChallengeProgressUpdate", "OnChallengeRewardsGranted", "OnSeasonalPointsUpdated",
                "OnChallengeCompleted", "OnChallengeExpired", "OnRedeemingQueueUpdated", "OnSeasonalGoalCompleted" }, sink.Notices);
            Assert.Same(PyBool.True, await Call("challenge_is_dormant", new PyInt(91000000)));
            Assert.Same(PyBool.False, await Call("challenge_is_dormant", new PyInt(91000001)));
            Assert.Same(PyBool.False, await Call("challenge_is_dormant", new PyInt(93000001)));
            Assert.Equal(100, store.State.Points);

            // campaignTrailPayloads.js:89-96 keeps only rewards earned before closure.
            store.State = store.State with { Count = 4, ReadyAt = 99 };
            service = new SeasonManagerService(seasonFile: path, store: store, clock: () => 100);
            var pending = Assert.IsType<PyDict>(await Call("fill_up_and_return_challenges_for_character"));
            Assert.Equal(new PyInt(93000001), Assert.Single(pending.Entries).Key);
            Assert.Same(PyBool.True, await Call("challenge_is_dormant", new PyInt(91000001)));
            Assert.Same(PyBool.True, await Call("claim_challenge_rewards", new PyInt(93000001)));
            var closed = Assert.IsType<PyObject>(await Call("get_character_progress_by_character_id"));
            Assert.Empty(Assert.IsType<PyDict>(Field(closed, "challenges")).Entries);
            Assert.Equal(new PyInt(175), Field(closed, "seasonal_points"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Warpath_keeps_a_ready_claim_after_close_without_starting_a_new_challenge()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                {"season_id":9012360,"template_id":9012360,"title":1042469,"news":1042469,
                 "start_time":10,"end_time":100,"max_active_challenges":1,"max_seasonal_points":530}
                """);
            var store = new Store();
            var sink = new Sink();
            var session = new ClientSession(sink) { CharacterId = 42, UserId = 7 };
            long clock = 9;
            IService service = new SeasonManagerService(seasonFile: path, store: store, clock: () => clock);
            ValueTask<PyValue> Call(string method, params PyValue[] args) =>
                service.CallAsync(new ServiceCall { Session = session, Method = method, Args = args });
            Assert.Same(PyNone.Instance, await Call("get_season_data_for_character"));
            clock = 10;
            Assert.IsType<PyObject>(await Call("get_season_data_for_character"));
            Assert.Same(PyBool.False, await Call("select_season", new PyInt(9012360)));
            Assert.IsType<PyObjectEx>(await Call("get_challenge", new PyInt(98000000)));
            Assert.Same(PyNone.Instance, await Call("get_challenge", new PyInt(93000000)));
            store.State = new MissionSeason(9012360, 10, 100, 10, Count: 5, ReadyAt: 99);
            clock = 100;
            Assert.IsType<PyObject>(await Call("get_season_data_for_character"));
            Assert.Equal(new PyLong(100), await Call("get_season_end_time"));
            Assert.Equal(new PyInt(1), await Call("get_max_active_challenges"));
            Assert.Same(PyBool.True, await Call("claim_challenge_rewards", new PyInt(98000000)));
            Assert.Equal(new[] { "OnSeasonalPointsUpdated", "OnChallengeCompleted", "OnChallengeExpired",
                "OnRedeemingQueueUpdated" }, sink.Notices);
            Assert.Same(PyNone.Instance, await Call("get_season_data_for_character"));
            Assert.Empty(Assert.IsType<PyDict>(await Call("fill_up_and_return_challenges_for_character")).Entries);
            Assert.Same(PyBool.False, await Call("claim_challenge_rewards", new PyInt(98000000)));
        }
        finally { File.Delete(path); }
    }

    // gallenteMiningCatalog.js:5-29 and campaignTrailRuntime.js:182-203.
    [Fact]
    public void Mining_uses_delivered_volume_and_discards_excess_at_the_tier_boundary()
    {
        var state = new MissionSeason(900129, 10, 200, 20, Count: 2);
        Assert.Null(state.Mine(19, 500004, 1228, 1, 0.15m));
        Assert.Null(state.Mine(21, 500001, 1228, 1, 0.15m));
        Assert.Null(state.Mine(21, 500004, 1230, 1, 0.15m));
        Assert.Null(state.Mine(200, 500004, 1228, 1, 0.15m));
        var partial = state.Mine(21, 500004, 1228, 199999, 0.15m)!;
        Assert.Equal(29999.85m, partial.Volume);
        Assert.Null(partial.ClaimChallenge(91000000, 22));
        var ready = partial.Mine(25, 500004, 1229, 10, 5m)!;
        Assert.Equal(30000m, ready.Volume);
        Assert.Null(ready.Mine(26, 500004, 1228, 1, 0.15m));
        var next = ready.ClaimChallenge(91000000, 27)!;
        Assert.Equal(50, next.Points);
        Assert.Equal(2, next.Count);
        Assert.Equal(0m, next.Volume);
        Assert.Equal(91000001, next.MiningId);
        Assert.Equal(45000, next.MiningStep.Count);
        Assert.Null(next.Mine(26, 500004, 1228, 1, 0.15m));
        Assert.Null(next.ClaimChallenge(91000000, 28));
        Assert.Equal(0.15m, next.Mine(28, 500004, 17463, 1, 0.15m)!.Volume);
    }

    // warpathMissionCatalog.js:7-19 and warpathMissionRuntime.js:34-43,74-78.
    [Fact]
    public void Warpath_requires_five_completions_and_replaces_the_claimed_challenge_once()
    {
        var state = new MissionSeason(9012360, 10, 100, 10);
        Assert.Null(state.ClaimChallenge(98000000, 15));
        Assert.Null(state.Complete(9));
        Assert.Null(state.Complete(100));
        for (var i = 1; i <= 5; i++)
            state = Assert.IsType<MissionSeason>(state.Complete(10 + i));
        Assert.Equal(15, state.ReadyAt);
        Assert.Null(state.Complete(17));
        Assert.Null(state.ClaimChallenge(98000001, 17));
        var next = Assert.IsType<MissionSeason>(state.ClaimChallenge(98000000, 17));
        Assert.Equal(40, next.Points);
        Assert.Equal(0, next.Count);
        Assert.Null(next.ReadyAt);
        Assert.Equal(98000001, next.ChallengeId);
        Assert.Equal(7, next.Step.Count);
        Assert.Null(next.ClaimChallenge(98000000, 17));
        Assert.Equal(new SeasonReward(93592, 30), state.Step.Reward);
        Assert.Empty(state.Goals);
        Assert.NotNull(state.ClaimChallenge(98000000, 110));
    }

    // gallenteMissionCatalog.js:3-16, gallenteHistoricalRewards.json:6-26.
    [Theory]
    [InlineData(900129, 92284)]
    [InlineData(900130, 92283)]
    [InlineData(900131, 92282)]
    public void Election_uses_the_selected_track_and_manual_goal_claims(int seasonId, int ship)
    {
        var state = new MissionSeason(seasonId, 10, 100, 12);
        Assert.Equal(21, state.Goals.Count);
        Assert.Equal(ship, state.Goals[15].Reward.TypeId);
        Assert.Null(state.ClaimGoal(0));
        Assert.Null(state.ClaimGoal(-1));
        Assert.Null(state.ClaimGoal(21));
        for (var i = 0; i < 3; i++)
            state = Assert.IsType<MissionSeason>(state.Complete(15 + i));
        var next = Assert.IsType<MissionSeason>(state.ClaimChallenge(93000000, 20));
        Assert.Equal(50, next.Points);
        Assert.Equal(93000001, next.ChallengeId);
        Assert.Equal(new SeasonReward(92391, 10), state.Step.Reward);
        Assert.False(next.Claimed(0));
        Assert.Null(next.ClaimGoal(1));
        var claimed = Assert.IsType<MissionSeason>(next.ClaimGoal(0));
        Assert.True(claimed.Claimed(0));
        Assert.Same(claimed, claimed.ClaimGoal(0));
        Assert.Equal(new SeasonReward(92181, 1), claimed.Goals[0].Reward);
        Assert.Null((claimed with { Points = 1500 }).Complete(30));
    }

    [Fact]
    public void Repeatable_tier_keeps_the_type_and_advances_the_instance_without_an_item()
    {
        var state = new MissionSeason(9012360, 10, 100, 20, Claims: 5, Points: 500);
        for (var i = 0; i < 12; i++)
        {
            state = state.Complete(21 + i)!;
            if (state.ReadyAt is not null)
                state = state.ClaimChallenge(state.ChallengeId, 21 + i)!;
        }
        Assert.Equal(560, state.Points);
        Assert.Equal(98000007, state.ChallengeId);
        Assert.Equal(3488, state.Step.TypeId);
        Assert.Null(state.Step.Reward);
    }
}
