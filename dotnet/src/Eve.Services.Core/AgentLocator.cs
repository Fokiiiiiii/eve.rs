using System.Text.Json.Nodes;
using Eve.Agents;
using Eve.Marshal;

namespace Eve.Services.Core;

/// <summary>Where a character is now: the solar system, and the station when docked (0 in space).</summary>
public sealed record LocateTarget(long SolarSystemId, long StationId);

/// <summary>The constellation and region of a solar system.</summary>
public sealed record LocatePlace(long ConstellationId, long RegionId);

public static class AgentLocatorDetails
{
    public static PyValue ToWire(int level, DateTimeOffset? lastUsed)
    {
        var delays = new List<PyValue>();
        foreach (var distance in Enum.GetValues<LocateDistance>())
        {
            // The result is delivered as soon as the fee commits.
            if (LocatorRules.Fee(level, distance) is { } fee)
                delays.Add(Py.Tuple(new PyInt((int)distance), new PyInt(0), new PyInt(fee)));
        }
        return Py.KeyVal(
            ("agentServiceType", new PyStr("locate")),
            ("frequency", new PyLong(TimeSpan.FromMinutes(LocatorRules.CooldownMinutesFor(level)).Ticks)),
            ("delays", new PyList(delays)),
            ("callbackID", PyNone.Instance),
            ("lastUsed", lastUsed is { } at ? new PyLong(at.ToFileTime()) : PyNone.Instance));
    }
}

/// <summary>Outcome of claiming a pending locate request and delivering its result.</summary>
public enum LocateDeliveryResult
{
    Delivered,
    InsufficientFunds,
    RequestUnavailable,
}

/// <summary>
/// What the locator needs from the server: the character by name, the target's place from the session that is online, the
/// geography of a system (the SDE), and the delivery of a located result: the fee and the notification, in one transaction.
/// </summary>
public interface IAgentLocatorPort
{
    LocateStore Locates { get; }

    ValueTask<long?> FindCharacterAsync(string name, CancellationToken cancellationToken);

    /// <summary>The target's place, or null when the character is not online.</summary>
    ValueTask<LocateTarget?> TargetAsync(long characterId, CancellationToken cancellationToken);

    ValueTask<LocatePlace?> PlaceAsync(long solarSystemId, CancellationToken cancellationToken);

    /// <summary>

    /// written, when the pilot cannot pay.
    /// </summary>
    ValueTask<LocateDeliveryResult> DeliverAsync(
        long characterId, long agentId, long targetCharacterId, long fee, int cooldownMinutes,
        JsonObject result, CancellationToken cancellationToken);
}
