using Eve.Corporations;
using Eve.Host.PublicGateway;
using Eve.Services.Ships;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private PersistenceSovHubGateway? skyhookAccounting;

    private async Task<SovHubGateway> CreateSovHubGatewayAsync()
    {
        var definitions = await PersistenceSovHubGateway.LoadDefinitionsAsync(sde);
        var network = stargateGraph ?? await Eve.Universe.StargateGraph.LoadAsync(sde);
        var persistence = new PersistenceSovHubGateway(source, mailStore, mailStoreOwner, mailCache, sovereigntyWriteGate, items, definitions, network, now,
            async (character, token) =>
            {
                var affiliation = await AffiliationOfAsync(character, token);
                return (affiliation.Corporation ?? 0, affiliation.Alliance ?? 0);
            },
            HasHubFuelAccessAsync, HubTransferShipAsync,
            (character, changes) =>
            {
                if (characterSessions.Of(character) is not { } session)
                    return;
                foreach (var change in changes)
                    ShipNotifications.SendItemChange(session, change, item => StructureFuelBayNotifications.RowOf(item, dogma));
            }, PublishSovHubChange, systemId => mercenaryDens?.WorkforceBySkyhook(systemId), foundations.Events)
        {
            AnnounceWorkforce = PublishSovWorkforceChange,
            ReadDens = () => mercenaryDens?.WorkforceDens ?? [],
            MayManageAsync = async (connection, transaction, character, corporation, token) =>
                await corporations.GetForUpdateAsync(connection, transaction, corporation, token) is { IsNpc: false, Deleted: false } owner &&
                await corporations.HasLockedRoleAsync(connection, transaction, owner, character, CorporationRoles.Director, token),
        };
        skyhookAccounting = persistence;
        if (definitions.Count != 0)
        {
            await persistence.InitializeFuelAccountingAsync();
            sovWriteOperations.HubGateway = persistence;
            sovereigntyReadModel.HubGateway = persistence;
        }
        if (cosmicSites is not null && stargateGraph is { } gates)
        {
            var detectorTypes = Eve.Services.Space.Sites.SovUpgradeSites.Detectors.Keys.ToHashSet();
            // every system with a pilot asks for the detectors of all systems when its sites are looked at, which reads the whole table: once a minute is enough
            (long At, IReadOnlyList<Eve.Services.Space.Sites.SovDetector> Found) detectors = (long.MinValue, []);
            cosmicSites.Sovereignty = new(persistence.OnlineUpgrades,
                () =>
                {
                    var known = detectors;
                    if (known.At == long.MinValue || now() - known.At >= 60_000)
                        detectors = known = (now(), [.. persistence.OnlineUpgradesOf(detectorTypes).Select(row => new Eve.Services.Space.Sites.SovDetector(row.SolarSystemId, row.TypeId))]);
                    return known.Found;
                },
                from => [.. gates.JumpsFrom(from)
                    .Where(row => row.Value <= Eve.Services.Space.Sites.SovUpgradeSites.DetectorMaxJumps && cosmicSites.BandOf(row.Key) == "nullsec").Select(row => row.Key).Order()],
                system => solarSystems.Get(system) is { } place ? pirateRegions?.PirateOfRegion(place.RegionId) : null);
        }
        if (skyhooks is not null)
        {
            if (mailCache.Read("sovereignty", "/skyhooks").Data is not System.Text.Json.Nodes.JsonObject)
            {
                if (!mailCache.Write("sovereignty", "/skyhooks", new System.Text.Json.Nodes.JsonObject()).Success)
                    throw new InvalidOperationException("Could not initialize the sovereignty Skyhook projection.");
                await mailCache.FlushTableAndWaitAsync("sovereignty");
            }
            await skyhooks.StartAsync();
        }
        await sovWriteOperations.ReplayPendingSkyhookAcquisitionsAsync(CancellationToken.None);
        return new SovHubGateway(definitions, persistence.ExecuteAsync,
            (account, character) => characterSessions.Of(character) is { } session && session.UserId == account &&
                Eve.Services.GameMasterRoles.Has(session, Eve.Services.GameMasterRoles.Programmer),
            persistence.ReadWorkforce,
            (account, character) => characterSessions.Of(character) is { } session && !session.IsClosed && session.UserId == account);
    }

    private async ValueTask<bool> HasHubFuelAccessAsync(long character, long corporation, long? group, CancellationToken token)
    {
        if (corporation > 0 && characterSessions.Of(character) is { } session && session.GetInt("corpid") == corporation &&
            ((session.GetInt("corprole") ?? 0) & (CorporationRoles.Director | CorporationRoles.StationManager)) != 0)
            return true;
        return group is { } id && await sovereigntyReadModel.HasFuelGroupAccessAsync(character, id, token);
    }

    private async Task<long> HubTransferShipAsync(long character, long system, long hub, CancellationToken token)
    {
        // V24.02 hubController._IsInTransferRange uses maxCargoContainerTransferDistance.
        const double maxDistance = 2_500;
        if (spaceSessions is not { } space || characterSessions.Of(character) is not { } session ||
            session.GetInt("solarsystemid") != system || space.ShipIdOf(session) is not { } ship ||
            await space.SurfaceDistanceToItemAsync(session, hub, token) is not { } distance ||
            !double.IsFinite(distance) || distance > maxDistance ||
            space.ShipIdOf(session) != ship || session.GetInt("solarsystemid") != system)
            return 0;
        return ship;
    }

    private void PublishSovWorkforceChange(long character, SovHubView hub, SovWorkforce before, SovWorkforce after,
        bool configured, bool stateChanged)
    {
        var recipients = characterSessions.All().Where(session => !session.IsClosed &&
                (session.CharacterId == character || hub.AllianceId > 0 && session.GetInt("allianceid") == hub.AllianceId))
            .Select(session => session.CharacterId).OfType<long>().Distinct();
        var configuration = configured ? SovHubGateway.WorkforceNotice(hub, before, after, false) : null;
        var state = stateChanged ? SovHubGateway.WorkforceNotice(hub, before, after, true) : null;
        foreach (var id in recipients)
        {
            if (configuration is not null)
                notices.Publish(SovHubGateway.WorkforceConfiguredNotice, configuration, character: id);
            if (state is not null)
                notices.Publish(SovHubGateway.WorkforceStateChangedNotice, state, character: id);
        }
    }

    private void PublishSovHubChange(long character, SovHubAction action, SovHubView state)
    {
        var recipients = new HashSet<long>();
        foreach (var session in characterSessions.InSolarSystem(state.SystemId))
            if (session.CharacterId is { } id &&
                (state.CorporationId > 0 && session.GetInt("corpid") == state.CorporationId ||
                 state.AllianceId > 0 && session.GetInt("allianceid") == state.AllianceId))
                recipients.Add(id);
        if (action is SovHubAction.Configure or SovHubAction.Uninstall)
            recipients.Add(character);
        var payload = SovHubGateway.Upgrades(state);
        var resources = SovHubGateway.ResourcesNotice(state);
        foreach (var id in recipients)
        {
            if (action is SovHubAction.Configure or SovHubAction.Uninstall)
                notices.Publish(SovHubGateway.ConfiguredNotice, payload, character: id);
            notices.Publish(SovHubGateway.SimulatedNotice, payload, character: id);
            notices.Publish(SovHubGateway.ResourcesSimulatedNotice, resources, character: id);
        }
    }
}
