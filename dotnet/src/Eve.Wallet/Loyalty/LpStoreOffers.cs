using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Npgsql;

namespace Eve.Wallet;

/// <summary>An item an offer takes from the buyer, per offer.</summary>
public sealed record LpStoreRequirement(long TypeId, long Quantity);

/// <summary>
/// One offer of a corporation's loyalty store, as ESI returns it. The offer has no standing condition: ESI does not return one, so
/// none is held here (the reference's <c>requiredStandings</c> is absent for these offers).
/// </summary>
public sealed record LpStoreOffer(
    long CorporationId,
    long OfferId,
    long TypeId,
    long Quantity,
    long LpCost,
    long IskCost,
    long AkCost,
    IReadOnlyList<LpStoreRequirement> RequiredItems);

/// <summary>What the store holds for a corporation: its offers, and when they were fetched (null when never).</summary>
public sealed record LpStoreCatalogRead(IReadOnlyList<LpStoreOffer> Offers, DateTimeOffset? FetchedAt);

/// <summary>The offers of loyalty stores in PostgreSQL (migration 007, the wallet schema).</summary>
public sealed class LpStoreOfferStore
{
    private readonly NpgsqlDataSource _source;
    private readonly string _schema;

    public LpStoreOfferStore(NpgsqlDataSource source, string schema = PgWalletStore.DefaultSchema)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
        {
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        }
        _source = source;
        _schema = schema;
    }

    /// <summary>The corporation's offers in offer order, with their required items, and when they were fetched.</summary>
    public async Task<LpStoreCatalogRead> ReadAsync(long corporationId, CancellationToken cancellationToken = default)
    {
        var offers = await ReadOffersAsync(corporationId, null, cancellationToken);
        return new LpStoreCatalogRead(offers, await FetchedAtAsync(corporationId, cancellationToken));
    }

    internal async Task<DateTimeOffset?> FetchedAtAsync(long corporationId, CancellationToken cancellationToken)
    {
        await using var command = _source.CreateCommand($"SELECT fetched_at FROM {_schema}.lp_store_refresh WHERE corporation_id = $1");
        command.Parameters.AddWithValue(corporationId);
        return await command.ExecuteScalarAsync(cancellationToken) is DateTime at ? new DateTimeOffset(at) : null;
    }

    internal async Task<IReadOnlyList<LpStoreOffer>> ReadOffersAsync(long corporationId, long? offerId, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await ReadOffersAsync(connection, null, corporationId, offerId, cancellationToken);
    }

    internal async Task<IReadOnlyList<LpStoreOffer>> ReadOffersAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long corporationId, long? offerId, CancellationToken cancellationToken)
    {
        // A purchase protects its offer from replacement until settlement. Requirements are replaced with their parent offer.
        var filter = offerId.HasValue ? "AND o.offer_id = $2" : "";
        var rowLock = transaction is null ? "" : "FOR SHARE OF o";
        await using var command = new NpgsqlCommand($"""
            SELECT o.offer_id, o.type_id, o.quantity, o.lp_cost, o.isk_cost, o.ak_cost, r.type_id, r.quantity
            FROM {_schema}.lp_store_offers o
            LEFT JOIN {_schema}.lp_store_offer_requirements r USING (corporation_id, offer_id)
            WHERE o.corporation_id = $1 {filter}
            ORDER BY o.offer_id, r.type_id
            {rowLock}
            """, connection, transaction);
        command.Parameters.AddWithValue(corporationId);
        if (offerId.HasValue) command.Parameters.AddWithValue(offerId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var offers = new List<LpStoreOffer>();
        List<LpStoreRequirement> requirements = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            if (offers.Count == 0 || offers[^1].OfferId != id)
            {
                requirements = [];
                offers.Add(new LpStoreOffer(corporationId, id, reader.GetInt64(1), reader.GetInt64(2),
                    reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5), requirements));
            }
            if (!reader.IsDBNull(6)) requirements.Add(new LpStoreRequirement(reader.GetInt64(6), reader.GetInt64(7)));
        }
        return offers;
    }

    /// <summary>Replaces the corporation's offers with <paramref name="offers"/> and records when they were fetched, in one transaction.</summary>
    public async Task ReplaceAsync(long corporationId, IReadOnlyList<LpStoreOffer> offers, DateTimeOffset fetchedAt, CancellationToken cancellationToken = default)
    {
        if (corporationId <= 0) throw new ArgumentOutOfRangeException(nameof(corporationId), "the corporation id must be positive");
        if (offers.Any(offer => offer.CorporationId != corporationId))
            throw new ArgumentException("an offer belongs to another corporation", nameof(offers));
        var requirements = offers.SelectMany(offer => offer.RequiredItems.Select(item => (offer.OfferId, Item: item))).ToArray();

        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var clear = new NpgsqlCommand($"DELETE FROM {_schema}.lp_store_offers WHERE corporation_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = corporationId } },
        })
        {
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }
        if (offers.Count > 0)
        {
            await using var insert = new NpgsqlCommand($"""
                INSERT INTO {_schema}.lp_store_offers (corporation_id, offer_id, type_id, quantity, lp_cost, isk_cost, ak_cost)
                SELECT $1, offer_id, type_id, quantity, lp_cost, isk_cost, ak_cost
                FROM unnest($2::bigint[], $3::bigint[], $4::bigint[], $5::bigint[], $6::bigint[], $7::bigint[])
                    AS incoming(offer_id, type_id, quantity, lp_cost, isk_cost, ak_cost)
                """, connection, transaction)
            {
                Parameters =
                {
                    new() { Value = corporationId },
                    new() { Value = offers.Select(offer => offer.OfferId).ToArray() },
                    new() { Value = offers.Select(offer => offer.TypeId).ToArray() },
                    new() { Value = offers.Select(offer => offer.Quantity).ToArray() },
                    new() { Value = offers.Select(offer => offer.LpCost).ToArray() },
                    new() { Value = offers.Select(offer => offer.IskCost).ToArray() },
                    new() { Value = offers.Select(offer => offer.AkCost).ToArray() },
                },
            };
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        if (requirements.Length > 0)
        {
            await using var insert = new NpgsqlCommand($"""
                INSERT INTO {_schema}.lp_store_offer_requirements (corporation_id, offer_id, type_id, quantity)
                SELECT $1, offer_id, type_id, quantity
                FROM unnest($2::bigint[], $3::bigint[], $4::bigint[]) AS incoming(offer_id, type_id, quantity)
                """, connection, transaction)
            {
                Parameters =
                {
                    new() { Value = corporationId },
                    new() { Value = requirements.Select(requirement => requirement.OfferId).ToArray() },
                    new() { Value = requirements.Select(requirement => requirement.Item.TypeId).ToArray() },
                    new() { Value = requirements.Select(requirement => requirement.Item.Quantity).ToArray() },
                },
            };
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var refresh = new NpgsqlCommand(
            $"""
            INSERT INTO {_schema}.lp_store_refresh (corporation_id, fetched_at, offer_count) VALUES ($1, $2, $3)
            ON CONFLICT (corporation_id) DO UPDATE SET fetched_at = EXCLUDED.fetched_at, offer_count = EXCLUDED.offer_count
            """,
            connection, transaction)
        {
            Parameters = { new() { Value = corporationId }, new() { Value = fetchedAt }, new() { Value = offers.Count } },
        })
        {
            await refresh.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }
}

