using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace Eve.Sde;

/// <summary>One record of an SDE table: its key and its document.</summary>
public sealed record SdeRow(long Key, JsonElement Doc);

/// <summary>What a choice among all types needs of each: its group, its English name and whether it is published.</summary>
public sealed record SdeTypeSummary(int TypeId, int GroupId, string Name, bool Published, int MetaGroupId = 0);

/// <summary>
/// Read access to a static data export as <c>eve-sde</c> loads it: one table per file in the selected schema,
/// <c>(ord, key, doc jsonb)</c>. The default schema is the client-pinned <c>sde</c> export.
/// </summary>
public sealed partial class SdeReader
{
    public const string DefaultSchema = "sde";
    public const string MissionSchema = "sde_mission";

    [GeneratedRegex(@"\A[a-z_][a-z0-9_]{0,62}\z")]
    private static partial Regex SchemaName();

    [GeneratedRegex(@"\A[A-Za-z0-9_]+\z")]
    private static partial Regex TableName();

    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NpgsqlDataSource, SdeBuildCache> SdeBuildCaches = new();
    private readonly SdeBuildCache _sdeBuildCache;
    private long _buildNumber = -1;

    private sealed class SdeBuildCache
    {
        private readonly object _gate = new();
        private readonly Dictionary<(string Schema, long Build, string Table), Lazy<Task<IReadOnlyList<SdeRow>>>> _tables = [];
        private readonly Dictionary<(string Schema, long Build), Lazy<Task<IReadOnlyList<SdeTypeSummary>>>> _summaries = [];

        public async Task<IReadOnlyList<SdeRow>> ReadAsync(
            string schema,
            long build,
            string table,
            Func<Task<IReadOnlyList<SdeRow>>> load,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (schema, build, table);
            Lazy<Task<IReadOnlyList<SdeRow>>> lazy;
            lock (_gate)
            {
                if (!_tables.TryGetValue(key, out lazy!) ||
                    (lazy.IsValueCreated && (lazy.Value.IsFaulted || lazy.Value.IsCanceled)))
                {
                    lazy = new Lazy<Task<IReadOnlyList<SdeRow>>>(load, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
                    _tables[key] = lazy;
                }
            }

            var task = lazy.Value;
            try
            {
                return await task.WaitAsync(cancellationToken);
            }
            catch
            {
                if (task.IsFaulted || task.IsCanceled)
                {
                    lock (_gate)
                    {
                        if (_tables.TryGetValue(key, out var current) && ReferenceEquals(current, lazy))
                        {
                            _tables.Remove(key);
                        }
                    }
                }
                throw;
            }
        }

        public async Task<IReadOnlyList<SdeTypeSummary>> ReadSummariesAsync(
            string schema,
            long build,
            Func<Task<IReadOnlyList<SdeTypeSummary>>> load,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (schema, build);
            Lazy<Task<IReadOnlyList<SdeTypeSummary>>> lazy;
            lock (_gate)
            {
                if (!_summaries.TryGetValue(key, out lazy!) ||
                    (lazy.IsValueCreated && (lazy.Value.IsFaulted || lazy.Value.IsCanceled)))
                {
                    lazy = new Lazy<Task<IReadOnlyList<SdeTypeSummary>>>(load, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
                    _summaries[key] = lazy;
                }
            }

            var task = lazy.Value;
            try
            {
                return await task.WaitAsync(cancellationToken);
            }
            catch
            {
                if (task.IsFaulted || task.IsCanceled)
                {
                    lock (_gate)
                    {
                        if (_summaries.TryGetValue(key, out var current) && ReferenceEquals(current, lazy))
                        {
                            _summaries.Remove(key);
                        }
                    }
                }
                throw;
            }
        }

        public void Invalidate(string schema, long build)
        {
            lock (_gate)
            {
                foreach (var key in _tables.Keys.Where(key => key.Schema == schema && key.Build != build).ToArray())
                {
                    _tables.Remove(key);
                }
                foreach (var key in _summaries.Keys.Where(key => key.Schema == schema && key.Build != build).ToArray())
                {
                    _summaries.Remove(key);
                }
            }
        }
    }

    /// <summary>Shares only build-keyed rows of the same default export across short-lived data sources.</summary>
    public sealed class CacheScope
    {
        private readonly SdeBuildCache _rows = new();

        public SdeReader CreateReader(NpgsqlDataSource source) => new(source, DefaultSchema, _rows);
    }

    public SdeReader(NpgsqlDataSource source, string schema = DefaultSchema)
        : this(source, schema, SdeBuildCaches.GetValue(source, static _ => new SdeBuildCache())) { }

    private SdeReader(NpgsqlDataSource source, string schema, SdeBuildCache cache)
    {
        if (!SchemaName().IsMatch(schema))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
        _sdeBuildCache = cache;
    }

    /// <summary>The build number of the loaded export, or null when none is loaded.</summary>
    public async Task<long?> BuildAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var exists = new NpgsqlCommand("SELECT to_regclass($1) IS NOT NULL", connection) { Parameters = { new() { Value = $"{_schema}._build" } } };
        if (!(bool)(await exists.ExecuteScalarAsync(cancellationToken))!)
        {
            Interlocked.Exchange(ref _buildNumber, -1);
            return null;
        }
        await using var read = new NpgsqlCommand($"SELECT build_number FROM {_schema}._build", connection);
        var build = await read.ExecuteScalarAsync(cancellationToken) as long?;
        if (build is long buildNumber)
        {
            _sdeBuildCache.Invalidate(_schema, buildNumber);
            Interlocked.Exchange(ref _buildNumber, buildNumber);
        }
        else
        {
            Interlocked.Exchange(ref _buildNumber, -1);
        }

        return build;
    }

