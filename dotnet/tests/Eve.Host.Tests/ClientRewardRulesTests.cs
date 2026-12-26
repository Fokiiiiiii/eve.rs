using System.IO.Compression;
using Eve.Dungeons.Incursions;
using Eve.Services.Core;
using Eve.Services.Space;

namespace Eve.Host.Tests;

public sealed class ClientRewardRulesTests
{
    [Fact]
    public void Native_exports_override_only_authored_mission_and_matching_group_rewards()
    {
        using var export = new RewardExport();
        export.Write("missions", """
            {"_key":101,"fixedLpRewardOmega":51,"fixedLpRewardAlpha":17}
            {"_key":102,"fixedLpRewardAlpha":23,"contentTemplate":"test"}
            {"_key":103,"fixedLpRewardOmega":0,"fixedLpRewardAlpha":0}
            {"_key":104,"fixedLpRewardOmega":null}
            """);
        var templates = ClientMissionTemplates.Parse(ClientMissionMessages.Open(export.DirectoryPath), out var fixedLp);
        Assert.Equal("test", templates[102]);
        Assert.Equal(2, fixedLp.Count);
        Assert.Equal(51, fixedLp[101]);
        Assert.Equal(23, fixedLp[102]);

        Assert.Null(ClientGroupRewards.Load(export.DirectoryPath).ImmediateIsk(12, IncursionBand.HighSec, 2));
        export.Write("grouprewards", """
            {"_key":12,"tables":[{"securityCriteria":1,"rewardType":2,"delayed":false,"entries":[{"playerCount":2,"quantity":70},{"playerCount":5,"quantity":0}]},{"securityCriteria":0,"rewardType":1,"delayed":1,"entries":[{"playerCount":1,"quantity":16}]}]}
            {"_key":13,"tables":[{"securityCriteria":0,"rewardType":2,"delayed":1,"entries":[{"playerCount":1,"quantity":22}]}]}
            {"_key":14,"tables":[{"securityCriteria":0,"rewardType":2,"entries":[{"playerCount":3,"quantity":77},{"playerCount":2,"quantity":11}]}]}
            """);
        var groups = ClientGroupRewards.Load(export.DirectoryPath);
        Assert.Equal(0L, groups.ImmediateIsk(12, IncursionBand.HighSec, 1));
        Assert.Equal(70L, groups.ImmediateIsk(12, IncursionBand.HighSec, 2));
        Assert.Equal(70L, groups.ImmediateIsk(12, IncursionBand.HighSec, 4));
        Assert.Equal(0L, groups.ImmediateIsk(12, IncursionBand.HighSec, 5));
        Assert.Null(groups.ImmediateIsk(12, IncursionBand.LowSec, 2));
        Assert.Equal(16L, groups.DelayedLp(12, IncursionBand.NullSec, 2));
        Assert.Null(groups.ImmediateIsk(13, IncursionBand.HighSec, 2));
        Assert.Null(groups.ImmediateIsk(14, IncursionBand.HighSec, 3));
    }
}

internal sealed class RewardExport : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    public string DirectoryPath => _directory.FullName;

    public void Write(string name, string content)
    {
        var folder = _directory.CreateSubdirectory("native");
        using var writer = new StreamWriter(new GZipStream(File.Create(Path.Combine(folder.FullName, name + ".jsonl.gz")), CompressionLevel.Fastest));
        writer.WriteLine(content);
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
