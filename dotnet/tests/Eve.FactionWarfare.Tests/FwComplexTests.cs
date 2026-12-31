using Npgsql;

namespace Eve.FactionWarfare.Tests;

public sealed class FwComplexRulesTests
{
    private static FwComplexVariant Named(string name) => FwComplexVariants.ByDungeon.Values.Single(variant => variant.Name == name);

    [Fact]
    public void Each_faction_has_nineteen_complexes_in_six_sizes_with_guards_of_both_militias()
    {
        Assert.Equal(76, FwComplexVariants.ByDungeon.Count);
        foreach (var faction in FwFactions.Occupiers)
        {
            var own = FwComplexVariants.ByDungeon.Values.Where(variant => variant.FactionId == faction).ToArray();
            Assert.Equal([4, 6, 4, 3, 1, 1], FwComplexes.Sizes.Select(size => own.Count(variant => variant.Size == size)));
            Assert.All(own, variant => Assert.Equal(new[] { faction, FwFactions.OccupationEnemyOf(faction) }.Order(), variant.Guards.Select(guard => guard.FactionId).Order()));
        }
        var open = Named("Amarr Open Complex");
        Assert.Equal((9666L, 900, 5, 30_000L, 350L), (open.DungeonId, open.CaptureSeconds, open.Capacity, open.LoyaltyPoints, open.VictoryPoints));
    }

    [Fact]
    public void A_slot_gets_a_complex_of_its_holder_that_comes_in_the_state_of_the_system()
    {
        string[] Drawn(ComplexSize size, string? state) => [.. Enumerable.Range(0, 60)
            .Select(seed => FwComplexVariants.Choose(size, FwFactions.AmarrEmpire, state, seed).Name).Distinct().Order(StringComparer.Ordinal)];

        Assert.Equal(["Amarr Scout NVY-1"], Drawn(ComplexSize.Scout, "BL"));
        Assert.Equal(["Amarr Scout ADV-1", "Amarr Scout NVY-1", "Amarr Scout NVY-2"], Drawn(ComplexSize.Scout, "SL"));
        Assert.Contains("Amarr Scout BSC-1", Drawn(ComplexSize.Scout, "FL"));
        Assert.Equal(["Amarr Moderate NVY-3"], Drawn(ComplexSize.Moderate, "BL"));   // the only one of its size
        Assert.DoesNotContain("Amarr Small AF-1", Drawn(ComplexSize.Small, null));    // it requires a front or a second line
    }

    [Fact]
    public void Winners_are_paid_in_full_up_to_the_capacity_and_by_the_state_of_the_system()
    {
        var open = Named("Amarr Open Complex");
        Assert.Equal(45_000, open.LoyaltyEach(true, 0, "FL", 5));
        Assert.Equal(30_000, open.LoyaltyEach(true, 0, "SL", 1));
        Assert.Equal(300, open.LoyaltyEach(true, 0, "BL", 1));
        Assert.Equal(15_000, open.LoyaltyEach(true, 0, "SL", 10));
        Assert.Equal(0, open.LoyaltyEach(false, 0, "FL", 1));
        Assert.Equal(45_000, open.LoyaltyEach(false, 1, "FL", 1));
        Assert.Equal(0, open.LoyaltyEach(true, 0, "FL", 0));
    }

    [Fact]
    public void A_guard_and_a_complex_come_back_after_the_times_of_the_complex()
    {
        var basic = Named("Amarr Scout BSC-1");
        Assert.Equal(180_000, basic.GuardMs(FwFactions.AmarrEmpire, FwFactions.AmarrEmpire));
        Assert.Equal(90_000, basic.GuardMs(FwFactions.MinmatarRepublic, FwFactions.AmarrEmpire));
        Assert.Equal(600_000, basic.ReplacementMs("BL"));
        var large = Named("Amarr Large NVY-1");
        Assert.Equal((1_200_000L, 2_400_000L, 3_600_000L, 2_400_000L), (large.ReplacementMs("FL"), large.ReplacementMs("SL"), large.ReplacementMs("BL"), large.ReplacementMs(null)));
    }

