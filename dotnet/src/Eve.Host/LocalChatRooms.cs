using Eve.Scheduler;
using Eve.Sde;
using Eve.Services;

namespace Eve.Host;

internal sealed class LocalChatRooms(IReadOnlySet<long>? triglavianSystems = null)
{
    private const long ZarzakhSystemId = 30_100_000;
    private const int TriglavianFactionId = 500026;

    public static LocalChatRooms FromSde(IEnumerable<SdeRow> systems) => new(systems
        .Where(system => system.Doc.TryGetProperty("factionID", out var faction)
            && faction.ValueKind == System.Text.Json.JsonValueKind.Number && faction.TryGetInt32(out var id)
            && id == TriglavianFactionId)
        .Select(system => system.Key).ToHashSet());

    public static long CurrentSystem(ClientSession session) =>
        session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0;

    private string Prefix(long systemId) =>
        systemId is ZarzakhSystemId or (>= 31_000_000 and <= 31_999_999) ? "wormhole"
        : triglavianSystems?.Contains(systemId) == true ? "triglavian" : "local";

    public string Name(long systemId) => FormattableString.Invariant($"{Prefix(systemId)}_{systemId}");
    public bool IsDelayed(long systemId) => Prefix(systemId) != "local";

    public static bool IsDelayedRoom(string room) => room.StartsWith("wormhole_", StringComparison.Ordinal)
        || room.StartsWith("triglavian_", StringComparison.Ordinal);

    public static bool IsLocalRoom(string room) => room.StartsWith("local_", StringComparison.Ordinal)
        || IsDelayedRoom(room);
}

// Calls and expiry notifications are serialized with the owning room's membership changes.
internal sealed class RecentLocalSpeakers<TKey>(
    object gate, LocalTimers? timers, Func<long> nowMs, string timerPrefix, Action<TKey> expired) where TKey : notnull
{
    private const long VisibilityMs = 900_000;
    private readonly Dictionary<TKey, long> _expiresAt = [];

    public bool Contains(TKey key) => _expiresAt.TryGetValue(key, out var deadline) && deadline > nowMs();

    public bool MarkSpoken(TKey key)
    {
        var now = nowMs();
        if (_expiresAt.TryGetValue(key, out var old) && old > now)
        {
            _expiresAt[key] = now + VisibilityMs;
            return false;
        }
        if (Remove(key))
            expired(key);
        _expiresAt[key] = now + VisibilityMs;
        Schedule(key, VisibilityMs);
        return true;
    }

    public bool Remove(TKey key)
    {
        if (!_expiresAt.Remove(key))
            return false;
        timers?.Cancel(TimerKey(key));
        return true;
    }

    private string TimerKey(TKey key) => $"{timerPrefix}.{key}";

    private void Schedule(TKey key, long delay) => timers?.Set(TimerKey(key), TimeSpan.FromMilliseconds(delay), () =>
    {
        lock (gate)
        {
            if (!_expiresAt.TryGetValue(key, out var deadline))
                return;
            var remaining = deadline - nowMs();
            if (remaining > 0)
                Schedule(key, remaining);
            else if (Remove(key))
                expired(key);
        }
    });
}
