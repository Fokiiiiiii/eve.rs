using Eve.Inventory;
using Eve.Planets;
using Eve.Services.Planets;
using Eve.Marshal;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private PlanetMgrService planetMgr = default!;
    private PlanetOrbitalRegistryService planetRegistry = default!;

    /// <summary>
    /// The planetary interaction (planetMgr): the colony store (schema <c>planets</c>, or <c>EVE_PLANETS_SCHEMA</c>) and the static data

    /// </summary>
    private async Task Planets()
    {
        var schema = Env("EVE_PLANETS_SCHEMA", PlanetStore.DefaultSchema);
        await PlanetStore.MigrateAsync(source, schema);
        var catalog = await PlanetCatalogLoader.LoadAsync(source);
        planetMgr = new PlanetMgrService(source, new PlanetStore(source, schema), catalog, new DeterministicResourceField(), items, economyWallets,
            skills, now, NotifyPlanetChanged, NotifyLaunchesChanged, Env("EVE_INVENTORY_SCHEMA", PgItemStore.DefaultSchema), sim, spaceItemStore, dogma,
            (characterId, corporationId, token) => corporations.HasRoleAsync(characterId, corporationId,
                Eve.Corporations.CorporationRoles.Director, token),
            notifyColonyPresence: (owner, planet) => NotifyPlanetChanged(owner, planet, presenceChanged: true));
        planetMgr.RegisterJobs(foundations.Scheduler);
        planetMgr.EnableCustomsCombat((connection, transaction, office, token) =>
            ships.RemoveContainerAsync(connection, transaction, office, withContents: true, token));
        await planetMgr.PlaceOfficesAsync();
        // a pilot that enters a system brings its offices back into the simulation's scene (as the cans and the structures are)
        if (spaceSessions is not null)
            spaceSessions.SystemEntered += system => _ = planetMgr.PlaceOfficesAsync(system);
        planetRegistry = new PlanetOrbitalRegistryService(planetMgr, now,
            async (id, token) => skyhooks?.GetOrbitalSettings(id) ?? await structureDeployment.SkyhookOrbitalSettingsAsync(id, token),
            (call, id, settings, token) => skyhooks is { } service && service.Get(id) is not null
                ? service.UpdateOrbitalSettingsAsync(call, id, settings, token)
                : structureDeployment.UpdateSkyhookOrbitalSettingsAsync(call, id, settings, token),
            async (session, groupId, token) =>
            {
                if (session.CharacterId is not { } characterId || session.GetInt("corpid") is not { } corporationId || corporationId <= 0)
                    return false;
                return await accessGroups.VisibleGroupAsync(
                    new Eve.AccessGroups.Affiliation(characterId, corporationId, session.GetInt("allianceid") ?? 0), groupId, token) is not null;
            });
    }

    /// <summary>The inventory broker, opened with the planetary customs offices (their import and export runs in the planets' transaction).</summary>
    private Eve.Services.Inventory.InvBrokerService WithCustoms(Eve.Services.Inventory.InvBrokerService broker)
    {
        broker.Customs = planetMgr;
        return broker;
    }

    private Task NotifyPlanetChanged(long owner, PyValue? planet) => NotifyPlanetChanged(owner, planet, presenceChanged: false);

    private Task NotifyPlanetChanged(long owner, PyValue? planet, bool presenceChanged)
    {
        if (characterSessions.Of(owner) is { } session)
            session.SendNotification("OnMajorPlanetStateUpdate", "charid", planet ?? PyNone.Instance, PyValue.Of(presenceChanged));
        return Task.CompletedTask;
    }

    /// <summary>OnPILaunchesChange: a launch was made or ended; the client reloads its launches (no arguments on the wire).</summary>
    private Task NotifyLaunchesChanged(long owner)
    {
        if (characterSessions.Of(owner) is { } session)
            session.SendNotification("OnPILaunchesChange", "clientID");
        return Task.CompletedTask;
    }
}