/// <summary>
/// The official ESI loyalty store route (<c>GET /loyalty/stores/{corporation_id}/offers</c>, tranquility). It is the only offer
/// </summary>
public sealed class EsiLpStoreOffers(HttpClient http, Uri baseUri)
{
    public static readonly Uri DefaultBase = new("https://esi.evetech.net/latest/");

    public async Task<IReadOnlyList<LpStoreOffer>> FetchAsync(long corporationId, CancellationToken cancellationToken = default)
    {
        if (corporationId <= 0) throw new ArgumentOutOfRangeException(nameof(corporationId), "the corporation id must be positive");
        var uri = new Uri(baseUri, $"loyalty/stores/{corporationId.ToString(CultureInfo.InvariantCulture)}/offers/?datasource=tranquility");
        using var response = await http.GetAsync(uri, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new FormatException("the loyalty store offers are not a list");
        var offers = new List<LpStoreOffer>();
        foreach (var row in document.RootElement.EnumerateArray())
        {
            offers.Add(ParseOffer(corporationId, row));
        }
        return offers;
    }

    private static LpStoreOffer ParseOffer(long corporationId, JsonElement row)
    {
        var requirements = new List<LpStoreRequirement>();
        if (row.TryGetProperty("required_items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                requirements.Add(new LpStoreRequirement(Integer(item, "type_id", 1), Integer(item, "quantity", 1)));
            }
        }
        return new LpStoreOffer(
            corporationId,
            Integer(row, "offer_id", 1),
            Integer(row, "type_id", 1),
            Integer(row, "quantity", 1),
            Integer(row, "lp_cost", 0),
            Integer(row, "isk_cost", 0),
            row.TryGetProperty("ak_cost", out _) ? Integer(row, "ak_cost", 0) : 0,
            requirements);
    }

    private static long Integer(JsonElement element, string name, long minimum)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number) || number < minimum)
        {
            throw new FormatException($"the loyalty store offer has no valid {name}");
        }
        return number;
    }
}

