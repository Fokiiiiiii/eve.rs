using Eve.Data;
using Eve.Dogma;
using Eve.Sde;
using Npgsql;

namespace Eve.Npc.Tests;

/// <summary>Who leaves what: the loot of an NPC by its rank, its pirates, its size and its weapons, with the hulls and items of the real static data.</summary>
public sealed class NpcDropperTests
{
    private sealed record World(NpcAuthority Authority, NpcLoot Loot, IReadOnlyDictionary<int, TypeDef> Hulls, IReadOnlyDictionary<int, LootType> Items)
    {
        public NpcDropper Dropper(NpcProfile profile) => Loot.DropperOf(profile, Hulls[profile.ShipTypeId])!;

        public IReadOnlyList<LootType> Leaves(NpcProfile profile, int wrecks, int seed = 1)
        {
            var random = new Random(seed);
            var npc = Dropper(profile);
            return [.. Enumerable.Range(0, wrecks).SelectMany(_ => Loot.Roll(Authority.LootTable(profile.LootTableId), npc, random.NextDouble, Authority.LootTable)).Select(drop => Items[drop.TypeId])];
        }

        public NpcProfile Named(string name, Func<NpcProfile, bool>? which = null) =>
            Authority.Profiles.First(profile => profile.Name == name && Hulls.ContainsKey(profile.ShipTypeId) && (which is null || which(profile)));
    }

    private static readonly Lazy<Task<World>> Shared = new(LoadAsync);

