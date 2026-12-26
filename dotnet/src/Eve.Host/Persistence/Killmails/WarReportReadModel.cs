using Eve.GameStore;
using Eve.Relations;
using Eve.Sde;
using Eve.Services.Core;
using Eve.Services.Corporations;

namespace Eve.Host.Persistence.Killmails;

internal sealed class WarReportReadModel(PersistenceStore store, RelationStore relations, SdeReader sde)
{
    // cfg.GetShipGroupByClassType in the client maps inventory groups to the war report's graph bars.
    private static readonly int[][] ClientShipGroups =
    [
        [29],
        [31, 237, 25, 324, 830, 893, 1022, 831, 834, 1283, 1527],
        [420, 541, 1305, 1534],
        [26, 963, 906, 833, 358, 894, 832, 1972, 5087],
        [27, 898, 900],
        [419, 1201, 540, 4902],
        [547, 5120, 883, 485, 30, 659, 1538, 4594],
        [1202, 543, 513, 28, 941, 902, 463, 380],
    ];

    public WarReportCallbacks Callbacks => new(ReadWarAsync, ReadLossesAsync, ReadKillsAsync);

    private async Task<WarReportWar?> ReadWarAsync(long id, CancellationToken token) =>
        await WarRegistryService.ReadReportWarAsync(relations, id, token) is { } war
            ? new(war.War, war.Allies, war.AttackerId, war.DefenderId, war.DefenderAllyIds)
            : null;

    private async Task<IReadOnlyList<WarReportLoss>> ReadLossesAsync(long id, WarReportWar war, CancellationToken token)
    {
        var losses = await store.ReadWarKillmailLossesAsync(id, war.AttackerId, [war.DefenderId, .. war.DefenderAllyIds], token);
        var types = await sde.ReadAsync("types", losses.Select(loss => loss.TypeId).Where(id => id > 0).Distinct().ToArray(), token);
        var groups = types.ToDictionary(row => row.Key, row => row.Doc.GetProperty("groupID").GetInt32());
        return [.. losses.Select(loss => new WarReportLoss(groups.GetValueOrDefault(loss.TypeId), loss.AttackerLoss, loss.Count, loss.Isk))];
    }

    private async Task<IReadOnlyList<(long Id, System.Text.Json.Nodes.JsonObject Record)>> ReadKillsAsync(
        long id, long owner, int? shipClass, WarReportWar war, long before, int limit, CancellationToken token)
    {
        long[]? types = null;
        if (shipClass is { } selected)
        {
            long[] groups = selected switch
            {
                >= 0 and < 8 => [.. ClientShipGroups[selected].Select(id => (long)id)],
                8 or 9 => [.. (await sde.ReadByFieldAsync("groups", "categoryID", [selected == 8 ? 23L : 65L], token)).Select(row => row.Key)],
                _ => [],
            };
            if (groups.Length == 0)
                return [];
            types = [.. (await sde.ReadByFieldAsync("types", "groupID", groups, token)).Select(row => row.Key)];
        }
        bool? attackerLoss = owner == war.AttackerId ? false
            : owner == war.DefenderId || war.DefenderAllyIds.Contains(owner) ? true : null;
        return await store.ReadWarKillmailPageAsync(id, war.AttackerId, [war.DefenderId, .. war.DefenderAllyIds],
            attackerLoss, types, before, limit, token);
    }

    internal static async Task<(long Id, string VictimSide)?> FindWarAsync(
        RelationStore relations, long[] attacker, long[] victim, long timeMs, CancellationToken token)
    {
        if (attacker.Length == 0 || victim.Length == 0)
            return null;
        return await relations.ReadSnapshotAsync<(long Id, string VictimSide)?>(async (connection, transaction, ct) =>
        {
            var wars = await relations.BetweenAsync(RelationKinds.War.Name, attacker, victim, connection, transaction, ct);
            var direct = wars.Where(war => WarRelationTimes.IsHostile(war, timeMs)).OrderBy(war => war.Id).FirstOrDefault();
            if (direct is not null)
                return (direct.Id, victim.Contains(direct.Subject) ? "attacker" : "defender");

            var allies = (await relations.FromAnyAsync(RelationKinds.WarAlly.Name, attacker.Concat(victim), connection, transaction, ct))
                .Where(ally => WarRelationTimes.IsHostile(ally, timeMs)).ToArray();
            var alliedWars = await relations.GetManyByIdAsync(RelationKinds.War.Name,
                allies.Select(ally => ally.Object).Distinct(), connection, transaction, ct);
            foreach (var war in alliedWars.Where(war => WarRelationTimes.IsHostile(war, timeMs)).OrderBy(war => war.Id))
            {
                bool OnSide(long[] owners, string side, long principal) => owners.Contains(principal) || allies.Any(ally =>
                    ally.Object == war.Id && owners.Contains(ally.Subject) &&
                    (ally.Attrs<System.Text.Json.JsonElement>() is { ValueKind: System.Text.Json.JsonValueKind.Object } attrs &&
                     attrs.TryGetProperty("side", out var value) ? value.GetString() : "defender") == side);
                if (OnSide(attacker, "aggressor", war.Subject) && OnSide(victim, "defender", war.Object))
                    return (war.Id, "defender");
                if (OnSide(attacker, "defender", war.Object) && OnSide(victim, "aggressor", war.Subject))
                    return (war.Id, "attacker");
            }
            return null;
        }, token);
    }
}
