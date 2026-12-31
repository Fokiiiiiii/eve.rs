using Eve.Data;
using Eve.Inventory;
using Eve.Wallet;
using Npgsql;

namespace Eve.Trade;

/// <summary>A trade the rules refuse. The message is what the pilots are told (the client shows it as a notification).</summary>
public sealed class TradeRefusedException(string message, string? errorName = null, IReadOnlySet<int>? typeIds = null) : Exception(message)
{
    public string? ErrorName { get; } = errorName;
    public IReadOnlySet<int> TypeIds { get; } = typeIds ?? new HashSet<int>();
}

/// <summary>
/// The trade as it stands: the two traders in the order the client lists them (initiator first), what each offers in ISK, who has
/// accepted, and the items in custody in the trade container.
/// </summary>
public sealed record TradeView(long TradeId, long LocationId, long SolarSystemId, long InitiatorId, long TargetId, string Status,
    decimal InitiatorIsk, decimal TargetIsk, bool InitiatorAccepted, bool TargetAccepted, IReadOnlyList<Item> Items)
{
    public bool IsOpen => Status == "open";
    public bool Involves(long characterId) => characterId == InitiatorId || characterId == TargetId;
    public long OtherOf(long characterId) => characterId == InitiatorId ? TargetId : InitiatorId;
    public decimal MoneyOf(long characterId) => characterId == InitiatorId ? InitiatorIsk : TargetIsk;
    public bool AcceptedBy(long characterId) => characterId == InitiatorId ? InitiatorAccepted : TargetAccepted;
}

/// <summary>
/// <c>OnItemChange</c> reports). <see cref="Removed"/> marks a stack that was merged back into another (its size is now 0 for the client).
/// </summary>
public sealed record TradeItemMove(Item After, long PreviousOwnerId, long PreviousLocationId, int PreviousFlag, long PreviousQuantity, bool Removed = false);

/// <summary>A change to a trade: the view after it and the item moves the pilots must be told about.</summary>
public sealed record TradeChange(TradeView View, IReadOnlyList<TradeItemMove> Moves);

public enum TradeOfferOutcome
{
    /// <summary>The manifest the pilot sent is not the trade's: the acceptance is cleared.</summary>
    Mismatch,
    /// <summary>The pilot accepted; the other has not.</summary>
    Pending,
    /// <summary>Both accepted: the items and the ISK moved in one transaction.</summary>
    Completed,
    /// <summary>Both accepted, but a pilot no longer has the offered ISK.</summary>
    InsufficientFunds,
    /// <summary>Both accepted, but the receiving wallet could not hold the offered ISK.</summary>
    Refused,
}

public sealed record TradeOfferResult(TradeOfferOutcome Outcome, TradeChange Change, string? Reason = null);

/// <summary>
/// Direct trades between two pilots docked in the same place. A trade's items sit in its container until the trade completes (both
/// accepted, the items and the manifest unchanged) or is aborted (every item goes back to where it was). Every change is one
/// PostgreSQL transaction that locks the trade first; ISK moves through <see cref="WalletTransactions"/> in the same transaction.
/// </summary>
public sealed class TradeAuthority
{
    public const string DefaultSchema = "trade";

    /// <summary>The ISK account of a character's wallet.</summary>
    private const int IskAccount = 1000;

    /// <summary>The ESI wallet ref type <c>player_trading</c> (CCP eve-glue, <c>JournalRefTypeEnumV2</c>).</summary>
    public const int PlayerTradingRefType = 1;

    private readonly NpgsqlDataSource _source;
    private readonly PgItemStore _items;
    private readonly WalletTransactions _wallets;
    private readonly PgWalletStore _balances;
    private readonly ItemTypeCatalog _itemTypes;
    private readonly Func<long> _nowMs;
    private readonly string _schema;
    private readonly CorporationOfficeTake? _takeFromCorporationOffice;
    private readonly Func<NpgsqlConnection, NpgsqlTransaction, long, long, long, CancellationToken, Task<long?>>? _displayCorporationOffice;

