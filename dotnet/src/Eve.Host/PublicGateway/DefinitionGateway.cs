using System.Security.Cryptography;

namespace Eve.Host.PublicGateway;

internal sealed class DefinitionGateway
{
    private const string AchievementPrefix = "eve_public.achievement.definition.api.cdn.";
    private const string TitlePrefix = "eve_public.cosmetic.character.title.definition.api.";

    public static DefinitionGateway Unavailable { get; } = new("", "");

    private readonly GatewayCdnAsset? _achievementAsset;
    private readonly GatewayCdnAsset? _titleAsset;
    public AchievementCatalog? Achievements { get; }
    public IReadOnlySet<Guid> TitleIds { get; } = new HashSet<Guid>();

    public DefinitionGateway(string achievementFile, string titleFile)
    {
        if (achievementFile.Length > 0)
        {
            var content = File.ReadAllBytes(achievementFile);
            Achievements = AchievementCatalog.Read(content);
            _achievementAsset = new GatewayCdnAsset("/elysian-eve/achievements/latest.achv", content);
        }
        if (titleFile.Length > 0)
        {
            var content = File.ReadAllBytes(titleFile);
            TitleIds = AchievementCatalog.ReadTitleIds(content);
            _titleAsset = new GatewayCdnAsset("/elysian-eve/character-titles/latest.chti", content);
        }
    }

    public void Register(Dictionary<string, GatewayHandler> handlers)
    {
        handlers[AchievementPrefix + "GetLatestRequest"] = Checkpoint(AchievementPrefix, _achievementAsset);
        handlers[TitlePrefix + "GetLatestRequest"] = Checkpoint(TitlePrefix, _titleAsset);
    }

    public GatewayCdnAsset? AssetAt(string? path) =>
        path is null ? null : path == _achievementAsset?.Path ? _achievementAsset : path == _titleAsset?.Path ? _titleAsset : null;

    private static GatewayHandler Checkpoint(string prefix, GatewayCdnAsset? asset)
    {
        var response = prefix + "GetLatestResponse";
        return asset is null
            ? (_, _) => Task.FromResult(new GatewayAnswer(503, "definition asset unavailable", response, []))
            : asset.Checkpoint(response, prereleaseTag: "catalog-" + Convert.ToHexString(SHA256.HashData(asset.Content.Span)));
    }
}
