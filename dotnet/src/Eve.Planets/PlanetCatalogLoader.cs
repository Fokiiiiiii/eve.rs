using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace Eve.Planets;

/// <summary>A planet body of the static data: its system, type, radius, number and place.</summary>
public sealed record PlanetBody(long PlanetId, int TypeId, long SolarSystemId, double Radius, int CelestialIndex, double X, double Y, double Z)
{
    public (double X, double Y, double Z) LaunchPosition(Random random)
    {
        var height = 2 * random.NextDouble() - 1;
        var (sin, cos) = Math.SinCos(Math.Tau * random.NextDouble());
        var distance = 2 * Radius;
        var horizontal = distance * Math.Sqrt(1 - height * height);
        return (X + horizontal * cos, Y + distance * height, Z + horizontal * sin);
    }
}

/// <summary>
/// Reads the planetary static data from the SDE tables of the server database (<c>sde</c>): the pins, links and commodity types,
/// their dogma attributes (missing ones take the attribute default, as the client's <c>GetTypeAttribute</c> does), the
/// schematics, and the planet bodies.
/// </summary>
public static class PlanetCatalogLoader
{
    /// <summary>The pin groups, the link group, and the planetary resource and commodity categories (42, 43).</summary>
    private static readonly string[] Groups = ["1027", "1063", "1028", "1029", "1030", "1036"];
    private static readonly string[] Categories = ["42", "43"];

    public static async Task<PlanetCatalog> LoadAsync(NpgsqlDataSource source, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);

