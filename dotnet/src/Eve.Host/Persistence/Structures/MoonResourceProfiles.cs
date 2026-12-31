using System.Buffers.Binary;
using System.Security.Cryptography;
using Eve.Dogma;
using Eve.Sde;
using Eve.Services.Space;
using Eve.Structures;
using Npgsql;

namespace Eve.Host;

/// <summary>Binds a refinery to its mining point and seeds a stable ore profile from the SDE's base moon ore types.</summary>
public sealed class MoonResourceProfiles(
    MoonExtractionStore store, StructureRulesSource rules, IReadOnlySet<int> refineries, DogmaStatic dogma,
    IReadOnlyList<long[]> oresByTier)
{
    // Ubiquitous, Common, Uncommon, Rare and Exceptional Moon Asteroids in the SDE.
    private static readonly long[] OreGroups = [1884, 1920, 1921, 1922, 1923];
    private const int MoonYieldMultiplier = 2704;

    public static async Task<MoonResourceProfiles> LoadAsync(
        SdeReader sde, MoonExtractionStore store, StructureRulesSource rules, IReadOnlySet<int> refineries, DogmaStatic dogma)
    {
        var types = await sde.ReadByFieldAsync("types", "groupID", OreGroups);
        var ores = types.Where(row => row.Doc.GetProperty("published").GetBoolean() &&
                (!row.Doc.TryGetProperty("variationParentTypeID", out var parent) || parent.ValueKind == System.Text.Json.JsonValueKind.Null ||
                    parent.GetInt64() == row.Key) &&
                // The SDE does not name a parent for the graded moon ores. A base ore's name is one word; the graded and
                // compressed ones prefix it ("Brimful Zeolites", "Compressed Zeolites").
                !SdeReader.English(row.Doc.GetProperty("name")).Contains(' '))
            .ToLookup(row => row.Doc.GetProperty("groupID").GetInt64(), row => row.Key);
        var tiers = OreGroups.Select(group => ores[group].Order().ToArray()).ToArray();
        if (tiers.Any(tier => tier.Length < 2))
            throw new InvalidOperationException("The pinned SDE is missing base moon ores.");
        return new MoonResourceProfiles(store, rules, refineries, dogma, tiers);
    }

    internal long? MoonAt(StructureRecord structure) =>
        structure.Snapshot.DestroyedMs == 0 && structure.Snapshot.State != StructureState.Unanchored
            ? MoonAt(structure.TypeId, structure.SolarSystemId, structure.X, structure.Y, structure.Z)
            : null;

    internal Task SeedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StructureRecord structure, CancellationToken token) =>
        MoonAt(structure) is { } moonId
            ? SeedAsync(connection, transaction, structure.Snapshot.StructureId, structure.TypeId, structure.SolarSystemId,
                structure.OwnerCorporationId, moonId, token)
            : Task.CompletedTask;

    internal Task SeedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, NewStructure structure, CancellationToken token) =>
        MoonAt(structure.TypeId, structure.SolarSystemId, structure.X, structure.Y, structure.Z) is { } moonId
            ? SeedAsync(connection, transaction, structure.StructureId, structure.TypeId, structure.SolarSystemId,
                structure.OwnerCorporationId, moonId, token)
            : Task.CompletedTask;

    private long? MoonAt(int typeId, int systemId, double x, double y, double z) =>
        (refineries.Contains(typeId) || typeId == 81_826) && rules.RulesOf(typeId, systemId).Band != SecurityBand.Pochven
            ? MoonMiningPointCatalog.FindNearest(systemId, x, y, z)
            : null;

    private async Task SeedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, int typeId,
        int systemId, long ownerId, long moonId, CancellationToken token)
    {
        if (await store.ProfileAsync(connection, transaction, structureId, token) is { Resources.Count: > 0 })
            return;

        var resources = Survey(systemId, moonId);
        await dogma.EnsureTypesAsync([typeId], token);
        var yield = dogma.Type(typeId)?.Attributes.GetValueOrDefault(MoonYieldMultiplier) ?? 0;
        await store.SeedProfileAsync(connection, transaction,
            new MoonResourceProfile(structureId, moonId, systemId, ownerId, yield > 0 ? yield : 1, resources), token);
    }

    internal IReadOnlyDictionary<long, double> Survey(int systemId, long moonId) =>
        Generate(moonId, rules.BandOf(systemId), oresByTier);

    // The SDE has ore types but no per-moon assay. The moon ID is the seed, so a new owner or refinery gets the same mix.
    private static IReadOnlyDictionary<long, double> Generate(long moonId, SecurityBand band, IReadOnlyList<long[]> tiers)
    {
        Span<byte> seed = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(seed, moonId);
        var hash = SHA256.HashData(seed);
        var grade = band is SecurityBand.LowSec or SecurityBand.NullSec
            ? hash[0] switch { < 140 => 0, < 204 => 1, < 235 => 2, < 250 => 3, _ => 4 }
            : 0;
        var primaryTier = tiers[grade];
        var primary = primaryTier[hash[1] % primaryTier.Length];
        var secondaryTypes = tiers[0].Where(typeId => typeId != primary).ToArray();
        var secondary = secondaryTypes[hash[2] % secondaryTypes.Length];
        var share = (55 + hash[3] % 31) / 100d;
        return new Dictionary<long, double> { [primary] = share, [secondary] = 1 - share };
    }
}