    /// <summary>Whether an export includes this table (some tables were added in later builds).</summary>
    public async Task<bool> HasTableAsync(string table, CancellationToken cancellationToken = default)
    {
        if (!TableName().IsMatch(table))
            throw new ArgumentException($"not a usable table name: {table}", nameof(table));
        await using var command = _source.CreateCommand("SELECT to_regclass($1) IS NOT NULL");
        command.Parameters.Add(new NpgsqlParameter { Value = $"{_schema}.\"{table}\"" });
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>Type and group IDs for a set of groups and explicitly requested types.</summary>
    public async Task<IReadOnlyDictionary<int, int>> ReadTypeGroupsAsync(
        IEnumerable<int> groupIds, IEnumerable<int> typeIds, CancellationToken cancellationToken = default)
    {
        var groups = new Dictionary<int, int>();
        await using var command = _source.CreateCommand($"""
            SELECT key, COALESCE(doc->>'groupID', doc->>'groupId')
            FROM {_schema}."types"
            WHERE COALESCE(doc->>'groupID', doc->>'groupId') = ANY($1) OR key = ANY($2)
            ORDER BY ord
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = groupIds.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray() });
        command.Parameters.Add(new NpgsqlParameter { Value = typeIds.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray() });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (int.TryParse(reader.GetString(0), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var type) &&
                type > 0 && !reader.IsDBNull(1) &&
                int.TryParse(reader.GetString(1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var group) &&
                group > 0)
                groups[type] = group;
        }
        return groups;
    }

    /// <summary>
    /// The records of <paramref name="table"/> in file order, all of them or only those whose key is in
    /// <paramref name="keys"/>. Records whose key is not a number are skipped.
    /// </summary>
    public async Task<IReadOnlyList<SdeRow>> ReadAsync(string table, IEnumerable<long>? keys = null, CancellationToken cancellationToken = default)
    {
        if (!TableName().IsMatch(table))
        {
            throw new ArgumentException($"not a usable table name: {table}", nameof(table));
        }

        var isHotFullTable = table is "types" or "typeDogma" or "missions" or "mapSolarSystems";
        if (keys is null && isHotFullTable)
        {
            var build = Interlocked.Read(ref _buildNumber);
            if (build >= 0)
            {
                return await _sdeBuildCache.ReadAsync(
                    _schema,
                    build,
                    table,
                    () => ReadCoreAsync(table, null, CancellationToken.None),
                    cancellationToken);
            }
        }

        return await ReadCoreAsync(table, keys, cancellationToken);
    }

    private async Task<IReadOnlyList<SdeRow>> ReadCoreAsync(string table, IEnumerable<long>? keys, CancellationToken cancellationToken)
    {
        var rows = new List<SdeRow>();
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            keys is null
                ? $"SELECT key, doc FROM {_schema}.\"{table}\" ORDER BY ord"
                : $"SELECT key, doc FROM {_schema}.\"{table}\" WHERE key = ANY($1) ORDER BY ord",
            connection);
        if (keys is not null)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = keys.Select(k => k.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray() });
        }
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (long.TryParse(reader.GetString(0), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var key))
            {
                using var document = reader.GetFieldValue<JsonDocument>(1);
                rows.Add(new SdeRow(key, document.RootElement.Clone()));
            }
        }
        return keys is null ? rows.AsReadOnly() : rows;
    }

    /// <summary>
    /// The records of <paramref name="table"/> whose number field <paramref name="field"/> is one of <paramref name="values"/>
    /// (<c>groupID</c> of the types of some groups), in file order.
    /// </summary>
    public async Task<IReadOnlyList<SdeRow>> ReadByFieldAsync(string table, string field, IEnumerable<long> values, CancellationToken cancellationToken = default)
    {
        if (!TableName().IsMatch(table) || !TableName().IsMatch(field))
        {
            throw new ArgumentException($"not a usable table or field name: {table}.{field}");
        }
        var rows = new List<SdeRow>();
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT key, doc FROM {_schema}.\"{table}\" WHERE jsonb_typeof(doc->'{field}') = 'number' AND (doc->>'{field}')::bigint = ANY($1) ORDER BY ord",
            connection)
        {
            Parameters = { new() { Value = values.ToArray() } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (long.TryParse(reader.GetString(0), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var key))
            {
                using var document = reader.GetFieldValue<JsonDocument>(1);
                rows.Add(new SdeRow(key, document.RootElement.Clone()));
            }
        }
        return rows;
    }

    /// <summary>
    /// The records of <paramref name="table"/> whose document contains <paramref name="containment"/> (a JSON value, matched with PostgreSQL's <c>@&gt;</c>), in file order.
    /// This asks which types carry an effect (<c>{"dogmaEffects":[{"effectID":101}]}</c>) without reading every document.
    /// </summary>
    public async Task<IReadOnlyList<SdeRow>> ReadContainingAsync(string table, string containment, CancellationToken cancellationToken = default)
    {
        if (!TableName().IsMatch(table))
        {
            throw new ArgumentException($"not a usable table name: {table}", nameof(table));
        }
        var rows = new List<SdeRow>();
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"SELECT key, doc FROM {_schema}.\"{table}\" WHERE doc @> $1::jsonb ORDER BY ord", connection)
        {
            Parameters = { new() { Value = containment } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (long.TryParse(reader.GetString(0), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var key))
            {
                using var document = reader.GetFieldValue<JsonDocument>(1);
                rows.Add(new SdeRow(key, document.RootElement.Clone()));
            }
        }
        return rows;
    }

    /// <summary>Every type in file order with only what a choice among them needs (the whole documents of the types are large; a type without a published flag is published).</summary>
    private async Task<IReadOnlyList<SdeTypeSummary>> ReadTypeSummariesCoreAsync(CancellationToken cancellationToken)
    {
        var types = new List<SdeTypeSummary>();
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT key, doc->>'groupID', doc->'name'->>'en', doc->>'published', doc->>'metaGroupID' FROM {_schema}.\"types\" ORDER BY ord", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (long.TryParse(reader.GetString(0), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var key)
                && !reader.IsDBNull(1) && int.TryParse(reader.GetString(1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var group))
            {
                types.Add(new SdeTypeSummary((int)key, group, reader.IsDBNull(2) ? "" : reader.GetString(2), reader.IsDBNull(3) || reader.GetString(3) != "false",
                    !reader.IsDBNull(4) && int.TryParse(reader.GetString(4), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var meta) ? meta : 0));
            }
        }
        return types.AsReadOnly();
    }

    public Task<IReadOnlyList<SdeTypeSummary>> ReadTypeSummariesAsync(CancellationToken cancellationToken = default)
    {
        var build = Interlocked.Read(ref _buildNumber);
        if (build < 0)
        {
            return ReadTypeSummariesCoreAsync(cancellationToken);
        }
        return _sdeBuildCache.ReadSummariesAsync(
            _schema,
            build,
            () => ReadTypeSummariesCoreAsync(CancellationToken.None),
            cancellationToken);
    }

    /// <summary>The distinct searchable names of each type, without loading its other static data.</summary>
    public async Task<IReadOnlyList<(int TypeId, string Name)>> ReadTypeNamesAsync(CancellationToken cancellationToken)
    {
        var names = new List<(int, string)>();
        await using var command = _source.CreateCommand($"SELECT key, doc->'name' FROM {_schema}.\"types\"");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!int.TryParse(reader.GetString(0), out var id) || id <= 0 || reader.IsDBNull(1)) continue;
            using var doc = reader.GetFieldValue<JsonDocument>(1);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            foreach (var name in doc.RootElement.EnumerateObject()
                .Where(field => field.Value.ValueKind == JsonValueKind.String)
                .Select(field => field.Value.GetString()!).Distinct(StringComparer.Ordinal))
                if (!string.IsNullOrWhiteSpace(name)) names.Add((id, name));
        }
        return names;
    }

    /// <summary>A text in the export's English, from a <c>{"en": ..., ...}</c> object.</summary>
    public static string English(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty("en", out var en) && en.ValueKind == JsonValueKind.String
            ? en.GetString() ?? ""
            : "";
}