    [Fact]
    public void The_timer_advances_only_for_a_side_alone_in_the_complex_and_one_tick_at_most()
    {
        const long tick = 10_000;
        Assert.Equal(10_000, FwComplexes.Advance(0, attackersPresent: true, defendersPresent: false, elapsedMs: 10_000, tickMs: tick));
        Assert.Equal(-10_000, FwComplexes.Advance(0, attackersPresent: false, defendersPresent: true, elapsedMs: 10_000, tickMs: tick));
        Assert.Equal(0, FwComplexes.Advance(0, attackersPresent: true, defendersPresent: true, elapsedMs: 10_000, tickMs: tick));
        Assert.Equal(0, FwComplexes.Advance(0, attackersPresent: false, defendersPresent: false, elapsedMs: 10_000, tickMs: tick));
        // a restart after an hour credits one tick only
        Assert.Equal(10_000, FwComplexes.Advance(0, attackersPresent: true, defendersPresent: false, elapsedMs: 3_600_000, tickMs: tick));
    }

    [Fact]
    public void A_complex_resolves_at_its_capture_time_on_either_side()
    {
        Assert.Null(FwComplexes.Resolved(299_999, 300));
        Assert.True(FwComplexes.Resolved(300_000, 300));
        Assert.Null(FwComplexes.Resolved(-299_999, 300));
        Assert.False(FwComplexes.Resolved(-300_000, 300));
    }
}

/// <summary>The complex ticker on PostgreSQL: spawns, capture by either side, the victory points, and the respawn time.</summary>
public sealed class FwComplexTickerTests
{
    private static readonly long SystemId = FwWarzones.SystemsOf(FwWarzones.AmarrMinmatar)[0];

