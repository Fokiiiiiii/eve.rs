using System.Runtime.CompilerServices;
using Eve.Services;

namespace Eve.Services.Space.Scanning;

/// <summary>
/// The exact places a pilot has resolved to 100%. The client and EveJS cache cosmic signatures across scans and system visits.
/// Transient numeric targets (such as ships) are only valid for the latest completed scan.
/// </summary>
public sealed class ProbeScanWarpAuthority
{
    internal sealed record Destination(double[] Position, long? SiteId, bool OwnerOnly = false);

    private sealed record Completed(int SolarSystemId, IReadOnlyDictionary<string, Destination> Places);

    private sealed class PilotScans
    {
        public long? CharacterId;
        public Completed? Latest;
        public readonly Dictionary<int, Dictionary<string, Destination>> Signatures = [];
    }

    private const int MaxCachedSignatureSystems = 50;
    private readonly ConditionalWeakTable<ClientSession, PilotScans> _bySession = new();

    public void Record(ClientSession session, int solarSystemId, IEnumerable<ScanResultRow> results,
        IReadOnlySet<long>? liveSignatureIds = null, IReadOnlySet<long>? privateSignatureIds = null)
    {
        var scans = _bySession.GetValue(session, _ => new PilotScans());
        lock (scans)
        {
            if (scans.CharacterId != session.CharacterId)
            {
                scans.CharacterId = session.CharacterId;
                scans.Signatures.Clear();
            }
            if (!scans.Signatures.Remove(solarSystemId, out var signatures))
                signatures = new Dictionary<string, Destination>(StringComparer.OrdinalIgnoreCase);

            if (liveSignatureIds is not null)
            {
                foreach (var (code, _) in signatures.Where(entry => entry.Value.SiteId is { } id && !liveSignatureIds.Contains(id)).ToArray())
                    signatures.Remove(code);
            }
            var numeric = new Dictionary<string, Destination>(StringComparer.Ordinal);
            foreach (var result in results.Where(result => result.Perfect))
            {
                if (result.Code is { } code)
                    signatures[code] = new Destination(result.Position, result.Id, privateSignatureIds?.Contains(result.Id) == true);
                else
                    numeric[result.Key] = new Destination(result.Position, null);
            }
            if (signatures.Count > 0)
            {
                if (scans.Signatures.Count == MaxCachedSignatureSystems)
                    scans.Signatures.Remove(scans.Signatures.Keys.First());
                scans.Signatures[solarSystemId] = signatures;
            }
            scans.Latest = new Completed(solarSystemId, numeric);
        }
    }

    public IReadOnlyList<int> KnownSignatureSystems(ClientSession session)
    {
        if (!_bySession.TryGetValue(session, out var scans))
            return [];
        lock (scans)
            return scans.CharacterId == session.CharacterId ? scans.Signatures.Keys.ToArray() : [];
    }

    public bool KnowsSignature(ClientSession session, int solarSystemId, string code, long instanceId, double[] position) =>
        code.Length != 0 && ResolveDestination(session, solarSystemId, code) is { SiteId: { } resolvedId } known &&
        resolvedId == instanceId && known.Position.AsSpan().SequenceEqual(position);

    /// <summary>The exact place of a target resolved in this system, or null when the pilot has no eligible result.</summary>
    public double[]? Resolve(ClientSession session, int solarSystemId, long targetId) =>
        Resolve(session, solarSystemId, ScanResultRow.ItemKey(targetId));

    public double[]? Resolve(ClientSession session, int solarSystemId, string target) =>
        ResolveDestination(session, solarSystemId, target)?.Position;

    internal Destination? ResolveDestination(ClientSession session, int solarSystemId, string target)
    {
        if (!_bySession.TryGetValue(session, out var scans))
            return null;
        target = target.Trim();
        lock (scans)
        {
            if (scans.CharacterId != session.CharacterId)
                return null;
            return scans.Signatures.GetValueOrDefault(solarSystemId)?.GetValueOrDefault(target)
                ?? (scans.Latest is { } latest && latest.SolarSystemId == solarSystemId
                    ? latest.Places.GetValueOrDefault(target)
                    : null);
        }
    }
}
