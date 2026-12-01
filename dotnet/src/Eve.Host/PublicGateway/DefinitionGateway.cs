using System.Buffers.Binary;

namespace Eve.Host.PublicGateway;

internal static class DefinitionGateway
{
    private const string AchievementsPath = "/elysian-eve/achievements/empty-v1.achv";
    private const string TitlesPath = "/elysian-eve/character-titles/empty-v1.chti";
    private const string VersionTag = "eve-rs-empty";

    private static readonly GatewayCdnAsset Achievements = new(AchievementsPath, EmptyTable("ACHV"u8, 5));
    private static readonly GatewayCdnAsset Titles = new(TitlesPath, EmptyTable("TITL"u8, 1));

    public static void Register(Dictionary<string, GatewayHandler> handlers)
    {
        const string achievements = "eve_public.achievement.definition.api.cdn.";
        const string titles = "eve_public.cosmetic.character.title.definition.api.";
        handlers[achievements + "GetLatestRequest"] = Achievements.Checkpoint(achievements + "GetLatestResponse", prereleaseTag: VersionTag);
        handlers[titles + "GetLatestRequest"] = Titles.Checkpoint(titles + "GetLatestResponse", prereleaseTag: VersionTag);
    }

    public static GatewayCdnAsset? AssetAt(string? path) => path switch
    {
        AchievementsPath => Achievements,
        TitlesPath => Titles,
        _ => null,
    };

    private static byte[] EmptyTable(ReadOnlySpan<byte> identifier, int fieldCount)
    {
        const int vtable = 8; // The root offset and the four-byte file identifier precede the vtable.
        var vtableSize = 4 + fieldCount * sizeof(ushort);
        var table = (vtable + vtableSize + 3) & ~3;
        var bytes = new byte[table + sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, table);
        identifier.CopyTo(bytes.AsSpan(sizeof(int)));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(vtable), (ushort)vtableSize);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(vtable + sizeof(ushort)), sizeof(int));
        // Zero field offsets omit every optional category and vector.
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(table), table - vtable);
        return bytes;
    }
}
