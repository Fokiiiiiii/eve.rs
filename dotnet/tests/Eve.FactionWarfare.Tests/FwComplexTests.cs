using Npgsql;

namespace Eve.FactionWarfare.Tests;

public sealed class FwComplexRulesTests
{
    [Fact]
    public void Sizes_match_the_wiki_rank_size_table()
    {
        Assert.Equal(300, FwComplexes.SpecOf(ComplexSize.Scout).CaptureSeconds);
        Assert.Equal(600, FwComplexes.SpecOf(ComplexSize.Small).CaptureSeconds);
        Assert.Equal(900, FwComplexes.SpecOf(ComplexSize.Medium).CaptureSeconds);
        Assert.Equal(900, FwComplexes.SpecOf(ComplexSize.Large).CaptureSeconds);
        Assert.Equal(1, FwComplexes.SpecOf(ComplexSize.Scout).MaxHullSize);
        Assert.Equal(5, FwComplexes.SpecOf(ComplexSize.Large).MaxHullSize);
        Assert.Equal(50, FwComplexes.SpecOf(ComplexSize.Scout).VictoryPoints);
        Assert.Equal(250, FwComplexes.SpecOf(ComplexSize.Large).VictoryPoints);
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
        var scout = FwComplexes.SpecOf(ComplexSize.Scout);
        Assert.Null(FwComplexes.Resolved(299_999, scout));
        Assert.True(FwComplexes.Resolved(300_000, scout));
        Assert.Null(FwComplexes.Resolved(-299_999, scout));
        Assert.False(FwComplexes.Resolved(-300_000, scout));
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
    public async Task Defenders_capture_subtracts_the_points_and_the_complex_respawns_after_thirty_minutes()
    {
        await using var rig = await FwRig.CreateAsync();
        await rig.OccupyWarzoneAsync(FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire);
        var resolved = await TicksAsync(rig, 31, [FwFactions.AmarrEmpire]);
        var scout = Assert.Single(resolved, r => r.Size == ComplexSize.Scout && r.SolarSystemId == SystemId);
        Assert.False(scout.AttackersWon);
        Assert.Equal(0, scout.AttackerPoints);

        // the scout complex of the system is not back before thirty minutes after its capture
        long closedAt = rig.Now;
        var none = await TicksAsync(rig, 179, []);
        Assert.Empty(none);
        Assert.True(await OpenSizeAsync(rig, SystemId, ComplexSize.Scout) is null);
        await TicksAsync(rig, 1, []);
        Assert.NotNull(await OpenSizeAsync(rig, SystemId, ComplexSize.Scout));
        Assert.True(rig.Now - closedAt >= (long)FwComplexes.Respawn.TotalMilliseconds);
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
        rig.Now += (long)FwComplexes.Respawn.TotalMilliseconds;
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
        Assert.Equal(-280_000, after.ProgressMs);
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
        Assert.Equal(10_000, running.ProgressMs);

        sites.Factions = [attacker, occupier];
        var (_, contested) = await TickAsync();
        Assert.Equal(0, contested.ActiveFactionId);
        Assert.Equal(running.ProgressMs, contested.ProgressMs);
        Assert.Equal(new long[] { 1000, 1001 }, contested.PilotIds);

        sites.Factions = [attacker];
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
            return (resolved, Assert.Single(states, s => s.SolarSystemId == SystemId && s.Size == ComplexSize.Scout));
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
        }
        return resolved;
    }

    /// <summary>The sites of the test: each complex's site is its complex id, the defenders are cleared, and the pilots are the given factions.</summary>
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

        public Task<long> StartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, ComplexSize size, long complexId, CancellationToken cancellationToken)
        {
            Starts++;
            return Task.FromResult(complexId + 1_000_000);
        }
        public Task<bool> DefendersClearedAsync(long instanceId, CancellationToken cancellationToken) => Task.FromResult(Cleared);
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
