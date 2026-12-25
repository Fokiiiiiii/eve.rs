using System.Text.Json;
using System.Text.Json.Serialization;

namespace Eve.Dungeons;

/// <summary>
/// What one acceleration gate takes, of the client's dungeon data: <paramref name="Ships"/> is the type list (static data <c>typeLists</c>) of the ships it takes,
/// <paramref name="Fitted"/> the type list of what a ship must not have fitted, <paramref name="Races"/> the races of the ships it takes. A gate with none
/// of them takes every ship but those of the client's default list.
/// </summary>
public sealed record DungeonGateAccess(
    [property: JsonPropertyName("objectID")] long ObjectID,
    [property: JsonPropertyName("ships")] int? Ships = null,
    [property: JsonPropertyName("fitted")] int? Fitted = null,
    [property: JsonPropertyName("races")] IReadOnlyList<long>? Races = null);

public sealed record DungeonGatesAccess(
    [property: JsonPropertyName("dungeonID")] long DungeonID,
    [property: JsonPropertyName("gates")] IReadOnlyList<DungeonGateAccess> Gates);

public sealed record GateRestrictionsFile(
    [property: JsonPropertyName("schema")] string Schema,
    [property: JsonPropertyName("dungeons")] IReadOnlyList<DungeonGatesAccess> Dungeons);

/// <summary>The gates of every dungeon of the client with the ships they take (<c>tools/dev/extract-gate-restrictions.py</c> writes the file).</summary>
public sealed class DungeonGateRestrictions
{
    public const string Schema = "eve.dungeon-catalog.gate-restrictions.v1";

    private const string File = "gate-restrictions.json";

    private readonly Dictionary<long, IReadOnlyList<DungeonGateAccess>> _gates;

    public DungeonGateRestrictions(GateRestrictionsFile file)
    {
        if (file.Schema != Schema)
        {
            throw new InvalidDataException($"unexpected gate restrictions schema '{file.Schema}'");
        }
        _gates = file.Dungeons.ToDictionary(dungeon => dungeon.DungeonID, dungeon => dungeon.Gates);
    }

    public static DungeonGateRestrictions LoadEmbedded()
    {
        using var stream = typeof(DungeonGateRestrictions).Assembly.GetManifestResourceStream(File) ?? throw new InvalidDataException($"the resource '{File}' is not embedded");
        return new DungeonGateRestrictions(JsonSerializer.Deserialize<GateRestrictionsFile>(stream) ?? throw new InvalidDataException($"'{File}' is empty"));
    }

    /// <summary>The gates of a dungeon; none for a dungeon without a gate.</summary>
    public IReadOnlyList<DungeonGateAccess> Of(long dungeonId) => _gates.GetValueOrDefault(dungeonId) ?? [];
}
