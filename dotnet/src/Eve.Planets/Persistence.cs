using System.Text.Json;
using Eve.Data;
using Npgsql;

namespace Eve.Planets;

/// <summary>A colony as stored: the domain objects as JSON, with the time and the route id counter the document keeps.</summary>
public sealed record ColonyDocument(long PlanetId, long OwnerId, int PlanetTypeId, double Radius, int Level, long CurrentSimTime, long NextRouteId,
    List<Pin> Pins, List<Link> Links, List<Route> Routes)
{
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = false };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static ColonyDocument FromJson(string json) =>
        JsonSerializer.Deserialize<ColonyDocument>(json, Options) ?? throw new InvalidDataException("colony document is empty");

    /// <summary>The colony the document describes, with its route ids continuing from the stored counter.</summary>
    public Colony ToColony(PlanetCatalog catalog, IResourceField field)
    {
        var colony = new Colony(catalog, field, PlanetId, PlanetTypeId, Radius, OwnerId) { Level = Level, CurrentSimTime = CurrentSimTime, RouteCounter = NextRouteId };
        foreach (var pin in Pins)
        {
            if (pin.Kind == PinKind.Ecu && pin.ProgramType is not null && pin.QtyPerCycle <= 0)
                Colony.ClearProgram(pin);
            colony.Pins[pin.Id] = pin;
        }
        foreach (var link in Links) colony.Links[(link.End1, link.End2)] = link;
        foreach (var route in Routes) colony.Routes[route.Id] = route;
        return colony;
    }

    /// <summary>The document of a colony (its route counter is kept).</summary>
    public static ColonyDocument From(Colony colony) => new(colony.PlanetId, colony.OwnerId, colony.PlanetTypeId, colony.Radius,
        colony.Level, colony.CurrentSimTime, colony.RouteCounter,
        [.. colony.Pins.Values.OrderBy(p => p.Id)], [.. colony.Links.Values.OrderBy(l => l.End1).ThenBy(l => l.End2)], [.. colony.Routes.Values.OrderBy(r => r.Id)]);
}

/// <summary>One orbital's durable anchor, online, or unanchor transition.</summary>
public sealed record OrbitalStateRecord(long ItemId, int SolarSystemId, int State, long? StartedAtMs, long? EndsAtMs);

public sealed record MapPin(long ColonyOwnerId, long Id, int TypeId, long OwnerId, double Latitude, double Longitude);
public sealed record ColonySummary(long PlanetId, int PlanetTypeId, int PinCount);

