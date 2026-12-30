using System.Runtime.CompilerServices;
using Eve.Inventory;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Slash;

public sealed partial class ItemCommands
{
    private sealed record CleanupTicket(long Owner, long Ship, long? Dock, long? System,
        long Expires, string Token, IReadOnlyList<CleanupTarget> Approved);

    private readonly ConditionalWeakTable<ClientSession, CleanupTicket> _cleanupTickets = new();

    public async Task<string> CleanupAsync(ClientSession session, string argument, CancellationToken token)
    {
        if (containers is null || session.CharacterId is not { } owner ||
            session.GetInt("shipid") is not { } ship)
            return "Cleanup is unavailable.";
        var dock = session.DockedLocationId;
        var system = session.GetInt(dock is null ? "solarsystemid" : "solarsystemid2");
        var parts = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            lock (_cleanupTickets) _cleanupTickets.Remove(session);
            var targets = await containers.PreviewCleanupAsync(session, token);
            if (targets is null) return "Cleanup is unavailable at your current location.";
            if (targets.Count == 0) return "No owned empty capsules or wrecks at your current location.";
            var ticket = new CleanupTicket(owner, ship, dock, system, nowUnixMs() + 120_000,
                Guid.NewGuid().ToString("N"), targets.ToArray());
            lock (_cleanupTickets)
            {
                _cleanupTickets.Remove(session);
                _cleanupTickets.Add(session, ticket);
            }
            return $"Cleanup preview ({targets.Count} empty objects in your current system or hangar): " +
                string.Join(", ", targets.Select(target => $"{target.ItemId} ({statics.Type(target.TypeId)?.Name ?? target.TypeId.ToString()})")) +
                $". Run /cleanup confirm {ticket.Token} within 2 minutes to remove exactly these objects.";
        }
        if (parts.Length != 2 || !parts[0].Equals("confirm", StringComparison.OrdinalIgnoreCase))
            return "Usage: /cleanup [confirm <preview token>]";

        CleanupTicket? approved;
        lock (_cleanupTickets)
        {
            _cleanupTickets.TryGetValue(session, out approved);
            _cleanupTickets.Remove(session);
        }
        if (approved is null || approved.Owner != owner || approved.Ship != ship || approved.Dock != dock ||
            approved.System != system || approved.Expires < nowUnixMs() || parts[1] != approved.Token)
            return "Cleanup preview expired or changed. Run /cleanup again.";
        var result = await containers.ConfirmCleanupAsync(session, approved.Approved, token);
        if (result is null) return "Cleanup changed or is unavailable. Nothing was removed; run /cleanup again.";

        foreach (var removal in result.Removed.Where(removal => removal.Target.PlacementKind is null))
        {
            var item = removal.Original;
            ShipNotifications.SendItemChange(session,
                new ItemChanged(item with { LocationId = CharacterShips.JunkLocation }, item.LocationId, item.Flag, item.Quantity),
                DogmaInfoRow);
        }
        if (dock is not null && hangarChanged is not null)
            await hangarChanged(session, CancellationToken.None);
        return result.PendingRuntime.Count == 0
            ? $"Removed {result.Removed.Count} confirmed empty objects."
            : $"Removed {result.Removed.Count} confirmed empty objects from storage; runtime reconciliation pending in this host for: {string.Join(", ", result.PendingRuntime)}.";
    }
}
