using System.Globalization;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Inventory.Mutation;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Slash;

public sealed partial class ItemCommands
{
    /// <summary>
    /// <c>/mutatemax [itemID]</c>: every fitted module of the active ship and every drone in its bay (or the one item) becomes its best abyssal result: the
    /// mutaplasmid that improves it the most, with each attribute at the good end of its interval. Drones that are out of the bay are not touched.
    /// </summary>
    public async Task<string> MutateMaxAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        long itemId = 0;
        if (argument.Trim() is { Length: > 0 } token &&
            (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out itemId) || itemId <= 0))
            return "Usage: /mutatemax [itemID]";
        if (session.CharacterId is not { } character) return "Select a character before using /mutatemax.";
        if (mutations is null || inventory is null) return "Mutations are unavailable.";
        if (await ships.LoadAsync(character, cancellationToken) is not { } snapshot || !CanModify(session, snapshot))
            return "The ship must be docked here or be your active ship in space.";

        var shipId = snapshot.Ship.Id;
        var drones = (await inventory.InLocationAsync(shipId, character, cancellationToken)).Where(item => item.Flag == CharacterShips.DroneBayFlag);
        var candidates = snapshot.Fitted.Concat(drones).Where(item => itemId == 0 || item.Id == itemId).ToArray();
        if (candidates.Length == 0) return "No such module or drone on your ship.";

        var best = await mutations.BestAsync(candidates, cancellationToken);
        var chosen = new Dictionary<Item, BestMutation>();
        foreach (var item in candidates.Where(item => best.ContainsKey(item.Id)))
        {
            // a module that runs in space is stopped under its old id before that id goes away
            if (session.DockedLocationId is null && modules is not null && Slots.IsSlotFlag(item.Flag) &&
                await modules.OfflineAsync(session, item.Id, cancellationToken) is not { Ok: true })
                continue;
            chosen[item] = best[item.Id];
        }
        var made = 0;
        if (chosen.Count > 0)
        {
            var changed = await ships.MutateAsync(snapshot, chosen, mutations, cancellationToken);
            made = changed.Stacks!.Count(change => change.PreviousLocationId == 0);
            var fileTime = Py.FileTimeFromUnixMs(nowUnixMs());
            // the client must know a module before it is told the module is online
            var started = changed.Events.Where(change => change is EffectChanged { Started: true }).ToArray();
            ShipNotifications.Send(session, character, changed with { Events = [.. changed.Events.Except(started)] }, item => DogmaInfoRow(item), fileTime);
            ShipNotifications.SendEvents(session, character, shipId, started, fileTime);
            if (await ships.WeaponBanksAsync(shipId, cancellationToken) is { Count: > 0 } banks)
                session.SendNotification("OnWeaponBanksChanged", "clientID", InventoryWire.Id(shipId), new PyDict([.. banks.Select(bank =>
                    new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(bank.Key), new PyList([.. bank.Value.Select(InventoryWire.Id)])))]));
            if (session.DockedLocationId is null && modules is not null)
                await modules.RefreshShipAsync(session, cancellationToken);
        }
        return $"Changed {made}, skipped {candidates.Length - chosen.Count} (no mutaplasmid applies, or already at its best).";
    }

    public async Task<string> UnmutateAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        const string operation = "Mutation restoration";
        const string command = "/unmutate";
        if (mutations is null || inventory is null) return $"{operation} is unavailable.";
        if (session.CharacterId is not { } character) return $"Select a character before using {command}.";
        var snapshot = await ships.LoadAsync(character, cancellationToken);
        if (snapshot is null || !CanModify(session, snapshot))
            return "The active ship must be docked here or be your ship in space.";
        if (session.DockedLocationId is null && modules is null)
            return $"{operation} in space is unavailable because the ship simulation cannot be refreshed.";

        var targets = new List<ItemMutationMaximumTarget>();
        if (argument.Length == 0)
        {
            targets.AddRange(snapshot.Fitted.Select(item => new ItemMutationMaximumTarget(item.Id, item.LocationId, item.Flag)));
            var contents = await inventory.InLocationAsync(snapshot.Ship.Id, character, cancellationToken);
            targets.AddRange(contents.Where(item => item.Flag == ItemFlags.DroneBay)
                .Select(item => new ItemMutationMaximumTarget(item.Id, item.LocationId, item.Flag)));
            if (session.DockedLocationId is null && session.GetInt("solarsystemid") is { } systemId
                && statics.CategoryId("Drone") is { } droneCategory)
            {
                var inSpace = await inventory.InLocationAsync(systemId, character, cancellationToken);
                targets.AddRange(inSpace.Where(item => item.Flag == ItemFlags.InSpace && statics.Type(item.TypeId)?.CategoryId == droneCategory)
                    .Select(item => new ItemMutationMaximumTarget(item.Id, item.LocationId, item.Flag)));
            }
        }
        else
        {
            if (!long.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var itemId) || itemId <= 0)
                return $"Usage: {command} [itemID]";
            var item = await inventory.GetAsync(itemId, cancellationToken);
            if (item is null)
                return "Changed 0, skipped 1: item not found.";
            if (item.OwnerId == character)
            {
                var fitted = snapshot.Fitted.Any(module => module.Id == item.Id);
                var inActiveShip = item.LocationId == snapshot.Ship.Id
                    && (item.Flag == ItemFlags.Cargo || item.Flag == ItemFlags.DroneBay);
                var inCurrentHangar = session.DockedLocationId is { } stationId
                    && item.LocationId == stationId && item.Flag == ItemFlags.Hangar;
                var inFlight = session.GetInt("solarsystemid") is { } systemId
                    && item.LocationId == systemId && item.Flag == ItemFlags.InSpace
                    && statics.CategoryId("Drone") is { } droneCategory
                    && statics.Type(item.TypeId)?.CategoryId == droneCategory;
                if (!fitted && !inActiveShip && !inCurrentHangar && !inFlight)
                    return "Changed 0, skipped 1: item is outside your active ship and current station.";
            }
            targets.Add(new ItemMutationMaximumTarget(item.Id, item.LocationId, item.Flag));
        }

        if (targets.Count == 0) return "Changed 0, skipped 0: no fitted modules or drones are available.";
        ItemMutationStateCopyAsync copyState = (connection, transaction, _, _, oldId, newId, token) =>
            ships.ReplaceRestoredItemStateAsync(connection, transaction, snapshot.Ship.Id, oldId, newId, token);
        var result = await mutations.RestoreAsync(character, targets, copyState, cancellationToken);
        if (result.Changed > 0)
        {
            await statics.EnsureTypesAsync(result.Changes.Select(change => change.After.TypeId), cancellationToken);
            if (session.DockedLocationId is null) await modules!.RefreshShipAsync(session, cancellationToken);
            ItemRow Row(Item item)
            {
                var type = statics.Type(item.TypeId);
                return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag,
                    item.Quantity, type?.GroupId ?? 0, type?.CategoryId ?? 0);
            }
            foreach (var change in result.Changes)
                ShipNotifications.SendItemChange(session, new ItemChanged(change.After, change.PreviousLocationId, change.PreviousFlag, change.PreviousQuantity), Row);
            if (result.Changes.Any(change => change.After.Quantity == 0 && snapshot.Fitted.Any(module => module.Id == change.After.Id))
                && await ships.WeaponBanksAsync(snapshot.Ship.Id, cancellationToken) is { Count: > 0 } banks)
                session.SendNotification("OnWeaponBanksChanged", "clientID", InventoryWire.Id(snapshot.Ship.Id), new PyDict([.. banks.Select(bank =>
                    new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(bank.Key), new PyList([.. bank.Value.Select(InventoryWire.Id)])))]));
        }
        if (result.Changed == 0)
        {
            var reason = result.SkippedReasons.Keys.FirstOrDefault() ?? "nothing was eligible";
            return $"Changed 0, skipped {result.Skipped}: {reason}.";
        }
        return $"Changed {result.Changed}, skipped {result.Skipped}.";
    }
}
