using Eve.Wallet;
using Npgsql;

namespace Eve.FactionWarfare.Tests;

public sealed class FwBattlefieldRulesTests
{
    [Fact]
    public void The_hold_timer_gives_one_point_per_full_tick_and_carries_the_rest()
    {
        Assert.Equal((5_000L, 0), FwBattlefields.Hold(0, 5_000));
        Assert.Equal((0L, 1), FwBattlefields.Hold(15_000, 5_000));
        Assert.Equal((4_000L, 2), FwBattlefields.Hold(16_000, 28_000));
    }

    [Fact]
    public void The_battle_is_decided_at_plus_or_minus_150_and_the_score_stays_between()
    {
        Assert.Null(FwBattlefields.Decided(149));
        Assert.Null(FwBattlefields.Decided(-149));
        Assert.True(FwBattlefields.Decided(150));
        Assert.False(FwBattlefields.Decided(-150));
        Assert.Equal(150, FwBattlefields.Clamp(400));
        Assert.Equal(-150, FwBattlefields.Clamp(-151));
    }

    [Fact]
    public void Points_and_scoreboards_are_the_sde_types_of_the_occupier()
    {
        Assert.Equal(73_443, FwBattlefields.PointTypeOf(500_003, 0));
        Assert.Equal(73_860, FwBattlefields.PointTypeOf(500_004, 1));
        Assert.Equal(73_449, FwBattlefields.ScoreboardTypeOf(500_001));
        Assert.Equal("Caldari Control Zone C", FwBattlefields.NameOf(500_001, 2));
    }

    [Fact]
    public void The_outer_points_are_80_km_either_side_of_the_centre()
    {
        var origin = new double[] { 0, 0, 1e9 };
        Assert.Equal(new double[] { 0, 0, 1e9 }, FwBattlefields.PointPosition(origin, 0));
        Assert.Equal(new double[] { 80_000, 0, 1e9 }, FwBattlefields.PointPosition(origin, 1));
        Assert.Equal(new double[] { -80_000, 0, 1e9 }, FwBattlefields.PointPosition(origin, 2));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(2, 1_666)]
    [InlineData(35, 1_428)]
    public void Loyalty_points_are_shared_by_all_winning_capturers(int capturers, long expectedShare)
    {
        Assert.Equal(expectedShare, FwBattlefields.LpShare(capturers));
    }

    [Fact]
    public void The_ball_ids_of_a_battlefield_do_not_overlap_the_next_battlefields()
    {
        var ids = new HashSet<long>();
        for (long battlefield = 1; battlefield <= 3; battlefield++)
        {
            for (int index = 0; index < FwBattlefields.PointCount; index++)
                Assert.True(ids.Add(FwBattlefields.PointId(battlefield, index)));
            Assert.True(ids.Add(FwBattlefields.ScoreboardId(battlefield)));
        }
    }
}

/// <summary>The battlefield ticker on PostgreSQL: the spawn, the capture of the points by one side, the award, and the spawn gap after a win.</summary>
public sealed class FwBattlefieldTickerTests
{
    private static readonly long Amarr = FwFactions.AmarrEmpire;
    private static readonly long Minmatar = FwFactions.OccupationEnemyOf(FwFactions.AmarrEmpire);

