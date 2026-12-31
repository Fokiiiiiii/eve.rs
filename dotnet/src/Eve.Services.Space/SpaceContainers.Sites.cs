using Eve.Marshal;
using Eve.Space;
using Eve.Services.Space.Sites;

namespace Eve.Services.Space;

public sealed partial class SpaceContainers
{
    /// <summary>The site containers (their rows are in <see cref="SiteContainerStore"/>). Null: no site container is put in the scene.</summary>
    public SiteContainerStore? SiteContainers { get; set; }

    /// <summary>Restores system containers on entry, or the containers of one site before a scan warp.</summary>
    public async Task RestoreSiteContainersAsync(int system, long? siteId = null, CancellationToken cancellationToken = default)
    {
        if (SiteContainers is not { } store)
        {
            return;
        }
        try
        {
            var containers = await store.InSystemAsync(system, cancellationToken, siteId);
            await _statics.EnsureTypesAsync(containers.Select(container => container.TypeId).Distinct(), cancellationToken);
            var now = _nowUnixMs();
            foreach (var container in containers)
            {
                if (container.ExpiresAtMs <= now)
                {
                    continue;
                }
                if (!await _sim.QueueOneWayAsync(new SimDeployed(
                    container.SolarSystemId, container.ContainerId, _statics.Type(container.TypeId)?.Name ?? "Site container",
                    container.TypeId, container.GroupId, container.Position, container.Radius,
                    container.MissionOwnerId, 0, 0, 0, container.ExpiresAtMs - now), cancellationToken))
                    return;
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _log?.Invoke($"the site containers of system {system} were not put back: {error.Message}");
        }
    }

    /// <summary>A destroyed container leaves the scene.</summary>
    public void RemoveSiteContainer(long containerId) => _sim.RemoveDeployed(containerId);

    // The same groups are materialized as SiteContainer by the simulation.
    private static bool IsSiteContainerGroup(int groupId) => groupId is 306 or 314 or 1207;

    private async Task CheckSiteContainerAccessAsync(ClientSession session, SiteContainerRecord site, string rangeError, CancellationToken cancellationToken)
    {
        if (!_space.IsInPublicSystem(session, site.SolarSystemId) ||
            site.ExpiresAtMs <= _nowUnixMs() || site.State is not ("secure" or "looted") ||
            (site.MissionOwnerId != 0 && site.MissionOwnerId != session.CharacterId))
            throw MachoErrors.ThrowUserError("FakeItemNotFound");
        if (await MeasureContainerAsync(session, [(double)site.ContainerId], cancellationToken) > OpenRange)
            throw MachoErrors.ThrowUserError(rangeError, ("maxdist", new PyInt((int)OpenRange)));
        // EveJS invBrokerService maps CONTAINER_NOT_HACKED to this message.
        if (site.State != "looted")
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Hack this container successfully before accessing its contents.")));
    }
}
