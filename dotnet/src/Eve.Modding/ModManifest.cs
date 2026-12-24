using System.Text.Json;
using System.Text.RegularExpressions;

namespace Eve.Modding;

/// <summary>The manifest (<c>mod.json</c>) or the assembly of a mod cannot be used; the message says why.</summary>
public sealed class ModLoadException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>What <c>mod.json</c> in the folder of a mod says.</summary>
public sealed partial record ModManifest
{
    public const string FileName = "mod.json";

    /// <summary>The identity of the mod: lower-case letters, digits and underscores. It names the mod's topics, jobs and tables, so it never changes.</summary>
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Version { get; init; }

    /// <summary>The <see cref="ModApi.Version"/> the mod was written for.</summary>
    public required int ApiVersion { get; init; }

    /// <summary>The file name of the mod's assembly, in the same folder.</summary>
    public required string Assembly { get; init; }

    /// <summary>The full name of the class that implements <see cref="IMod"/>.</summary>
    public required string Entry { get; init; }

    public string Description { get; init; } = "";

    /// <summary>The ids of the mods that must be loaded before this one.</summary>
    public IReadOnlyList<string> Dependencies { get; init; } = [];

    /// <summary>False keeps the folder in place without loading the mod.</summary>
    public bool Enabled { get; init; } = true;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
    };

    // the id is part of a schema name (mod_<id>), which PostgreSQL limits to 63 characters
    [GeneratedRegex("^[a-z][a-z0-9_]{1,39}$")]
    private static partial Regex IdPattern();

    /// <summary>Reads and checks a manifest.</summary>
    /// <exception cref="ModLoadException">The text is not a manifest this server can use.</exception>
    public static ModManifest Parse(string json)
    {
        ModManifest manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ModManifest>(json, Json) ?? throw new ModLoadException($"{FileName} is empty");
        }
        catch (JsonException error)
        {
            throw new ModLoadException($"{FileName} cannot be read: {error.Message}", error);
        }
        if (!IdPattern().IsMatch(manifest.Id))
            throw new ModLoadException($"the mod id '{manifest.Id}' must be 2 to 40 lower-case letters, digits or underscores and begin with a letter");
        if (string.IsNullOrWhiteSpace(manifest.Name) || string.IsNullOrWhiteSpace(manifest.Version) || string.IsNullOrWhiteSpace(manifest.Entry))
            throw new ModLoadException($"{FileName} of '{manifest.Id}' needs a name, a version and an entry class");
        if (manifest.Assembly.Length == 0 || manifest.Assembly != Path.GetFileName(manifest.Assembly) || manifest.Assembly.Contains('\\'))
            throw new ModLoadException($"the assembly of '{manifest.Id}' must be a file name in the mod's own folder");
        if (manifest.ApiVersion is < ModApi.OldestSupported or > ModApi.Version)
            throw new ModLoadException($"'{manifest.Id}' was written for mod API {manifest.ApiVersion}; this server offers {ModApi.OldestSupported} to {ModApi.Version}");
        return manifest;
    }
}
