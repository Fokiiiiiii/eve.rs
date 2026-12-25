using System.Text.Json;
using Eve.Content;
using Eve.Events;
using Eve.Services;
using Eve.Services.Space;
using Eve.Services.Space.Waves;
using Npgsql;

namespace Eve.Host.MercenaryDens;

/// <summary>
/// The sites of the tactical operations of the mercenary dens. A site is a dungeon of the catalogue with two rooms: a gate leads to the four waves of ships. It is made
/// when the owner of the den first warps to a started operation, one astronomical unit from the ship, and lasts as long as the operation; clearing it completes the
/// operation at its den.
/// </summary>
public sealed class MercenaryOperations(
    NpgsqlDataSource source, ContentRuntime content, DungeonWaveDirector dungeons, MercenaryDenService dens, SpaceSessions space, Func<long> now, Action<string> log)
{
    public const double DistanceMeters = 149_597_870_700;
    public const double LaneMeters = 10_000_000;
    private const string Prefix = "mercenary-operation:";

    /// <summary>Watches the end of the sites. Call it before the foundations start.</summary>
    public void Attach(EventBus events) => events.Subscribe("mercenary-operations", ["content.dungeon.completed"], async (context, token) =>
    {
        if (context.Event.Json().TryGetProperty("data", out var dungeon) && dungeon.TryGetProperty("startedBy", out var starter) && starter.ValueKind == JsonValueKind.String
            && starter.GetString() is { } key && key.StartsWith(Prefix, StringComparison.Ordinal) && Guid.TryParse(key[Prefix.Length..], out var activity))
            await dens.CompleteActivityAsync(activity, token);
    });

    /// <summary>Where the site of a started operation of the pilot is, or null when the pilot has none by that id in the system.</summary>
    public async Task<WarpCoordinates?> SiteAsync(ClientSession session, Guid activityId, int solarSystemId, CancellationToken cancellationToken = default)
    {
        if (dens.ActivityOf(activityId) is not { } found || found.Den.CharacterId != session.CharacterId || found.Den.SolarSystemId != solarSystemId
            || !found.Activity.Started || found.Activity.ExpiresMs <= now())
            return null;
        if (session.GetInt("shipid") is not { } ship || await space.PositionOfAsync(session, ship, cancellationToken) is not { } pilot)
            return null;
        var key = Prefix + activityId.ToString("D");
        var taken = (await dungeons.ActivePocketsAsync(cancellationToken)).Where(pocket => pocket.SolarSystemId == solarSystemId).Select(pocket => pocket.Origin).ToList();
        double[] origin = [pilot.X + DistanceMeters, pilot.Y, pilot.Z];
        while (taken.Any(other => Math.Sqrt(other.Zip(origin, (a, b) => (a - b) * (a - b)).Sum()) < LaneMeters / 2))
            origin[2] += LaneMeters;

        DungeonStart site;
        await using (var connection = await source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            site = await dungeons.StartForSystemAsync(solarSystemId, origin, found.Activity.DungeonId, key, TimeSpan.FromMilliseconds(found.Activity.ExpiresMs - now()),
                connection, transaction, cancellationToken, startedBy: key);
            await transaction.CommitAsync(cancellationToken);
        }
        // a site that is already there keeps its place
        if (site.InstanceId is not { } instance || await content.GetAsync(instance, cancellationToken) is not { State: "active" } running
            || running.Data<DungeonInstanceData>() is not { Origin: [var x, var y, var z] })
        {
            log($"the operation {activityId} (dungeon {found.Activity.DungeonId}) has no site: {site.Refusal}");
            return null;
        }
        return new WarpCoordinates(solarSystemId, x, y, z);
    }
}
