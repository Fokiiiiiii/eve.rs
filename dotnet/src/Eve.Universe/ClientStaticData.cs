using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

namespace Eve.Universe;

/// <summary>
/// The client's static data that the server reads. The reduced JSONL copies hold only the fields the server uses.
/// The NPC Crimewatch map records its own source build. Both formats can be refreshed by tools/dev/extract-client-sde.py.
/// <c>EVE_CLIENT_SDE_DIR</c>, when it is set and holds the file, is read instead: an override, or a refresh from a newer export.
/// </summary>
public static class ClientStaticData
{
    private const string SpaceComponentsPath = "native/spacecomponentsbytype.jsonl.gz";

    /// <summary>The environment variable that names the client export directory (optional: without it the embedded copies are read).</summary>
    public const string DirectoryVariable = "EVE_CLIENT_SDE_DIR";

    /// <summary>The solar system content (the flags and the stargate lists) of the directory, or of the embedded copy.</summary>
    public static Stream OpenSolarSystemContent(string? directory) =>
        Open(typeof(ClientStaticData).Assembly, directory, "native/solarsystemcontent.jsonl.gz", "client-solarsystemcontent.jsonl.gz");

    /// <summary>The space components by type (the alignment tolls and the deploy blockers) of the directory, or of the embedded copy.</summary>
    public static Stream OpenSpaceComponents(string? directory) =>
        Open(typeof(ClientStaticData).Assembly, directory, SpaceComponentsPath, "client-spacecomponentsbytype.jsonl.gz");

    /// <summary>The capacitor multipliers of the Ansiblex's five destination zones, when the client export includes the component.</summary>
    public static async Task<double[]?> JumpBridgeZoneMultipliersAsync(string? directory)
    {
        await using var file = OpenSpaceComponents(directory);
        await foreach (var row in ClientGateRules.RowsAsync(file, CancellationToken.None))
        {
            if (!row.TryGetProperty("_key", out var key) || key.ValueKind != JsonValueKind.Number ||
                !key.TryGetInt32(out var typeId) || typeId != 35_841 ||
                !row.TryGetProperty("structureJumpBridge", out var component) || component.ValueKind != JsonValueKind.Object)
                continue;

            var multipliers = new double[5];
            for (var i = 0; i < multipliers.Length; i++)
            {
                if (!component.TryGetProperty($"zone{i + 1}Modifier", out var value) || value.ValueKind != JsonValueKind.Number ||
                    !value.TryGetDouble(out multipliers[i]) || !double.IsFinite(multipliers[i]) || multipliers[i] < 0)
                    throw new JsonException("Invalid Ansiblex zone multiplier in spacecomponentsbytype.");
            }
            return multipliers;
        }
        return null;
    }

    /// <summary>Reads types requiring a criminal (true) or suspect (false) flag for offensive effects.</summary>
    public static async Task<IReadOnlyDictionary<int, bool>> EnforcedNpcFlagsAsync(string? directory, CancellationToken token = default)
    {
        if (ExportPath(directory, SpaceComponentsPath) is not { } path)
        {
            using var embedded = Open(typeof(ClientStaticData).Assembly, null, SpaceComponentsPath, "client-npc-crimewatch.json");
            using var document = await JsonDocument.ParseAsync(embedded, cancellationToken: token);
            return document.RootElement.GetProperty("flags").Deserialize<Dictionary<int, bool>>()
                ?? throw new JsonException("Missing NPC Crimewatch flags");
        }

        var flags = new Dictionary<int, bool>();
        await using var file = File.OpenRead(path);
        await foreach (var row in ClientGateRules.RowsAsync(file, token))
        {
            if (!row.TryGetProperty("_key", out var key) || key.ValueKind != JsonValueKind.Number
                || !row.TryGetProperty("enforceCriminalFlag", out var component)
                || component.ValueKind != JsonValueKind.Object)
                continue;
            if (component.TryGetProperty("enforceCriminalFlag", out var criminal) && criminal.ValueKind == JsonValueKind.True)
                flags[key.GetInt32()] = true;
            else if (component.TryGetProperty("enforceSuspectFlag", out var suspect) && suspect.ValueKind == JsonValueKind.True)
                flags[key.GetInt32()] = false;
        }
        return flags;
    }

    /// <summary>The wormhole class of each system of the directory, or of the embedded copy.</summary>
    public static Stream OpenSystems(string? directory) =>
        Open(typeof(ClientStaticData).Assembly, directory, "native/systems.jsonl.gz", "client-systems.jsonl.gz");

    /// <summary>
    /// The file <paramref name="relativePath"/> of <paramref name="directory"/> when that directory is set and holds it; otherwise the
    /// </summary>
    public static Stream Open(Assembly owner, string? directory, string relativePath, string resource)
    {
        if (ExportPath(directory, relativePath) is { } path)
        {
            return File.OpenRead(path);
        }
        return owner.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"{resource} is not embedded in {owner.GetName().Name}");
    }

    /// <summary>The JSON file <paramref name="name"/> of the directory, or the embedded gzip copy <c>client-{name}.gz</c> of <paramref name="owner"/>.</summary>
    public static Stream OpenJson(Assembly owner, string? directory, string name)
    {
        var stream = Open(owner, directory, name, $"client-{name}.gz");
        return stream is FileStream ? stream : new GZipStream(stream, CompressionMode.Decompress);
    }

    /// <summary>The export's file when <paramref name="directory"/> is set and holds it; null when the embedded copy is read.</summary>
    public static string? ExportPath(string? directory, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }
        var path = Path.Combine(directory, relativePath);
        return File.Exists(path) ? path : null;
    }
}
