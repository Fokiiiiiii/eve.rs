using Eve.Data;
using Eve.Dogma;
using Eve.Events;
using Eve.Inventory;
using Eve.Scheduler;
using Eve.Sde;
using Npgsql;

namespace Eve.Services.Space.Tests;

/// <summary>The site containers in PostgreSQL: each scratch schema of its own, a clock the test moves, and a bus that delivers what the win publishes.</summary>
internal sealed class SiteContainerRig : IAsyncDisposable
{
    public const int SolarSystemId = 30_000_142;

    private readonly string _id = Guid.NewGuid().ToString("N")[..12];

    private SiteContainerRig(NpgsqlDataSource source)
    {
        Source = source;
    }

    public NpgsqlDataSource Source { get; }
    public long Now { get; set; } = 1_700_006_400_000;
    public List<long> Removed { get; } = [];
    public List<(long SolarSystemId, long Site, long Container)> Cleared { get; } = [];
    public DurableScheduler Scheduler { get; private set; } = null!;
    public EventBus Bus { get; private set; } = null!;
    public string SitesSchema => "sitc_" + _id;
    public string ItemsSchema => "sitc_i_" + _id;

    public static async Task<SiteContainerRig> CreateAsync()
    {
        var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var rig = new SiteContainerRig(source);
        await DurableScheduler.MigrateAsync(source, "sch_" + rig._id);
        await EventBus.MigrateAsync(source, "evt_" + rig._id);
        await SiteContainerStore.MigrateAsync(source, rig.SitesSchema);
        await PgItemStore.MigrateAsync(source, rig.ItemsSchema);
        rig.Start();
        // the first pump makes the subscriber start now (events published before it are not delivered)
        await rig.Bus.PumpAsync();
        return rig;
    }

    /// <summary>A new process on the same database: a new scheduler and bus; the rows stay.</summary>
    public void Start()
    {
        Scheduler = new DurableScheduler(Source, () => Now, new SchedulerOptions { Concurrency = 1 }, "sch_" + _id, _ => { });
        Bus = new EventBus(Source, Scheduler, new EventBusOptions { MaxAttempts = 3 }, "evt_" + _id, _ => { });
        // the container clears when its loot is taken: the move is announced in its transaction, and the container's hacks hear it
        Bus.Subscribe("test.site-container.emptied", [PgItemStore.ItemMovedTopic], Hacks().OnItemLeftAsync);
        Bus.Subscribe("test.site-container", [SiteContainerTopics.Cleared], (context, _) =>
        {
            var payload = context.Event.Json();
            Cleared.Add((payload.GetProperty("solarSystemId").GetInt64(), payload.GetProperty("site").GetInt64(), payload.GetProperty("container").GetInt64()));
            return Task.CompletedTask;
        });
    }

    /// <summary>Pumps until nothing is delivered: an event a handler publishes is past the pump's horizon, so it is delivered by the next pump.</summary>
    public async Task DrainAsync()
    {
        while ((await Bus.PumpAsync()).Delivered > 0)
        {
        }
    }

    public SiteContainerStore Store => new(Source, SitesSchema);

    public SiteContainerHacks Hacks(DogmaStatic? statics = null) =>
        new(Source, Store, new PgItemStore(Source, ItemsSchema), Bus, () => Now, id => Removed.Add(id), statics);

    public async Task InsertAsync(params SiteContainerRecord[] records)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Store.InsertAsync(connection, transaction, records);
        await transaction.CommitAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var schema in new[] { "sch_" + _id, "evt_" + _id, SitesSchema, ItemsSchema })
        {
            try
            {
                await using var drop = Source.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE");
                await drop.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException)
            {
                // Leaving a scratch schema behind is better than failing the test.
            }
        }
        await Source.DisposeAsync();
    }
}

public sealed class SiteContainerTests
{
    private const long Site = 5_300_000_000_500L;
    private const long Container = 7_000_000_000_000_501L;
    private const long Character = 99_001;

    private static SiteContainerRecord Secure(long expiresMs, long container = Container, bool relic = false) => new(
        container, Site, SiteContainerRig.SolarSystemId, relic ? "research_laboratory" : "containment_facility", relic, 17, 306,
        [1_000, 2_000, 3_000], 50, 4, 0, "secure", expiresMs);