    public TradeAuthority(NpgsqlDataSource source, PgItemStore items, WalletTransactions wallets, PgWalletStore balances, Func<long> nowMs,
        string schema = DefaultSchema, ItemTypeCatalog? itemTypes = null,
        CorporationOfficeTake? takeFromCorporationOffice = null,
        Func<NpgsqlConnection, NpgsqlTransaction, long, long, long, CancellationToken, Task<long?>>? displayCorporationOffice = null)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(schema, "^[a-z_][a-z0-9_]{0,62}$"))
            throw new ArgumentException($"not a usable schema name: {schema}", nameof(schema));
        _source = source;
        _items = items;
        _wallets = wallets;
        _balances = balances;
        _itemTypes = itemTypes ?? throw new ArgumentNullException(nameof(itemTypes));
        _nowMs = nowMs;
        _schema = schema;
        _takeFromCorporationOffice = takeFromCorporationOffice;
        _displayCorporationOffice = displayCorporationOffice;
    }

    public static IReadOnlyList<Migration> MigrationSet() => [.. Migrations.Embedded(typeof(TradeAuthority).Assembly, "Migrations")];

    public static Task<IReadOnlyList<string>> MigrateAsync(NpgsqlDataSource source, string schema = DefaultSchema, CancellationToken cancellationToken = default) =>
        Migrations.ApplyAsync(source, schema, MigrationSet(), cancellationToken);

    // ── reads ────────────────────────────────────────────────────────────────

    /// <summary>The trade with this id, or null.</summary>
    public async Task<TradeView?> ViewAsync(long tradeId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var view = await ReadViewAsync(connection, transaction, tradeId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return view;
    }

    /// <summary>Reads the trade session without loading or locking the items in custody.</summary>
    public async Task<TradeView?> SessionViewAsync(long tradeId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await ReadSessionAsync(connection, null, tradeId, cancellationToken);
    }

    /// <summary>The open trade a pilot is in, or null.</summary>
    public async Task<TradeView?> OpenViewForAsync(long characterId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        return await ReadOpenViewAsync(connection, characterId, cancellationToken);
    }

    private async Task<TradeView?> ReadOpenViewAsync(NpgsqlConnection connection, long characterId, CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT p.trade_id FROM {_schema}.participants p JOIN {_schema}.sessions s ON s.trade_id = p.trade_id WHERE p.character_id = $1 AND s.status = 'open'",
            connection, transaction)
        {
            Parameters = { new() { Value = characterId } },
        };
        if (await command.ExecuteScalarAsync(cancellationToken) is not long tradeId)
            return null;

        var view = await ReadViewAsync(connection, transaction, tradeId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return view is { IsOpen: true } ? view : null;
    }

    /// <summary>The staged roots and every contained item, in depth-first item order, for the client prime notification.</summary>
    public async Task<IReadOnlyList<long>> PrimingItemIdsAsync(IEnumerable<long> rootIds, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var ids = new List<long>();
        var seen = new HashSet<long>();
        foreach (var rootId in rootIds.Distinct())
        {
            foreach (var item in await _items.TreeAsync(connection, transaction, rootId, cancellationToken).ConfigureAwait(false))
                if (seen.Add(item.Id)) ids.Add(item.Id);
        }
        await transaction.CommitAsync(cancellationToken);
        return ids;
    }

    // ── writes ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Opens a trade between two pilots. Each pilot can be in one open trade at a time (the participant key), and an id names the trade
    /// in every later call. The caller has checked that both are docked at <paramref name="locationId"/>.
    /// </summary>
    public async Task<TradeView> InitiateAsync(long initiatorId, long targetId, long locationId, long solarSystemId, CancellationToken cancellationToken = default)
    {
        if (initiatorId <= 0 || targetId <= 0 || initiatorId == targetId) throw new ArgumentOutOfRangeException(nameof(targetId));
        if (locationId <= 0) throw new ArgumentOutOfRangeException(nameof(locationId));
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        long tradeId;
        await using (var insert = new NpgsqlCommand(
            $"INSERT INTO {_schema}.sessions(trade_id, location_id, solar_system_id, initiator_id, target_id, status, created_ms) VALUES (nextval('{_schema}.trade_ids'), $1, $2, $3, $4, 'open', $5) RETURNING trade_id",
            connection, transaction)
        {
            Parameters = { new() { Value = locationId }, new() { Value = solarSystemId }, new() { Value = initiatorId }, new() { Value = targetId }, new() { Value = _nowMs() } },
        })
        {
            tradeId = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
        }
        try
        {
            foreach (var character in new[] { initiatorId, targetId }.Order())
            {
                await using var participant = new NpgsqlCommand(
                    $"INSERT INTO {_schema}.participants(character_id, trade_id) VALUES ($1, $2)", connection, transaction)
                {
                    Parameters = { new() { Value = character }, new() { Value = tradeId } },
                };
                await participant.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await transaction.RollbackAsync(cancellationToken);
            var existing = await ReadOpenViewAsync(connection, initiatorId, cancellationToken);
            if (existing is not null && existing.OtherOf(initiatorId) == targetId && existing.LocationId == locationId)
                return existing;

            throw new TradeRefusedException("One of those pilots is already in another direct trade.");
        }
        var view = await ReadViewAsync(connection, transaction, tradeId, cancellationToken) ?? throw new InvalidOperationException("the trade was not stored");
        await transaction.CommitAsync(cancellationToken);
        return view;
    }

    /// <summary>
    /// Puts an item of one trader into the trade's container. <paramref name="quantity"/> 0 (or a singleton, or the whole stack) moves the item;
    /// a smaller quantity splits the stack and moves the new part. Any change clears both acceptances.
    /// </summary>
    public Task<TradeChange> StageAsync(long tradeId, long characterId, long itemId, long quantity, CancellationToken cancellationToken = default) =>
        StageAsync(tradeId, characterId, itemId, quantity, 0, 0, cancellationToken);

    public Task<TradeChange> StageAsync(long tradeId, long characterId, long itemId, long quantity, long sourceLocationId, long activeShipId, CancellationToken cancellationToken = default) =>
        StageItemsAsync(tradeId, characterId, [(itemId, quantity)], sourceLocationId, activeShipId, cancellationToken);

    /// <summary>Stages the whole charge stacks fitted to the specified modules, preserving their original slot for abort.</summary>
    public Task<TradeChange> StageFittedChargesAsync(long tradeId, long characterId, long shipId,
        IReadOnlyList<(long ModuleId, long ChargeId)> fittedCharges, CancellationToken cancellationToken = default)
    {
        if (fittedCharges.Count is 0 or > 256 || fittedCharges.Select(pair => pair.ModuleId).Distinct().Count() != fittedCharges.Count
            || fittedCharges.Select(pair => pair.ChargeId).Distinct().Count() != fittedCharges.Count)
            throw new TradeRefusedException("The trade item list is invalid.");
        return StageItemsAsync(tradeId, characterId, fittedCharges.Select(pair => (pair.ChargeId, 0L)).ToArray(),
            shipId, shipId, cancellationToken, fittedCharges.ToDictionary(pair => pair.ChargeId, pair => pair.ModuleId));
    }

    /// <summary>Stages a batch only after every item and source chain has passed validation, in one transaction.</summary>
    public Task<TradeChange> StageManyAsync(long tradeId, long characterId, IReadOnlyList<long> itemIds, long sourceLocationId, long activeShipId, CancellationToken cancellationToken = default)
    {
        if (itemIds.Count == 0 || itemIds.Distinct().Count() != itemIds.Count)
            throw new TradeRefusedException("The trade item list is invalid.");
        return StageItemsAsync(tradeId, characterId, itemIds.Select(id => (id, 0L)).ToArray(), sourceLocationId, activeShipId, cancellationToken);
    }

    private async Task<TradeChange> StageItemsAsync(long tradeId, long characterId, IReadOnlyList<(long ItemId, long Quantity)> requested,
        long sourceLocationId, long activeShipId, CancellationToken cancellationToken, IReadOnlyDictionary<long, long>? fittedSourceModules = null)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var staged = await StageItemsAsync(connection, transaction, tradeId, characterId, requested, sourceLocationId,
            activeShipId, cancellationToken, fittedSourceModules);
        await transaction.CommitAsync(cancellationToken);
        return staged;
    }

    public Task<TradeChange> StagePlexWithdrawalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long tradeId, long characterId, long otherPartyId, long stationId, long itemId, CancellationToken cancellationToken) =>
        StageItemsAsync(connection, transaction, tradeId, characterId, [(itemId, 0L)], stationId, 0, cancellationToken,
            expectedTrade: (stationId, otherPartyId));

    private async Task<TradeChange> StageItemsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long tradeId,
        long characterId, IReadOnlyList<(long ItemId, long Quantity)> requested, long sourceLocationId, long activeShipId,
        CancellationToken cancellationToken, IReadOnlyDictionary<long, long>? fittedSourceModules = null,
        (long StationId, long OtherPartyId)? expectedTrade = null)
    {
        var view = await ReadViewAsync(connection, transaction, tradeId, cancellationToken)
            ?? throw new TradeRefusedException("Trade session is no longer available.");
        RequireOpenParticipant(view, characterId);
        if (expectedTrade is { } expected && (view.LocationId != expected.StationId
            || (view.InitiatorId == characterId ? view.TargetId : view.InitiatorId) != expected.OtherPartyId))
            throw new TradeRefusedException("The trade destination changed.");

        var locked = (await _items.GetManyAsync(connection, transaction, requested.Select(pair => pair.ItemId).ToArray(),
            forUpdate: true, cancellationToken)).ToDictionary(item => item.Id);
        var selected = new List<(Item Item, long Quantity, HashSet<long> SourceChain, long? OfficeId)>(requested.Count);
        foreach (var (itemId, quantity) in requested)
        {
            if (!locked.TryGetValue(itemId, out var item))
                throw new TradeRefusedException("That item is no longer there.");
            var (chain, officeId) = fittedSourceModules is not null && fittedSourceModules.TryGetValue(itemId, out var moduleId)
                ? await ValidateFittedChargeAsync(connection, transaction, view, characterId, item, moduleId, sourceLocationId, activeShipId, cancellationToken)
                : await ValidateOfferedItemAsync(connection, transaction, view, characterId, item, sourceLocationId, activeShipId, cancellationToken);
            if (item.Singleton && !await _items.CanOfferSecureItemTreeAsync(connection, transaction, item.Id, cancellationToken))
                throw new TradeRefusedException("Secure container password required.", "SCGeneralPasswordRequired");
            selected.Add((item, quantity, chain, officeId));
        }
        var offeredTypes = new HashSet<int>();
        foreach (var (item, _, _, _) in selected)
        {
            offeredTypes.Add(item.TypeId);
            if (item.Singleton)
                foreach (var child in await _items.TreeAsync(connection, transaction, item.Id, cancellationToken))
                    offeredTypes.Add(child.TypeId);
        }
        await CheckTradableAsync(offeredTypes, cancellationToken);
        for (var i = 0; i < selected.Count; i++)
        for (var j = i + 1; j < selected.Count; j++)
        {
            if (selected[i].SourceChain.Contains(selected[j].Item.Id) || selected[j].SourceChain.Contains(selected[i].Item.Id))
                throw new TradeRefusedException("A trade batch cannot contain both a container and its contents.");
        }

        var moves = new List<TradeItemMove>();
        foreach (var (item, quantity, _, officeId) in selected)
        {
            var displayedOrigin = officeId ?? item.LocationId;
            Item staged;
            long? sourceId = null;
            if (item.Singleton || quantity <= 0 || quantity >= item.Quantity)
            {
                await _items.MoveToOwnerAsync(connection, transaction, item.Id, characterId, tradeId, ItemFlags.Hangar, cancellationToken);
                staged = await _items.LockAndGetAsync(connection, transaction, item.Id, cancellationToken)
                    ?? throw new InvalidOperationException("the staged item vanished");
                moves.Add(new TradeItemMove(staged, item.OwnerId, displayedOrigin, item.Flag, item.Quantity));
            }
            else
            {
                staged = await _items.MoveStackAsync(connection, transaction, item, quantity, characterId, tradeId, ItemFlags.Hangar, cancellationToken);
                sourceId = item.Id;
                var source = await _items.LockAndGetAsync(connection, transaction, item.Id, cancellationToken)
                    ?? throw new InvalidOperationException("the split stack vanished");
                moves.Add(new TradeItemMove(source with { LocationId = displayedOrigin }, source.OwnerId, displayedOrigin, source.Flag, item.Quantity));
                moves.Add(new TradeItemMove(staged, item.OwnerId, displayedOrigin, item.Flag, 0));
            }

            await using var stage = new NpgsqlCommand(
                $"INSERT INTO {_schema}.staged_items(item_id, trade_id, owner_id, source_item_id, origin_owner_id, origin_location_id, origin_flag) VALUES ($1, $2, $3, $4, $5, $6, $7)",
                connection, transaction)
            {
                Parameters =
                {
                    new() { Value = staged.Id }, new() { Value = tradeId }, new() { Value = characterId },
                    new() { Value = (object?)sourceId ?? DBNull.Value }, new() { Value = item.OwnerId },
                    new() { Value = item.LocationId }, new() { Value = item.Flag },
                },
            };
            await stage.ExecuteNonQueryAsync(cancellationToken);
        }

        await ClearAcceptanceAsync(connection, transaction, tradeId, cancellationToken);
        var after = await ReadViewAsync(connection, transaction, tradeId, cancellationToken)
            ?? throw new InvalidOperationException("the trade vanished");
        return new TradeChange(after, moves);
    }

    private async Task<(HashSet<long> Chain, long? OfficeId)> ValidateFittedChargeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        TradeView view, long characterId, Item charge, long moduleId, long shipId, long activeShipId, CancellationToken cancellationToken)
    {
        var chargeType = await _itemTypes.GetAsync(charge.TypeId, cancellationToken).ConfigureAwait(false);
        var module = await _items.LockAndGetAsync(connection, transaction, moduleId, cancellationToken).ConfigureAwait(false);
        var moduleType = module is null ? null : await _itemTypes.GetAsync(module.TypeId, cancellationToken).ConfigureAwait(false);
        if (chargeType?.CategoryId != 8 || moduleType?.CategoryId != 7
            || charge.OwnerId != characterId || charge.LocationId != shipId || module is null
            || module.OwnerId != characterId || module.LocationId != shipId || module.Flag != charge.Flag
            || module.Id == charge.Id || activeShipId != shipId)
            throw new TradeRefusedException("That fitted charge is no longer available to trade.");

        return await ValidateOfferedItemAsync(connection, transaction, view, characterId, charge, shipId, activeShipId, cancellationToken);
    }

    private async Task<(HashSet<long> Chain, long? OfficeId)> ValidateOfferedItemAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TradeView view,
        long characterId, Item item, long sourceLocationId, long activeShipId, CancellationToken cancellationToken)
    {
        var officeId = item.OwnerId != characterId && ItemFlags.IsCorporationHangar(item.Flag) && !item.BlueprintLocked
            && _takeFromCorporationOffice is { } take
            ? await take(connection, transaction, characterId, view.LocationId, sourceLocationId, item, cancellationToken).ConfigureAwait(false)
            : null;
        if (item.OwnerId != characterId && officeId is null)
            throw new TradeRefusedException("That item is not available to trade.");
        if (item.Id == activeShipId && activeShipId > 0)
            throw new TradeRefusedException("People aboard the active ship cannot trade it.", "PeopleAboardShip");
        if (item.TypeId == 60)
            throw new TradeRefusedException("Asset Safety wraps cannot be traded.", "CannotTradeAssetSafety");
        if (sourceLocationId > 0 && item.LocationId != sourceLocationId && officeId is null)
            throw new TradeRefusedException("That item is no longer in the source inventory.");

        if (officeId.HasValue)
        {
            var tree = await _items.TreeAsync(connection, transaction, item.Id, cancellationToken).ConfigureAwait(false);
            if (tree.Any(child => child.OwnerId != item.OwnerId && child.OwnerId != characterId))
                throw new TradeRefusedException("That item contains inventory unavailable to trade.");
            return ([item.Id], officeId);
        }

        var chain = new HashSet<long> { item.Id };
        var root = item;
        while (root.LocationId != view.LocationId)
        {
            if (root.LocationId <= 0 || !chain.Add(root.LocationId))
                throw new TradeRefusedException("That item is not available to trade from your current docked inventory.");
            var parent = await _items.LockAndGetAsync(connection, transaction, root.LocationId, cancellationToken);
            if (parent is null || parent.OwnerId != characterId)
                throw new TradeRefusedException("That item is not available to trade from your current docked inventory.");
            if (parent.TypeId == 60)
                throw new TradeRefusedException("Asset Safety contents cannot be traded.", "CannotTradeAssetSafety");
            root = parent;
        }
        return (chain, null);
    }

    /// <summary>Sets what a pilot offers in ISK and clears both acceptances. The result describes the session without loading its items.</summary>
    public async Task<TradeChange> SetMoneyAsync(long tradeId, long characterId, decimal amount, CancellationToken cancellationToken = default)
    {
        if (amount < 0 || decimal.Round(amount, 2) != amount) throw new TradeRefusedException("ISK offer must be zero or greater.");
        var wallet = await _balances.GetAsync(characterId, cancellationToken);
        if (wallet is null || wallet.Isk < amount) throw new TradeRefusedException("You do not have enough ISK to offer that amount.");

        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var view = await ReadSessionAsync(connection, transaction, tradeId, cancellationToken) ?? throw new TradeRefusedException("Trade session is no longer available.");
        RequireOpenParticipant(view, characterId);
        var initiator = characterId == view.InitiatorId;
        var column = initiator ? "initiator_isk" : "target_isk";
        await using (var update = new NpgsqlCommand(
            $"UPDATE {_schema}.sessions SET {column} = $2, initiator_accepted = false, target_accepted = false, accepted_contents = NULL WHERE trade_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = tradeId }, new() { Value = amount } },
        })
        {
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new TradeChange(view with
        {
            InitiatorIsk = initiator ? amount : view.InitiatorIsk,
            TargetIsk = initiator ? view.TargetIsk : amount,
            InitiatorAccepted = false,
            TargetAccepted = false,
        }, []);
    }

    /// <summary>
    /// A pilot accepts the manifest it was shown: the ISK of both sides (trader order) and the items in custody. A manifest that is not the
    /// trade's clears both acceptances. When both pilots have accepted the trade completes, or is refused if a pilot no longer has the ISK.
    /// </summary>
    public async Task<TradeOfferResult> OfferAsync(long tradeId, long characterId, IReadOnlyList<decimal> manifestMoney, IReadOnlySet<long> manifestItems, CancellationToken cancellationToken = default)
    {
        try
        {
            return await OfferTransactionAsync(tradeId, characterId, manifestMoney, manifestItems, cancellationToken);
        }
        catch (Exception error) when (error is InsufficientFundsException or MoneyLimitException)
        {
            // the transaction above rolled back: clear the acceptances and report the refusal with the trade as it stands
            var change = await ClearAcceptanceChangeAsync(tradeId, cancellationToken);
            return error is InsufficientFundsException
                ? new TradeOfferResult(TradeOfferOutcome.InsufficientFunds, change,
                    "One pilot no longer has enough ISK to complete the trade.")
                : new TradeOfferResult(TradeOfferOutcome.Refused, change,
                    "The receiving pilot's wallet cannot hold that much ISK to complete the trade.");
        }
    }

    private async Task<TradeOfferResult> OfferTransactionAsync(long tradeId, long characterId, IReadOnlyList<decimal> manifestMoney, IReadOnlySet<long> manifestItems, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var view = await ReadViewAsync(connection, transaction, tradeId, cancellationToken) ?? throw new TradeRefusedException("Trade session is no longer available.");
        RequireOpenParticipant(view, characterId);

        // The manifest names the items, not what they are worth: a stack or a container that shrank since the first acceptance is not
        // what the other pilot accepted.
        var contents = await ContentsDigestAsync(connection, transaction, tradeId, cancellationToken);
        var accepted = await AcceptedContentsAsync(connection, transaction, tradeId, cancellationToken);
        var manifestMatches = (accepted is null || accepted == contents) && manifestMoney.Count == 2
            && manifestMoney[0] == view.InitiatorIsk && manifestMoney[1] == view.TargetIsk
            && view.Items.Count == manifestItems.Count && view.Items.All(item => manifestItems.Contains(item.Id));
        if (!manifestMatches)
        {
            await ClearAcceptanceAsync(connection, transaction, tradeId, cancellationToken);
            var reset = await ReadViewAsync(connection, transaction, tradeId, cancellationToken) ?? throw new InvalidOperationException("the trade vanished");
            await transaction.CommitAsync(cancellationToken);
            return new TradeOfferResult(TradeOfferOutcome.Mismatch, new TradeChange(reset, []));
        }

        await SetAcceptedAsync(connection, transaction, tradeId, characterId == view.InitiatorId, contents, cancellationToken);
        if (!(view.InitiatorAccepted || characterId == view.InitiatorId) || !(view.TargetAccepted || characterId == view.TargetId))
        {
            var pending = await ReadViewAsync(connection, transaction, tradeId, cancellationToken) ?? throw new InvalidOperationException("the trade vanished");
            await transaction.CommitAsync(cancellationToken);
            return new TradeOfferResult(TradeOfferOutcome.Pending, new TradeChange(pending, []));
        }

        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        // both accepted: complete in this transaction
        var moves = new List<TradeItemMove>();
        foreach (var staged in await StagedRowsAsync(connection, transaction, tradeId, cancellationToken))
        {
            var itemId = staged.ItemId;
            var owner = staged.OwnerId;
            var receiver = view.OtherOf(owner);
            var tree = await _items.TreeAsync(connection, transaction, itemId, cancellationToken);
            if (tree.Count == 0 || tree[0].Id != itemId
                || tree.Any(item => item.OwnerId != owner && item.OwnerId != staged.OriginOwnerId))
                throw new InvalidOperationException("a staged item tree is inconsistent");
            foreach (var before in tree)
            {
                await _items.MoveToOwnerAsync(connection, transaction, before.Id, receiver,
                    before.Id == itemId ? view.LocationId : before.LocationId,
                    before.Id == itemId ? ItemFlags.Hangar : before.Flag, cancellationToken);
                var after = await _items.LockAndGetAsync(connection, transaction, before.Id, cancellationToken)
                    ?? throw new InvalidOperationException("a moved item vanished");
                moves.Add(new TradeItemMove(after, before.OwnerId, before.LocationId, before.Flag, before.Quantity));
            }
        }

        var now = _nowMs();
        var transfers = new List<(long From, long To, decimal Amount)>();
        if (view.InitiatorIsk > 0) transfers.Add((view.InitiatorId, view.TargetId, view.InitiatorIsk));
        if (view.TargetIsk > 0) transfers.Add((view.TargetId, view.InitiatorId, view.TargetIsk));
        var balances = new Dictionary<long, decimal>(transfers.Count == 0 ? 0 : 2);
        if (view.InitiatorIsk > 0 && view.TargetIsk > 0)
        {
            (balances[view.InitiatorId], balances[view.TargetId]) = await _wallets.TransferOpposingAsync(
                connection, transaction, view.InitiatorId, view.TargetId, view.InitiatorIsk, view.TargetIsk,
                PlayerTradingRefType, $"Trade with {view.TargetId}", $"Trade with {view.InitiatorId}", now,
                $"trade:{tradeId}:isk:0", $"trade:{tradeId}:isk:1", cancellationToken);
        }
        else
        {
            var index = 0;
            foreach (var (from, to, amount) in transfers)
            {
                (balances[from], balances[to]) = await _wallets.TransferAsync(connection, transaction, from, to, amount, PlayerTradingRefType,
                    $"Trade with {to}", now, $"trade:{tradeId}:isk:{index++}", cancellationToken, receiverReason: $"Trade with {from}");
            }
        }

        await using (var close = new NpgsqlCommand(
            $"UPDATE {_schema}.sessions SET status = 'completed', closed_ms = $2 WHERE trade_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = tradeId }, new() { Value = now } },
        })
        {
            await close.ExecuteNonQueryAsync(cancellationToken);
        }
        await DeleteStagingAsync(connection, transaction, tradeId, cancellationToken);
        var done = await ReadViewAsync(connection, transaction, tradeId, cancellationToken) ?? throw new InvalidOperationException("the trade vanished");
        await transaction.CommitAsync(cancellationToken);

        foreach (var (owner, balance) in balances)
        {
            try
            {
                _wallets.AnnounceCommitted(new WalletBalanceChange(owner, IskAccount, balance));
            }
            catch (Exception error)
            {
                // A wallet observer cannot undo settlement or stop the trade completion reply.
                Console.Error.WriteLine($"eve-host: trade {tradeId} wallet notification failed: {error.Message}");
            }
        }
        return new TradeOfferResult(TradeOfferOutcome.Completed, new TradeChange(done, moves));
    }

    /// <summary>
    /// Ends an open trade: every item in custody goes back to its origin (a split stack merges into the stack it came from), the trade
    /// is marked aborted and both pilots are free again. A trade that is not open is left as it is.
    /// </summary>
    public async Task<TradeChange?> AbortAsync(long tradeId, CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var view = await ReadViewAsync(connection, transaction, tradeId, cancellationToken);
        if (view is null || !view.IsOpen)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var moves = new List<TradeItemMove>();
        foreach (var staged in await StagedRowsAsync(connection, transaction, tradeId, cancellationToken))
        {
            var item = await _items.LockAndGetAsync(connection, transaction, staged.ItemId, cancellationToken)
                ?? throw new InvalidOperationException("a staged item vanished");
            var location = staged.OriginLocationId;
            var flag = staged.OriginFlag;
            long? officeId = null;
            if (staged.OriginOwnerId != staged.OwnerId && ItemFlags.IsCorporationHangar(flag) &&
                _displayCorporationOffice is { } displayOffice)
            {
                officeId = await displayOffice(connection, transaction, staged.OriginOwnerId, view.LocationId, location, cancellationToken);
                if (officeId is null)
                    location = view.LocationId;
            }
            else if (location != view.LocationId)
            {
                // Trash and inventory moves hold the same row lock while changing the original container.
                var origin = await _items.LockAndGetAsync(connection, transaction, location, cancellationToken);
                if (origin is not { Singleton: true, Quantity: 1 } || origin.OwnerId != staged.OriginOwnerId ||
                    await _items.IsInCustodyAsync(connection, transaction, origin, cancellationToken))
                {
                    location = view.LocationId;
                    flag = ItemFlags.Hangar;
                }
            }

            await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
            await _items.MoveToOwnerAsync(connection, transaction, item.Id, staged.OriginOwnerId, location, flag, cancellationToken);
            var merged = location == staged.OriginLocationId && staged.SourceItemId is { } source &&
                await _items.LockAndGetAsync(connection, transaction, source, cancellationToken) is { Flag: var sourceFlag } && sourceFlag == flag
                ? await _items.MergeAsync(connection, transaction, item.Id, source, item.Quantity, staged.OriginOwnerId,
                    location, location, cancellationToken)
                : null;
            if (merged is not null)
            {
                var displayedLocation = officeId ?? location;
                moves.Add(new TradeItemMove(merged.DestinationAfter with { LocationId = displayedLocation },
                    merged.DestinationBefore.OwnerId, displayedLocation, merged.DestinationBefore.Flag, merged.DestinationBefore.Quantity));
                moves.Add(new TradeItemMove(item with { Quantity = 0 }, staged.OwnerId, tradeId, ItemFlags.Hangar, item.Quantity, Removed: true));
                continue;
            }
            var returned = await _items.LockAndGetAsync(connection, transaction, item.Id, cancellationToken) ?? throw new InvalidOperationException("a returned item vanished");
            moves.Add(new TradeItemMove(returned with { LocationId = officeId ?? location },
                staged.OwnerId, tradeId, ItemFlags.Hangar, item.Quantity));
        }

        await DeleteStagingAsync(connection, transaction, tradeId, cancellationToken);
        await using (var close = new NpgsqlCommand(
            $"UPDATE {_schema}.sessions SET status = 'aborted', closed_ms = $2 WHERE trade_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = tradeId }, new() { Value = _nowMs() } },
        })
        {
            await close.ExecuteNonQueryAsync(cancellationToken);
        }
        var after = await ReadViewAsync(connection, transaction, tradeId, cancellationToken) ?? throw new InvalidOperationException("the trade vanished");
        await transaction.CommitAsync(cancellationToken);
        return new TradeChange(after, moves);
    }

    /// <summary>At start-up: every trade left open by a stopped host is aborted, so its items go back. Returns the trades aborted.</summary>
    public async Task<IReadOnlyList<TradeChange>> RecoverOpenAsync(CancellationToken cancellationToken = default)
    {
        var open = new List<long>();
        await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
        await using (var command = new NpgsqlCommand($"SELECT trade_id FROM {_schema}.sessions WHERE status = 'open' ORDER BY trade_id", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken)) open.Add(reader.GetInt64(0));
        }
        var changes = new List<TradeChange>();
        foreach (var tradeId in open)
        {
            if (await AbortAsync(tradeId, cancellationToken) is { } change) changes.Add(change);
        }
        return changes;
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private static void RequireOpenParticipant(TradeView view, long characterId)
    {
        if (!view.IsOpen) throw new TradeRefusedException("Trade session is no longer available.");
        if (!view.Involves(characterId)) throw new TradeRefusedException("You are not a participant in this trade.");
    }

    private async Task<TradeView?> ReadSessionAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long tradeId, CancellationToken cancellationToken)
    {
        var rowLock = transaction is null ? "" : " FOR UPDATE";
        await using var command = new NpgsqlCommand(
            $"SELECT location_id, solar_system_id, initiator_id, target_id, status, initiator_isk, target_isk, initiator_accepted, target_accepted FROM {_schema}.sessions WHERE trade_id = $1{rowLock}",
            connection, transaction)
        {
            Parameters = { new() { Value = tradeId } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new TradeView(tradeId, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4),
            reader.GetDecimal(5), reader.GetDecimal(6), reader.GetBoolean(7), reader.GetBoolean(8), []);
    }

    private async Task<TradeView?> ReadViewAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long tradeId, CancellationToken cancellationToken)
    {
        var view = await ReadSessionAsync(connection, transaction, tradeId, cancellationToken);
        if (view is null) return null;
        var items = new List<Item>();
        foreach (var row in await StagedRowsAsync(connection, transaction, tradeId, cancellationToken))
        {
            if (await _items.LockAndGetAsync(connection, transaction, row.ItemId, cancellationToken) is { } item)
                items.Add(item);
        }
        return view with { Items = items };
    }

    private sealed record StagedRow(long ItemId, long OwnerId, long? SourceItemId, long OriginOwnerId, long OriginLocationId, int OriginFlag);

    private async Task<IReadOnlyList<StagedRow>> StagedRowsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long tradeId, CancellationToken cancellationToken)
    {
        var rows = new List<StagedRow>();
        await using var command = new NpgsqlCommand(
            $"SELECT item_id, owner_id, source_item_id, origin_owner_id, origin_location_id, origin_flag FROM {_schema}.staged_items WHERE trade_id = $1 ORDER BY item_id",
            connection, transaction)
        {
            Parameters = { new() { Value = tradeId } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new StagedRow(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.GetInt64(3), reader.GetInt64(4), reader.GetInt32(5)));
        }
        return rows;
    }

    private async Task<IReadOnlyList<(long ItemId, long Owner)>> StagedOwnersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long tradeId, CancellationToken cancellationToken) =>
        (await StagedRowsAsync(connection, transaction, tradeId, cancellationToken)).Select(r => (r.ItemId, r.OwnerId)).ToList();

    private async Task DeleteStagingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long tradeId, CancellationToken cancellationToken)
    {
        await using (var staged = new NpgsqlCommand($"DELETE FROM {_schema}.staged_items WHERE trade_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = tradeId } },
        })
        {
            await staged.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var participants = new NpgsqlCommand($"DELETE FROM {_schema}.participants WHERE trade_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = tradeId } },
        };
        await participants.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task ClearAcceptanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long tradeId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"UPDATE {_schema}.sessions SET initiator_accepted = false, target_accepted = false, accepted_contents = NULL WHERE trade_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = tradeId } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<string?> AcceptedContentsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long tradeId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT accepted_contents FROM {_schema}.sessions WHERE trade_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = tradeId } },
        };
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private async Task CheckTradableAsync(HashSet<int> types, CancellationToken cancellationToken)
    {
        await _itemTypes.GetAsync(types, cancellationToken).ConfigureAwait(false);
        var blocked = new HashSet<int>();
        foreach (var type in types)
            if (!await _itemTypes.IsTradableAsync(type, cancellationToken).ConfigureAwait(false))
                blocked.Add(type);
        if (blocked.Count > 0)
            throw new TradeRefusedException("This item cannot be traded.", "ItemCannotBeTraded", blocked);
    }

    /// <summary>A digest of every offered item and everything inside it: what it is, how many, and where it lies.</summary>
    private async Task<string> ContentsDigestAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long tradeId, CancellationToken cancellationToken)
    {
        var text = new System.Text.StringBuilder();
        var types = new HashSet<int>();
        foreach (var staged in await StagedRowsAsync(connection, transaction, tradeId, cancellationToken))
            foreach (var item in await _items.TreeAsync(connection, transaction, staged.ItemId, cancellationToken))
            {
                types.Add(item.TypeId);
                text.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"{item.Id}:{item.TypeId}:{item.LocationId}:{item.Flag}:{item.Quantity}:{item.Singleton}:{item.BlueprintCopy}:{item.BlueprintRuns}:{item.MaterialEfficiency}:{item.TimeEfficiency};");
            }
        await CheckTradableAsync(types, cancellationToken);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
    }

    private async Task SetAcceptedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long tradeId, bool initiator, string contents, CancellationToken cancellationToken)
    {
        var column = initiator ? "initiator_accepted" : "target_accepted";
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.sessions SET {column} = true, accepted_contents = $2 WHERE trade_id = $1", connection, transaction)
        {
            Parameters = { new() { Value = tradeId }, new() { Value = contents } },
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<TradeChange> ClearAcceptanceChangeAsync(long tradeId, CancellationToken cancellationToken)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ClearAcceptanceAsync(connection, transaction, tradeId, cancellationToken);
        var view = await ReadViewAsync(connection, transaction, tradeId, cancellationToken) ?? throw new InvalidOperationException("the trade vanished");
        await transaction.CommitAsync(cancellationToken);
        return new TradeChange(view, []);
    }
}
