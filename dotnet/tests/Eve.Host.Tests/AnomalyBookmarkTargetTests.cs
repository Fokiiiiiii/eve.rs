using Eve.Host;
using Eve.Services.Space.Sites;

namespace Eve.Host.Tests;

public sealed class AnomalyBookmarkTargetTests
{
    [Fact]
    public void Resolves_only_the_active_anomaly_in_the_callers_system()
    {
        const int system = 30_000_001;
        var anomaly = new SiteRecord(42, system, "anomaly", 2, "site", "ABC-123", [12, -34, 56], null);
        var signature = anomaly with { Kind = "signature", Slot = 3 };
        var item = CosmicSiteDirector.SiteIdOf(system, anomaly.Slot);

        var result = CharacterServicesComposition.ResolveAnomalyBookmarkTarget(system, item, [anomaly, signature]);
        Assert.NotNull(result);
        Assert.Equal(system, result.SolarSystemId);
        Assert.Equal((12d, -34d, 56d), (result.X, result.Y, result.Z));
        Assert.Null(CharacterServicesComposition.ResolveAnomalyBookmarkTarget(system + 1, item, [anomaly]));
        Assert.Null(CharacterServicesComposition.ResolveAnomalyBookmarkTarget(system, CosmicSiteDirector.SiteIdOf(system, 3), [signature]));
        Assert.Null(CharacterServicesComposition.ResolveAnomalyBookmarkTarget(system, item, []));
        Assert.Null(CharacterServicesComposition.ResolveAnomalyBookmarkTarget(system, item, [anomaly with { Position = [double.NaN, 0, 0] }]));
    }
}
