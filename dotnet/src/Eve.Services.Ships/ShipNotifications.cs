using Eve.Dogma;
using Eve.Marshal;
using Eve.Ships;

namespace Eve.Services.Ships;

/// <summary>What the client is told when its ship or an item changes: the events dogma reports, and the items that moved.</summary>
public static class ShipNotifications
{
    /// <summary>The attributes the client reads as real numbers even when they are whole: the duration, the rate of fire, the recharge time and the capacitor size.</summary>
    private static readonly HashSet<int> AlwaysReal = [73, 51, 55, 482];

    public static PyValue AttributeValue(int attributeId, double value) =>
        AlwaysReal.Contains(attributeId) ? (value < 0 ? new PyInt((long)Math.Truncate(value)) : new PyReal(value)) : Py.Number(value);

    /// <summary>A dictionary of attribute id to value, in the order of the ids.</summary>
    public static PyValue DogmaAttributes(IReadOnlyDictionary<int, double> attributes) =>
        new PyDict([.. attributes.OrderBy(a => a.Key).Select(a => new KeyValuePair<PyValue, PyValue>(new PyInt(a.Key), AttributeValue(a.Key, a.Value)))]);

    private static PyValue ChargeKey(long shipId, int flag, int typeId) =>
        Py.Tuple(InventoryWire.Id(shipId), new PyInt(flag), new PyInt(typeId));

    /// <summary>Introduces the charge's sublocation before its first quantity update.</summary>
    public static void SendChargePrime(ClientSession session, ChargePrimed charge, long fileTime) =>
        session.SendNotification(
            "OnGodmaPrimeItem", "clientID", InventoryWire.Id(charge.ShipId),
            Py.KeyVal(
                ("itemID", ChargeKey(charge.ShipId, charge.Flag, charge.TypeId)),
                ("invItem", PyNone.Instance),
                ("activeEffects", new PyDict([])),
                ("attributes", DogmaAttributes(charge.Attributes)),
                ("description", new PyStr("charge")),
                ("time", new PyLong(fileTime)),
                ("wallclockTime", new PyLong(fileTime))));

    /// <summary>Updates the rounds in a fitted charge's sublocation. A zero quantity empties the slot.</summary>
    public static void SendChargeQuantity(ClientSession session, long characterId, ChargeQuantityChanged charge, long fileTime) =>
        session.SendNotification(
            "OnModuleAttributeChanges", "clientID",
            new PyList([AttributeChange(characterId, ChargeKey(charge.ShipId, charge.Flag, charge.TypeId),
                ShipSnapshot.QuantityCharge, fileTime, charge.Old, charge.New)]));

