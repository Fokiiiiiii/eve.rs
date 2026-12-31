using System.Text.Json;

namespace Eve.Corporations;

public readonly record struct CorporationColor(byte Red, byte Green, byte Blue);

public sealed record CorporationColors(CorporationColor Main, CorporationColor? Secondary, CorporationColor? Tertiary);

public sealed record CorporationPalette(CorporationColors Colors, long ModifierId, long ModifiedMs);

public sealed partial class CorporationStore
{
    public async Task<CorporationPalette?> GetPaletteAsync(long corporationId, CancellationToken token)
    {
        var corporation = await GetAsync(corporationId, token);
        return corporation is { Deleted: false } && corporation.Settings.TryGetProperty("colorPalette", out var palette)
            ? palette.Deserialize<CorporationPalette>()
            : null;
    }

    public Task<bool> SetPaletteAsync(long actor, long corporationId, CorporationColors colors, CancellationToken token) =>
        WriteAsync(async (connection, transaction) =>
        {
            var corporation = await GetForUpdateAsync(connection, transaction, corporationId, token);
            if (corporation is null ||
                !await HasRoleAsync(connection, transaction, corporation, actor, CorporationRoles.BrandManager, token))
                return false;

            var palette = new CorporationPalette(colors, actor, _now());
            await using var command = Command(connection, transaction,
                $"UPDATE {_schema}.corporations SET settings=settings || $2::jsonb WHERE id=$1",
                corporationId, JsonSerializer.Serialize(new { colorPalette = palette }));
            return await command.ExecuteNonQueryAsync(token) == 1;
        }, token);
}