    [PgFact]
    public async Task One_side_holding_the_three_points_wins_the_battlefield_and_gets_the_awards()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, Amarr);
        var sites = new BattleSites();
        var rewards = new RecordingRewards();
        var first = await TickAsync(rig, sites, rewards);
        Assert.Empty(first);
        var opened = (await OpenAsync(rig)).First();
        Assert.Equal(0, opened.InstanceId); // no pilot in the system yet: no site
        sites.ActiveSystem = opened.SolarSystemId;
        sites.Pilots = Enumerable.Range(0, 36).Select(index => new FwComplexPilot(2000 + index, Minmatar)).ToList();
        await TickAsync(rig, sites, rewards);
        sites.Pilots = sites.Pilots.Take(35).ToArray();
        opened = (await OpenAsync(rig)).First();
        Assert.True(opened.InstanceId > 0, "the site starts with the first pilot in the system");
        Assert.Equal(1, sites.Started);
        var wins = new List<FwBattlefieldWon>();
        for (int tick = 0; tick < 400 && wins.Count == 0; tick++)
            wins.AddRange(await TickAsync(rig, sites, rewards));

        var won = Assert.Single(wins);
        Assert.Equal(sites.ActiveSystem, won.SolarSystemId);
        Assert.Equal(opened.InstanceId, Assert.Single(sites.Ended)); // the won battlefield's site ends with it
        Assert.Equal(Minmatar, won.WinnerId);
        Assert.Equal(FwBattlefields.VictoryPoints, won.VictoryPoints);
        Assert.Equal(FwBattlefields.VictoryPoints, won.AttackerPoints);
        Assert.Equal(35, won.LpRecipients);
        Assert.Equal(35, rewards.Credits.Count);
        Assert.All(rewards.Credits, credit => Assert.Equal(1_428, credit.Amount));
        Assert.All(rewards.Credits, credit => Assert.Equal(FwFactions.MilitiaCorporationOf(Minmatar), credit.Issuer));
        Assert.Equal(Enumerable.Range(0, 35).Select(index => 2000L + index), rewards.Credits.Select(credit => credit.CharacterId));

        // the won battlefield is closed; the other stays open, and no third one comes within three hours of the win
        var open = await OpenAsync(rig);
        Assert.Single(open);
        rig.Now += 60 * 60 * 1000;
        await TickAsync(rig, sites, rewards);
        Assert.Single(await OpenAsync(rig));
        rig.Now += 3 * 60 * 60 * 1000;
        await TickAsync(rig, sites, rewards);
        var second = (await OpenAsync(rig)).Single(battlefield => battlefield.InstanceId == 0);
        sites.ActiveSystem = second.SolarSystemId;
        sites.Pilots = Enumerable.Range(0, 35).Select(index => new FwComplexPilot(3000 + index, Minmatar)).ToList();
        await TickAsync(rig, sites, rewards);
        second = (await OpenAsync(rig)).Single(battlefield => battlefield.SolarSystemId == second.SolarSystemId);
        Assert.True(second.InstanceId > 0);
        var secondWins = new List<FwBattlefieldWon>();
        for (int tick = 0; tick < 400 && secondWins.Count == 0; tick++)
            secondWins.AddRange(await TickAsync(rig, sites, rewards));

        var secondWon = Assert.Single(secondWins);
        Assert.Equal(second.SolarSystemId, secondWon.SolarSystemId);
        Assert.Equal(second.InstanceId, Assert.Single(sites.Ended, instance => instance == second.InstanceId));
        Assert.Equal(Minmatar, secondWon.WinnerId);
        Assert.Equal(FwBattlefields.VictoryPoints, secondWon.AttackerPoints);
    }

    [PgFact]
    public async Task One_side_holding_the_points_wins_for_the_occupier_and_takes_the_points_away()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, Amarr);
        var sites = new BattleSites();
        var rewards = new RecordingRewards();
        await TickAsync(rig, sites, rewards);
        sites.ActiveSystem = (await OpenAsync(rig)).First().SolarSystemId;
        sites.Pilots = [new FwComplexPilot(3001, Amarr), new FwComplexPilot(3002, Amarr)];
        var wins = new List<FwBattlefieldWon>();
        for (int tick = 0; tick < 400 && wins.Count == 0; tick++)
            wins.AddRange(await TickAsync(rig, sites, rewards));

        var won = Assert.Single(wins);
        Assert.Equal(Amarr, won.WinnerId);
        Assert.Equal(-FwBattlefields.VictoryPoints, won.VictoryPoints);
        Assert.Equal(0, won.AttackerPoints);
        Assert.Equal(2, won.LpRecipients);
        Assert.All(rewards.Credits, credit => Assert.Equal(FwFactions.MilitiaCorporationOf(Amarr), credit.Issuer));
    }

    [PgFact]
    public async Task A_battlefield_open_during_a_control_transfer_closes_without_a_second_win()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, Amarr);
        var sites = new BattleSites();
        var rewards = new RecordingRewards();
        await TickAsync(rig, sites, rewards);
        var battlefield = Assert.Single(await OpenAsync(rig));
        sites.ActiveSystem = battlefield.SolarSystemId;
        sites.Pilots = [new FwComplexPilot(4001, Amarr)];
        await TickAsync(rig, sites, rewards);
        battlefield = (await OpenAsync(rig)).Single(row => row.BattlefieldId == battlefield.BattlefieldId);
        Assert.True(battlefield.InstanceId > 0);
        await rig.Service.AddVictoryPointsAsync(battlefield.SolarSystemId, FwRules.VulnerabilityPoints, rig.Now);
        Assert.Equal(CaptureOutcome.Captured, await rig.Service.CaptureAsync(battlefield.SolarSystemId, rig.Now));

        Assert.Empty(await TickAsync(rig, sites, rewards));
        Assert.DoesNotContain(await OpenAsync(rig), row => row.BattlefieldId == battlefield.BattlefieldId);
        Assert.Equal(battlefield.InstanceId, Assert.Single(sites.Ended));
        Assert.Empty(rewards.Credits);
    }

    [PgFact]
    public async Task Expired_battlefield_closes_without_rewards_and_can_be_replaced()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, Amarr);
        var sites = new BattleSites();
        var rewards = new RecordingRewards();
        await TickAsync(rig, sites, rewards);
        var battlefield = Assert.Single(await OpenAsync(rig));
        sites.ActiveSystem = battlefield.SolarSystemId;
        sites.Pilots = [new FwComplexPilot(4001, Amarr)];
        await TickAsync(rig, sites, rewards);
        battlefield = (await OpenAsync(rig)).Single(row => row.BattlefieldId == battlefield.BattlefieldId);
        Assert.True(battlefield.InstanceId > 0);
        sites.Expired.Add(battlefield.InstanceId);
        var oldIds = (await OpenAsync(rig)).Select(row => row.BattlefieldId).ToHashSet();
        rig.Now += (long)FwBattlefields.SiteLifetime.TotalMilliseconds;

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var (states, wins, _) = await FwBattlefieldTicker.TickAsync(rig.Store, sites, rewards, connection, transaction, rig.Now, CancellationToken.None);
            Assert.Empty(wins);
            Assert.Contains(states, state => state.BattlefieldId == battlefield.BattlefieldId && state.Closed);
            await transaction.CommitAsync();
        }
        Assert.DoesNotContain(await OpenAsync(rig), row => row.BattlefieldId == battlefield.BattlefieldId);
        Assert.Empty(rewards.Credits);
        rig.Now += (long)FwBattlefields.Cooldown.TotalMilliseconds;
        await TickAsync(rig, sites, rewards);
        Assert.Contains(await OpenAsync(rig), row => !oldIds.Contains(row.BattlefieldId));
    }

    [PgFact]
    public async Task Both_sides_present_pause_every_point_and_no_score_moves()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, Amarr);
        var sites = new BattleSites();
        var rewards = new RecordingRewards();
        await TickAsync(rig, sites, rewards);
        sites.ActiveSystem = (await OpenAsync(rig)).First().SolarSystemId;
        sites.Pilots = [new FwComplexPilot(4001, Amarr), new FwComplexPilot(4002, Minmatar)];
        for (int tick = 0; tick < 60; tick++)
            Assert.Empty(await TickAsync(rig, sites, rewards));

        var battlefield = (await OpenAsync(rig)).First(b => b.SolarSystemId == sites.ActiveSystem);
        Assert.Equal(0, battlefield.Score);
        Assert.All(battlefield.Points, point => Assert.Equal(0, point.HoldMs));
        Assert.Empty(rewards.Credits);
    }

    [PgFact]
    public async Task Battlefield_points_only_count_time_between_uncontested_observations()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, Amarr);
        var sites = new BattleSites();
        var rewards = new RecordingRewards();
        await TickAsync(rig, sites, rewards);
        sites.ActiveSystem = (await OpenAsync(rig)).First().SolarSystemId;
        var attacker = new FwComplexPilot(4001, Minmatar);
        var defender = new FwComplexPilot(4002, Amarr);

        async Task AssertHoldAsync(long holdMs, long score)
        {
            var battlefield = (await OpenAsync(rig)).Single(b => b.SolarSystemId == sites.ActiveSystem);
            Assert.Equal(score, battlefield.Score);
            Assert.All(battlefield.Points, point => Assert.Equal(holdMs, point.HoldMs));
        }

        sites.Pilots = [attacker];
        await TickAsync(rig, sites, rewards);
        await AssertHoldAsync(0, 0);
        await TickAsync(rig, sites, rewards);
        await AssertHoldAsync(10_000, 0);

        sites.Pilots = [attacker, defender];
        await TickAsync(rig, sites, rewards);
        sites.Pilots = [attacker];
        double[] origin = [0, 0, 1e9];
        sites.Npcs = Enumerable.Range(0, 3).Select(index => (Amarr, FwBattlefields.PointPosition(origin, index))).ToArray();
        await TickAsync(rig, sites, rewards);
        await AssertHoldAsync(10_000, 0);
        var friendly = Enumerable.Range(0, 3)
            .Select(index => (Minmatar, FwBattlefields.PointPosition(origin, index)));
        sites.Npcs = [.. friendly, (Amarr, new double[] { 0, 0, 1e9 + 30_001 })];
        await TickAsync(rig, sites, rewards);
        await AssertHoldAsync(10_000, 0);

        await TickAsync(rig, sites, rewards, captureEpochMs: rig.Now + 1);
        await AssertHoldAsync(10_000, 0);
        await TickAsync(rig, sites, rewards);
        await AssertHoldAsync(0, 3);
    }

    private static async Task<IReadOnlyList<FwBattlefield>> OpenAsync(FwRig rig)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        return await rig.Store.OpenBattlefieldsAsync(connection, null);
    }

    /// <summary>One tick of 10 s; returns the battlefields it won.</summary>
    private static async Task<IReadOnlyList<FwBattlefieldWon>> TickAsync(FwRig rig, IFwComplexSites sites, IFwRewards rewards, long captureEpochMs = 0)
    {
        rig.Now += 10_000;
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var (_, wins, _) = await FwBattlefieldTicker.TickAsync(rig.Store, sites, rewards, connection, transaction, rig.Now, CancellationToken.None, captureEpochMs);
        await transaction.CommitAsync();
        return wins;
    }

    /// <summary>The sites of the test: the pilots are in the active system only, at any point of it.</summary>
    private sealed class BattleSites : IFwComplexSites
    {
        public Task<IReadOnlySet<long>> EndedSitesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            IReadOnlyList<long> instanceIds, long nowMs, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<long>>(Expired.Where(instanceIds.Contains).ToHashSet());

        public HashSet<long> Expired { get; } = [];
        public long ActiveSystem { get; set; }
        public IReadOnlyList<FwComplexPilot> Pilots { get; set; } = [];
        public IReadOnlyList<(long FactionId, double[] Position)> Npcs { get; set; } = [];

        public Task<IReadOnlyList<(long FactionId, double[] Position)>> BattlefieldNpcsAsync(NpgsqlConnection connection,
            NpgsqlTransaction transaction, long solarSystemId, long instanceId, CancellationToken cancellationToken) => Task.FromResult(Npcs);

        public Task<double[]> OriginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, CancellationToken cancellationToken) =>
            Task.FromResult<double[]>([0d, 0d, 1e9]);

        public Task<IReadOnlyList<FwComplexPilot>> PilotsNearAsync(long solarSystemId, double[] at, double radius, CancellationToken cancellationToken) =>
            Task.FromResult(solarSystemId == ActiveSystem ? Pilots : (IReadOnlyList<FwComplexPilot>)[]);

        public Task<long> StartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, FwComplexVariant variant, long complexId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("the battlefield tests start no complex site");

        public Task<long> SpawnGuardAsync(long solarSystemId, long instanceId, FwComplexVariant variant, long factionId, int slot, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<IReadOnlySet<long>> LostGuardsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, IReadOnlyList<long> shipIds,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> GuardAtPointAsync(long solarSystemId, long instanceId, IReadOnlyList<long> shipIds, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public void RemoveGuards(IReadOnlyList<long> shipIds) => throw new NotSupportedException();

        public bool PilotsIn(long solarSystemId) => solarSystemId == ActiveSystem && Pilots.Count > 0;

        public Task<ILookup<long,FwComplexPilot>> PilotsInsideAsync(long solarSystemId, IReadOnlyList<long> instances, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public List<long> Ended { get; } = [];

        public int Started { get; private set; }

        public Task<long> StartBattlefieldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, long battlefieldId,
            CancellationToken cancellationToken)
        {
            Started++;
            return Task.FromResult(9_000 + battlefieldId);
        }

        public Task EndAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long instanceId, CancellationToken cancellationToken)
        {
            Ended.Add(instanceId);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingRewards : IFwRewards
    {
        public List<(long CharacterId, long Issuer, long Amount, string Reference)> Credits { get; } = [];

        public Task<LoyaltyMemberCredit> CreditLpAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long issuerCorpId, long amount, string reason, string reference,
            CancellationToken cancellationToken)
        {
            Credits.Add((characterId, issuerCorpId, amount, reference));
            return Task.FromResult(new LoyaltyMemberCredit(amount, 0, []));
        }
    }
}
