using Eve.Services;
using Eve.Services.Space;
using Eve.Services.Space.Entosis;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private Eve.Host.Persistence.Sovereignty.SovereigntyClaimNotifications sovClaimNotifications = default!;
    private Eve.Services.Space.Entosis.EntosisCaptureService? entosisCaptureService;

    /// <summary>


    /// </summary>
    private Task<bool> EntosisHubDestroyedAsync(Eve.Services.Space.Entosis.EntosisDestroyedHub hub, CancellationToken cancellationToken) =>
        sovWriteOperations.DestroyLostHubAsync(hub.SolarSystemId, hub.HubId, hub.DefenderAllianceId,
            Py.FileTimeFromUnixMs(now()), cancellationToken);


    private async Task<int> EntosisConstellationOfAsync(int solarSystemId, CancellationToken cancellationToken)
    {
        var systems = await mapSolarSystems.Value.WaitAsync(cancellationToken);
        var home = systems.FirstOrDefault(row => row.Key == solarSystemId);
        return home is not null && home.Doc.TryGetProperty("constellationID", out var value) && value.TryGetInt32(out var id) ? id : 0;
    }

    /// <summary>

    /// member when the static data has no constellation for it.
    /// </summary>
    private async Task<IReadOnlyList<int>> EntosisConstellationSystemsAsync(int solarSystemId, CancellationToken cancellationToken)
    {
        var systems = await mapSolarSystems.Value.WaitAsync(cancellationToken);
        static long ConstellationOf(Eve.Sde.SdeRow row) =>
            row.Doc.TryGetProperty("constellationID", out var value) && value.TryGetInt64(out var id) ? id : 0;
        var home = systems.FirstOrDefault(row => row.Key == solarSystemId);
        if (home is null || ConstellationOf(home) == 0)
        {
            return [solarSystemId];
        }
        var constellation = ConstellationOf(home);
        return systems.Where(row => row.Key > 0 && ConstellationOf(row) == constellation).Select(row => (int)row.Key).ToList();
    }

    /// <summary>


    /// </summary>
    private async Task<EntosisHandover> EntosisHandoverAsync(EntosisCapturedHub captured, CancellationToken cancellationToken)
    {
        var fileTime = DateTime.UtcNow.ToFileTimeUtc();
        // the claim is committed for the capturing alliance's executor corporation (EVE.js commitInitialSovereigntyHubCapture: executorCorporationID); a
        // capturing corporation stands in when the alliance has none
        var executor = (await corporations.AllianceAsync(captured.AllianceId, cancellationToken))?.ActiveExecutorId ?? captured.CorporationId;
        var claimed = await sovWriteOperations.ClaimCapturedHubAsync(
            captured.SolarSystemId, captured.HubId, executor, captured.AllianceId, fileTime, cancellationToken);
        if (!claimed)
        {
            return EntosisHandover.Superseded;
        }
        if (spaceSovHubs is not null)
        {
            await spaceSovHubs.ReplaceAsync(captured.HubId, captured.SolarSystemId, cancellationToken);
        }

        var snapshot = await sovereigntyReadModel.ReadSnapshotAsync(cancellationToken);
        var claimTime = snapshot.HubsBySolarSystemId.TryGetValue(captured.SolarSystemId, out var claimed0) ? claimed0.ClaimTimeFileTime : null;
        if (claimTime is not { } claimedAt)
        {
            throw new InvalidOperationException($"The claim of hub {captured.HubId} has no claim time in the records; its notices are tried again.");
        }
        // A replay keeps the original claim time. Only the transition refreshes the live caches.
        if (claimedAt == fileTime)
            PublishSovereigntyClaim(characterSessions, snapshot, captured.SolarSystemId);
        await sovClaimNotifications.WriteAsync(captured.HubId, claimedAt, executor, captured.AllianceId, cancellationToken);
        return EntosisHandover.Claimed;
    }

    private async Task PublishClaimLossesAsync(WarSovereigntyEvents.ClaimLost[] losses, CancellationToken token)
    {
        var snapshot = await sovereigntyReadModel.ReadSnapshotAsync(token);
        foreach (var loss in losses)
        {
            if (snapshot.ClaimsBySolarSystemId.TryGetValue(loss.SolarSystemId, out var current) &&
                current.AllianceId == loss.AllianceId)
                continue;
            PublishSovereigntyClaim(characterSessions, snapshot, loss.SolarSystemId, loss.AllianceId);
        }
    }

    internal static void PublishSovereigntyClaim(CharacterSessions sessions, Eve.Services.Core.SovFwReadSnapshot snapshot, long systemId,
        long? previousAllianceId = null)
    {
        var claim = Eve.Services.Core.SovMgrService.ClaimInfo(snapshot, systemId);
        var structures = Eve.Services.Core.SovMgrService.StructureList(snapshot, systemId);
        var alliances = new HashSet<long>();
        if (previousAllianceId is > 0)
            alliances.Add(previousAllianceId.Value);
        if (snapshot.ClaimsBySolarSystemId.TryGetValue(systemId, out var owner) && owner.AllianceId is > 0)
            alliances.Add(owner.AllianceId.Value);
        if (snapshot.StructuresBySolarSystemId.TryGetValue(systemId, out var rows))
            foreach (var row in rows)
                if (row.AllianceId is > 0)
                    alliances.Add(row.AllianceId.Value);

        var system = Py.Number(systemId);
        var changed = new ClientNotification.Prepared("OnSovereigntyChanged", "solarsystemid2", system, claim);
        var status = new ClientNotification.Prepared("ProcessSovStatusChanged", "clientID", system, claim);
        var updated = new ClientNotification.Prepared("OnSolarSystemSovStructuresUpdated", "solarsystemid2", system, structures);
        foreach (var session in sessions.All())
        {
            if (session.IsClosed || !session.CharacterId.HasValue)
                continue;
            var affected = (session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid")) == systemId ||
                session.GetInt("allianceid") is { } alliance && alliances.Contains(alliance);
            if (affected) session.SendNotification(changed);
            // sovSvc caches claims even for systems the character has left.
            session.SendNotification(status);
            if (affected) session.SendNotification(updated);
        }
    }

    /// <summary>



    /// </summary>
    private async Task<EntosisHubReading?> EntosisHubReadingAsync(int solarSystemId, CancellationToken cancellationToken)
    {
        var snapshot = await sovereigntyReadModel.ReadSnapshotAsync(cancellationToken);
        if (SpaceSovHubs.HubOf(snapshot, solarSystemId) is not { } hub)
        {
            return null;
        }
        var multiplier = 1.0;
        var primeHour = 0;
        if (hub.AllianceId is { } allianceId and > 0)
        {
            primeHour = (await corporations.AlliancePrimeTimeAsync(allianceId, cancellationToken)).CurrentHour;
            var indices = await sovereigntyReadModel.ReadAllDevelopmentIndicesAsync(cancellationToken);
            if (indices.FirstOrDefault(index => index.SolarSystemId == solarSystemId) is { } record)
            {
                multiplier = StructureAnchorAuthority.ActivityDefenseMultiplier(record);
            }
        }
        return new EntosisHubReading(hub.HubId, solarSystemId, hub.AllianceId, multiplier, primeHour);
    }
}
