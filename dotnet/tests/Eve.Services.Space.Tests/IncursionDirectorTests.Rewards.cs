using Eve.Dungeons.Incursions;
using Eve.Events;
using Eve.Services.Core;
using Eve.Services.Space.Incursions;
using Eve.Wallet;

namespace Eve.Services.Space.Tests;

/// <summary>The payout of the incursion sites (B-R1): who is paid, the tax, the loyalty points kept for the mothership, and that nothing is paid twice.</summary>
public sealed partial class IncursionDirectorTests
{
    private const long Concord = 1_000_125, PlayerCorporation = 98_000_001, NpcCorporation = 1_000_006;
    private const int Stored = 312, Paid = 313, Lost = 314, Disqualified = 315;

    [PgFact]
    public async Task A_fleet_of_one_is_paid_at_once_and_a_pilot_without_a_fleet_is_told_so()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var (tale, sites) = await rig.HighSecAsync();
        var vanguards = sites.Where(site => site.Role == "vanguard").Take(2).ToList();

        await rig.WinAsync(vanguards[0], [new Shooter(11)]);
        Assert.Empty(await rig.JournalAsync(11));
        Assert.Equal((Disqualified, (int?)IncursionRefusal.NotInFleet), (await rig.LogAsync(11)).Select(row => (row.EventTypeId, row.Refusal)).Single());

