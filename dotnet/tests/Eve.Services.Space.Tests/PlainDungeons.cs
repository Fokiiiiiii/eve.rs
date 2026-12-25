using System.Text;
using System.Text.Json.Nodes;
using Eve.Dungeons;

namespace Eve.Services.Space.Tests;

/// <summary>
/// The catalogue without the rooms and waves of the agent missions: dungeon 2158 has four waves (7, 8, 9 and 10 ships) and 2173 one of 8 there, which the tests of
/// the wave runtime count.
/// </summary>
internal static class PlainDungeons
{
    public static DungeonCatalog Load() => Without("dungeons-missions.json");

    /// <summary>The catalogue without one of its files: the dungeons that file replaces are as the earlier files give them.</summary>
    public static DungeonCatalog Without(string left) => DungeonCatalog.Load(name =>
    {
        var stream = typeof(DungeonCatalog).Assembly.GetManifestResourceStream(name)!;
        if (name != "manifest.json")
            return stream;
        using (stream)
        {
            var manifest = JsonNode.Parse(stream)!;
            var files = manifest["dungeonFiles"]!.AsArray();
            files.Remove(files.Single(file => file!.GetValue<string>() == left));
            return new MemoryStream(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
        }
    });
}
