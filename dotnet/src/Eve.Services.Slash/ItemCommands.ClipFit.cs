using System.Globalization;
using System.Text;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Slash;

public sealed partial class ItemCommands
{
    private const string ClipFitUsage = "Usage: /clipfit (copy a ship fitting to the clipboard first)";

    /// <summary>
    /// <c>/clipfit</c> asks the client for the fitting on its clipboard; the client reads it with its own importer and answers
    /// <c>/clipfit shipTypeID typeID:flag:quantity,... base64Name</c> (<c>clipfit_client.py</c>), which makes that ship in the hangar.
    /// </summary>
    public async Task<string> ClipFitAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character || session.DockedLocationId is not { } location)
            return "Dock before using /clipfit.";
        if (argument.Length == 0)
        {
            session.SendNotification("OnClipFit", "clientID");
            return "Reading the fitting on your clipboard.";
        }

        var parts = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is not (2 or 3) || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var shipTypeId)
            || ClipFitRows(parts[1]) is not { } rows)
            return ClipFitUsage;
        var encoded = parts.ElementAtOrDefault(2) ?? "";
        var bytes = new byte[encoded.Length];
        if (!Convert.TryFromBase64String(encoded, bytes, out var length))
            return ClipFitUsage;

        await statics.EnsureTypesAsync([shipTypeId, .. rows.Select(row => row.TypeId)], cancellationToken);
        if (statics.Type(shipTypeId) is not { CategoryId: ShipCategory } hull)
            return "Only ship fittings can be created.";
        if (await ships.GrantAsync(character, shipTypeId, 1, singleton: true, cancellationToken) is not [var created])
            return "Dock before using /clipfit.";
        var shipId = created.After.Id;
        if (inventory is not null && CharacterShips.NormalizeName(Encoding.UTF8.GetString(bytes, 0, length)) is { } name
            && await inventory.SetCustomNameAsync(created.After, name, cancellationToken) is { } renamed)
            created = created with { After = renamed };
        ShipNotifications.SendItemChange(session, created, item => DogmaInfoRow(item));

        var now = Py.FileTimeFromUnixMs(nowUnixMs());
        var problems = new List<string>();
        // Subsystems and rigs first: they decide the slots, the power and the size of the holds.
        foreach (var (typeId, flag, quantity) in rows.OrderBy(row => Slots.FamilyOfFlag(row.Flag) switch
                 {
                     SlotFamily.Subsystem => 0,
                     SlotFamily.Rig => 1,
                     null => 3,
                     _ => 2,
                 }).ThenBy(row => row.Flag))
        {
            if (statics.Type(typeId) is not { } type)
            {
                problems.Add($"Unknown item type {typeId}.");
                continue;
            }
            if (Slots.FamilyOfFlag(flag) is not { } family)
            {
                var (stacks, left) = await ships.CreateInShipHoldsAsync(character, shipId, typeId, quantity, cancellationToken);
                foreach (var stack in stacks)
                    ShipNotifications.SendItemChange(session, stack, item => DogmaInfoRow(item));
                if (left > 0)
                    problems.Add($"No room for {left} x {type.Name}.");
                continue;
            }
            var outcome = await ships.FitNewModuleAsync(character, shipId, typeId, flag, location, null, cancellationToken);
            if (outcome is not ShipChanged fitted)
            {
                problems.Add($"Not fitted: {type.Name} ({ClipFitReason(outcome)}).");
                continue;
            }
            ShipNotifications.Send(session, character, fitted, item => DogmaInfoRow(item), now);
            if (family is SlotFamily.Rig or SlotFamily.Subsystem || !type.EffectIds.Contains(BuiltInEffects.Online))
                continue;
            var switched = await ships.SetOnlineAsync(character, shipId, fitted.ItemId, true, cancellationToken);
            if (switched is ShipChanged online)
                ShipNotifications.Send(session, character, online, item => DogmaInfoRow(item), now);
            else
                problems.Add($"Offline: {type.Name} ({ClipFitReason(switched)}).");
        }
        if (hangarChanged is not null)
            await hangarChanged(session, cancellationToken);
        return string.Join('\n', problems.Prepend($"Created {created.After.CustomName ?? hull.Name} in your ship hangar."));
    }

    private static string ClipFitReason(ShipOutcome outcome) =>
        outcome is ShipRefused refused ? refused.Fit?.Error.ToString() ?? refused.Reason.ToString() : "nothing happened";

    private static List<(int TypeId, int Flag, int Quantity)>? ClipFitRows(string text)
    {
        var entries = text.Split(',');
        if (entries.Length > 256)
            return null;
        var rows = new List<(int, int, int)>();
        foreach (var entry in entries)
        {
            var numbers = entry.Split(':').Select(field =>
                int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1).ToArray();
            if (numbers is not [> 0, >= 0, > 0 and <= 10_000_000] || Slots.IsSlotFlag(numbers[1]) && numbers[2] != 1)
                return null;
            rows.Add((numbers[0], numbers[1], numbers[2]));
        }
        return rows;
    }
}