    [PgFact]
    public async Task A_hack_uses_the_container_type_tier_when_the_site_difficulty_is_different()
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        var statics = (await DogmaStatic.LoadAsync(new SdeReader(rig.Source))).WithFixtures(
        [
            new TypeDef(91_010_001, 306, 2, new Dictionary<int, double> { [1919] = 1 }, []),
            new TypeDef(91_010_002, 306, 2, new Dictionary<int, double>(), []),
        ]);
        var hacks = rig.Hacks(statics);
        await rig.InsertAsync(
            Secure(rig.Now + 60_000) with { TypeId = 91_010_001 },
            Secure(rig.Now + 60_000, Container + 1) with { TypeId = 91_010_002 });

        var standard = Assert.IsType<HackableTarget>(await hacks.FindAsync(Container, CancellationToken.None));
        var fallback = Assert.IsType<HackableTarget>(await hacks.FindAsync(Container + 1, CancellationToken.None));
        Assert.Equal(1, standard.Difficulty);
        Assert.Equal(4, fallback.Difficulty);
    }

    private static async Task EndAsync(SiteContainerHacks hacks, HackableTarget target, bool won)
    {
        var reservationId = Guid.NewGuid();
        Assert.True(await hacks.TryReserveAsync(target, reservationId, Character, 1, CancellationToken.None));
        await hacks.EndedAsync(target, reservationId, won, Character, CancellationToken.None);
    }

    [PgTheory]
    [InlineData("signature-4091", true, 32365, 20)]
    [InlineData("signature-4092", false, 32366, 10)]
    [InlineData("dungeon.2054", false, 2595, 20)]
    [InlineData("dungeon.2059", true, 27059, 20)]
    public async Task Mission_hacks_keep_their_small_board_and_award_one_objective_item(
        string template, bool relic, int proofType, int coreCoherence)
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        await rig.InsertAsync(Secure(rig.Now + 60_000, relic: relic) with
        {
            Template = template, MissionOwnerId = Character, RewardTypeId = proofType,
        });
        var hacks = rig.Hacks();
        Assert.Null(await hacks.FindAsync(Container, CancellationToken.None, Character + 1));
        var target = Assert.IsType<HackableTarget>(await hacks.FindAsync(Container, CancellationToken.None, Character));
        Assert.False(await hacks.TryReserveAsync(target, Guid.NewGuid(), Character + 1, 1, CancellationToken.None));
        var gameType = target.Relic ? Eve.Hacking.HackingWire.GameTypeArchaeology : Eve.Hacking.HackingWire.GameTypeHacking;
        var board = Eve.Hacking.HackingGame.Create(new(
            Container, 22329, gameType, target.Difficulty, 40, 20, 3, 123, Preset: target.Preset)).Board;
        Assert.Equal((6, 5), (board.Columns, board.Rows));
        Assert.Equal(coreCoherence, Assert.Single(board.Tiles.Values, tile => tile.Type == Eve.Hacking.HackingWire.TypeCore).Coherence);
        if (coreCoherence == 10)
            Assert.DoesNotContain(board.Tiles.Values, tile => tile.Type == Eve.Hacking.HackingWire.TypeDefenseSoftware);

        await EndAsync(hacks, target, won: false);
        if (template.StartsWith("signature-", StringComparison.Ordinal))
            await EndAsync(hacks, target, won: false);
        Assert.Equal(target, await hacks.FindAsync(Container, CancellationToken.None, Character));
        Assert.Empty(rig.Removed);

        var winner = Guid.NewGuid();
        Assert.True(await hacks.TryReserveAsync(target, winner, Character, 1, CancellationToken.None));
        var loot = await hacks.EndedAsync(target, winner, true, Character, CancellationToken.None);
        Assert.Equal(new HackingLootItem(proofType, 1), Assert.Single(loot));
        await hacks.EndedAsync(target, winner, true, Character, CancellationToken.None);

        var inventory = new PgItemStore(rig.Source, rig.ItemsSchema) { Events = rig.Bus };
        var proof = Assert.Single(await inventory.InLocationAsync(Container, Character));
        Assert.Equal(proofType, proof.TypeId);
        Assert.Equal(1L, proof.Quantity);
        Assert.Null(await hacks.FindAsync(Container, CancellationToken.None, Character));

        var recovered = new List<long>();
        rig.Bus.Subscribe("mission-hack-test", [SiteContainerTopics.Cleared], (context, _) =>
        {
            recovered.Add(context.Event.Json().GetProperty("missionOwner").GetInt64());
            return Task.CompletedTask;
        });
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await inventory.MoveAsync(connection, transaction, proof.Id, 60_000_001, ItemFlags.Hangar);
            await transaction.CommitAsync();
        }
        await rig.DrainAsync();
        Assert.Equal([Character], recovered);
        Assert.Equal("cleared", (await rig.Store.GetAsync(Container))!.State);
    }

    [Fact]
    public void Ghost_timers_are_stable_per_site_and_response_profiles_are_present()
    {
        var times = Enumerable.Range(1, 100).Select(i => Sites.CosmicSiteDirector.HiddenSeconds(i)).ToArray();
        Assert.All(times, time => Assert.InRange(time, 30, 180));
        Assert.True(times.Distinct().Count() > 1);
        Assert.Equal(times, Enumerable.Range(1, 100).Select(i => Sites.CosmicSiteDirector.HiddenSeconds(i)));
        var ghosts = Sites.SiteTemplates.Load().All.Where(site => site.Pool == "ghost").ToArray();
        Assert.NotEmpty(ghosts);
        Assert.All(ghosts, site => Assert.NotEmpty(site.Response));
    }

    [PgTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ghost_detonation_retries_on_the_new_host_with_only_this_sites_secure_research_caches(bool failedHack)
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        var cache = Secure(rig.Now + 86_400_000) with { Role = "research_cache" };
        await rig.InsertAsync(cache, cache with { ContainerId = Container + 1 },
            cache with { ContainerId = Container + 2, Role = "bonus_research_cache" },
            cache with { ContainerId = Container + 3, SiteId = Site + 1 });
        var hacks = rig.Hacks();
        var ghost = Sites.SiteTemplates.Load().All.First(site => site.Pool == "ghost");
        hacks.CanOf = record => new Sites.SiteCan(ghost, "", record.Role, false, null);
        var blasts = new List<(ulong Site, int System, int CacheCount)>();
        hacks.AttachGhostDetonations(rig.Scheduler, (_, _, _, _, _) =>
            Task.FromException<bool>(new Eve.Space.SimUnavailableException("link dropped")));
        if (failedHack)
        {
            var target = (await hacks.FindAsync(Container, CancellationToken.None))!;
            var reservation = Guid.NewGuid();
            Assert.True(await hacks.TryReserveAsync(target, reservation, Character, 1, CancellationToken.None));
            for (int i = 0; i < 2; i++)
                await hacks.EndedAsync(target, reservation, false, Character, CancellationToken.None);
        }
        else
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var caches = await hacks.DetonateAsync(connection, transaction, Site, CancellationToken.None);
            await transaction.CommitAsync();
            hacks.RemoveDetonatedCaches(caches);
        }
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        Assert.Empty(blasts);
        rig.Start();
        rig.Hacks().AttachGhostDetonations(rig.Scheduler, (_, site, system, positions, _) =>
        {
            blasts.Add((site, system, positions.Count));
            return Task.FromResult(true);
        });
        rig.Now += 5_000;
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        Assert.Equal(0, await rig.Scheduler.RunDueAsync());
        Assert.Equal(((ulong)Site, SiteContainerRig.SolarSystemId, 2), Assert.Single(blasts));
        Assert.Equal([Container, Container + 1], rig.Removed.Order());
        Assert.NotNull(await hacks.FindAsync(Container + 2, CancellationToken.None));
        Assert.NotNull(await hacks.FindAsync(Container + 3, CancellationToken.None));
    }

    [PgFact]
    public async Task A_ghost_blast_that_was_held_up_does_not_hit_a_pilot_who_comes_later()
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        await rig.InsertAsync(Secure(rig.Now + 86_400_000) with { Role = "research_cache" });
        var hacks = rig.Hacks();
        var attempts = 0;
        hacks.AttachGhostDetonations(rig.Scheduler, (_, _, _, _, _) =>
        {
            attempts++;
            return Task.FromResult(false);
        });
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await hacks.DetonateAsync(connection, transaction, Site, CancellationToken.None);
            await transaction.CommitAsync();
        }
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        Assert.Equal(1, attempts);
        rig.Now += 31_000;
        Assert.Equal(1, await rig.Scheduler.RunDueAsync());
        rig.Now += 60_000;
        Assert.Equal(0, await rig.Scheduler.RunDueAsync());
        Assert.Equal(1, attempts);
    }

    [PgFact]
    public async Task A_container_is_hackable_until_two_failures_then_it_is_destroyed_and_leaves_the_scene()
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        await rig.InsertAsync(Secure(rig.Now + 86_400_000));
        var hacks = rig.Hacks();

        var target = await hacks.FindAsync(Container, CancellationToken.None);
        Assert.NotNull(target);
        Assert.Equal((Container, SiteContainerRig.SolarSystemId, 4, false), (target.ItemId, target.SolarSystemId, target.Difficulty, target.Relic));

        await EndAsync(hacks, target, won: false);
        Assert.Equal(1, (await rig.Store.GetAsync(Container))!.Failures);
        Assert.Equal("secure", (await rig.Store.GetAsync(Container))!.State);
        Assert.Empty(rig.Removed);
        await rig.DrainAsync();
        Assert.Empty(rig.Cleared);

        var reservation = Guid.NewGuid();
        Assert.True(await hacks.TryReserveAsync(target, reservation, Character, 1, CancellationToken.None));
        Assert.Empty(await hacks.EndedAsync(target, reservation, false, Character, CancellationToken.None));
        Assert.Empty(await hacks.EndedAsync(target, reservation, false, Character, CancellationToken.None));
        await rig.DrainAsync();
        Assert.Equal([(SiteContainerRig.SolarSystemId, Site, Container)], rig.Cleared);
        Assert.Empty(await new PgItemStore(rig.Source, rig.ItemsSchema).InLocationAsync(Container, Character));
        Assert.Equal("destroyed", (await rig.Store.GetAsync(Container))!.State);
        Assert.Equal([Container], rig.Removed);
        Assert.Null(await hacks.FindAsync(Container, CancellationToken.None));
    }

    [PgFact]
    public async Task The_failure_count_survives_a_restart()
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        await rig.InsertAsync(Secure(rig.Now + 86_400_000));
        var target = (await rig.Hacks().FindAsync(Container, CancellationToken.None))!;
        await EndAsync(rig.Hacks(), target, won: false);

        // a new process: a new bus, scheduler and hacks, on the same rows
        rig.Start();
        Assert.Equal(1, (await rig.Store.GetAsync(Container))!.Failures);
        await EndAsync(rig.Hacks(), target, won: false);

        Assert.Equal("destroyed", (await rig.Store.GetAsync(Container))!.State);
        Assert.Equal([Container], rig.Removed);
    }

    [PgFact]
    public async Task A_win_leaves_the_loot_in_the_container_and_the_container_is_not_yet_cleared()
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        await rig.InsertAsync(Secure(rig.Now + 86_400_000, relic: true));
        var target = (await rig.Hacks().FindAsync(Container, CancellationToken.None))!;
        Assert.True(target.Relic);

        await EndAsync(rig.Hacks(), target, won: true);
        await rig.Bus.PumpAsync();

        Assert.Equal("looted", (await rig.Store.GetAsync(Container))!.State);
        Assert.Empty(rig.Cleared);
        Assert.Null(await rig.Hacks().FindAsync(Container, CancellationToken.None));

        var loot = await new PgItemStore(rig.Source, rig.ItemsSchema).InLocationAsync(Container, Character);
        Assert.NotEmpty(loot);
        Assert.All(loot, item => Assert.True(item.Quantity >= 1 && item.Flag == ItemFlags.Cargo));
    }

    [PgFact]
    public async Task A_reservation_without_an_in_memory_attempt_is_released_during_Host_restart()
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        await rig.InsertAsync(Secure(rig.Now + 86_400_000));
        var hacks = rig.Hacks();
        var target = (await hacks.FindAsync(Container, CancellationToken.None))!;
        Assert.True(await hacks.TryReserveAsync(target, Guid.NewGuid(), Character, 1, CancellationToken.None));

        await rig.Store.ResetActiveHackAttemptsAsync(rig.Now, CancellationToken.None);

        Assert.True(await hacks.TryReserveAsync(target, Guid.NewGuid(), Character + 1, 2, CancellationToken.None));
    }

    [PgFact]
    public async Task The_last_loot_taken_clears_the_container_announces_it_with_its_site_and_removes_its_ball()
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        await rig.InsertAsync(Secure(rig.Now + 86_400_000, relic: true));
        await EndAsync(rig.Hacks(), (await rig.Hacks().FindAsync(Container, CancellationToken.None))!, won: true);
        await rig.Bus.PumpAsync();
        var items = new PgItemStore(rig.Source, rig.ItemsSchema) { Events = rig.Bus };
        var loot = (await items.InLocationAsync(Container, Character)).ToList();
        Assert.True(loot.Count >= 2, "the loot has more than one piece, so the first taking does not clear it");
        const long Station = 60_000_001;

        foreach (var (piece, index) in loot.Select((piece, index) => (piece, index)))
        {
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await items.MoveAsync(connection, transaction, piece.Id, Station, ItemFlags.Hangar);
            await transaction.CommitAsync();
            await rig.DrainAsync();
            var last = index == loot.Count - 1;
            Assert.Equal(last ? "cleared" : "looted", (await rig.Store.GetAsync(Container))!.State);
        }

        Assert.Equal([(SiteContainerRig.SolarSystemId, Site, Container)], rig.Cleared);
        Assert.Equal([Container], rig.Removed);
    }

    [PgFact]
    public async Task A_container_of_a_site_that_has_ended_is_not_hackable()
    {
        await using var rig = await SiteContainerRig.CreateAsync();
        await rig.InsertAsync(Secure(rig.Now - 1));

        Assert.Null(await rig.Hacks().FindAsync(Container, CancellationToken.None));
    }
}