    /// <summary>What the client is told of a change of ammunition, event by event in the order the ship worked it out.</summary>
    public static void SendAmmo(ClientSession session, long characterId, ShipOutcome outcome,
        Func<Eve.Inventory.Item, ItemRow> rowOf, long fileTime)
    {
        if (outcome is Reloaded reloaded)
        {
            outcome = reloaded.Changed;
        }
        if (outcome is not AmmoChanged changed)
        {
            return;
        }
        // a ship in space is told what moved in its hold as a batch for the ship (the reference's OnItemsChanged, with the hold named); docked clients use item changes
        var inSpace = session.DockedLocationId is null;
        var cargo = Py.Tuple(new PyStr("Ship"), InventoryWire.Id(changed.ShipId), new PyStr("ShipCargo"));
        foreach (var e in changed.Events)
        {
            switch (e)
            {
                case ItemChanged when changed.ItemChangesAnnouncedExternally:
                    break;
                case ItemChanged item when inSpace:
                    SendItemsChanged(session, item, rowOf, cargo, "charid");
                    break;
                case ItemChanged item:
                    SendItemChange(session, item, rowOf);
                    break;
                case ChargeBeingLoaded loading:
                    session.SendNotification("OnChargeBeingLoadedToModule", "charid", new PyList([.. loading.ModuleIds.Select(InventoryWire.Id)]), new PyInt(loading.ChargeTypeId), new PyInt(loading.ReloadMs));
                    break;
                case ChargeQuantityChanged quantity:
                    SendChargeQuantity(session, characterId, quantity, fileTime);
                    break;
                case ChargePrimed primed:
                    SendChargePrime(session, primed, fileTime);
                    break;
                case RepairPasteShortage:
                    session.SendNotification("OnRemoteMessage", "clientID",
                        new PyStr("NotEnoughRepairMaterialToFinishAllRepairs"), PyNone.Instance);
                    break;
                case ModuleAttributesChanged attributes:
                    session.SendNotification(
                        "OnModuleAttributeChanges", "clientID",
                        new PyList([.. attributes.Changes.Select(c => AttributeChange(characterId, c.ItemId, c.AttributeId, fileTime, c.Old, c.New))]));
                    break;
                case FittingRefreshed refreshed:
                    foreach (var module in refreshed.Modules)
                    {
                        session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(rowOf(module)), new PyDict([]), PyNone.Instance);
                    }
                    break;
            }
        }
    }

    private static bool IsCharacterAttribute(int attributeId) => attributeId is >= 164 and <= 168;

    private static PyValue AttributeNumber(int attributeId, double value, bool characterAttribute) =>
        attributeId is 2 or 805 || (characterAttribute && IsCharacterAttribute(attributeId))
            ? Py.Number(value)
            : new PyReal(value);

    /// <summary>How the client is told an attribute of a module or ship has a new value (the client keeps the old one to show the change).</summary>
    public static PyValue AttributeChange(long characterId, long itemId, int attributeId, long fileTime, double? old, double now) => Py.Tuple(
        new PyStr("OnModuleAttributeChange"), InventoryWire.Id(characterId), InventoryWire.Id(itemId), new PyInt(attributeId), new PyLong(fileTime),
        AttributeNumber(attributeId, now, itemId == characterId),
        old is { } value ? AttributeNumber(attributeId, value, itemId == characterId) : PyNone.Instance,
        new PyLong(fileTime));

    /// <summary>The same for an item the client knows by a key of its own (a charge in a slot: the ship, the slot's flag and the type).</summary>
    public static PyValue AttributeChange(long characterId, PyValue itemKey, int attributeId, long fileTime, double? old, double now) => Py.Tuple(
        new PyStr("OnModuleAttributeChange"), InventoryWire.Id(characterId), itemKey, new PyInt(attributeId), new PyLong(fileTime),
        AttributeNumber(attributeId, now, IsCharacterItem(characterId, itemKey)),
        old is { } value ? AttributeNumber(attributeId, value, IsCharacterItem(characterId, itemKey)) : PyNone.Instance,
        new PyLong(fileTime));

    private static bool IsCharacterItem(long characterId, PyValue itemKey) => itemKey switch
    {
        PyInt id => id.Value == characterId,
        PyLong id => id.Value == characterId,
        _ => false,
    };

    /// <summary>An effect on a module that started or stopped: who and what it is on, and whether it is running.</summary>
    public static PyValue ShipEffect(long characterId, long shipId, long moduleId, int effectId, long fileTime, bool started) => Py.Tuple(
        new PyStr("OnGodmaShipEffect"), InventoryWire.Id(moduleId), new PyInt(effectId), new PyLong(fileTime), new PyInt(started ? 1 : 0), new PyInt(started ? 1 : 0),
        Py.Tuple(InventoryWire.Id(moduleId), InventoryWire.Id(characterId), InventoryWire.Id(shipId), PyNone.Instance, PyNone.Instance, new PyList([]), new PyInt(effectId), PyNone.Instance),
        PyNone.Instance, new PyInt(-1), PyBool.False, PyNone.Instance);

    /// <summary>
    /// <c>OnItemChange</c>: the row of an item that changed and the previous values of fields the client uses to move it between inventory owners and locations.
    /// </summary>
    public static void SendItemChange(ClientSession session, ItemChanged change, Func<Eve.Inventory.Item, ItemRow> row) =>
        session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(row(change.After)), Differences(change), PyNone.Instance);

    /// <summary>What an item was before it changed, as the reference tells it: the place it left (3), the flag it left (4) and the size of the stack it was (9), each only if it differs.</summary>
    private static PyDict Differences(ItemChanged change)
    {
        var differences = new List<KeyValuePair<PyValue, PyValue>>();
        if (change.After.LocationId != change.PreviousLocationId)
        {
            differences.Add(new(new PyInt(3), InventoryWire.Id(change.PreviousLocationId)));
        }
        if (change.After.Flag != change.PreviousFlag)
        {
            differences.Add(new(new PyInt(4), new PyInt(change.PreviousFlag)));
        }
        if (change.After.Quantity != change.PreviousQuantity)
        {
            differences.Add(new(new PyInt(9), InventoryWire.Id(change.PreviousQuantity)));
        }
        if (change.PreviousOwnerId is { } previousOwner && change.After.OwnerId != previousOwner)
        {
            differences.Add(new(new PyInt(2), InventoryWire.Id(previousOwner)));
        }
        return new PyDict(differences);
    }

    /// <summary>
    /// <c>OnItemsChanged</c> for an item that changed in space (the batch the reference sends for what moves between a ship and a can), told to the ship: the row, what it was before
    /// and, for what a pilot takes out of a can, the place the loot window shows it in (<c>("Ship", shipID, "ShipCargo")</c>). The reference addresses what a can and a hold
    /// exchange to the ship (<c>shipid</c>) and what a gun's rounds do to the hold's stacks to the character (<paramref name="idType"/> <c>charid</c>).
    /// </summary>
    public static void SendItemsChanged(ClientSession session, ItemChanged change, Func<Eve.Inventory.Item, ItemRow> row, PyValue? context = null, string idType = "shipid") =>
        session.SendNotification("OnItemsChanged", idType, new PyList([InventoryWire.PackedRow(row(change.After))]), Differences(change), context ?? PyNone.Instance);

    /// <summary>
    /// The ship RPC's scoop inventory sequence. Ordinary container scoops use V24's singular item-change form; Mobile Depot ejection uses the plural inventory batch
    /// form used by EveJS. A new ejection can and its contents precede the scooped depot.
    /// </summary>
    public static void SendScoop(ClientSession session, ShipChanged changed, Func<Eve.Inventory.Item, ItemRow> row, bool itemsChanged = false)
    {
        itemsChanged |= changed.CreatedItems is not null;
        if (changed.CreatedItems is { } created)
        {
            foreach (var item in created)
                SendItemsChanged(session, new ItemChanged(item, item.LocationId, item.Flag, item.Quantity), row, idType: "charid");
        }
        else
        {
            foreach (var stack in changed.Stacks ?? [])
            {
                if (itemsChanged)
                    SendItemsChanged(session, stack, row, idType: "charid");
                else
                    SendItemChange(session, stack, row);
            }
        }

        foreach (var moved in changed.Items)
        {
            var change = new ItemChanged(moved.After, moved.PreviousLocationId, moved.PreviousFlag,
                moved.After.Quantity, moved.PreviousOwnerId);
            if (itemsChanged)
                SendItemsChanged(session, change, row, idType: "charid");
            else
                SendItemChange(session, change, row);
        }

        if (changed.CreatedItems is not null)
        {
            foreach (var stack in changed.Stacks ?? [])
                SendItemsChanged(session, stack, row, idType: "charid");
        }
    }

    /// <summary>The events of a change as the batch the client is sent: each with the time it happened.</summary>
    public static PyValue MultiEvent(long characterId, long shipId, IEnumerable<DogmaEvent> events, long fileTime) => new PyList([.. events.Select(e => Py.Tuple(
        e switch
        {
            AttributeChanged a => AttributeChange(characterId, a.ItemId, a.AttributeId, fileTime, a.Old, a.New),
            EffectChanged c => ShipEffect(characterId, shipId, c.ItemId, c.EffectId, fileTime, c.Started),
            _ => throw new InvalidOperationException($"an event dogma has no words for: {e}"),
        },
        new PyLong(fileTime)))]);

    /// <summary>Tells the session about dogma changes without inventory moves.</summary>
    public static void SendEvents(ClientSession session, long characterId, long shipId, IReadOnlyList<DogmaEvent> events, long fileTime)
    {
        if (events.Count > 0)
            session.SendNotification("OnMultiEvent", "clientID", MultiEvent(characterId, shipId, events, fileTime));
    }

    /// <summary>
    /// <c>OnOreMined</c>, told to the pilot who ran a mining cycle once it is granted: the keys the client reads (<c>oreMinedNotificationAdapter.py</c>), with the
    /// reference's meaning (<c>quantity_removed</c> is the yield alone, <c>quantity_added</c> is what reached the hold, the critical bonus is extra to the hold).
    /// </summary>
    public static PyDict OreMined(long asteroidId, long moduleId, int oreTypeId, MiningResult mined) => new(
    [
        new(new PyStr("itemID"), InventoryWire.Id(asteroidId)),
        new(new PyStr("oreType"), new PyInt(oreTypeId)),
        new(new PyStr("quantity_added"), new PyLong(mined.TransferredQuantity)),
        new(new PyStr("quantity_removed"), new PyLong(mined.NormalQuantity)),
        new(new PyStr("amountWasted"), new PyLong(mined.WastedQuantity)),
        new(new PyStr("amountCritBonus"), new PyLong(mined.CriticalQuantity)),
        new(new PyStr("hasRewards"), PyBool.False),
        new(new PyStr("moduleItemID"), InventoryWire.Id(moduleId)),
    ]);

    /// <summary>Tells the session about a change: the dogma events first, then the items that moved.</summary>
    public static void Send(ClientSession session, long characterId, ShipChanged changed, Func<Eve.Inventory.Item, ItemRow> row, long fileTime)
    {
        if (changed.Events.Count > 0)
        {
            session.SendNotification("OnMultiEvent", "clientID", MultiEvent(characterId, changed.ShipId, changed.Events, fileTime));
        }
        foreach (var created in changed.CreatedItems ?? [])
        {
            // A newly created space can has no previous inventory fields. The reference sends it before the contents moved into it.
            session.SendNotification("OnItemsChanged", "charid", new PyList([InventoryWire.PackedRow(row(created))]), new PyDict([]), PyNone.Instance);
        }
        foreach (var moved in changed.Items)
        {
            var differences = new List<KeyValuePair<PyValue, PyValue>>
            {
                new(new PyInt(3), InventoryWire.Id(moved.PreviousLocationId)),
                new(new PyInt(4), new PyInt(moved.PreviousFlag)),
            };
            if (moved.PreviousOwnerId is { } previousOwner && moved.After.OwnerId != previousOwner)
            {
                differences.Add(new(new PyInt(2), InventoryWire.Id(previousOwner)));
            }
            session.SendNotification(
                "OnItemsChanged", "charid",
                new PyList([InventoryWire.PackedRow(row(moved.After))]),
                new PyDict(differences),
                PyNone.Instance);
        }
        foreach (var stack in changed.Stacks ?? [])
        {
            SendItemChange(session, stack, row);
        }
    }

    /// <summary>
    /// message for all the events, and the item rows grouped where consecutive rows have the same previous place (one <c>OnItemsChanged</c> each).
    /// </summary>
    public static void SendBatch(ClientSession session, long characterId, IReadOnlyList<ShipChanged> outcomes, Func<Eve.Inventory.Item, ItemRow> row, long fileTime)
    {
        if (outcomes.Count == 0)
        {
            return;
        }
        var events = outcomes.SelectMany(o => o.Events).ToList();
        if (events.Count > 0)
        {
            session.SendNotification("OnMultiEvent", "clientID", MultiEvent(characterId, outcomes[^1].ShipId, events, fileTime));
        }
        var moved = outcomes.SelectMany(o => o.Items).ToList();
        var movedItemIds = moved.Select(item => item.After.Id).ToHashSet();
        for (var i = 0; i < moved.Count;)
        {
            var place = (moved[i].PreviousLocationId, moved[i].PreviousFlag);
            var rows = new List<PyValue>();
            while (i < moved.Count && (moved[i].PreviousLocationId, moved[i].PreviousFlag) == place)
            {
                rows.Add(InventoryWire.PackedRow(row(moved[i].After)));
                i++;
            }
            session.SendNotification(
                "OnItemsChanged", "charid",
                new PyList(rows),
                new PyDict([new(new PyInt(3), InventoryWire.Id(place.PreviousLocationId)), new(new PyInt(4), new PyInt(place.PreviousFlag))]),
                PyNone.Instance);
        }
        foreach (var stack in outcomes.SelectMany(o => o.Stacks ?? []).Where(change => !movedItemIds.Contains(change.After.Id)))
        {
            // A source stack can be reused for another slot in the same FitFitting call. If its last unit is moved,
            // the final OnItemsChanged row supersedes the intermediate remainder row from an earlier split.
            SendItemChange(session, stack, row);
        }
    }
}
