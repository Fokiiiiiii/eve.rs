using System.Text.Json;
using Eve.Sde;
using Eve.Services.Core;

namespace Eve.Host.PublicGateway;

/// <summary>
/// What the planets and the stars give a sovereignty hub (<c>eve_public.sovereignty.resource</c>): power, workforce and the reagent of a planet, the power of a
/// star. The values are the static data's (<c>planetResources</c>), and the version the client keeps them under is the build of that data.
/// </summary>
internal sealed class SovResourceGateway(IReadOnlyList<SdeRow> rows, IReadOnlySet<long> stars, long build)
{
    private const string PlanetApi = "eve_public.sovereignty.resource.planet.api.";
    private const string StarApi = "eve_public.sovereignty.resource.star.api.";

    private readonly byte[] _definitions = Payload(rows.Where(row => !stars.Contains(row.Key)), Planet);
    private readonly byte[] _stars = Payload(rows.Where(row => stars.Contains(row.Key)), Star);

    public static async Task<SovResourceGateway> LoadAsync(SdeReader sde)
    {
        // an older build of the static data has no such table: the client is told that no planet gives anything
        var rows = await sde.HasTableAsync("planetResources") ? await sde.ReadAsync("planetResources") : [];
        var stars = rows.Count > 0 ? await sde.ReadAsync("mapStars", rows.Select(row => row.Key)) : [];
        return new SovResourceGateway(rows, stars.Select(row => row.Key).ToHashSet(), await sde.BuildAsync() ?? 0);
    }

    public IReadOnlyDictionary<string, GatewayHandler> Handlers() => new Dictionary<string, GatewayHandler>(StringComparer.Ordinal)
    {
        [PlanetApi + "GetAllDefinitionsRequest"] = (request, _) => Task.FromResult(Read(request, known =>
        {
            if (known == build)
                return new GatewayAnswer(304, "NOT_MODIFIED", "", []);
            var version = new ProtoWriter();
            version.Uint(1, (ulong)build);
            var end = new ProtoWriter();
            end.Message(2, version.ToArray());
            return new GatewayAnswer(200, "", PlanetApi + "GetAllDefinitionsResponse", [.. _definitions, .. end.ToArray()]);
        })),
        [PlanetApi + "GetDefinitionsVersionRequest"] = (request, _) => Task.FromResult(Read(request, asked => asked == build
            ? new GatewayAnswer(200, "", PlanetApi + "GetDefinitionsVersionResponse", _definitions)
            : new GatewayAnswer(404, "NOT_FOUND", "", []))),
        [StarApi + "GetAllConfigurationsRequest"] = (_, _) => Task.FromResult(new GatewayAnswer(200, "", StarApi + "GetAllConfigurationsResponse", _stars)),
    };

    /// <summary>Answers with the major number of the version in the request (field 1), or null when it names none or another form of version.</summary>
    private static GatewayAnswer Read(GatewayRequest request, Func<long?, GatewayAnswer> answer)
    {
        try
        {
            var version = ProtoReader.Fields(request.Payload).LastOrDefault(field => field.Number == 1 && field.WireType == 2);
            if (version.Number == 0)
                return answer(null);
            var parts = ProtoReader.Fields(version.Bytes);
            var plain = parts.All(part => part.Number == 1 || part is { WireType: 0, Scalar: 0 });
            return answer(plain ? checked((long)parts.LastOrDefault(part => part.Number == 1 && part.WireType == 0).Scalar) : null);
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            return new GatewayAnswer(400, "invalid sovereignty resource request", "", []);
        }
    }

    private static byte[] Payload(IEnumerable<SdeRow> rows, Func<SdeRow, byte[]> message)
    {
        var writer = new ProtoWriter();
        foreach (var row in rows)
            writer.Message(1, message(row));
        return writer.ToArray();
    }

    private static byte[] Star(SdeRow row)
    {
        var writer = new ProtoWriter();
        writer.Message(1, Identifier(row.Key));
        writer.Uint(2, Number(row.Doc, "power"));
        return writer.ToArray();
    }

    private static byte[] Planet(SdeRow row)
    {
        var writer = new ProtoWriter();
        writer.Message(1, Identifier(row.Key));
        writer.Uint(2, Number(row.Doc, "power"));
        writer.Uint(3, Number(row.Doc, "workforce"));
        if (row.Doc.TryGetProperty("reagent", out var reagent))
        {
            var (secured, unsecured) = (Number(reagent, "secured_capacity"), Number(reagent, "unsecured_capacity"));
            var period = new ProtoWriter();
            period.Uint(1, Number(reagent, "cycle_period"));
            var definition = new ProtoWriter();
            definition.Uint(1, Number(reagent, "amount_per_cycle"));
            definition.Message(2, period.ToArray());
            // the static data has no share of its own: the harvest fills both parts of the hold alike
            definition.Uint(3, secured + unsecured == 0 ? 0 : 100 * secured / (secured + unsecured));
            definition.Uint(4, secured);
            definition.Uint(5, unsecured);
            var type = Identifier((long)Number(reagent, "type_id"));
            var entry = new ProtoWriter();
            entry.Message(1, type);
            entry.Message(2, definition.ToArray());
            entry.Message(3, type);
            writer.Message(4, entry.ToArray());
        }
        return writer.ToArray();
    }

    private static ulong Number(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.GetUInt64() : 0;

    private static byte[] Identifier(long id)
    {
        var writer = new ProtoWriter();
        writer.Uint(1, (ulong)id);
        return writer.ToArray();
    }
}