public sealed class SiteLootTests
{
    private static readonly Dictionary<string, int> AllNames = new(StringComparer.Ordinal)
    {
        ["Datacore - Electronic Engineering"] = 1, ["Accelerant Decryptor"] = 2, ["Esoteric Data Interface"] = 3,
        ["Burned Logic Circuit"] = 4, ["Alloyed Tritanium Bar"] = 5,
    };

    [Fact]
    public void A_roll_is_deterministic_for_a_seed_and_stays_within_the_profiles_bounds()
    {
        var first = SiteLoot.Roll(SiteLoot.GenericDataProfile, 77, AllNames);
        Assert.Equal(first, SiteLoot.Roll(SiteLoot.GenericDataProfile, 77, AllNames));
        foreach (var (typeId, quantity) in first)
        {
            Assert.Contains(typeId, AllNames.Values);
            Assert.True(quantity >= 1 && quantity <= 4 + 1 + 2, $"quantity {quantity}");
        }
    }

    [Fact]
    public void Only_the_candidates_the_static_data_has_are_rolled()
    {
        var rolled = SiteLoot.Roll(SiteLoot.GenericRelicProfile, 5, new Dictionary<string, int> { ["Burned Logic Circuit"] = 4 });
        Assert.Equal([(4, rolled[0].Quantity)], rolled);
        Assert.InRange(rolled[0].Quantity, 2, 7);
        Assert.Empty(SiteLoot.Roll(SiteLoot.GenericRelicProfile, 5, new Dictionary<string, int>()));
    }

    [Fact]
    public void A_relic_container_has_the_relic_profile_and_a_data_container_the_data_profile()
    {
        Assert.Equal(SiteLoot.GenericRelicProfile, SiteLoot.ProfileOf(relic: true));
        Assert.Equal(SiteLoot.GenericDataProfile, SiteLoot.ProfileOf(relic: false));
    }
}
