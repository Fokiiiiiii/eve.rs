using System.Collections.Concurrent;
using System.Text.Json;
using Eve.Scheduler;
using Npgsql;

namespace Eve.Services.Space.Gates;

/// <summary>
/// A restricted system permits departure through the arrival gate until the lock expires.
/// The scheduled expiry holds the original gate and deadline across host restarts.
/// </summary>
public sealed class EmanationLocks
{

    public const long DurationMs = 6L * 60 * 60 * 1000;

    /// <summary>The systems that have the lock (Zarzakh, 30100000).</summary>
    public static readonly IReadOnlySet<int> RestrictedSystems = new HashSet<int> { 30_100_000 };

    public sealed record Lock(int SolarSystemId, long GateId, long ExpiresMs);

    private readonly ConcurrentDictionary<long, Lock> _locks = new();

    private const string ExpiryKind = "space.emanation.expire";
    private sealed record Expiry(long CharacterId, Lock GateLock);
    private static string Key(long characterId) => $"emanation:{characterId}";

    public void Register(DurableScheduler scheduler, Action<long, Lock> expired) =>
        scheduler.Register(ExpiryKind, (job, _) =>
        {
            var due = job.Payload<Expiry>() ?? throw new InvalidDataException("Missing emanation lock.");
            job.AfterCommit(_ =>
            {
                if (_locks.TryRemove(new KeyValuePair<long, Lock>(due.CharacterId, due.GateLock)))
                    expired(due.CharacterId, due.GateLock);
                return Task.CompletedTask;
            });
            return Task.CompletedTask;
        });

    internal static async Task RecordJumpAsync(DurableScheduler scheduler, NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, int fromSystem, int toSystem, long gateId, long now, CancellationToken token)
    {
        if (gateId > 0 && RestrictedSystems.Contains(toSystem))
        {
            var gateLock = new Lock(toSystem, gateId, now + DurationMs);
            await scheduler.ScheduleAsync(connection, transaction, new JobSpec(ExpiryKind, gateLock.ExpiresMs)
            {
                Key = Key(characterId),
                Payload = new Expiry(characterId, gateLock),
            }, token);
        }
        else if (RestrictedSystems.Contains(fromSystem))
            await scheduler.CancelAsync(connection, transaction, ExpiryKind, Key(characterId), token);
    }

    public async Task RestoreAsync(DurableScheduler scheduler, long characterId, int system, CancellationToken token, Action<string>? log = null)
    {
        if (!RestrictedSystems.Contains(system)) return;
        var job = await scheduler.FindAsync(ExpiryKind, Key(characterId), token);
        try
        {
            if (job is not null &&
                JsonSerializer.Deserialize<Expiry>(job.PayloadJson, JsonSerializerOptions.Web) is { GateLock: { GateId: > 0 } gateLock } due &&
                due.CharacterId == characterId && gateLock.SolarSystemId == system && gateLock.ExpiresMs > scheduler.Now)
            {
                _locks[characterId] = gateLock;
                return;
            }
        }
        catch (JsonException error)
        {
            log?.Invoke($"Emanation expiry job {job?.Id} could not be read: {error.Message}");
        }
        _locks.TryRemove(characterId, out _);
    }

    /// <summary>Records an entry into a restricted system through <paramref name="gateId"/> (the arrival gate). Other systems have no lock.</summary>
    public Lock? Entered(long characterId, int solarSystemId, long gateId, long nowMs)
    {
        if (!RestrictedSystems.Contains(solarSystemId))
            return null;
        return _locks[characterId] = new Lock(solarSystemId, gateId, nowMs + DurationMs);
    }

    /// <summary>The character's lock in this system while it runs, or null.</summary>
    public Lock? Active(long characterId, int solarSystemId, long nowMs) =>
        _locks.TryGetValue(characterId, out var locked) && locked.SolarSystemId == solarSystemId && locked.ExpiresMs > nowMs ? locked : null;

    /// <summary>Clears the lock when the character leaves the restricted system (the client's text: "The lock is removed after exiting Zarzakh.").</summary>
    public Lock? Left(long characterId, int solarSystemId) =>
        RestrictedSystems.Contains(solarSystemId) && _locks.TryRemove(characterId, out var locked) ? locked : null;

    /// <summary>Whether the character may leave the system through this gate: no lock runs there, or the lock names this gate.</summary>
    public bool MayLeave(long characterId, int solarSystemId, long gateId, long nowMs) =>
        Active(characterId, solarSystemId, nowMs) is not { } locked || locked.GateId == gateId;
}
