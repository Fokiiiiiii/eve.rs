using Eve.Services.Space.Waves;
using Npgsql;

namespace Eve.Services.Space.Sites;

/// <summary>The rooms of the cosmic sites as dungeons of the wave runtime: started with their site, owned by no pilot, ended with it.</summary>
public sealed class SiteRooms(DungeonWaveDirector dungeons) : ISiteRooms
{
    internal DungeonWaveDirector Director => dungeons;

    public async Task StartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, int dungeonId, int solarSystemId, double[] origin, long siteId, TimeSpan lifetime,
        CancellationToken cancellationToken)
    {
        var start = await dungeons.StartForSystemAsync(solarSystemId, origin, dungeonId, $"site:{siteId}", lifetime, connection, transaction, cancellationToken, siteId);
        if (!start.Started)
        {
            throw new InvalidOperationException($"the rooms of site {siteId} (dungeon {dungeonId}) did not start: {start.Refusal}");
        }
    }

    public IReadOnlyDictionary<string, double[]> AnchorsOf(int dungeonId, double[] origin) => dungeons.RoomAnchorsOf(dungeonId, origin);
}
