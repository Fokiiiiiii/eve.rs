using System.Text.Json;
using Eve.Events;
using Eve.Host.DailyGoals;
using Eve.Host.PublicGateway;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Sde;
using Eve.Services;
using Eve.Ships;
using Eve.Skills;
using Eve.Wallet;

namespace Eve.Host.Tests;

/// <summary>The daily goals and the monthly reward track: what a day offers, what counts, and that each reward is paid once.</summary>
public sealed class DailyGoalTests
{
    private const int Tritanium = 34;

    private static long At(int day, int hour) => new DateTimeOffset(2026, 12, day, hour, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    [Fact]
    public void A_period_runs_from_one_downtime_to_the_next_and_a_month_from_its_first_downtime()
    {
        Assert.Equal((At(8, 11), At(9, 11)), DailyGoalCatalog.PeriodAt(At(9, 11) - 1));
        Assert.Equal((At(9, 11), At(10, 11)), DailyGoalCatalog.PeriodAt(At(9, 11)));

        // the morning of the first still belongs to the last period of November
        var november = new DateTimeOffset(2026, 11, 1, 11, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var january = new DateTimeOffset(2027, 1, 1, 11, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Equal((november, At(1, 11)), DailyGoalCatalog.MonthAt(At(1, 11) - 1));
        Assert.Equal((At(1, 11), january), DailyGoalCatalog.MonthAt(At(1, 11)));
    }

    [Theory]
    [InlineData(1798110000000, "manufacture_item")]
    [InlineData(1798196400000, "mine_ore")]
    [InlineData(1798282800000, "manufacture_item")]
    [InlineData(1798369200000, "mine_ore")]
    public void A_day_offers_one_goal_of_each_career_and_the_jumps_as_the_reference_draws_them(long periodMs, string industrialist) =>
        Assert.Equal(["scan_signatures", industrialist, "destroy_noncapsuleers", "earn_lp", "complete_jumps"], DailyGoalCatalog.GoalsOf(periodMs).Select(goal => goal.Key));

    [Fact]
    public void An_item_takes_the_place_of_a_milestones_reward_and_a_wrong_setting_is_refused()
    {
        var milestone = Assert.Single(DailyGoalCatalog.FromSetting("""{"alpha_6":{"typeID":34,"quantity":7}}""").Milestones, milestone => milestone.Key == "alpha_6");
        Assert.Equal(new GoalReward(ItemTypeId: Tritanium, ItemQuantity: 7), milestone.Reward);
        Assert.All(DailyGoalCatalog.FromSetting("").Milestones, plain => Assert.Equal(0, plain.Reward.ItemTypeId));
        foreach (var wrong in new[] { "{", "[]", """{"alpha_7":{"typeID":34,"quantity":7}}""", """{"alpha_6":{"typeID":34}}""", """{"alpha_6":{"typeID":34,"quantity":0}}""" })
            Assert.Throws<InvalidOperationException>(() => DailyGoalCatalog.FromSetting(wrong));
    }

    [Fact]
    public void Ore_counts_by_the_unit_and_ice_not_at_all()
    {
        static DomainEvent Fact(string kind) => new(1, OreMinedEvent.Topic, null, JsonSerializer.Serialize(new OreMinedEvent(
            1001, 98000001, 30000142, 9000001, 11019, 9000002, 3651, MiningSource.Module, 1230, kind, 1500, 0, 0), new JsonSerializerOptions(JsonSerializerDefaults.Web)), At(9, 12));
        Assert.Equal((1001L, GoalActivity.MineOre, 1500L), DailyGoalEvents.CountOf(Fact("ore")));
        Assert.Null(DailyGoalEvents.CountOf(Fact("ice")));
    }

    [PgFact]
    public async Task Two_goals_of_a_day_count_towards_the_month_and_every_reward_is_paid_once()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        var (nowMs, omega) = (At(9, 12), false);
        var loyalty = new LoyaltyPointStore(rig.Source, rig.WalletSchema);
        var wallets = new PgWalletStore(rig.Source, rig.WalletSchema);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await new WalletTransactions(rig.Source, rig.WalletSchema).EnsureAsync(connection, transaction, character);
            await transaction.CommitAsync();
        }
        var skills = new PgSkillStore(rig.Source, rig.SkillsSchema);
        var items = new PgItemStore(rig.Source, rig.InventorySchema);
        var told = new List<(GoalNotice Notice, Guid Id, long Progress)>();
        var goals = new DailyGoalService(rig.Source, rig.CharactersSchema, DailyGoalCatalog.FromSetting("""{"alpha_3":{"typeID":34,"quantity":1000}}"""), () => nowMs,
            rig.Characters, new WalletTransactions(rig.Source, rig.WalletSchema), loyalty, skills, items, new ItemTypeCatalog(new SdeReader(rig.Source)), rig.Sessions, _ => omega, _ => { })
        {
            Notify = (_, notice, id, progress) => told.Add((notice, id, progress)),
        };

        async Task<decimal> IskAsync() => (await wallets.GetAsync(character))?.Isk ?? 0;
        async Task<long> EvermarksAsync() =>
            (await loyalty.ReadAsync(new LoyaltyHolder(LoyaltyHolderKind.Character, character))).FirstOrDefault(row => row.IssuerCorpId == DailyGoalCatalog.EvermarkIssuer)?.Amount ?? 0;
        async Task<GoalState> GoalAsync(string key) => (await goals.GoalsAsync(character)).Single(goal => goal.Template.Key == key);
        async Task<MilestoneState> MilestoneAsync(string key) => (await goals.MilestonesAsync(character)).Single(state => state.Milestone.Key == key);
        async Task<long> TritaniumAsync()
        {
            await using var command = rig.Source.CreateCommand($"SELECT COALESCE(sum(quantity), 0)::bigint FROM {rig.InventorySchema}.items WHERE owner_id = $1 AND type_id = 34 AND location_id = $2");
            command.Parameters.Add(new() { Value = character });
            command.Parameters.Add(new() { Value = rig.Station });
            return (long)(await command.ExecuteScalarAsync())!;
        }

        // an unfinished goal pays nothing; a signature that was scanned before does not count again
        await goals.RecordAsync(character, GoalActivity.Jump);
        await goals.RecordAsync(character, GoalActivity.ScanSignature, 1, "a");
        await goals.RecordAsync(character, GoalActivity.ScanSignature, 1, "a");
        Assert.Equal((1L, 1L), ((await GoalAsync("complete_jumps")).Progress, (await GoalAsync("scan_signatures")).Progress));
        var iskBefore = await IskAsync();
        Assert.Equal(GoalAnswer.NotFound, await goals.RedeemAsync(character, (await GoalAsync("complete_jumps")).Id, true));

        // the third jump finishes the goal; more than the target is not counted
        await goals.RecordAsync(character, GoalActivity.Jump, 5);
        var jumps = await GoalAsync("complete_jumps");
        Assert.Equal((3L, true, false), (jumps.Progress, jumps.Completed, jumps.Redeemed));
        Assert.Equal((GoalNotice.Completed, jumps.Id, 3L), told.Single(entry => entry.Notice == GoalNotice.Completed));
        Assert.Equal(1, (await GoalAsync("daily_completion_bonus")).Progress);
        Assert.Equal(GoalAnswer.Done, await goals.RedeemAsync(character, jumps.Id, true));
        Assert.Equal(GoalAnswer.Done, await goals.RedeemAsync(character, jumps.Id, true));
        Assert.Equal((iskBefore + 500_000m, 500L), (await IskAsync(), await EvermarksAsync()));

        // a goal can be finished for EverMarks, not with too few of them
        var signatures = await GoalAsync("scan_signatures");
        Assert.Equal(GoalAnswer.Refused, await goals.PayForCompletionAsync(character, signatures.Id));
        await loyalty.ApplyAndCommitAsync(new LoyaltyHolder(LoyaltyHolderKind.Character, character), DailyGoalCatalog.EvermarkIssuer, 2500, "test", "test");
        Assert.Equal(GoalAnswer.Done, await goals.PayForCompletionAsync(character, signatures.Id));
        Assert.Equal((500L, true), (await EvermarksAsync(), (await GoalAsync("scan_signatures")).Paid));

        // the bonus of the day: free skill points, and a day of the month
        var pointsBefore = await skills.FreeSkillPointsAsync(character);
        Assert.Equal(GoalAnswer.Done, await goals.RedeemAsync(character, (await GoalAsync("daily_completion_bonus")).Id, true));
        Assert.Equal(pointsBefore + 10_000, await skills.FreeSkillPointsAsync(character));
        Assert.Equal((1L, false), ((await MilestoneAsync("alpha_3")).Progress, (await MilestoneAsync("alpha_3")).Earned));

        // two more days, the second of them claimed by nobody
        for (var day = 10; day <= 11; day++)
        {
            nowMs = At(day, 12);
            Assert.Equal(0, (await GoalAsync("complete_jumps")).Progress);
            await goals.RecordAsync(character, GoalActivity.Jump, 3);
            await goals.RecordAsync(character, GoalActivity.EarnLoyaltyPoints, 50);
        }
        var milestone = await MilestoneAsync("alpha_3");
        Assert.Equal((3L, true, false), (milestone.Progress, milestone.Earned, milestone.Claimed));

        // the item goes where the pilot is docked: nowhere in space, once in the station
        Assert.Equal(GoalAnswer.Refused, await goals.RedeemAsync(character, milestone.Id, true));
        var session = new ClientSession { CharacterId = character };
        session.Set("stationid", new PyInt(rig.Station));
        rig.Sessions.Enter(character, session);
        Assert.Equal(GoalAnswer.Done, await goals.RedeemAsync(character, milestone.Id, true));
        Assert.Equal(GoalAnswer.Done, await goals.RedeemAsync(character, milestone.Id, true));
        Assert.Equal(1000, await TritaniumAsync());

        // the Omega row waits for Omega, and pays by itself once the month is over
        var isk = await IskAsync();
        Assert.Equal(GoalAnswer.NotFound, await goals.RedeemAsync(character, (await MilestoneAsync("omega_3")).Id, true));
        nowMs = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        await goals.MilestonesAsync(character);
        Assert.Equal(isk, await IskAsync());
        omega = true;
        Assert.Equal(0, (await MilestoneAsync("alpha_3")).Progress);
        await goals.MilestonesAsync(character);
        Assert.Equal(isk + 2_000_000m, await IskAsync());
    }

    [Fact]
    public void The_gateway_answers_the_calls_of_the_goals_window()
    {
        string[] calls = ["GetAllCurrent", "GetAllWithRewards", "GetAllCompletedWithEntitlements", "Get", "Redeem", "RedeemAll", "PayForCompletion"];
        Assert.Equal(calls.Select(call => $"eve_public.dailygoal.api.{call}Request").Order(), DailyGoalGateway.Handlers(null!).Keys.Order());
    }
}
