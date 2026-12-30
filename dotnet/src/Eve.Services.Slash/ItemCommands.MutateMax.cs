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
}
