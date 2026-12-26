using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Skills;
using Npgsql;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private async Task<bool> VerifyAirStepAsync(NpgsqlConnection connection, NpgsqlTransaction tx, long id,
        long station, long ship, AirGraphState state, AirGraphProgram program, int graph, string key, string? value,
        CancellationToken ct)
    {
        if (state.ClientGraph == 0 || !program.Graphs.TryGetValue(graph, out var client)) return false;
        if (key is "client_task_complete" or "client_complete_task" && state.TaskValue != value) return false;
        var senders = client.Nodes.Where(p => p.Value.NodeType == 33 &&
            p.Value.Literal("message_key") == key && p.Value.Literal("message_value") == value)
            .Select(p => p.Key).ToHashSet();
        if (senders.Count == 0) return false;
        if (key == "client_upgrade_missing" && !client.Nodes.Values.Any(n => n.NodeType == 33 &&
                n.Literal("message_key") == "client_task_complete" && n.Literal("message_value") == state.TaskValue))
            return false;

        // Walk back through presentation nodes to the client's actual completion predicates.
        // UI acknowledgements can satisfy a listener, but never substitute for a server-owned item or ship.
        var pending = new Stack<string>(senders);
        var visited = new HashSet<string>();
        while (pending.TryPop(out var target))
        {
            if (!visited.Add(target)) continue;
            foreach (var (sourceKey, sourceNode) in client.Nodes)
            {
                if (!sourceNode.Connections.Values.Any(port => port.Contains(target))) continue;
                if (sourceNode.NodeType is 4 or 17 or 43)
                {
                    pending.Push(sourceKey);
                    continue;
                }
                if (sourceNode.NodeType == 5)
                {
                    var pocket = state.Pocket;
                    if (sourceNode.Atom == 238 && !pocket.CapsuleLost) return false;
                    if (sourceNode.Atom == 133 && (!pocket.HullLost || ship != pocket.Capsule)) return false;
                    if (sourceNode.Atom == 223 &&
                        await items.LockAndGetAsync(connection, tx, ship, ct) is not { Flag: ItemFlags.Hangar }) return false;
                    if (sourceNode.Atom == 167)
                    {
                        if (!pocket.Rooms.TryGetValue(pocket.Current, out var room)) return false;
                        var targets = client.Nodes.Values.Where(n => n.Atom == 98)
                            .Select(n => n.AtomParameters.GetValueOrDefault("type_id")?["value"]?.GetValue<int>()).OfType<int>();
                        if (!targets.Any(t => room.Npcs.TryGetValue(t, out var entity) && room.Destroyed.Contains(entity))) return false;
                    }
                    continue;
                }
                if (sourceNode.NodeType != 9) continue;
                if (sourceNode.Atom is 35 or 37)
                {
                    pending.Push(sourceKey);
                    continue;
                }
                var success = sourceNode.Port("on_success").Contains(target);
                var type = sourceNode.AtomParameters.GetValueOrDefault("type_id")?["value"]?.GetValue<int>();
                var group = sourceNode.AtomParameters.GetValueOrDefault("group_id")?["value"]?.GetValue<int>();
                if (sourceNode.Atom == 137 && type.HasValue)
                {
                    var minimum = sourceNode.AtomParameters["min_skill_level"]["value"]!.GetValue<int>();
                    if ((await skills.LevelAsync(connection, tx, id, type.Value, ct) >= minimum) != success) return false;
                }
                if (sourceNode.Atom is 28 or 29 or 132 or 33 or 23 or 20 or 258)
                {
                    var hull = await items.LockAndGetAsync(connection, tx, ship, ct);
                    if (hull is null || hull.OwnerId != id) return false;
                    var actual = sourceNode.Atom switch
                    {
                        28 => hull.Flag == ItemFlags.InSpace,
                        29 => hull.Flag == ItemFlags.Hangar && hull.LocationId == station,
                        258 => hull.Flag == ItemFlags.Hangar && hull.LocationId == station &&
                            agentMissionAgentRows.Any(a => a.AgentTypeId == 12 && (a.BaseLocationId ?? a.StationId) == station),
                        132 => (type is null || type == hull.TypeId) && (group is null ||
                            (await itemTypes.GetAsync(hull.TypeId, ct))?.GroupId == group),
                        _ => await MatchesInventoryAsync(sourceNode.Atom, type, group)
                    };
                    if (sourceNode.Atom is 20 or 23 && sourceNode.AtomParameters.GetValueOrDefault("operator")?["value"]?.ToString() == "equalTo" &&
                        sourceNode.AtomParameters.GetValueOrDefault("quantity")?["value"] is null)
                        actual = !actual;
                    if (actual != success) return false;
                }
            }
        }
        foreach (var check in client.Nodes.Values.Where(n => key == "client_task_complete" && n.NodeType == 9 && n.Atom == 129))
        {
            var required = check.AtomParameters.GetValueOrDefault("group_id")?["value"]?.GetValue<int>();
            if (required.HasValue && !await MatchesInventoryAsync(129, null, required)) return false;
        }
        return true;

        async Task<bool> MatchesInventoryAsync(int atom, int? type, int? group)
        {
            var owned = type is { } t
                ? await items.LockOwnedOfTypeAsync(connection, tx, id, t, ct)
                : await items.LockAllInLocationAsync(connection, tx, ship, id, ct);
            foreach (var item in owned)
            {
                if (atom == 129 && await modules.StateAsync(connection, tx, item.Id, ct) == Eve.Dogma.ItemState.Offline) continue;
                if (atom is 33 or 129 && (item.LocationId != ship || item.Flag < ItemFlags.LowSlot0 || item.Flag > ItemFlags.HiSlot0 + 7)) continue;
                if (atom == 23 && (item.LocationId != ship || item.Flag != ItemFlags.Cargo)) continue;
                if (atom == 20 && item.LocationId != ship && item.LocationId != station) continue;
                if (group is null || (await itemTypes.GetAsync(item.TypeId, ct))?.GroupId == group) return true;
            }
            return false;
        }
    }

    private async Task SettleAirEffectAsync(NpgsqlConnection connection, NpgsqlTransaction tx, ClientSession session,
        long id, long station, long ship, AirEffect effect, List<Func<Task>> announce, CancellationToken ct)
    {
        var p = effect.Parameters;
        int Number(string key) => p[key]?.GetValue<int>() ?? throw new InvalidDataException($"Missing AIR {key}");
        switch (effect.Atom)
        {
            case 363:
                // appConst.refRewardManager. The operation key survives retries independently of the active frame.
                var amount = Number("isk_amount");
                if (amount <= 0) throw new InvalidDataException("Invalid AIR credit");
                var receipt = await economyWallets.AdjustWithReceiptAsync(connection, tx, id, amount,
                    Number("corporation_id"), 99, "AIR tutorial", now(), $"air:{id}:{effect.Id}", ct);
                if (!receipt.Replayed) announce.Add(() =>
                {
                    economyWallets.AnnounceCommitted(new(id, 1000, receipt.Balance));
                    return Task.CompletedTask;
                });
                break;
            case 364:
                var skill = Number("type_id");
                if (Number("level") != 0) throw new InvalidDataException("Unsupported AIR training level");
                var before = await skills.ForCharacterAsync(id, ct);
                if (before.Any(s => s.TypeId == skill)) break;
                var granted = new CharacterSkill(skill, 0, 0);
                await skills.GrantStartingSkillsAsync(connection, tx, id, [granted], ct);
                announce.Add(() => announcer.AnnounceSkillsChangedAsync(session, id, before, [granted]));
                break;
            case 365:
                var total = await skills.GrantFreeSkillPointsAsync(connection, tx, id, Number("skill_points"), ct);
                announce.Add(() =>
                {
                    session.SendNotification("OnFreeSkillPointsChanged", "charid", new PyInt(total));
                    return Task.CompletedTask;
                });
                break;
            case 269:
                var type = Number("type_id");
                if (p["should_only_create_if_missing"]?.ToString() == "1" &&
                    (await items.LockOwnedOfTypeAsync(connection, tx, id, type, ct)).Count != 0) break;
                var definition = await itemTypes.GetAsync(type, ct) ?? throw new InvalidDataException("Unknown AIR item");
                var item = await items.CreateAsync(connection, tx, new NewItem(type, id, station, ItemFlags.Hangar), ct);
                announce.Add(() =>
                {
                    var row = new ItemRow(item, type, id, station, ItemFlags.Hangar, 1, definition.GroupId, definition.CategoryId);
                    session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(row), new PyDict([]), PyNone.Instance);
                    return Task.CompletedTask;
                });
                break;
            case 419:
                var keep = p["quantity_to_keep"]?.GetValue<long>() ?? 0;
                foreach (var stack in await items.LockOwnedOfTypeAsync(connection, tx, id, Number("type_id"), ct))
                {
                    if (stack.Singleton || stack.LocationId != ship || stack.Flag != ItemFlags.Cargo) continue;
                    var retained = Math.Min(stack.Quantity, keep);
                    keep -= retained;
                    if (retained == 0) await items.DeleteAsync(connection, tx, stack.Id, ct);
                    else if (retained < stack.Quantity) await items.SetQuantityAsync(connection, tx, stack.Id, retained, ct);
                }
                break;
            default:
                throw new InvalidDataException($"Unknown AIR settlement {effect.Atom}");
        }
    }
}
