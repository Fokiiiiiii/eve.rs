using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eve.FactionWarfare;

/// <summary>The NPC profile a militia's guards of a complex have.</summary>
public sealed record FwGuardKind(
    [property: JsonPropertyName("factionID")] long FactionId,
    [property: JsonPropertyName("profileID")] string ProfileId);

/// <summary>
/// A complex the client has (its dungeon, of the faction that holds the system) and its rules: the warzone states it comes in, its capture time, its points, how
/// many pilots are paid in full (<paramref name="Capacity"/>), its guards, how soon another complex of its size replaces it, and where its capture point stands
/// in its capture room. The rows are <c>Data/complexes.json</c> (<c>tools/dev/extract-warfare-dungeons.py</c>).
/// </summary>
public sealed record FwComplexVariant(
    [property: JsonPropertyName("dungeonID")] long DungeonId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("size")] ComplexSize Size,
    [property: JsonPropertyName("factionID")] long FactionId,
    [property: JsonPropertyName("states")] IReadOnlyList<string> States,
    [property: JsonPropertyName("requiredStates")] IReadOnlyList<string> RequiredStates,
    [property: JsonPropertyName("captureSeconds")] int CaptureSeconds,
    [property: JsonPropertyName("capacity")] int Capacity,
    [property: JsonPropertyName("loyaltyPoints")] long LoyaltyPoints,
    [property: JsonPropertyName("victoryPoints")] long VictoryPoints,
    [property: JsonPropertyName("guards")] IReadOnlyList<FwGuardKind> Guards,
    [property: JsonPropertyName("guardCount")] int GuardCount,
    [property: JsonPropertyName("guardDeaths")] int GuardDeaths,
    [property: JsonPropertyName("occupierGuardSeconds")] int OccupierGuardSeconds,
    [property: JsonPropertyName("opponentGuardSeconds")] int OpponentGuardSeconds,
    [property: JsonPropertyName("replacementSeconds")] IReadOnlyDictionary<string, int> ReplacementSeconds,
    [property: JsonPropertyName("capturePoint")] double[] CapturePoint)
{
    /// <summary>How long after its end the next complex of its size comes, in a system of this state (a state that is not known counts as a second line).</summary>
    public long ReplacementMs(string? state) => ReplacementSeconds[state is not null && ReplacementSeconds.ContainsKey(state) ? state : "SL"] * 1000L;

    /// <summary>How long after a guard's death the next one takes its place.</summary>
    public long GuardMs(long guardFaction, long occupier) => (guardFaction == occupier ? OccupierGuardSeconds : OpponentGuardSeconds) * 1000L;

    /// <summary>
    /// The loyalty points of each winner: a front line pays 150 percent, a rear guard system 1 percent; more winners than the complex has room for share what a
    /// full complex pays, and a defender of a system nobody has contested gets nothing.
    /// </summary>
    public long LoyaltyEach(bool attackersWon, long attackerPoints, string? state, int winners)
    {
        if (winners <= 0 || !attackersWon && attackerPoints == 0)
            return 0;
        long percent = state switch { "FL" => 150, "BL" => 1, _ => 100 };
        return LoyaltyPoints * percent * Math.Min(Capacity, winners) / (100 * winners);
    }
}

public static class FwComplexVariants
{
    public static readonly IReadOnlyDictionary<long, FwComplexVariant> ByDungeon = Load();

    /// <summary>
    /// The complex a slot of a system gets: one of the occupier's of its size, preferably one that comes in the system's warzone state. A complex that requires
    /// a state is in no other.
    /// </summary>
    public static FwComplexVariant Choose(ComplexSize size, long occupier, string? state, long seed)
    {
        var known = ByDungeon.Values.Where(variant => variant.Size == size && variant.FactionId == occupier
            && (variant.RequiredStates.Count == 0 || variant.RequiredStates.Contains(state))).OrderBy(variant => variant.DungeonId).ToArray();
        var fitting = known.Where(variant => variant.States.Contains(state)).ToArray();
        var from = fitting.Length > 0 ? fitting : known;
        return from[(int)(seed % from.Length)];
    }

    private static Dictionary<long, FwComplexVariant> Load()
    {
        using var stream = typeof(FwComplexVariants).Assembly.GetManifestResourceStream("fw-complexes.json")
            ?? throw new InvalidOperationException("fw-complexes.json is not embedded in Eve.FactionWarfare");
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter<ComplexSize>(JsonNamingPolicy.CamelCase) } };
        return (JsonSerializer.Deserialize<FwComplexVariant[]>(stream, options) ?? []).ToDictionary(variant => variant.DungeonId);
    }
}