        rig.Fleets[11] = 5;
        await rig.WinAsync(vanguards[1], [new Shooter(11)]);
        var entry = Assert.Single(await rig.JournalAsync(11));
        Assert.Equal((99, 3_143_448m, Concord), (entry.RefType, entry.Amount, entry.Counterparty));
        Assert.StartsWith("DESC: \"Incursion ", entry.Reason);
        Assert.DoesNotContain("103:", entry.Reason);
        Assert.Equal(423, (await rig.Director.Rewards!.PendingAsync(11, [tale]))[tale]);
        Assert.Empty(await rig.Loyalty.ReadAsync(new(LoyaltyHolderKind.Character, 11)));
        var stored = (await rig.LogAsync(11)).Single(row => row.EventTypeId == Stored);
        Assert.Equal((tale, 1, 545502, 423L, 0L), (stored.TaleId, stored.Pilots, stored.NameMessageId, stored.Stored, stored.Paid));
        Assert.NotEqual("", stored.DungeonName);
    }

    [PgFact]
    public async Task The_fleet_is_paid_by_its_number_on_the_grid_at_the_end_with_its_helper_and_without_those_who_left_or_belong_to_another()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var (_, sites) = await rig.HighSecAsync();
        foreach (var member in new long[] { 21, 22, 23, 24 }) rig.Fleets[member] = 5;
        rig.Fleets[31] = 6;
        var site = sites.First(candidate => candidate.Role == "vanguard");

        // 24 shoots and is gone when the last ship falls; 23 only repairs 21
        await rig.KillOneAsync(site.Instance, [new Shooter(21), new Shooter(24, 900)]);
        await rig.WinAsync(site, [new Shooter(21), new Shooter(22), new Shooter(23, 0, Aids: 21), new Shooter(31, 50)]);

        foreach (var member in new long[] { 21, 22, 23 })
            Assert.Equal(8_316_000m, Assert.Single(await rig.JournalAsync(member)).Amount);
        Assert.Empty(await rig.JournalAsync(24));
        Assert.Empty(await rig.LogAsync(24));
        Assert.Empty(await rig.JournalAsync(31));
        Assert.Equal((int)IncursionRefusal.NotBestFleet, Assert.Single(await rig.LogAsync(31)).Refusal);
    }

    [PgFact]
    public async Task Repairs_count_only_for_a_present_fleet_member_who_damaged_the_site()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var (_, sites) = await rig.HighSecAsync();
        var site = sites.First(candidate => candidate.Role == "vanguard");
        foreach (var member in new long[] { 21, 22, 23, 24, 25, 26 }) rig.Fleets[member] = 5;

        await rig.KillOneAsync(site.Instance, [new Shooter(21, 0), new Shooter(22, 0, Aids: 21),
            new Shooter(23, 0), new Shooter(24, 0, Aids: 23), new Shooter(25), new Shooter(26, 0, Aids: 25)]);
        await rig.WinAsync(site, [new Shooter(21), new Shooter(22, 0), new Shooter(23, 0), new Shooter(24, 0), new Shooter(26, 0)]);

        Assert.Single(await rig.JournalAsync(22));
        Assert.Empty(await rig.JournalAsync(24));
        Assert.Empty(await rig.JournalAsync(26));
    }

    [PgFact]
    public async Task Repairs_accumulate_by_target_and_fleet_across_a_restart_without_counting_the_same_hp_per_kill()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var (_, sites) = await rig.HighSecAsync();
        var site = sites.First(candidate => candidate.Role == "vanguard");
        foreach (var member in new long[] { 21, 22, 23, 24, 25, 26, 27 }) rig.Fleets[member] = 5;

        Task Repair(long helper, long target, double amount, long fleet = 5) =>
            rig.Bus.PublishAsync(IncursionRepair.Topic, new IncursionRepair(site.Instance, helper, fleet, target, amount));
        await Repair(23, 21, 0.25);
        await Repair(23, 21, 0.25);
        await Repair(24, 21, 0.5);
        await Repair(25, 21, 3, 6);
        await Repair(26, 21, 0.5);
        await rig.KillOneAsync(site.Instance, [new Shooter(21), new Shooter(24, 0), new Shooter(26, 0.5)]);
        await rig.RestartAsync();
        await Repair(23, 22, 0.5);
        await Repair(23, 27, 5);
        await Repair(24, 27, 5);
        await rig.WinAsync(site, [new Shooter(21), new Shooter(22), new Shooter(23, 0), new Shooter(24, 0),
            new Shooter(25, 0), new Shooter(26, 0), new Shooter(27, 0)]);

        Assert.Single(await rig.JournalAsync(23));
        Assert.Empty(await rig.JournalAsync(24));
        Assert.Empty(await rig.JournalAsync(25));
        Assert.Single(await rig.JournalAsync(26));
    }

    [PgFact]
    public async Task Too_many_pilots_get_nothing()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var (tale, sites) = await rig.HighSecAsync();
        var pilots = Enumerable.Range(100, 21).Select(id => new Shooter(id)).ToList();
        foreach (var pilot in pilots) rig.Fleets[pilot.Id] = 5;

        await rig.WinAsync(sites.First(site => site.Role == "vanguard"), pilots);

        Assert.All(pilots, pilot => Assert.Empty(rig.JournalAsync(pilot.Id).GetAwaiter().GetResult()));
        Assert.Empty(await rig.Director.Rewards!.PendingAsync(100, [tale]));
        Assert.Equal((Disqualified, (int?)IncursionRefusal.WrongNumberOfPilots, 21), (await rig.LogAsync(100)).Select(row => (row.EventTypeId, row.Refusal, row.Pilots)).Single());
    }

    [PgFact]
    public async Task A_corporation_takes_its_tax_and_an_npc_corporation_only_withholds_it()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var (_, sites) = await rig.HighSecAsync();
        rig.Fleets[41] = rig.Fleets[42] = 5;
        rig.Terms[41] = new(PlayerCorporation, false, 0.1m, 0.2m);
        rig.Terms[42] = new(NpcCorporation, true, 0.11m, 0);

        await rig.WinAsync(sites.First(site => site.Role == "vanguard"), [new Shooter(41), new Shooter(42)]);

        var own = Assert.Single(await rig.JournalAsync(41));
        Assert.Equal(4_715_172m, own.Amount);
        Assert.EndsWith($"\n103: [{PlayerCorporation}, 523908]", own.Reason);
        var tax = Assert.Single(await rig.JournalAsync(PlayerCorporation));
        Assert.Equal((103, 523_908m, 41L), (tax.RefType, tax.Amount, tax.Counterparty));
        Assert.Equal(4_662_781.20m, Assert.Single(await rig.JournalAsync(42)).Amount);
        Assert.Empty(await rig.JournalAsync(NpcCorporation));
    }

    [PgFact]
    public async Task The_kept_loyalty_points_are_paid_when_the_mothership_falls_once_and_over_a_restart()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var (tale, sites) = await rig.HighSecAsync();
        rig.Fleets[51] = rig.Fleets[52] = 5;
        rig.Terms[51] = new(PlayerCorporation, false, 0, 0.1m);
        var vanguards = sites.Where(site => site.Role == "vanguard").Take(2).ToList();

        await rig.WinAsync(vanguards[0], [new Shooter(51), new Shooter(52)]);
        // the part of the pilots in the second site and the terms of the first one outlive the host
        await rig.KillOneAsync(vanguards[1].Instance, [new Shooter(51)]);
        await rig.RestartAsync();
        rig.Terms[51] = new(PlayerCorporation, false, 0, 0);
        await rig.CompleteAsync(vanguards[1].Instance);
        Assert.Equal([5_239_080m, 3_143_448m], (await rig.JournalAsync(51)).Select(entry => entry.Amount));
        Assert.Equal(706 + 423, (await rig.Director.Rewards!.PendingAsync(51, [tale]))[tale]);

        foreach (var site in sites.Except(vanguards)) await rig.CompleteAsync(site.Instance);
        rig.Advance(IncursionRules.MothershipProtection(IncursionBand.HighSec));
        await rig.RunDueAsync();
        var mothership = (await rig.SitesOfAsync(tale)).Single(site => site.Role == "mothership");
        await rig.WinAsync(mothership, [new Shooter(51)]);
        Assert.Equal("mothership_defeated", await rig.EndReasonAsync(tale));

        // 70 of the first 706 go to the corporation, by the rate of that day; one pilot is too few for the mothership itself
        async Task CheckAsync()
        {
            Assert.Equal(new LoyaltyPointBalance(Concord, 706 - 70 + 423), Assert.Single(await rig.Loyalty.ReadAsync(new(LoyaltyHolderKind.Character, 51))));
            Assert.Equal(new LoyaltyPointBalance(Concord, 706), Assert.Single(await rig.Loyalty.ReadAsync(new(LoyaltyHolderKind.Character, 52))));
            Assert.Equal(new LoyaltyPointBalance(Concord, 70), Assert.Single(await rig.Loyalty.ReadAsync(new(LoyaltyHolderKind.Corporation, PlayerCorporation))));
            Assert.Equal(2, (await rig.JournalAsync(51)).Count);
        }
        await CheckAsync();
        Assert.Empty(await rig.Director.Rewards!.PendingAsync(51, [tale]));
        var log = await rig.LogAsync(51);
        Assert.Equal(1_059, Assert.Single(log, row => row.EventTypeId == Paid).Paid);
        Assert.Equal(2, log.Count(row => row.EventTypeId == Stored));
        Assert.Equal((int)IncursionRefusal.WrongNumberOfPilots, Assert.Single(log, row => row.EventTypeId == Disqualified).Refusal);
        var freed = Assert.Single(rig.Freed);
        Assert.Equal([51L, 52L], freed.Pilots);
        Assert.Equal([new IncursionHonour(51, 1_129), new IncursionHonour(52, 706)], freed.Honours);

        await rig.RestartAsync();
        foreach (var site in await rig.SitesOfAsync(tale)) await rig.AnnounceCompletedAsync(site.Instance);
        await rig.RunDueAsync();
        await CheckAsync();
        Assert.Single(rig.Freed);
    }

    [PgFact]
    public async Task A_withdrawal_takes_the_kept_loyalty_points_along()
    {
        await using var rig = await IncursionRig.CreateAsync();
        await rig.RunDueAsync();
        var (tale, sites) = await rig.HighSecAsync();
        rig.Fleets[61] = 5;
        await rig.WinAsync(sites.First(site => site.Role == "vanguard"), [new Shooter(61)]);

        rig.Advance(Mobilized + Established + Withdrawing);
        await rig.RunDueAsync();

        Assert.Equal("withdrawn", await rig.EndReasonAsync(tale));
        Assert.Empty(await rig.Director.Rewards!.PendingAsync(61, [tale]));
        Assert.Empty(await rig.Loyalty.ReadAsync(new(LoyaltyHolderKind.Character, 61)));
        Assert.Equal([Lost, Stored], (await rig.LogAsync(61)).Select(row => row.EventTypeId));
        Assert.Empty(rig.Freed);
    }

    /// <summary>A pilot on the grid of a dying ship: the damage done to it and whom the pilot repairs.</summary>
    private sealed record Shooter(long Id, double Damage = 100, long Aids = 0);

    private sealed record WalletLine(int RefType, decimal Amount, long Counterparty, string Reason);

    private sealed partial class IncursionRig
    {
        private const string DeathTopic = "test.npc.death";

        public Dictionary<long, long> Fleets { get; } = [];

        public Dictionary<long, IncursionTaxTerms> Terms { get; } = [];

        public List<(IReadOnlyList<long> Pilots, IReadOnlyList<IncursionHonour> Honours)> Freed { get; } = [];

        public LoyaltyPointStore Loyalty => new(_source, _schemas[5]);

        private IncursionRewards NewRewards() => new(_source, _schemas[4], new WalletTransactions(_source, _schemas[5]), Loyalty)
        {
            FleetsOf = (_, _, _, _) => Task.FromResult<IReadOnlyDictionary<long, long>>(Fleets),
            TaxTermsOf = (characterId, _) => ValueTask.FromResult(Terms.GetValueOrDefault(characterId) ?? new IncursionTaxTerms(0, false, 0, 0)),
            NotifyFreedAsync = (_, _, _, pilots, honours, _) =>
            {
                Freed.Add((pilots, honours));
                return Task.CompletedTask;
            },
        };

        /// <summary>A death is settled as the space sessions settle it: the hook first, then the announcement, in one transaction.</summary>
        private void SubscribeDeaths() => Bus.Subscribe("test.deaths", [DeathTopic], async (context, token) =>
        {
            var death = context.Event.Payload<SettledNpcDeath>()!;
            await Director.OnNpcDeathAsync(context, death, token);
            await context.PublishAsync("npc.killed", new { shipId = death.ShipId }, cancellationToken: token);
        });

        public async Task<(long Tale, List<SiteRow> Sites)> HighSecAsync()
        {
            var tale = (await ReadActiveAsync()).Single(row => BandOf(row) == IncursionBand.HighSec)["taleID"]!.GetValue<long>();
            return (tale, await SitesOfAsync(tale));
        }

        /// <summary>One ship of the site dies on the grid of the pilots.</summary>
        public async Task KillOneAsync(long instanceId, IReadOnlyList<Shooter> pilots)
        {
            long ship;
            await using (var command = _source.CreateCommand($"SELECT min(ship_id) FROM \"{_schemas[3]}\".dungeon_wave_npcs WHERE instance_id = $1"))
            {
                command.Parameters.AddWithValue(instanceId);
                ship = Assert.IsType<long>(await command.ExecuteScalarAsync());
            }
            var system = 0;
            await using (var command = _source.CreateCommand($"SELECT solar_system_id FROM \"{_schemas[4]}\".incursion_sites WHERE instance_id = $1"))
            {
                command.Parameters.AddWithValue(instanceId);
                system = Assert.IsType<int>(await command.ExecuteScalarAsync());
            }
            foreach (var helper in pilots.Where(pilot => pilot.Aids > 0))
                await Bus.PublishAsync(IncursionRepair.Topic, new IncursionRepair(instanceId, helper.Id, Fleets[helper.Id], helper.Aids, 1));
            await Bus.PublishAsync(DeathTopic, new SettledNpcDeath(ship, system, _now, true,
                pilots.Where(pilot => pilot.Damage > 0).Select(pilot => new ShipKillmailAttacker(pilot.Id, 0, 0, 0, 0, 0, 0, pilot.Damage, null, 0)).ToList(),
                pilots.Select(pilot => new NpcGridPilot(pilot.Id, false, false, 0)).ToList()));
            await RunDueAsync();
        }

        /// <summary>The pilots kill a ship of the site, and the site is done.</summary>
        public async Task WinAsync(SiteRow site, IReadOnlyList<Shooter> pilots)
        {
            await KillOneAsync(site.Instance, pilots);
            await CompleteAsync(site.Instance);
        }

        /// <summary>The event of a finished site comes once more.</summary>
        public Task AnnounceCompletedAsync(long instanceId) => Bus.PublishAsync("content.dungeon.completed", new { instanceId });

        public Task<IReadOnlyList<RewardLpLogEntry>> LogAsync(long characterId) => Director.Rewards!.LogOfAsync(characterId);

        public async Task<List<WalletLine>> JournalAsync(long owner)
        {
            var lines = new List<WalletLine>();
            await using var command = _source.CreateCommand($"SELECT ref_type_id, amount, counterparty_id, reason FROM \"{_schemas[5]}\".journal WHERE owner_id = $1 ORDER BY id");
            command.Parameters.AddWithValue(owner);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                lines.Add(new(reader.GetInt32(0), reader.GetDecimal(1), reader.GetInt64(2), reader.GetString(3)));
            return lines;
        }
    }
}
