namespace Eve.Npc;

/// <summary>Where an NPC died, as far as its loot goes: the security (<c>highsec</c>, <c>lowsec</c>, <c>nullsec</c>, <c>wormhole</c>), and the rating and the pirates of the DED complex it was in.</summary>
public sealed record NpcDeathPlace(string? Security = null, int? DedRating = null, string? DedPirate = null);

/// <summary>
/// The blueprint copies NPCs leave: the belt patrols of Mordu's Legion their ship, pirate overseers a ship of their pirates, the faction capitals their heavy warp scramblers, the
/// Sansha motherships a Sansha ship, belt commanders and officers a prototype module. The facts are of EveJS 261223.2 (docs/reference/compat/DEVIATIONS.md, "Blueprint copies as loot").
/// </summary>
public static class NpcBlueprints
{
    private const double OverseerShipChance = 0.05, PrototypeChance = 0.01, CapitalScramblerChance = 0.1, MothershipChance = 0.25, FrentixChance = 0.25;
    private const int OnuotoStandardFrentix = 25509, OnuotoImprovedFrentix = 25505, Onuoto = 29923, Revenant = 3515;

    private static readonly Dictionary<int, int> PatrolShip = new() { [33864] = 33817, [33865] = 33819, [33866] = 33821 };

    private static readonly int[] DominationScramblers = [40747, 40765], ShadowScramblers = [40746, 40763];

    private static readonly Dictionary<int, int[]> CapitalScramblers = new()
    {
        [37462] = DominationScramblers, [41396] = DominationScramblers, [40637] = ShadowScramblers, [41400] = ShadowScramblers,
    };

    private static readonly HashSet<int> Motherships = [2192, 3071];

    /// <summary>The ships of the pirates: small, medium, large.</summary>
    private static readonly Dictionary<string, int[]> PirateShips = new(StringComparer.Ordinal)
    {
        ["angel"] = [17933, 17721, 17739], ["blood"] = [17927, 17923, 17921], ["guristas"] = [17931, 17716, 17919], ["sansha"] = [17925, 17719, 17737], ["serpentis"] = [17929, 17723, 17741],
    };

    private static readonly int[] Prototypes = [4404, 32775, 32773, 4392, 32781, 4410], AncillaryArmor = [33077, 33102, 33104];

    /// <summary>The copies the NPC leaves this time. Only those of a type in <paramref name="nameOf"/> (the static data) are left.</summary>
    public static IReadOnlyList<LootDrop> Roll(NpcDropper npc, NpcDeathPlace place, Func<double> random, Func<int, string?> nameOf)
    {
        var drops = new List<LootDrop>();
        if (PatrolShip.TryGetValue(npc.HullTypeId, out var patrol))
        {
            Leave(1, [patrol], 1, 1);
        }
        else if (npc.HullTypeId == Onuoto)
        {
            Leave(FrentixChance, [OnuotoStandardFrentix], 200, 200);
            Leave(FrentixChance, [OnuotoImprovedFrentix], 100, 100);
        }
        else if (CapitalScramblers.TryGetValue(npc.HullTypeId, out var scramblers))
        {
            Leave(CapitalScramblerChance, scramblers, 1, 1);
        }
        else if (Motherships.Contains(npc.HullTypeId))
        {
            var ships = PirateShips["sansha"];
            Leave(MothershipChance, place.Security == "lowsec" ? [.. ships, Revenant] : ships, 1, 1);
        }
        else
        {
            if (npc.Rank == NpcRank.Overseer)
            {
                Leave(OverseerShipChance, OverseerShips(npc, place), 1, 1);
            }
            if (npc.Rank == NpcRank.Officer || (npc.IsCommander && npc.Pirate is not null))
            {
                Leave(PrototypeChance, Prototypes, 3, 50);
                Leave(PrototypeChance, AncillaryArmor, 1, 5);
            }
        }
        return drops;

        void Leave(double chance, int[] types, int minimumRuns, int maximumRuns)
        {
            if (types.Length == 0 || random() >= chance)
            {
                return;
            }
            var type = types[Math.Min(types.Length - 1, (int)(random() * types.Length))];
            var runs = minimumRuns == maximumRuns ? minimumRuns : minimumRuns + (int)(random() * (maximumRuns - minimumRuns + 1));
            if (nameOf(type) is { } name)
            {
                drops.Add(new LootDrop(type, name, 1, true) { BlueprintRuns = runs });
            }
        }
    }

    /// <summary>In a DED complex the site says whose ship and how large; elsewhere the overseer's hull does, and one of no size may leave any.</summary>
    private static int[] OverseerShips(NpcDropper npc, NpcDeathPlace place)
    {
        if (place.DedRating is { } rating)
        {
            return place.DedPirate is { } holder && PirateShips.TryGetValue(holder, out var ofSite) ? [ofSite[rating <= 3 ? 0 : rating <= 6 ? 1 : 2]] : [];
        }
        if (npc.Pirate is null || !PirateShips.TryGetValue(npc.Pirate, out var ships))
        {
            return [];
        }
        return npc.SizeBand switch { "small" => [ships[0]], "medium" => [ships[1]], "large" => [ships[2]], _ => ships };
    }
}