    [PgFact]
    public async Task Attackers_capture_a_scout_complex_after_its_timer_and_gain_its_victory_points()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire);
        var attackers = FwFactions.OccupationEnemyOf(FwFactions.AmarrEmpire);
        // the first tick spawns the complexes (no time has passed for them yet), so a 300 s timer needs 31 ticks
        var resolved = await TicksAsync(rig, 31, [attackers]);
        var scout = Assert.Single(resolved, r => r.Size == ComplexSize.Scout && r.SolarSystemId == SystemId);
        Assert.True(scout.AttackersWon);
        Assert.Equal(50, scout.VictoryPoints);
        Assert.Equal(50, scout.AttackerPoints);
        await using var connection = await rig.Source.OpenConnectionAsync();
        Assert.Equal(50, (await rig.Store.SystemAsync(connection, null, SystemId, false))!.AttackerPoints);
    }

    [PgFact]
    public async Task The_winning_pilots_split_the_victory_points_on_their_stats_rows()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire);
        var attackers = FwFactions.OccupationEnemyOf(FwFactions.AmarrEmpire);
        var resolved = await TicksAsync(rig, 31, [attackers, attackers]);
        var scout = Assert.Single(resolved, r => r.Size == ComplexSize.Scout && r.SolarSystemId == SystemId);
        Assert.Equal(new long[] { 1000, 1001 }, scout.WinnerIds);
        Assert.Equal(25, scout.PilotShare);
        // the pilots are in every occupied system of the warzone, so each system's scout credits them: the rows hold the sum of the shares won
        await using var connection = await rig.Source.OpenConnectionAsync();
        foreach (long characterId in new long[] { 1000, 1001 })
        {
            long won = resolved.Where(r => r.Size == ComplexSize.Scout && r.WinnerIds.Contains(characterId)).Sum(r => r.PilotShare);
            Assert.Equal(won, (await rig.Store.PilotStatsAsync(connection, null, characterId, FwRules.DayOf(rig.Now))).VictoryPointsTotal);
            Assert.True(won > 0);
        }
    }

    [PgFact]
    public async Task Defenders_capture_subtracts_the_points_and_the_complex_respawns_after_ten_minutes()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire);
        var resolved = await TicksAsync(rig, 31, [FwFactions.AmarrEmpire]);
        var scout = Assert.Single(resolved, r => r.Size == ComplexSize.Scout && r.SolarSystemId == SystemId);
        Assert.False(scout.AttackersWon);
        Assert.Equal(0, scout.AttackerPoints);

        // the scout complex of the system is not back before ten minutes after its capture
        long closedAt = rig.Now;
        var none = await TicksAsync(rig, 59, []);
        Assert.Empty(none);
        Assert.True(await OpenSizeAsync(rig, SystemId, ComplexSize.Scout) is null);
        await TicksAsync(rig, 1, []);
        Assert.NotNull(await OpenSizeAsync(rig, SystemId, ComplexSize.Scout));
        Assert.True(rig.Now - closedAt >= 600_000);
    }

    [PgFact]
    public async Task A_complex_starts_its_site_only_when_a_pilot_is_in_its_system()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire);
        var sites = new FakeSites([]) { Pilots = false };
        await TickWithAsync(rig, sites, 3);
        // the complex is open with no site: nobody is there to spawn its NPCs into
        var scout = await OpenSizeAsync(rig, SystemId, ComplexSize.Scout);
        Assert.NotNull(scout);
        Assert.Equal(0, scout.InstanceId);
        Assert.Equal(0, sites.Starts);

        sites.Pilots = true;
        await TickWithAsync(rig, sites, 1);
        Assert.True(sites.Starts > 0, "the sites start once a pilot is in the system");
        Assert.Equal(scout.ComplexId + 1_000_000, (await OpenSizeAsync(rig, SystemId, ComplexSize.Scout))!.InstanceId);
    }

    [PgFact]
    public async Task A_terminal_site_releases_its_complex_size_for_respawn()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire);
        var sites = new FakeSites([]);
        await TickWithAsync(rig, sites, 1);
        var opened = (await OpenSizeAsync(rig, SystemId, ComplexSize.Scout))!;
        sites.EndedSites.Add(opened.InstanceId);

        await TickWithAsync(rig, sites, 1);
        Assert.Null(await OpenSizeAsync(rig, SystemId, ComplexSize.Scout));
        rig.Now += 600_000;
        await TickWithAsync(rig, sites, 1);
        Assert.NotEqual(opened.InstanceId, (await OpenSizeAsync(rig, SystemId, ComplexSize.Scout))!.InstanceId);
    }

    [PgFact]
    public async Task A_control_transfer_keeps_existing_complex_progress_with_the_same_faction()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire);
        var sites = new FakeSites([FwFactions.MinmatarRepublic]);
        await TickWithAsync(rig, sites, 30);
        var before = (await OpenSizeAsync(rig, SystemId, ComplexSize.Scout))!;
        Assert.Equal(290_000, before.ProgressMs);
        await rig.Service.AddVictoryPointsAsync(SystemId, FwRules.VulnerabilityPoints, rig.Now);
        Assert.Equal(CaptureOutcome.Captured, await rig.Service.CaptureAsync(SystemId, rig.Now));
        sites.Factions = [FwFactions.AmarrEmpire];
        await TickWithAsync(rig, sites, 1);
        var after = (await OpenSizeAsync(rig, SystemId, ComplexSize.Scout))!;
        Assert.Equal(before.InstanceId, after.InstanceId);
        Assert.Equal(-290_000, after.ProgressMs);
    }

    [PgFact]
    public async Task An_open_complex_publishes_only_local_militia_and_closes_at_full_progress()
    {
        await using var rig = await FwRig.CreateAsync();
        const long occupier = FwFactions.AmarrEmpire;
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, occupier);
        long attacker = FwFactions.OccupationEnemyOf(occupier);
        var sites = new FakeSites([attacker, 0, attacker]) { FilteredPilotId = 1002, Cleared = false };

        var (_, started) = await TickAsync();
        Assert.Equal(started.ComplexId + 1_000_000, started.InstanceId);
        Assert.Equal(0, started.ActiveFactionId);
        Assert.Equal(0, started.ProgressMs);
        Assert.Equal(new long[] { 1000 }, started.PilotIds);

        sites.Cleared = true;
        var (_, running) = await TickAsync();
        Assert.Equal(attacker, running.ActiveFactionId);
        Assert.Equal(0, running.ProgressMs);

        var (_, continuous) = await TickAsync();
        Assert.Equal(10_000, continuous.ProgressMs);

        sites.Factions = [attacker, occupier];
        var (_, contested) = await TickAsync();
        Assert.Equal(0, contested.ActiveFactionId);
        Assert.Equal(continuous.ProgressMs, contested.ProgressMs);
        Assert.Equal(new long[] { 1000, 1001 }, contested.PilotIds);

        sites.Factions = [attacker];
        var (_, resumed) = await TickAsync();
        Assert.Equal(contested.ProgressMs, resumed.ProgressMs);
        rig.Now += 60_000;
        var (_, afterGap) = await TickAsync();
        Assert.Equal(resumed.ProgressMs, afterGap.ProgressMs);
        for (int i = 0; i < 28; i++)
            await TickAsync();
        var (resolved, completed) = await TickAsync();
        Assert.True(completed.Closed);
        Assert.Equal(300_000, completed.ProgressMs);
        Assert.Equal(new long[] { 1000 }, completed.PilotIds);
        Assert.Equal(new long[] { 1000 }, Assert.Single(resolved, r => r.ComplexId == completed.ComplexId).WinnerIds);
        Assert.Contains(completed.InstanceId, sites.Ended);
        Assert.Null(await OpenSizeAsync(rig, SystemId, ComplexSize.Scout));

        async Task<(IReadOnlyList<FwComplexResolution>, FwComplexCaptureState)> TickAsync()
        {
            rig.Now += 10_000;
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var states = new List<FwComplexCaptureState>();
            var resolved = await FwComplexTicker.TickAsync(rig.Store, sites, connection, transaction, rig.Now, CancellationToken.None,
                (state, _) => { states.Add(state); return Task.CompletedTask; });
            await transaction.CommitAsync();
            await MakeScoutsBasicAsync(rig);
            return (resolved, Assert.Single(states, s => s.SolarSystemId == SystemId && s.Size == ComplexSize.Scout));
        }
    }

    /// <summary>The basic scout complex (300 s, 50 points) in every scout slot, whichever was drawn.</summary>
    private static async Task MakeScoutsBasicAsync(FwRig rig)
    {
        await using var command = rig.Source.CreateCommand($"UPDATE {rig.Store.Schema}.fw_complexes SET dungeon_id = 14043 WHERE size = 1 AND closed_ms IS NULL");
        await command.ExecuteNonQueryAsync();
    }

    [PgFact]
    public async Task A_guard_that_is_killed_comes_back_five_times_and_a_lost_one_at_once()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire);
        var sites = new FakeSites([]);
        await TickWithAsync(rig, sites, 1);
        var scout = (await OpenSizeAsync(rig, SystemId, ComplexSize.Scout))!;
        async Task<FwGuard> GuardAsync(long faction, int slot)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            return (await rig.Store.GuardsAsync(connection, null))[scout.ComplexId].Single(guard => guard.FactionId == faction && guard.Slot == slot);
        }
        async Task<bool> KillAsync(long ship)
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var counted = await rig.Store.GuardKilledAsync(connection, transaction, ship, rig.Now);
            await transaction.CommitAsync();
            return counted;
        }

        var first = await GuardAsync(FwFactions.MinmatarRepublic, 1);
        Assert.NotEqual(0, first.ShipId);
        Assert.NotEqual(first.ShipId, (await GuardAsync(FwFactions.AmarrEmpire, 1)).ShipId);
        sites.Lost.Add(first.ShipId);
        await TickWithAsync(rig, sites, 1);
        var restored = await GuardAsync(FwFactions.MinmatarRepublic, 1);
        Assert.NotEqual(first.ShipId, restored.ShipId);
        Assert.Equal(0, restored.Deaths);
        Assert.False(await KillAsync(first.ShipId));

        // the guards of the side that does not hold the system are back after 90 s
        for (int death = 1; death <= 5; death++)
        {
            Assert.True(await KillAsync((await GuardAsync(FwFactions.MinmatarRepublic, 1)).ShipId));
            await TickWithAsync(rig, sites, 8);
            Assert.Equal((0L, death), ((await GuardAsync(FwFactions.MinmatarRepublic, 1)).ShipId, (await GuardAsync(FwFactions.MinmatarRepublic, 1)).Deaths));
            await TickWithAsync(rig, sites, 1);
            Assert.Equal(death < 5, (await GuardAsync(FwFactions.MinmatarRepublic, 1)).ShipId != 0);
        }
    }

    [PgFact]
    public async Task Winners_get_the_loyalty_points_of_their_militia_and_the_guards_go()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire);
        var sites = new FakeSites([FwFactions.MinmatarRepublic, FwFactions.MinmatarRepublic]);
        await TickWithAsync(rig, sites, 30);
        var scout = (await OpenSizeAsync(rig, SystemId, ComplexSize.Scout))!;
        rig.Now += 10_000;
        var rewards = new Rewards();
        await using var connection = await rig.Source.OpenConnectionAsync();
        var ships = (await rig.Store.GuardsAsync(connection, null))[scout.ComplexId].Select(guard => guard.ShipId).ToArray();
        Assert.Equal(4, ships.Length);
        await using var transaction = await connection.BeginTransactionAsync();
        var resolved = await FwComplexTicker.TickAsync(rig.Store, sites, connection, transaction, rig.Now, CancellationToken.None, rewards: rewards);
        await transaction.CommitAsync();

        // one enemy of the whole warzone holds no system, so no state is known: 100 percent of 7,500, for one pilot's worth, shared by two
        Assert.Equal(3_750, Assert.Single(resolved, r => r.ComplexId == scout.ComplexId).LoyaltyEach);
        Assert.Equal([(1000L, 1000182L, 3_750L, "factionwarfare_complex"), (1001L, 1000182L, 3_750L, "factionwarfare_complex")],
            rewards.Paid.Where(paid => paid.Reference.StartsWith($"factionwarfare:complex:{scout.ComplexId}:", StringComparison.Ordinal)).Select(paid => paid.Credit));
        Assert.Subset(sites.Removed, ships.ToHashSet());
        Assert.Empty((await rig.Store.GuardsAsync(connection, null))[scout.ComplexId]);
    }

    private sealed class Rewards : IFwRewards
    {
        public List<((long Character, long Issuer, long Amount, string Reason) Credit, string Reference)> Paid { get; } = [];

        public Task<Eve.Wallet.LoyaltyMemberCredit> CreditLpAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId, long issuerCorpId, long amount,
            string reason, string reference, CancellationToken cancellationToken)
        {
            Paid.Add(((characterId, issuerCorpId, amount, reason), reference));
            return Task.FromResult(new Eve.Wallet.LoyaltyMemberCredit(amount, 0, []));
        }
    }

    private static async Task TickWithAsync(FwRig rig, IFwComplexSites sites, int ticks)
    {
        for (int i = 0; i < ticks; i++)
        {
            rig.Now += 10_000;
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await FwComplexTicker.TickAsync(rig.Store, sites, connection, transaction, rig.Now, CancellationToken.None);
            await transaction.CommitAsync();
            await MakeScoutsBasicAsync(rig);
        }
    }

    /// <summary>Runs <paramref name="ticks"/> ticks of 10 s with the given war factions inside every complex; returns what resolved.</summary>
    private static async Task<List<FwComplexResolution>> TicksAsync(FwRig rig, int ticks, long[] factions)
    {
        var resolved = new List<FwComplexResolution>();
        var sites = new FakeSites(factions);
        for (int i = 0; i < ticks; i++)
        {
            rig.Now += 10_000;
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            resolved.AddRange(await FwComplexTicker.TickAsync(rig.Store, sites, connection, transaction, rig.Now, CancellationToken.None));
            await transaction.CommitAsync();
            await MakeScoutsBasicAsync(rig);
        }
        return resolved;
    }

    /// <summary>The sites of the test: each complex's site is its complex id, its guards are away from the point when cleared, and the pilots are the given factions.</summary>
    private sealed class FakeSites(long[] factions) : IFwComplexSites
    {
        public HashSet<long> EndedSites { get; } = [];

        public Task<IReadOnlySet<long>> EndedSitesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
            IReadOnlyList<long> instanceIds, long nowMs, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<long>>(EndedSites);

        public bool Pilots { get; set; } = true;
        public bool Cleared { get; set; } = true;
        public long FilteredPilotId { get; init; }
        public long[] Factions { get; set; } = factions;
        public List<long> Ended { get; } = [];
        public int Starts { get; private set; }

        public bool PilotsIn(long solarSystemId) => Pilots;

        public Task<long> StartBattlefieldAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, long battlefieldId,
            CancellationToken cancellationToken) => throw new NotSupportedException("the complex tests start no battlefield site");

        public Task<long> StartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, FwComplexVariant variant, long complexId, CancellationToken cancellationToken)
        {
            Starts++;
            return Task.FromResult(complexId + 1_000_000);
        }
        private long _ship = 9_000_000;
        public HashSet<long> Lost { get; } = [];
        public HashSet<long> Removed { get; } = [];
        public Task<long> SpawnGuardAsync(long solarSystemId, long instanceId, FwComplexVariant variant, long factionId, int slot, CancellationToken cancellationToken) =>
            Task.FromResult(++_ship);
        public Task<IReadOnlySet<long>> LostGuardsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, IReadOnlyList<long> shipIds,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlySet<long>>(Lost);
        public Task<bool> GuardAtPointAsync(long solarSystemId, long instanceId, IReadOnlyList<long> shipIds, CancellationToken cancellationToken) => Task.FromResult(!Cleared);
        public void RemoveGuards(IReadOnlyList<long> shipIds) => Removed.UnionWith(shipIds);
        public Task<ILookup<long,FwComplexPilot>> PilotsInsideAsync(long solarSystemId, IReadOnlyList<long> instances, CancellationToken cancellationToken) =>
            Task.FromResult(instances.SelectMany(instance => Factions.Select((faction, index) => (instance,pilot: new FwComplexPilot(1000 + index, faction))))
                .Where(entry => entry.pilot.CharacterId != FilteredPilotId).ToLookup(entry => entry.instance,entry => entry.pilot));
        public Task EndAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long instanceId, CancellationToken cancellationToken)
        {
            Ended.Add(instanceId);
            return Task.CompletedTask;
        }
        public Task<double[]> OriginAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, CancellationToken cancellationToken) =>
            Task.FromResult<double[]>([0d, 0d, 1e9]);
        public Task<IReadOnlyList<FwComplexPilot>> PilotsNearAsync(long solarSystemId, double[] at, double radius, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FwComplexPilot>>(Factions.Select((faction, index) => new FwComplexPilot(1000 + index, faction))
                .Where(pilot => pilot.CharacterId != FilteredPilotId).ToList());
    }

    private static async Task<FwComplex?> OpenSizeAsync(FwRig rig, long systemId, ComplexSize size)
    {
        await using var connection = await rig.Source.OpenConnectionAsync();
        return (await rig.Store.OpenComplexesAsync(connection, null)).FirstOrDefault(c => c.SolarSystemId == systemId && c.Size == size);
    }
}
