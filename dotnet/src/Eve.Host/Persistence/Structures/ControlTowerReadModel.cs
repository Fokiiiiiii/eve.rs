using Eve.Services;
using Eve.Services.Core;
using Eve.Ships;

namespace Eve.Host.Persistence;

/// <summary>Reads the POS rows the current character's corporation can see from the deployed-object store.</summary>
internal sealed class ControlTowerReadModel(PgDeployedStore deployed)
{
    public async ValueTask<IReadOnlyList<ControlTowerRow>> ReadAsync(ClientSession session, CancellationToken cancellationToken)
    {
        var corporationId = session.GetInt("corpid") ?? session.GetInt("corporationid") ?? session.GetInt("corporationID") ?? 0;
        if (corporationId <= 0)
            return [];

        var towers = await deployed.CorporationControlTowersAsync(corporationId, cancellationToken);
        return [.. towers
            .Select(tower => new ControlTowerRow(tower.TypeId, tower.DeployableId, tower.SolarSystemId))];
    }
}
