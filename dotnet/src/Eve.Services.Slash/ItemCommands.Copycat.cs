using System.Globalization;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Slash;

public sealed partial class ItemCommands
{
    private static readonly SlotFamily[] DnaRacks = [SlotFamily.High, SlotFamily.Medium, SlotFamily.Low, SlotFamily.Rig, SlotFamily.Subsystem];

    private static long? TargetShip(ClientSession session, string text)
    {
        text = text.Trim('"');
        return text.Equals("me", StringComparison.OrdinalIgnoreCase) ? session.GetInt("shipid") :
            long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
    }

    public async Task<string> CreateBlueprintAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        if (!int.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var typeId) || typeId <= 0)
            return "Usage: /bp <blueprint typeID>";
        if ((await names.FindAsync(argument, cancellationToken)).Type is not { CategoryId: 9 })
            return "The requested type is not a blueprint.";
        return await GiveAsync(session, argument, cancellationToken);
    }

    public async Task<string> GetShipSetupAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        if (TargetShip(session, argument.Trim()) is not { } shipId ||
            inventory is null || await inventory.GetAsync(shipId, cancellationToken) is not { } ship)
            return "Usage: /getshipsetup <shipID|me> (ship must exist)";
        await statics.EnsureTypesAsync([ship.TypeId], cancellationToken);
        if (statics.Type(ship.TypeId)?.CategoryId != ShipCategory)
            return "The target is not a ship.";

        var contents = (await inventory.InLocationAsync(shipId, ship.OwnerId, cancellationToken))
            .Where(item => Slots.IsSlotFlag(item.Flag)).ToArray();
        await statics.EnsureTypesAsync([.. contents.Select(item => item.TypeId).Distinct()], cancellationToken);
        var fitting = contents.Where(item => Slots.FamilyOfFlag(item.Flag) is { } rack &&
                statics.Type(item.TypeId) is { } type && Slots.FamilyOfType(type) == rack)
            .ToDictionary(item => item.Flag, item => item.TypeId);
        var parts = new List<string> { "DNA", ship.TypeId.ToString(CultureInfo.InvariantCulture) };
        for (var rack = 0; rack < DnaRacks.Length; rack++)
        {
            var first = Slots.FirstFlag(DnaRacks[rack]);
            var last = Enumerable.Range(first, Slots.FlagsPerFamily).LastOrDefault(fitting.ContainsKey, first - 1);
            for (var flag = first; flag <= last; flag++)
            {
                if (fitting.TryGetValue(flag, out var typeId))
                    parts.Add(typeId.ToString(CultureInfo.InvariantCulture));
                else if (DnaRacks[rack] == SlotFamily.Subsystem)
                    return "This fitting has a gap in its subsystem slots that legacy DNA cannot represent.";
                else
                    parts.Add(rack.ToString(CultureInfo.InvariantCulture));
            }
        }
        return string.Join(':', parts);
    }

    public async Task<string> CopyShipAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        var args = argument.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (args is not [var target, "1"] || TargetShip(session, target) is not { } shipId)
            return "Usage: /copyship <activeShipID> 1";
        if (session.CharacterId is not { } owner || session.DockedLocationId is not { } location ||
            await ships.CopyActiveDockedShipAsync(owner, shipId, location, cancellationToken) is not { } changes)
            return "Dock in your own active ship before using /copyship.";
        await statics.EnsureTypesAsync([.. changes.Select(change => change.After.TypeId).Distinct()], cancellationToken);
        foreach (var change in changes)
            ShipNotifications.SendItemChange(session, change, item => DogmaInfoRow(item));
        if (hangarChanged is not null)
            await hangarChanged(session, cancellationToken);
        return $"Copied ship {shipId} to {changes[0].After.Id} in your hangar.";
    }

    public async Task<string> UnloadClientAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        var parts = argument.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || TargetShip(session, parts[0]) is not { } shipId)
            return "Usage: /unload <me|shipID> <all|itemID|typeID|name>";
        var docked = session.DockedLocationId;
        if (session.CharacterId is not { } owner ||
            await ships.LoadShipAsync(owner, shipId, cancellationToken) is not { } snapshot ||
            !CanModify(session, snapshot) || statics.Type(snapshot.Ship.TypeId)?.CategoryId != ShipCategory)
            return "The target ship must be docked here or be your active ship in space.";

        if (inventory is null)
            return "The inventory provider is unavailable.";
        var cargo = (await inventory.InLocationAsync(shipId, owner, cancellationToken)).Where(item => item.Flag == ItemFlags.Cargo);
        var query = parts[1].Trim();
        if (!query.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(query, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) &&
                cargo.FirstOrDefault(item => item.Id == numeric) is { } item)
                cargo = [item];
            else if ((await names.FindAsync(query, cancellationToken)).Type is { } type)
                cargo = cargo.Where(candidate => candidate.TypeId == type.TypeId);
            else
                return $"Cargo item not found: {query}.";
        }

        if (docked is not { } destination)
        {
            if (containers is null)
                return "Cargo jettison is unavailable.";
            var jettisoned = await containers.JettisonAsync(session, [.. cargo.Select(item => item.Id)], cancellationToken);
            return jettisoned.Count == 0 ? "Nothing to unload." : $"Jettisoned {jettisoned.Count} cargo stacks.";
        }

        var moved = 0;
        foreach (var item in cargo)
        {
            if (await ships.MoveAsync(owner, item.Id, shipId, destination, ItemFlags.Hangar, null, cancellationToken) is not ShipChanged change)
                continue;
            ShipNotifications.Send(session, owner, change, item => DogmaInfoRow(item), Py.FileTimeFromUnixMs(nowUnixMs()));
            moved++;
        }
        if (moved > 0 && hangarChanged is not null)
            await hangarChanged(session, cancellationToken);
        return moved == 0 ? "Nothing to unload." : $"Unloaded {moved} cargo {(moved == 1 ? "stack" : "stacks")} to your hangar.";
    }
}
