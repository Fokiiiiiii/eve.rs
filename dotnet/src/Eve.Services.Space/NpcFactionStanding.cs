using System.Collections.Concurrent;
using Eve.Relations;

namespace Eve.Services.Space;

/// <summary>Applies the measured faction loss for an NPC kill, with a ten-minute window per pilot, faction and system.</summary>
public sealed class NpcFactionStanding(RelationStore relations, Func<long> nowMs)
{

    public const double LossPerKillRaw = -0.00006875;
    private const string Reason = "Combat aggression";

    private static readonly long DebounceMs = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
    // The standing change persists. The kill window starts over when the process restarts.
    private readonly ConcurrentDictionary<(long Character, int Faction, int System), Window> _windows = new();

    private sealed class Window
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long? LastAppliedMs { get; set; }
    }

    /// <summary>Applies the loss for one kill and returns the committed change, or null if no loss was applied.</summary>
    public async Task<RelationChange?> ApplyAsync(long characterId, int factionId, int systemId, CancellationToken cancellationToken = default, long npcCorporationId = 0, int npcTypeId = 0)
    {
        if (characterId <= 0 || factionId <= 0)
            return null;
        var now = nowMs();
        var window = _windows.GetOrAdd((characterId, factionId, systemId), static _ => new Window());
        await window.Gate.WaitAsync(cancellationToken);
        try
        {
            if (window.LastAppliedMs is { } last && now - last < DebounceMs)
                return null;

            var reason = npcCorporationId > 0 && npcTypeId > 0
                ? System.Text.Json.JsonSerializer.Serialize(new { eventTypeID = 77, modification = LossPerKillRaw, msg = "Combat ship kill", int_1 = npcCorporationId, int_2 = systemId, int_3 = npcTypeId })
                : Reason;
            var change = await relations.TransformAsync(RelationKinds.Standing.Name, factionId, characterId,
                standing => Math.Max(-10d, standing + (10d + standing) * LossPerKillRaw), reason,
                cancellationToken: cancellationToken);
            if (change?.NewValue is not null)
                window.LastAppliedMs = now;
            return change;
        }
        finally
        {
            window.Gate.Release();
        }
    }
}