    private static async Task<World> LoadAsync()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(BountyRig.Url!));
        var sde = new SdeReader(source);
        var authority = NpcAuthority.Load();
        var ids = authority.Profiles.Select(profile => (long)profile.ShipTypeId).Distinct().ToArray();
        var dogma = (await sde.ReadAsync("typeDogma", ids)).ToDictionary(row => (int)row.Key);
        var groups = (await sde.ReadAsync("groups")).ToDictionary(row => (int)row.Key, row => (Name: SdeReader.English(row.Doc.GetProperty("name")), Category: row.Doc.GetProperty("categoryID").GetInt32()));
        var types = await sde.ReadTypeSummariesAsync();
        var hulls = types.Where(type => dogma.ContainsKey(type.TypeId)).ToDictionary(type => type.TypeId, type =>
        {
            var doc = dogma[type.TypeId].Doc;
            return new TypeDef(type.TypeId, type.GroupId, groups[type.GroupId].Category,
                doc.TryGetProperty("dogmaAttributes", out var attributes) ? attributes.EnumerateArray().ToDictionary(a => a.GetProperty("attributeID").GetInt32(), a => a.GetProperty("value").GetDouble()) : [],
                doc.TryGetProperty("dogmaEffects", out var effects) ? [.. effects.EnumerateArray().Select(e => e.GetProperty("effectID").GetInt32())] : [], type.Name);
        });
        return new World(authority, await NpcLoot.LoadAsync(sde), hulls,
            types.ToDictionary(type => type.TypeId, type => new LootType(type.TypeId, type.Name, groups[type.GroupId].Name, groups[type.GroupId].Category, type.MetaGroupId)));
    }

    [PgFact]
    public async Task No_npc_leaves_salvage_more_than_one_stack_of_charges_or_an_item_above_its_rank()
    {
        var world = await Shared.Value;
        var random = new Random(3);
        var ranks = new HashSet<NpcRank>();
        foreach (var profile in world.Authority.Profiles.Where(p => world.Hulls.ContainsKey(p.ShipTypeId)).DistinctBy(p => (p.ShipTypeId, p.LootTableId)))
        {
            var npc = world.Dropper(profile);
            ranks.Add(npc.Rank);
            for (var wreck = 0; wreck < 3; wreck++)
            {
                var drops = world.Loot.Roll(world.Authority.LootTable(profile.LootTableId), npc, random.NextDouble, world.Authority.LootTable);
                var items = drops.Select(drop => world.Items[drop.TypeId]).ToArray();
                var guaranteed = world.Authority.LootTable(profile.LootTableId)?.GuaranteedEntries?.Count ?? 0;
                Assert.True(items.Count(item => item.CategoryId == 8) <= Math.Max(1, guaranteed), profile.Name);
                Assert.DoesNotContain(items, item => item.GroupName == "Salvaged Materials" || item.Name == "Metal Scraps");
                Assert.DoesNotContain(items, item => npc.Rank != NpcRank.Own && (item.Name.Contains("Navy", StringComparison.Ordinal) || item.Name.StartsWith("Republic Fleet", StringComparison.Ordinal))
                    && item.GroupName != "Empire Insignia Drops");
                Assert.DoesNotContain(items, item => npc.Rank is NpcRank.Normal && item.CategoryId is 7 or 8 && item.MetaGroupId > 1);
                Assert.DoesNotContain(items, item => npc.Rank is not NpcRank.Officer && item.MetaGroupId == 5);
            }
        }
        Assert.Equal(Enum.GetValues<NpcRank>().Length, ranks.Count);
    }

    [PgFact]
    public async Task A_belt_rat_leaves_the_weapons_it_uses_in_the_size_of_its_hull()
    {
        var world = await Shared.Value;
        var profile = world.Authority.Profiles.First(p => p.LootTableId == "loot_belt_normal_small" && p.Name.StartsWith("Guristas ", StringComparison.Ordinal) && world.Dropper(p) is { SizeBand: "small", Rank: NpcRank.Normal } rat && rat.Weapons.Contains("missile"));
        var npc = world.Dropper(profile);
        Assert.Equal((NpcRank.Normal, "guristas", "small"), (npc.Rank, npc.Pirate, npc.SizeBand));

        var items = world.Leaves(profile, 400);

        Assert.Contains(items, item => LootWeapons.Of(item) == "missile");
        Assert.All(items, item => Assert.True(LootWeapons.Of(item) is not { } weapon || npc.Weapons.Contains(weapon), item.Name));
        Assert.All(items, item => Assert.True(LootWeapons.TankLayerOf(item) is not { } layer || layer == npc.Tank, item.Name));
    }

    [PgFact]
    public async Task The_faction_spawn_of_the_belts_leaves_items_of_its_own_pirates_and_a_plain_commander_does_not()
    {
        var world = await Shared.Value;
        var commanders = world.Authority.Profiles.Where(p => p.LootTableId == "loot_guristas_belt_commander").ToArray();
        var faction = commanders.First(p => world.Dropper(p).Rank == NpcRank.Faction);
        var plain = commanders.First(p => world.Dropper(p).Rank == NpcRank.Normal);

        var items = world.Leaves(faction, 200);
        Assert.Contains(items, item => item.Name.StartsWith("Dread Guristas ", StringComparison.Ordinal) && item.CategoryId == 7);
        Assert.Contains(items, item => item.Name.StartsWith("Dread Guristas ", StringComparison.Ordinal) && item.Name.EndsWith(" Tag", StringComparison.Ordinal));

        var common = world.Leaves(plain, 200);
        Assert.NotEmpty(common);
        Assert.DoesNotContain(common, item => item.Name.StartsWith("Dread Guristas ", StringComparison.Ordinal));
    }

    [PgFact]
    public async Task An_officer_leaves_its_own_named_module_in_half_of_its_wrecks_and_its_tag_in_all()
    {
        var world = await Shared.Value;
        var profile = world.Named("Estamel Tharchon");
        var items = world.Leaves(profile, 400);

        Assert.Equal(400, items.Count(item => item.Name == "Estamel's Tag" || item.Name == "Estamel Tharchon's Tag"));
        Assert.InRange(items.Count(item => item.Name.StartsWith("Estamel's Modified", StringComparison.Ordinal)), 150, 250);
        Assert.DoesNotContain(items, item => item.MetaGroupId == 5 && !item.Name.StartsWith("Estamel's", StringComparison.Ordinal));
        Assert.DoesNotContain(items, item => item.Name.StartsWith("Pith", StringComparison.Ordinal));
    }

    [PgFact]
    public async Task A_hauler_leaves_minerals_in_stacks_by_its_bounty()
    {
        var world = await Shared.Value;
        var haulers = world.Authority.Profiles.Where(p => p.LootTableId == "loot_pirate_hauler_cargo" && p.Bounty > 0 && world.Dropper(p).CargoBounty is not null).OrderBy(p => p.Bounty).ToArray();
        var random = new Random(5);
        long Most(NpcProfile profile) => Enumerable.Range(0, 200)
            .SelectMany(_ => world.Loot.Roll(world.Authority.LootTable(profile.LootTableId), world.Dropper(profile), random.NextDouble)).Where(drop => drop.TypeId == 34).Max(drop => drop.Quantity);

        Assert.All(world.Leaves(haulers[0], 50), item => Assert.Equal("Mineral", item.GroupName));
        var (small, large) = (Most(haulers[0]), Most(haulers[^1]));
        Assert.True(large > small, $"{haulers[^1].Name} {large}, {haulers[0].Name} {small}");
        Assert.InRange(large, 1, 25_000_000);
    }

    [PgFact]
    public async Task An_npc_of_an_agents_mission_leaves_plain_loot_where_its_table_had_none()
    {
        var world = await Shared.Value;
        var profile = world.Authority.Profiles.First(p => p.LootTableId == "parity_mission_generic_pending_loot" && world.Hulls.ContainsKey(p.ShipTypeId)
            && world.Dropper(p) is { Rank: NpcRank.Normal, HullClass: "cruiser", CargoBounty: null, Weapons.Count: > 0 });
        Assert.Empty(world.Loot.Roll(world.Authority.LootTable(profile.LootTableId), () => 0.5));
        Assert.NotEmpty(world.Leaves(profile, 20));
    }

    [PgFact]
    public async Task Elite_rats_are_rare_in_the_belts_and_the_class_of_a_hull_is_that_of_its_group()
    {
        var world = await Shared.Value;
        string? ClassOf(int type) => world.Items.TryGetValue(type, out var hull) ? NpcDropper.HullClassOf(hull.GroupName) : null;
        BeltRats Rats(double elites) => new(world.Authority, BeltRatConfig.Reference with { ChanceHighSec = 1, SpecialsEnabled = false, EliteChance = elites }, world.Hulls.ContainsKey, ClassOf);
        var random = new Random(9);
        NpcProfile[] Spawn(double elites, int groups)
        {
            var rats = Rats(elites);
            // a system of the Guristas, safe enough for frigates alone
            return [.. Enumerable.Range(1, groups).SelectMany(belt => rats.Decide(new BeltSystem(30000142, 0.9, 1, 500010), belt, 0, 0, random.NextDouble).Plan!.Profiles)];
        }

        Assert.All(Spawn(1, 50), rat => Assert.True(world.Dropper(rat).IsElite, rat.Name));
        var usual = Spawn(0.01, 2_000);
        Assert.All(usual, rat => Assert.Equal("frigate", ClassOf(rat.ShipTypeId)));
        Assert.InRange(usual.Count(rat => world.Dropper(rat).IsElite), 3, 50);
    }

    [Theory]
    [InlineData("1600mm Steel Plates I", "Armor Plate", 0, "large")]
    [InlineData("400mm Steel Plates I", "Armor Plate", 0, "medium")]
    [InlineData("50MN Microwarpdrive I", "Propulsion Module", 0, "medium")]
    [InlineData("720mm Howitzer Artillery I", "Projectile Weapon", 2, "medium")]
    [InlineData("Rapid Light Missile Launcher I", "Missile Launcher Rapid Light", 0, "medium")]
    [InlineData("Heavy Capacitor Booster I", "Capacitor Booster", 0, "large")]
    [InlineData("Damage Control I", "Damage Control", 0, null)]
    [InlineData("EM Armor Hardener I", "Armor Hardener", 0, "any")]
    public void A_module_is_of_the_size_of_the_hulls_it_is_fitted_on(string name, string group, int chargeSize, string? size) =>
        Assert.Equal(size, LootSize.Of(new LootType(1, name, group, 7, ChargeSize: chargeSize)));
}