public sealed class LpStoreCatalogUnavailableException() : Exception("The LP store catalog is temporarily unavailable.");

/// <summary>
/// The offers a corporation's store sells, from PostgreSQL, refreshed from ESI at most once a day by default. With no ESI client
/// (the offline switch, EVE_LP_STORE_SEED=skip) it answers what is stored and never calls out. A failed fetch keeps what is stored.
/// </summary>
public sealed class LpStoreOfferCache(LpStoreOfferStore store, EsiLpStoreOffers? esi, Func<DateTimeOffset> now, Action<string>? log = null)
{
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromDays(1);

    public TimeSpan MaxAge { get; init; } = DefaultMaxAge;

    private readonly ConcurrentDictionary<long, Lazy<Task<bool>>> _refreshes = new();

    public async Task<IReadOnlyList<LpStoreOffer>> GetAsync(long corporationId, CancellationToken cancellationToken = default)
    {
        var available = await EnsureFreshAsync(corporationId, cancellationToken)
            || await store.FetchedAtAsync(corporationId, cancellationToken) is not null;
        var offers = await store.ReadOffersAsync(corporationId, null, cancellationToken);
        if (!available && offers.Count == 0)
            throw new LpStoreCatalogUnavailableException();
        return offers;
    }

    public async Task<LpStoreOffer?> GetOfferAsync(long corporationId, long offerId, CancellationToken cancellationToken = default)
    {
        await EnsureFreshAsync(corporationId, cancellationToken);
        return (await store.ReadOffersAsync(corporationId, offerId, cancellationToken)).SingleOrDefault();
    }

    public async Task<LpStoreOffer?> GetLockedOfferAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long corporationId, long offerId, CancellationToken cancellationToken) =>
        (await store.ReadOffersAsync(connection, transaction, corporationId, offerId, cancellationToken)).SingleOrDefault();

    private Task<bool> EnsureFreshAsync(long corporationId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (esi is null) return Task.FromResult(true);
        // A disconnected buyer stops waiting without cancelling another buyer's refresh.
        return _refreshes.GetOrAdd(corporationId, id => new Lazy<Task<bool>>(() => RefreshAsync(id))).Value.WaitAsync(cancellationToken);
    }

    private async Task<bool> RefreshAsync(long corporationId)
    {
        try
        {
            if (await store.FetchedAtAsync(corporationId, CancellationToken.None) is { } at && now() - at < MaxAge) return true;
            var fetched = await esi!.FetchAsync(corporationId);
            await store.ReplaceAsync(corporationId, fetched, now());
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or FormatException or TaskCanceledException)
        {
            log?.Invoke($"lp store offers of corporation {corporationId} were not refreshed: {exception.Message}");
            // A corporation without an ESI store may still be included in the client's list of stores.
            return exception is HttpRequestException { StatusCode: HttpStatusCode.NotFound };
        }
        finally
        {
            _refreshes.TryRemove(corporationId, out _);
        }
    }
}
