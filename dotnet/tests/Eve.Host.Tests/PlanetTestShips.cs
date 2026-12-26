using Eve.Inventory;
using Eve.Planets;
using Npgsql;

namespace Eve.Host.Tests;

/// <summary>A pilot's ship in space at a planet: where the client builds a command center from (planetEditModeContainer.py).</summary>
internal static class PlanetTestShips
{
    private const int Velator = 606;

    public static async Task<long> CreateAtAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PgItemStore items,
        NpgsqlDataSource sde, long owner, long planetId)
    {
        var body = await PlanetCatalogLoader.PlanetAsync(sde, planetId) ?? throw new InvalidOperationException($"No planet {planetId}.");
        return await items.CreateAsync(connection, transaction,
            new NewItem(Velator, owner, body.SolarSystemId, ItemFlags.InSpace, Singleton: true));
    }
}