        var types = new Dictionary<int, (int Group, double Volume, long Price, double? Capacity)>();
        await using (var command = new NpgsqlCommand("""
            SELECT t.key, t.doc->>'groupID', t.doc->>'volume', t.doc->>'basePrice', t.doc->>'capacity'
            FROM sde.types t JOIN sde.groups g ON g.key = t.doc->>'groupID'
            WHERE g.key = ANY($1) OR g.doc->>'categoryID' = ANY($2)
            """, connection)
        { Parameters = { new() { Value = Groups }, new() { Value = Categories } } })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var id = int.Parse(reader.GetString(0), CultureInfo.InvariantCulture);
                var group = int.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
                var volume = reader.IsDBNull(2) ? 0 : double.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
                var price = reader.IsDBNull(3) ? 0 : (long)double.Parse(reader.GetString(3), CultureInfo.InvariantCulture);
                var capacity = reader.IsDBNull(4) ? (double?)null : double.Parse(reader.GetString(4), CultureInfo.InvariantCulture);
                types[id] = (group, volume, price, capacity);
            }

        var keys = types.Keys.Select(k => k.ToString(CultureInfo.InvariantCulture)).ToArray();
        var attributes = new Dictionary<int, Dictionary<int, double>>();
        await using (var command = new NpgsqlCommand("SELECT key, doc::text FROM sde.\"typeDogma\" WHERE key = ANY($1)", connection) { Parameters = { new() { Value = keys } } })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var values = new Dictionary<int, double>();
                foreach (var attr in JsonDocument.Parse(reader.GetString(1)).RootElement.GetProperty("dogmaAttributes").EnumerateArray())
                    values[attr.GetProperty("attributeID").GetInt32()] = attr.GetProperty("value").GetDouble();
                attributes[int.Parse(reader.GetString(0), CultureInfo.InvariantCulture)] = values;
            }

        var defaults = new Dictionary<int, double>();
        var wanted = PlanetAttributes.All.Select(a => a.ToString(CultureInfo.InvariantCulture)).ToArray();
        await using (var command = new NpgsqlCommand("SELECT key, doc::text FROM sde.\"dogmaAttributes\" WHERE key = ANY($1)", connection) { Parameters = { new() { Value = wanted } } })
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
                defaults[int.Parse(reader.GetString(0), CultureInfo.InvariantCulture)] = Number(JsonDocument.Parse(reader.GetString(1)).RootElement, "defaultValue") ?? 0;

        var typeInfos = new Dictionary<int, TypeInfo>();
        foreach (var (id, t) in types)
        {
            var values = attributes.GetValueOrDefault(id) ?? new Dictionary<int, double>();
            foreach (var attr in PlanetAttributes.All)
                if (!values.ContainsKey(attr) && defaults.TryGetValue(attr, out var fallback)) values[attr] = fallback;
            typeInfos[id] = new TypeInfo(id, t.Group, t.Volume, t.Price, t.Capacity, values);
        }

        var schematics = new Dictionary<int, Schematic>();
        await using (var command = new NpgsqlCommand("SELECT doc::text FROM sde.\"planetSchematics\"", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            while (await reader.ReadAsync(cancellationToken))
            {
                var doc = JsonDocument.Parse(reader.GetString(0)).RootElement;
                var inputs = new Dictionary<int, int>();
                var outputs = new Dictionary<int, int>();
                foreach (var t in doc.GetProperty("types").EnumerateArray())
                {
                    var target = t.GetProperty("isInput").GetBoolean() ? inputs : outputs;
                    target[t.GetProperty("_key").GetInt32()] = t.GetProperty("quantity").GetInt32();
                }
                var pins = doc.GetProperty("pins").EnumerateArray().Select(p => p.GetInt32()).ToHashSet();
                var id = doc.GetProperty("_key").GetInt32();
                schematics[id] = new Schematic(id, doc.GetProperty("cycleTime").GetDouble(), inputs, outputs, pins);
            }
        return new PlanetCatalog(typeInfos, schematics);
    }

    /// <summary>A planet body of the static data (mapPlanets); the system is the star's when the planet does not carry it.</summary>
    public static async Task<PlanetBody?> PlanetAsync(NpgsqlDataSource source, long planetId, CancellationToken cancellationToken = default) =>
        (await PlanetsAsync(source, [planetId], cancellationToken)).SingleOrDefault();

    public static async Task<IReadOnlyList<PlanetBody>> PlanetsAsync(NpgsqlDataSource source, long[] planetIds, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand("""
            SELECT p.key::bigint, (p.doc->>'typeID')::integer, (s.doc->>'solarSystemID')::bigint,
                   (p.doc->>'radius')::float8, (p.doc->>'celestialIndex')::integer,
                   (p.doc#>>'{position,x}')::float8, (p.doc#>>'{position,y}')::float8, (p.doc#>>'{position,z}')::float8,
                   p.doc->>'orbitID'
            FROM sde."mapPlanets" p LEFT JOIN sde."mapStars" s ON s.key = (p.doc->>'orbitID')
            WHERE p.key = ANY($1)
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = planetIds.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray() });
        var bodies = new List<PlanetBody>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(2)) throw new InvalidDataException($"planet orbit {reader.GetString(8)} is not a star of the static data");
            bodies.Add(new(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetDouble(3), reader.GetInt32(4),
                reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7)));
        }
        return bodies;
    }

    /// <summary>The security status of a solar system (sde.mapSolarSystems, securityStatus).</summary>
    public static async Task<double> SecurityAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long solarSystemId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand("SELECT doc::text FROM sde.\"mapSolarSystems\" WHERE key = $1", connection, transaction)
        {
            Parameters = { new() { Value = solarSystemId.ToString(CultureInfo.InvariantCulture) } },
        };
        var text = await command.ExecuteScalarAsync(cancellationToken) as string
            ?? throw new InvalidDataException($"solar system {solarSystemId} is not in the static data");
        return JsonDocument.Parse(text).RootElement.GetProperty("securityStatus").GetDouble();
    }

    private static double? Number(JsonElement doc, string name)
    {
        if (!doc.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == JsonValueKind.String ? double.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetDouble();
    }
}

/// <summary>The dogma attributes the planetary rules read (for their defaults and values).</summary>
public static class PlanetAttributes
{
    public static readonly int[] All =
    [
        PlanetAttr.Capacity, PlanetAttr.PowerOutput, PlanetAttr.PowerLoad, PlanetAttr.CpuOutput, PlanetAttr.CpuLoad, PlanetAttr.PinCycleTime,
        PlanetAttr.PinExtractionQuantity, PlanetAttr.PlanetRestriction, PlanetAttr.LogisticalCapacity, PlanetAttr.PowerLoadPerKm, PlanetAttr.CpuLoadPerKm,
        PlanetAttr.CpuLoadLevelModifier, PlanetAttr.PowerLoadLevelModifier, PlanetAttr.EcuMaxVolume, PlanetAttr.EcuDecayFactor, PlanetAttr.EcuOverlapFactor,
        PlanetAttr.ExtractorDepletionRange, PlanetAttr.ExtractorDepletionRate,
        PlanetAttr.ImportTax, PlanetAttr.ExportTax, PlanetAttr.ImportTaxMultiplier,
        PlanetAttr.EcuNoiseFactor, PlanetAttr.EcuAreaOfInfluence, PlanetAttr.ExtractorHeadCpu, PlanetAttr.ExtractorHeadPower,
    ];
}