/// <summary>The PostgreSQL side of PI: the colony documents and the launches. Writes run in the caller's transaction.</summary>
public sealed class PlanetStore(NpgsqlDataSource source, string schema = PlanetStore.DefaultSchema)
{
    public const string DefaultSchema = "planets";
      public string Schema => schema;

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, Migrations.Embedded(typeof(PlanetStore).Assembly, "Migrations"), cancellationToken);

    /// <summary>Checks live customs offices against the authoritative inventory owner.</summary>
    public async Task<bool> HasOwnedCustomsOfficeAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string inventorySchema, long[] ownerCorporationIds, CancellationToken cancellationToken = default)
    {
        if (ownerCorporationIds.Length == 0) return false;
        if (!System.Text.RegularExpressions.Regex.IsMatch(inventorySchema, "^[a-z_][a-z0-9_]{0,62}$"))
            throw new ArgumentException("Not a usable inventory schema name.", nameof(inventorySchema));
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS(SELECT 1 FROM {inventorySchema}.items i
                JOIN {schema}.customs_offices o ON o.office_id = i.id
                WHERE i.owner_id = ANY($1) AND i.type_id = $2)
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ownerCorporationIds });
        command.Parameters.Add(new NpgsqlParameter { Value = Customs.OfficeTypeId });
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Reads an orbital's transition under the same lock as its inventory item.</summary>
    public async Task<OrbitalStateRecord?> LockOrbitalStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long itemId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT solar_system_id, state, state_started_at_ms, state_ends_at_ms FROM {schema}.orbital_states WHERE item_id = $1 FOR UPDATE",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = itemId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new OrbitalStateRecord(itemId, reader.GetInt32(0), reader.GetInt16(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3));
    }

    /// <summary>Writes an orbital's state in the caller's inventory transaction.</summary>
    public async Task SaveOrbitalStateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrbitalStateRecord state, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {schema}.orbital_states (item_id, solar_system_id, state, state_started_at_ms, state_ends_at_ms)
            VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (item_id) DO UPDATE SET solar_system_id = EXCLUDED.solar_system_id,
                state = EXCLUDED.state, state_started_at_ms = EXCLUDED.state_started_at_ms, state_ends_at_ms = EXCLUDED.state_ends_at_ms
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = state.ItemId });
        command.Parameters.Add(new NpgsqlParameter { Value = state.SolarSystemId });
        command.Parameters.Add(new NpgsqlParameter { Value = (short)state.State });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)state.StartedAtMs ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)state.EndsAtMs ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Reads the persisted orbital state outside an operation transaction.</summary>
    public async Task<OrbitalStateRecord?> OrbitalStateAsync(long itemId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT solar_system_id, state, state_started_at_ms, state_ends_at_ms FROM {schema}.orbital_states WHERE item_id = $1",
            connection);
        command.Parameters.Add(new NpgsqlParameter { Value = itemId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new OrbitalStateRecord(itemId, reader.GetInt32(0), reader.GetInt16(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetInt64(3));
    }

    public async Task<IReadOnlySet<long>> CustomsOfficeOwnersAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, string inventorySchema, long[] ownerIds, CancellationToken cancellationToken = default)
    {
        var result = new HashSet<long>();
        if (ownerIds.Length == 0) return result;
        if (!System.Text.RegularExpressions.Regex.IsMatch(inventorySchema, "^[a-z_][a-z0-9_]{0,62}$"))
            throw new ArgumentException("Not a usable inventory schema name.", nameof(inventorySchema));
        await using var command = new NpgsqlCommand($"""
            SELECT DISTINCT i.owner_id FROM {inventorySchema}.items i
                JOIN {schema}.customs_offices o ON o.office_id = i.id
                WHERE i.owner_id = ANY($1) AND i.type_id = $2
            """, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ownerIds });
        command.Parameters.Add(new NpgsqlParameter { Value = Customs.OfficeTypeId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(reader.GetInt64(0));
        return result;
    }

    public async Task<IReadOnlyList<DepletionEvent>> ReadDepletionAsync(long planetId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return await ReadDepletionAsync(connection, null, planetId, cancellationToken);
    }

    public async Task<IReadOnlyList<DepletionEvent>> LockDepletionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long planetId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('eve.pi.resources:' || $1::text, 0))", connection, transaction)
        {
            Parameters = { new() { Value = planetId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
        return await ReadDepletionAsync(connection, transaction, planetId, cancellationToken);
    }

    private async Task<IReadOnlyList<DepletionEvent>> ReadDepletionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long planetId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT events::text FROM {schema}.resource_depletion WHERE planet_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = planetId } },
        };
        return await command.ExecuteScalarAsync(cancellationToken) is string json
            ? JsonSerializer.Deserialize<DepletionEvent[]>(json) ?? throw new InvalidDataException("depletion events are missing")
            : [];
    }

    public async Task SaveDepletionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long planetId,
        IReadOnlyList<DepletionEvent> events, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {schema}.resource_depletion (planet_id, events) VALUES ($1, $2::jsonb)
            ON CONFLICT (planet_id) DO UPDATE SET events = EXCLUDED.events
            """, connection, transaction)
        {
            Parameters = { new() { Value = planetId }, new() { Value = JsonSerializer.Serialize(events) } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ColonyDocument?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long ownerId, long planetId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"SELECT doc::text FROM {schema}.colonies WHERE owner_id = $1 AND planet_id = $2 FOR UPDATE", connection, transaction)
        {
            Parameters = { new() { Value = ownerId }, new() { Value = planetId } },
        };
        var text = await command.ExecuteScalarAsync(cancellationToken) as string;
        return text is null ? null : ColonyDocument.FromJson(text);
    }

    /// <summary>Writes the colony (null: the colony is gone).</summary>
    public async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long ownerId, long planetId, ColonyDocument? doc, long nowMs, CancellationToken cancellationToken = default)
    {
        if (doc is null)
        {
            await using var delete = new NpgsqlCommand($"DELETE FROM {schema}.colonies WHERE owner_id = $1 AND planet_id = $2", connection, transaction)
            {
                Parameters = { new() { Value = ownerId }, new() { Value = planetId } },
            };
            await delete.ExecuteNonQueryAsync(cancellationToken);
            return;
        }
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {schema}.colonies (owner_id, planet_id, doc, updated_ms) VALUES ($1, $2, $3::jsonb, $4)
            ON CONFLICT (owner_id, planet_id) DO UPDATE SET doc = EXCLUDED.doc, updated_ms = EXCLUDED.updated_ms
            """, connection, transaction)
        {
            Parameters = { new() { Value = ownerId }, new() { Value = planetId }, new() { Value = doc.ToJson() }, new() { Value = nowMs } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ColonyDocument>> ColoniesOfAsync(long ownerId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT doc::text FROM {schema}.colonies WHERE owner_id = $1 ORDER BY planet_id", connection)
        {
            Parameters = { new() { Value = ownerId } },
        };
        var found = new List<ColonyDocument>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) found.Add(ColonyDocument.FromJson(reader.GetString(0)));
        return found;
    }

    public async Task<IReadOnlyList<ColonySummary>> ColonySummariesAsync(long ownerId, CancellationToken cancellationToken = default)
    {
        await using var command = source.CreateCommand($"""
            SELECT planet_id, (doc->>'PlanetTypeId')::integer, jsonb_array_length(doc->'Pins')
            FROM {schema}.colonies WHERE owner_id = $1 ORDER BY planet_id
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = ownerId });
        var found = new List<ColonySummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            found.Add(new(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2)));
        return found;
    }

    /// <summary>Reads only the stored pin fields used to draw the planet map.</summary>
    public async Task<IReadOnlyList<MapPin>> MapPinsOnAsync(long planetId, PinKind kind, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT c.owner_id, p."Id", p."TypeId", p."OwnerId", p."Latitude", p."Longitude"
            FROM {schema}.colonies c
            CROSS JOIN LATERAL jsonb_to_recordset(c.doc->'Pins') AS p(
                "Kind" integer, "Id" bigint, "TypeId" integer, "OwnerId" bigint,
                "Latitude" double precision, "Longitude" double precision)
            WHERE c.planet_id = $1 AND p."Kind" = $2
            ORDER BY c.owner_id, p."Id"
            """, connection)
        {
            Parameters = { new() { Value = planetId }, new() { Value = (int)kind } },
        };
        var found = new List<MapPin>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            found.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetDouble(4), reader.GetDouble(5)));
        return found;
    }

    /// <summary>Counts the owner's other colonies in the caller's transaction snapshot.</summary>
    public async Task<int> OtherColoniesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long ownerId, long planetId, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT count(*) FROM {schema}.colonies WHERE owner_id = $1 AND planet_id <> $2", connection, transaction)
        {
            Parameters = { new() { Value = ownerId }, new() { Value = planetId } },
        };
        return checked((int)(long)(await command.ExecuteScalarAsync(cancellationToken))!);
    }

    public async Task<ColonyDocument?> ReadAsync(long ownerId, long planetId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT doc::text FROM {schema}.colonies WHERE owner_id = $1 AND planet_id = $2", connection)
        {
            Parameters = { new() { Value = ownerId }, new() { Value = planetId } },
        };
        var text = await command.ExecuteScalarAsync(cancellationToken) as string;
        return text is null ? null : ColonyDocument.FromJson(text);
    }

    /// <summary>Reads the surveyed pin and the ECU programs whose heads can overlap its quote.</summary>
    public async Task<IReadOnlyList<Pin>?> ReadProgramPinsAsync(long ownerId, long planetId, long pinId, int resourceTypeId,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT COALESCE((
                SELECT jsonb_agg(pin ORDER BY ordinal)
                FROM jsonb_array_elements(doc->'Pins') WITH ORDINALITY AS pins(pin, ordinal)
                WHERE pin->>'Id' = $3 OR (pin->>'Kind' = $4 AND pin->>'ProgramType' = $5)
            ), '[]'::jsonb)::text
            FROM {schema}.colonies WHERE owner_id = $1 AND planet_id = $2
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = ownerId });
        command.Parameters.Add(new NpgsqlParameter { Value = planetId });
        command.Parameters.Add(new NpgsqlParameter { Value = pinId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        command.Parameters.Add(new NpgsqlParameter { Value = ((int)PinKind.Ecu).ToString(System.Globalization.CultureInfo.InvariantCulture) });
        command.Parameters.Add(new NpgsqlParameter { Value = resourceTypeId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        var text = await command.ExecuteScalarAsync(cancellationToken) as string;
        return text is null ? null : JsonSerializer.Deserialize<List<Pin>>(text);
    }

    /// <summary>A launch (planetMgr.GetMyLaunchesDetails): recorded in the caller's transaction.</summary>
    public async Task<long> InsertLaunchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, LaunchRecord launch, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {schema}.launches (owner_id, planet_id, solar_system_id, item_id, status, launch_time, expires_ticks, x, y, z, contents)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11::jsonb) RETURNING launch_id
            """, connection, transaction)
        {
            Parameters =
            {
                new() { Value = launch.OwnerId }, new() { Value = launch.PlanetId }, new() { Value = launch.SolarSystemId }, new() { Value = launch.ItemId },
                new() { Value = launch.Status }, new() { Value = launch.LaunchTime }, new() { Value = launch.ExpiresTicks },
                new() { Value = launch.X }, new() { Value = launch.Y }, new() { Value = launch.Z }, new() { Value = launch.ContentsJson },
            },
        };
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<LaunchRecord>> LaunchesOfAsync(long ownerId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT launch_id, owner_id, planet_id, solar_system_id, item_id, status, launch_time, expires_ticks, x, y, z, contents::text
            FROM {schema}.launches WHERE owner_id = $1 AND NOT deleted ORDER BY launch_id
            """, connection)
        {
            Parameters = { new() { Value = ownerId } },
        };
        var found = new List<LaunchRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            found.Add(new LaunchRecord(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5),
                reader.GetInt64(6), reader.GetInt64(7), reader.GetDouble(8), reader.GetDouble(9), reader.GetDouble(10), reader.GetString(11)));
        return found;
    }

    /// <summary>Reads one live launch only when the caller owns it; the expiry predicate makes stale journal rows non-warpable.</summary>
    public async Task<LaunchRecord?> LaunchOfAsync(long ownerId, long launchId, long nowTicks, CancellationToken cancellationToken = default)
    {
        if (ownerId <= 0 || launchId <= 0)
            return null;

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT launch_id, owner_id, planet_id, solar_system_id, item_id, status, launch_time, expires_ticks, x, y, z, contents::text
            FROM {schema}.launches
            WHERE owner_id = $1 AND launch_id = $2 AND NOT deleted AND expires_ticks > $3
            """, connection)
        {
            Parameters = { new() { Value = ownerId }, new() { Value = launchId }, new() { Value = nowTicks } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new LaunchRecord(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetBoolean(5),
                reader.GetInt64(6), reader.GetInt64(7), reader.GetDouble(8), reader.GetDouble(9), reader.GetDouble(10), reader.GetString(11))
            : null;
    }

    public async Task PruneLaunchHistoryAsync(long ownerId, long nowTicks, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"UPDATE {schema}.launches SET deleted = true WHERE owner_id = $1 AND NOT deleted AND expires_ticks <= $2", connection)
        {
            Parameters = { new() { Value = ownerId }, new() { Value = nowTicks - PlanetRules.LaunchHistoryGrace } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> DeleteLaunchAsync(long ownerId, long launchId, CancellationToken cancellationToken = default)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"UPDATE {schema}.launches SET deleted = true WHERE launch_id = $1 AND owner_id = $2 AND NOT deleted", connection)
        {
            Parameters = { new() { Value = launchId }, new() { Value = ownerId } },
        };
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}

/// <summary>A launch record: the commodities put in orbit by a command center, their item and their place.</summary>
public sealed record LaunchRecord(long LaunchId, long OwnerId, long PlanetId, long SolarSystemId, long ItemId, bool Status, long LaunchTime,
    long ExpiresTicks, double X, double Y, double Z, string ContentsJson);

/// <summary>A finite, current-system destination projected from an owned, unexpired launch row.</summary>
public sealed record PlanetLaunchWarpTarget(int SolarSystemId, double X, double Y, double Z)
{
    public static PlanetLaunchWarpTarget? Resolve(
        LaunchRecord? launch,
        long ownerId,
        long launchId,
        long currentSystemId,
        long nowTicks)
    {
        if (launch is null
            || ownerId <= 0
            || launchId <= 0
            || currentSystemId <= 0
            || launch.OwnerId != ownerId
            || launch.LaunchId != launchId
            || launch.SolarSystemId != currentSystemId
            || launch.ExpiresTicks <= nowTicks
            || launch.SolarSystemId > int.MaxValue
            || !double.IsFinite(launch.X)
            || !double.IsFinite(launch.Y)
            || !double.IsFinite(launch.Z))
        {
            return null;
        }

        return new PlanetLaunchWarpTarget((int)launch.SolarSystemId, launch.X, launch.Y, launch.Z);
    }
}
