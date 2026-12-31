using System.Collections.Concurrent;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Trade;
using Eve.Universe;
using Npgsql;

namespace Eve.Services.Station;

/// <summary>
/// The direct trade between two pilots docked in the same place (<c>trademgr</c>). <c>InitiateTrade</c> validates the two pilots and returns the
/// trade as a moniker the client binds; the bound calls (<c>List</c>, <c>Add</c>, <c>MultiAdd</c>, <c>OfferMoney</c>, <c>MakeOffer</c>, <c>Abort</c>)
/// change the trade through <see cref="TradeAuthority"/>, then tell the two pilots what changed (after the commit).
/// </summary>
[Service("trademgr")]
public sealed partial class TradeMgrService(CharacterSessions sessions, TradeAuthority? trades = null, ItemTypeCatalog? types = null, Func<long>? nowUnixMs = null) : IBoundObjectReleaseHandler
{
    private const string MonikerName = "carbon.common.script.net.moniker.Moniker";
    internal const int MaxTradeBulkItems = 256;
    /// <summary>The client's typeTradeSession: it knows by this type that an item lies in a trade (menucheckers/itemCheckers.py, IsInTradeSession).</summary>
    private const int TradeSessionTypeId = 53;
    private const int TradeSessionGroupId = 95;

    /// <summary>The header of the trade's list row, in the client's order (the client reads <c>tradeContainerID</c>, <c>traders</c>, <c>money</c> and <c>items</c>).</summary>
    private static readonly string[] ListHeader = ["tradeContainerID", "traders", "state", "money", "items"];

    /// <summary>The bound objects of the trades: each bound object id names the trade it is for.</summary>
    private readonly ConcurrentDictionary<string, long> _bound = new(StringComparer.Ordinal);
    private readonly object _closeGate = new();
    private readonly Dictionary<long, Action> _detachCloseHandlers = [];

    private static PyValue None => PyNone.Instance;

    public void OnBoundObjectReleased(string oid, ClientSession? session) => _bound.TryRemove(oid, out _);

    [Method("InitiateTrade")]
    public async ValueTask<PyValue> InitiateTrade(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var initiator = call.Session;
        var initiatorCharacterId = initiator.CharacterId ?? initiator.GetInt("charID") ?? initiator.GetInt("characterID") ?? 0;
        var targetCharacterId = PositiveCharacterId(call.Arg(0));
        if (initiatorCharacterId <= 0 || targetCharacterId <= 0)
            throw Notify("Trade target could not be resolved.");
        if (initiatorCharacterId == targetCharacterId)
            throw Notify("You cannot trade with yourself.");

        var location = DockedLocationId(initiator);
        if (location <= 0)
            throw Notify("Both pilots must be docked in the same station or structure to trade.");

        var target = sessions.Of(targetCharacterId);
        if (target is null || DockedLocationId(target) <= 0)
            throw Notify("The selected pilot must be docked and online to trade.");
        if (location != DockedLocationId(target))
            throw Notify("Both pilots must be docked in the same station or structure to trade.");

        if (trades is null)
            throw new InvalidOperationException("The trade authority provider is missing.");
        var solarSystem = initiator.GetInt("solarsystemid2") ?? initiator.GetInt("solarsystemid") ?? target.GetInt("solarsystemid2") ?? target.GetInt("solarsystemid") ?? 0;
        TradeView view;
        try
        {
            view = await trades.InitiateAsync(initiatorCharacterId, targetCharacterId, location, solarSystem, call.Cancellation).ConfigureAwait(false);
        }
        catch (TradeRefusedException refused)
        {
            throw Refusal(refused);
        }

        TrackClose(view.TradeId, initiator, target);

        var moniker = Moniker(view.TradeId);
        target.SendNotification("OnTradeInitiate", "charid", new PyInt(initiatorCharacterId), moniker);
        return moniker;
    }

    // ── MachoBindObject: the moniker's door ──────────────────────────────────

