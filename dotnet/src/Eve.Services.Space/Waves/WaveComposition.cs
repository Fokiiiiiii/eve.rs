using Eve.Dungeons;
using Eve.Npc;

namespace Eve.Services.Space.Waves;

/// <summary>
/// The NPCs a wave asks for, resolved against the NPC authority: a spawn query names a pool or a profile of the authority exactly (never a partial match), and anything else is
/// refused with the reason, so no NPC type is ever invented for a wave.
/// </summary>
public static class WaveComposition
{
    public static DungeonSpawn[]? AuthoredMissionSpawns(DungeonWave wave) =>
        wave.Amount == wave.Spawns.Count && wave.Spawns.Any(spawn => spawn.EntityKind == "killableStructure") &&
        wave.Spawns.All(spawn => spawn.TypeID is > 0 and <= int.MaxValue && spawn.EntityKind is "npc" or "killableStructure")
            ? [.. wave.Spawns] : null;

    internal static NpcSelection ResolveAuthored(NpcSelector selector, string query, IEnumerable<DungeonSpawn> spawns)
    {
        var profiles = selector.Authority.Profiles.Where(profile => profile.EntityType == "npc").ToLookup(profile => profile.ShipTypeId);
        var candidates = spawns.Select(spawn =>
        {
            var type = checked((int)spawn.TypeID!.Value);
            var profile = profiles[type].FirstOrDefault() ?? new NpcProfile(
                $"dungeon-type:{type}", "", [], "npc", type, 0, 0, 0, NpcAuthority.RetailEmptyLoadoutId, "", "", 0, 0, 0);
            return spawn.EntityKind == "killableStructure" ? profile with { EntityType = "killableStructure" } : profile;
        }).ToArray();
        return new NpcSelection(NpcSelection.AuthoredKind, query, query, candidates, []);
    }

    public static (NpcSelection? Selection, string? Refusal) Resolve(NpcSelector selector, string spawnQuery)
    {
        if (spawnQuery.StartsWith('='))
        {
            return selector.SelectExact(spawnQuery) is { } exact ? (exact, null) : (null, $"'{spawnQuery}' names an NPC profile that the authority does not have");
        }
        var authority = selector.Authority;
        var profile = authority.ResolveProfile(spawnQuery).Match;
        var pool = authority.ResolvePool(spawnQuery).Match;
        if (profile is not { Exact: true } && pool is not { Exact: true })
        {
            var nearest = authority.ResolvePool(spawnQuery).Suggestions.Concat(authority.ResolveProfile(spawnQuery).Suggestions).Take(3).ToList();
            return (null, $"no NPC pool or profile is named '{spawnQuery}' exactly" + (nearest.Count > 0 ? $" (nearest: {string.Join(", ", nearest)})" : ""));
        }
        var (selection, error, _) = selector.Select(spawnQuery);
        return selection is null ? (null, $"'{spawnQuery}' does not resolve: {error}") : (selection, null);
    }
}