    /// <summary>
    /// <c>MachoBindObject((tradeID,), (method, args, kwargs))</c>: binds the trade for a participant, then makes the nested call, whose answer goes
    /// back with the bound object. A pilot who is not in the trade gets the same refusal as a missing trade.
    /// </summary>
    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var parameters = call.Arg(0) switch { PyTuple t when t.Items.Count > 0 => t.Items[0], PyList l when l.Items.Count > 0 => l.Items[0], var other => other };
        if (trades is null || IdOf(parameters) is not { } tradeId)
            throw Notify("Trade session is no longer available.");
        var view = await trades.ViewAsync(tradeId, call.Cancellation).ConfigureAwait(false);
        if (view is null || !view.IsOpen || !view.Involves(CharacterOf(call.Session)))
            throw Notify("Trade session is no longer available.");

        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        _bound[oid] = tradeId;
        var bound = new PySubStruct(new PySubStream(Py.Tuple(new PyStr(oid), new PyLong(Py.FileTimeFromUnixMs(Now())))));
        PyValue result = None;
        if (call.Arg(1) is PyTuple { Items.Count: > 0 } nested && Eve.Macho.JsSemantics.StringValue(nested.Items[0]) is { } method)
        {
            result = await ((IService)this).CallAsync(new ServiceCall
            {
                Method = method,
                Args = [.. ArgsOf(nested.Items.Count > 1 ? nested.Items[1] : None)],
                Kwargs = nested.Items.Count > 2 ? nested.Items[2] : None,
                Session = call.Session,
                CallId = call.CallId,
                BoundObjectId = oid,
                Cancellation = call.Cancellation,
            }).ConfigureAwait(false);
        }
        return Py.Tuple(bound, result);
    }

    /// <summary>Checks the binding and participation. Open trades also require the caller to be docked at the trade location.</summary>
    private async ValueTask<TradeView> BoundViewAsync(ServiceCall call, bool requireBothDocked = false,
        bool includeItems = true, bool allowClosed = false)
    {
        if (trades is null || call.BoundObjectId is not { } oid || !_bound.TryGetValue(oid, out var tradeId))
            throw Notify("Trade session is no longer available.");
        var view = await (includeItems ? trades.ViewAsync(tradeId, call.Cancellation)
            : trades.SessionViewAsync(tradeId, call.Cancellation)).ConfigureAwait(false);
        if (view is null || (!view.IsOpen && !allowClosed) || !view.Involves(CharacterOf(call.Session)))
            throw Notify("Trade session is no longer available.");
        if (!view.IsOpen)
            return view;
        if (DockedLocationId(call.Session) != view.LocationId)
        {
            await EndAsync(view.TradeId, call.Cancellation).ConfigureAwait(false);
            throw Notify("Both pilots must be docked in the same station or structure to trade.");
        }
        if (requireBothDocked && new[] { view.InitiatorId, view.TargetId }.Any(characterId =>
                sessions.Of(characterId) is not { } participant || DockedLocationId(participant) != view.LocationId))
        {
            await EndAsync(view.TradeId, call.Cancellation).ConfigureAwait(false);
            throw Notify("Both pilots must be docked in the same station or structure to trade.");
        }
        return view;
    }

    /// <summary>The trade as the client's list row: the container, the traders, each side's acceptance, the ISK offers and the items in custody.</summary>
    [Method("List")]
    public async ValueTask<PyValue> List(ServiceCall call)
    {
        var view = await BoundViewAsync(call).ConfigureAwait(false);
        return await ListRowAsync(view, call.Cancellation).ConfigureAwait(false);
    }

    [Method("GetSelfInvItem")]
    public async ValueTask<PyValue> GetSelfInvItem(ServiceCall call)
    {
        var view = await BoundViewAsync(call).ConfigureAwait(false);
        return Py.KeyVal(
            ("itemID", InventoryWire.Id(view.TradeId)),
            ("typeID", new PyInt(TradeSessionTypeId)),
            ("groupID", new PyInt(TradeSessionGroupId)),
            ("ownerID", InventoryWire.Id(CharacterOf(call.Session))),
            ("locationID", InventoryWire.Id(view.LocationId)),
            ("flagID", new PyInt(ItemFlags.Hangar)),
            ("stacksize", new PyInt(1)),
            ("quantity", new PyInt(-1)),
            ("singleton", new PyInt(1)));
    }

    /// <summary><c>Add(itemID, sourceLocationID, qty=...)</c>: puts one item (or a part of its stack, <c>qty</c>) into the trade.</summary>
    [Method("Add")]
    public async ValueTask<PyValue> Add(ServiceCall call)
    {
        var view = await BoundViewAsync(call, requireBothDocked: true).ConfigureAwait(false);
        var itemId = IdOf(call.Arg(0)) ?? throw Notify("That item is no longer there.");
        var sourceLocationId = call.Args.Count > 1 ? IdOf(call.Args[1]) ?? 0 : 0;
        if (sourceLocationId <= 0)
            throw Notify("The source inventory could not be resolved.");
        var quantity = IdOf(Kwarg(call.Kwargs, "qty")) ?? 0;
        await StageAsync(view, call, itemId, quantity, sourceLocationId).ConfigureAwait(false);
        return PyBool.True;
    }

    /// <summary><c>MultiAdd(itemIDs, sourceLocationID)</c>: validates and stages the full batch in one transaction.</summary>
    [Method("MultiAdd")]
    public async ValueTask<PyValue> MultiAdd(ServiceCall call)
    {
        var view = await BoundViewAsync(call, requireBothDocked: true).ConfigureAwait(false);
        var ids = ItemIdsOf(call.Arg(0));
        if (ids.Count == 0)
            return PyBool.False;
        var sourceLocationId = call.Args.Count > 1 ? IdOf(call.Args[1]) ?? 0 : 0;
        if (sourceLocationId <= 0)
            throw Notify("The source inventory could not be resolved.");
        try
        {
            using var access = PgItemStore.AuthorizeSecureContainerItems(call.Session.SecureContainerGrants());
            var change = await trades!.StageManyAsync(view.TradeId, CharacterOf(call.Session), ids,
                sourceLocationId, ActiveShipId(call.Session), call.Cancellation).ConfigureAwait(false);
            await AnnounceAsync(change, call.Cancellation, announceOffer: true, primeItems: true).ConfigureAwait(false);
        }
        catch (PostgresException error) when (error.SqlState == PgItemStore.SecurePasswordRequired)
        {
            throw MachoErrors.ThrowUserError("SCGeneralPasswordRequired");
        }
        catch (PostgresException error) when (error.SqlState == PgItemStore.SecureItemLocked)
        {
            throw Notify("Unlock the item in the secure container first.");
        }
        catch (TradeRefusedException refused)
        {
            throw Refusal(refused);
        }
        return PyBool.True;
    }

    [Method("OfferMoney")]
    public async ValueTask<PyValue> OfferMoney(ServiceCall call)
    {
        var view = await BoundViewAsync(call, requireBothDocked: true, includeItems: false).ConfigureAwait(false);
        var amount = Math.Round(AmountOf(call.Arg(0)), 2);
        try
        {
            var change = await trades!.SetMoneyAsync(view.TradeId, CharacterOf(call.Session), amount, call.Cancellation).ConfigureAwait(false);
            await AnnounceAsync(change, call.Cancellation, announceMoney: true, announceOffer: true).ConfigureAwait(false);
        }
        catch (TradeRefusedException refused)
        {
            throw Notify(refused.Message);
        }
        return PyBool.True;
    }

    /// <summary>
    /// <c>MakeOffer(manifest)</c>: the caller accepts what it was shown (<c>tradeContainerID</c>, <c>money</c>, <c>tradeItems</c>). A manifest that is
    /// not the trade's clears both acceptances and tells the caller so; when both accept, the trade completes.
    /// </summary>
    [Method("MakeOffer")]
    public async ValueTask<PyValue> MakeOffer(ServiceCall call)
    {
        var view = await BoundViewAsync(call, requireBothDocked: true).ConfigureAwait(false);
        var (container, money, items) = ManifestOf(call.Arg(0));
        if (container != view.TradeId)
            money = [];  // a manifest for another trade: the money check fails, so the offer is a mismatch
        TradeOfferResult outcome;
        try
        {
            outcome = await trades!.OfferAsync(view.TradeId, CharacterOf(call.Session), money, items, call.Cancellation).ConfigureAwait(false);
        }
        catch (TradeRefusedException refused)
        {
            throw Notify(refused.Message);
        }

        switch (outcome.Outcome)
        {
            case TradeOfferOutcome.Mismatch:
                call.Session.SendNotification("OnTradeOfferReset", "clientID", new PyLong(view.TradeId), PyBool.True);
                await AnnounceAsync(outcome.Change, call.Cancellation, announceOffer: true).ConfigureAwait(false);
                return PyBool.False;
            case TradeOfferOutcome.Pending:
                await AnnounceAsync(outcome.Change, call.Cancellation, announceOffer: true).ConfigureAwait(false);
                return PyBool.True;
            case TradeOfferOutcome.Refused:
                await AnnounceAsync(outcome.Change, call.Cancellation, announceOffer: true).ConfigureAwait(false);
                throw MachoErrors.ThrowUserError("ItemExchangeFailed");
            default:
                UntrackClose(view.TradeId);
                await AnnounceCompletedAsync(outcome, call.Cancellation).ConfigureAwait(false);
                return PyBool.True;
        }
    }

    /// <summary><c>Abort()</c>: a participant cancels the trade; every item goes back.</summary>
    [Method("Abort")]
    public async ValueTask<PyValue> Abort(ServiceCall call)
    {
        var view = await BoundViewAsync(call, includeItems: false, allowClosed: true).ConfigureAwait(false);
        if (view.IsOpen)
            await EndAsync(view.TradeId, call.Cancellation).ConfigureAwait(false);
        return PyBool.True;
    }

    private async Task StageAsync(TradeView view, ServiceCall call, long itemId, long quantity, long sourceLocationId)
    {
        var cancellationToken = call.Cancellation;
        TradeChange change;
        try
        {
            using var access = PgItemStore.AuthorizeSecureContainerItems(call.Session.SecureContainerGrants());
            change = await trades!.StageAsync(view.TradeId, CharacterOf(call.Session), itemId, quantity, sourceLocationId, ActiveShipId(call.Session), cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException error) when (error.SqlState == PgItemStore.SecurePasswordRequired)
        {
            throw MachoErrors.ThrowUserError("SCGeneralPasswordRequired");
        }
        catch (PostgresException error) when (error.SqlState == PgItemStore.SecureItemLocked)
        {
            throw Notify("Unlock the item in the secure container first.");
        }
        catch (TradeRefusedException refused)
        {
            throw Refusal(refused);
        }
        await AnnounceAsync(change, cancellationToken, announceOffer: true, primeItems: true).ConfigureAwait(false);
    }

    /// <summary>Stages loaded charge stacks through the same trade path used by the player's fitted-charge drag.</summary>
    public async Task<TradeChange> StageFittedChargesAsync(ClientSession actor, long tradeId, long shipId,
        IReadOnlyList<(long ModuleId, long ChargeId)> fittedCharges, CancellationToken cancellationToken)
    {
        if (trades is null || await trades.ViewAsync(tradeId, cancellationToken).ConfigureAwait(false) is not { IsOpen: true } view
            || !view.Involves(CharacterOf(actor)) || DockedLocationId(actor) != view.LocationId)
            throw Notify("Trade session is no longer available.");
        if (new[] { view.InitiatorId, view.TargetId }.Any(characterId =>
                sessions.Of(characterId) is not { } participant || DockedLocationId(participant) != view.LocationId))
        {
            await EndAsync(view.TradeId, cancellationToken).ConfigureAwait(false);
            throw Notify("Both pilots must be docked in the same station or structure to trade.");
        }

        TradeChange change;
        try
        {
            using var access = PgItemStore.AuthorizeSecureContainerItems(actor.SecureContainerGrants());
            change = await trades.StageFittedChargesAsync(tradeId, CharacterOf(actor), shipId, fittedCharges, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException error) when (error.SqlState == PgItemStore.SecurePasswordRequired)
        {
            throw MachoErrors.ThrowUserError("SCGeneralPasswordRequired");
        }
        catch (PostgresException error) when (error.SqlState == PgItemStore.SecureItemLocked)
        {
            throw Notify("Unlock the item in the secure container first.");
        }
        catch (TradeRefusedException refused)
        {
            throw Refusal(refused);
        }
        await AnnounceAsync(change, cancellationToken, announceOffer: true, primeItems: true).ConfigureAwait(false);
        return change;
    }

    private static long CharacterOf(ClientSession session) => session.CharacterId ?? session.GetInt("charID") ?? session.GetInt("characterID") ?? 0;

    private static long ActiveShipId(ClientSession session) => session.GetInt("shipid") ?? session.GetInt("activeShipID") ?? 0;

    private static MachoWrappedException Refusal(TradeRefusedException refused) => refused.ErrorName switch
    {
        "PeopleAboardShip" => MachoErrors.ThrowUserError("PeopleAboardShip"),
        "CannotTradeAssetSafety" => MachoErrors.ThrowUserError("CannotTradeAssetSafety"),
        "SCGeneralPasswordRequired" => MachoErrors.ThrowUserError("SCGeneralPasswordRequired"),
        "ItemCannotBeTraded" => MachoErrors.ThrowUserError("CannotTradeNonTradable",
            ("itemList", Py.Tuple(new PyInt(29), new PyList([.. refused.TypeIds.Order().Select(id => (PyValue)new PyInt(id))])))),
        _ => Notify(refused.Message),
    };

    /// <summary>Ends a trade (cancel or disconnect) and tells both pilots.</summary>
    private async Task EndAsync(long tradeId, CancellationToken cancellationToken)
    {
        if (trades is null) return;
        var change = await trades.AbortAsync(tradeId, cancellationToken).ConfigureAwait(false);
        if (change is null) return;
        UntrackClose(tradeId);
        await AnnounceAsync(change, cancellationToken).ConfigureAwait(false);
        foreach (var traderId in new[] { change.View.InitiatorId, change.View.TargetId })
            sessions.Of(traderId)?.SendNotification("OnTradeCancel", "clientID", new PyLong(tradeId));
    }

    private void TrackClose(long tradeId, ClientSession initiator, ClientSession target)
    {
        void OnClose()
        {
            lock (_closeGate)
                if (!_detachCloseHandlers.ContainsKey(tradeId)) return;
            _ = EndOnCloseAsync(tradeId);
        }

        lock (_closeGate)
        {
            _detachCloseHandlers.Add(tradeId, () =>
            {
                initiator.Closed -= OnClose;
                target.Closed -= OnClose;
            });
            initiator.Closed += OnClose;
            target.Closed += OnClose;
        }

        // A session can close while the trade is being opened.
        if (initiator.IsClosed || target.IsClosed) OnClose();
    }

    private void UntrackClose(long tradeId)
    {
        lock (_closeGate)
            if (_detachCloseHandlers.Remove(tradeId, out var detach)) detach();
    }

    private async Task EndOnCloseAsync(long tradeId)
    {
        try
        {
            await EndAsync(tradeId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"eve-host: trade {tradeId} could not be ended when a pilot disconnected: {error.Message}");
        }
    }

    /// <summary>After a change: the item moves, the priming of the items, the ISK offers and the acceptances, to both pilots.</summary>
    public Task AnnouncePlexWithdrawalAsync(TradeChange change, CancellationToken cancellationToken) =>
        AnnounceAsync(change, cancellationToken, announceOffer: true, primeItems: true);

    private async Task AnnounceAsync(TradeChange change, CancellationToken cancellationToken,
        bool announceMoney = false, bool announceOffer = false, bool primeItems = false)
    {
        var view = change.View;
        var stagedRootIds = primeItems
            ? change.Moves.Where(move => !move.Removed && move.After.LocationId == view.TradeId).Select(move => move.After.Id).ToArray()
            : [];
        var staged = stagedRootIds.Length > 0
            ? (await trades!.PrimingItemIdsAsync(stagedRootIds, cancellationToken).ConfigureAwait(false)).Select(id => (PyValue)new PyLong(id)).ToList()
            : [];
        var offers = announceOffer ? await OfferStatesAsync(view, cancellationToken).ConfigureAwait(false) : null;
        foreach (var traderId in new[] { view.InitiatorId, view.TargetId })
        {
            var session = sessions.Of(traderId);
            if (session is null) continue;
            foreach (var move in change.Moves)
                session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(await RowAsync(move.After, cancellationToken).ConfigureAwait(false)), Differences(move), PyNone.Instance);
            if (staged.Count > 0)
                session.SendNotification("OnPrimingNeededForTradeItems", "clientID", new PyList([.. staged]));
            if (announceMoney)
                session.SendNotification("OnTradeMoneyOffer", "clientID", new PyLong(view.TradeId),
                    new PyList([new PyReal((double)view.InitiatorIsk), new PyReal((double)view.TargetIsk)]));
            if (offers is not null)
                session.SendNotification("OnTradeOffer", "clientID", new PyLong(view.TradeId), offers);
        }
    }

    private async Task<PyValue> OfferStatesAsync(TradeView view, CancellationToken cancellationToken)
    {
        if (!view.InitiatorAccepted && !view.TargetAccepted)
            return new PyList([None, None]);
        var items = new List<PyValue>();
        foreach (var item in view.Items)
            items.Add(InventoryWire.PackedRow(await RowAsync(item, cancellationToken).ConfigureAwait(false)));
        var manifest = Py.KeyVal(
            ("tradeContainerID", new PyLong(view.TradeId)),
            ("money", new PyList([new PyReal((double)view.InitiatorIsk), new PyReal((double)view.TargetIsk)])),
            ("tradeItems", PyValue.PythonSet(items)));
        return new PyList([
            view.InitiatorAccepted ? manifest : None,
            view.TargetAccepted ? manifest : None,
        ]);
    }

    /// <summary>The trade completed: the items it moved, then <c>OnTradeComplete</c> with the items the pilots received.</summary>
    private async Task AnnounceCompletedAsync(TradeOfferResult outcome, CancellationToken cancellationToken)
    {
        var view = outcome.Change.View;
        var received = new List<PyValue>();
        foreach (var move in outcome.Change.Moves.Where(move => move.PreviousLocationId == view.TradeId))
            received.Add(InventoryWire.PackedRow(await RowAsync(move.After, cancellationToken).ConfigureAwait(false)));
        foreach (var traderId in new[] { view.InitiatorId, view.TargetId })
        {
            var session = sessions.Of(traderId);
            if (session is null) continue;
            foreach (var move in outcome.Change.Moves)
                session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(await RowAsync(move.After, cancellationToken).ConfigureAwait(false)), Differences(move), PyNone.Instance);
            session.SendNotification("OnTradeComplete", "clientID", new PyLong(view.TradeId), PyValue.PythonSet(received));
        }
    }

    private static PyDict Differences(TradeItemMove move)
    {
        var differences = new List<KeyValuePair<PyValue, PyValue>>();
        if (move.After.OwnerId != move.PreviousOwnerId)
            differences.Add(new(new PyInt(2), InventoryWire.Id(move.PreviousOwnerId)));
        if (move.After.LocationId != move.PreviousLocationId)
            differences.Add(new(new PyInt(3), InventoryWire.Id(move.PreviousLocationId)));
        if (move.After.Flag != move.PreviousFlag)
            differences.Add(new(new PyInt(4), new PyInt(move.PreviousFlag)));
        if (move.After.Quantity != move.PreviousQuantity)
            differences.Add(new(new PyInt(9), InventoryWire.Id(move.PreviousQuantity)));
        return new PyDict(differences);
    }

    private async Task<PyValue> ListRowAsync(TradeView view, CancellationToken cancellationToken)
    {
        var items = new List<PyValue>();
        foreach (var item in view.Items)
            items.Add(InventoryWire.PackedRow(await RowAsync(item, cancellationToken).ConfigureAwait(false)));
        return Py.Row(ListHeader, [
            InventoryWire.Id(view.TradeId),
            new PyList([InventoryWire.Id(view.InitiatorId), InventoryWire.Id(view.TargetId)]),
            new PyList([new PyInt(view.InitiatorAccepted ? 1 : 0), new PyInt(view.TargetAccepted ? 1 : 0)]),
            new PyList([new PyReal((double)view.InitiatorIsk), new PyReal((double)view.TargetIsk)]),
            PyValue.PythonSet(items),
        ]);
    }

    private async Task<ItemRow> RowAsync(Item item, CancellationToken cancellationToken)
    {
        if (types is null) throw new InvalidOperationException("The trade item type provider is missing.");
        var type = await types.GetAsync(item.TypeId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"the item type {item.TypeId} is not in the static data");
        return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.Singleton ? -1 : item.Quantity, type.GroupId, type.CategoryId);
    }

    private PyValue Moniker(long tradeId) => new PyObject(new PyStr(MonikerName),
        Py.Tuple(new PyStr("trademgr"), new PyInt(MachoMessage.ProxyNodeId), Py.Tuple(new PyLong(tradeId)), None));

    private long Now() => nowUnixMs?.Invoke() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>The manifest of <c>MakeOffer</c>: the container, the ISK in trader order and the item ids of the set (each item an object with <c>itemID</c>).</summary>
    internal static (long Container, List<decimal> Money, HashSet<long> Items) ManifestOf(PyValue manifest)
    {
        var container = IdOf(FieldOf(manifest, "tradeContainerID")) ?? 0;
        var moneyValues = ArgsOf(FieldOf(manifest, "money")).Take(3).ToArray();
        if (moneyValues.Length != 2)
            throw Notify("The trade offer is malformed.");
        var money = moneyValues.Select(v => Math.Round(AmountOf(v), 2)).ToList();
        var items = ReadItemIds(ArgsOf(FieldOf(manifest, "tradeItems"))).ToHashSet();
        return (container, money, items);
    }

    /// <summary>A named field of a marshalled object (a KeyVal, or a dict in its arguments); None when it has none.</summary>
    private static PyValue FieldOf(PyValue value, string name)
    {
        if (value is PyPackedRow packed)
        {
            foreach (var (key, field) in packed.Fields())
                if (key == name) return field;
            return None;
        }
        var entries = value switch
        {
            PyObjectEx ex => ex.Dict,
            PyObject { Args: PyDict dict } => dict.Entries,
            PyDict dict => dict.Entries,
            _ => null,
        };
        if (entries is null) return None;
        foreach (var (key, field) in entries)
        {
            if (Eve.Macho.JsSemantics.StringValue(key) == name) return field;
        }
        return None;
    }

    /// <summary>The item id of a trade item, read from plain ids, itemID fields, packed rows, or row objects whose line starts with the id.</summary>
    private static long? ItemIdOf(PyValue entry)
    {
        if (IdOf(entry) is { } direct) return direct;
        if (IdOf(FieldOf(entry, "itemID")) is { } named) return named;
        if (entry is PyObject { Args: PyDict } && FieldOf(entry, "line") is PyList { Items.Count: > 0 } line && IdOf(line.Items[0]) is { } fromLine)
            return fromLine;
        return null;
    }

    /// <summary>
    /// The elements of a list, tuple, or Python set (its marshalled form: the set's first element in the header, the rest in the list
    /// tail); empty for anything else.
    /// </summary>
    private static IEnumerable<PyValue> ArgsOf(PyValue value) => value switch
    {
        PyList list => list.Items,
        PyTuple tuple => tuple.Items,
        PyObjectEx { Header: PyTuple { Items.Count: 2 } header } ex when header.Items[0] is PyToken { Value: "__builtin__.set" } && header.Items[1] is PyTuple { Items.Count: 1 } payload
            => (payload.Items[0] is PyList first ? first.Items : []).Concat(ex.List),
        _ => [],
    };

    private static PyValue Kwarg(PyValue kwargs, string name) => FieldOf(kwargs, name);

    internal static List<long> ItemIdsOf(PyValue value)
    {
        var requested = ArgsOf(value).Take(MaxTradeBulkItems + 1).ToArray();
        if (requested.Length > MaxTradeBulkItems)
            throw Notify("The trade item list exceeds the limit.");
        return ReadItemIds(requested).Distinct().ToList();
    }

    private static IEnumerable<long> ReadItemIds(IEnumerable<PyValue> requested)
    {
        foreach (var entry in requested)
        {
            var id = ItemIdOf(entry);
            if (id is not > 0)
                throw Notify("The trade item list contains an invalid item.");
            yield return id.Value;
        }
    }

    private static decimal AmountOf(PyValue value)
    {
        try
        {
            return value switch
            {
                PyInt number => number.Value,
                PyLong number => number.Value,
                PyReal real when double.IsFinite(real.Value) => checked((decimal)real.Value),
                _ => throw Notify("The trade amount is invalid."),
            };
        }
        catch (OverflowException)
        {
            throw Notify("The trade amount is outside the supported range.");
        }
    }

    private static long? IdOf(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => null,
    };

    private static long PositiveCharacterId(PyValue value) => value switch
    {
        PyInt number when number.Value > 0 => number.Value,
        PyLong number when number.Value > 0 => number.Value,
        _ => 0,
    };

    private static long DockedLocationId(ClientSession session) => session.DockedLocationId ?? 0;

    private static MachoWrappedException Notify(string message) =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(message)));
}
