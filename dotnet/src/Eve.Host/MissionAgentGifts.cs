using System.Text.Json;
using Eve.Agents;
using Eve.Inventory;
using Eve.Services.Core;
using Eve.Ships;
using Npgsql;

namespace Eve.Host;

/// <summary>
/// The items an agent hands over when a mission is accepted (<c>initialAgentGiftTypeID</c> of the mission data), created in the accept's transaction: into the
/// hangar of the agent's station, or into the cargo hold of the pilot's ship when the agent is in space. A quit leaves them with the pilot, and accepting a new
/// offer hands them over again. A career agent hands over a blueprint as one copy with the quantity as its runs.
/// </summary>
internal sealed class MissionAgentGifts(
    PgItemStore items,
    ItemTypeCatalog types,
    Func<long, MissionStatic?> missionOf,
    Func<long, AgentMissionAgentData?> agentOf,
    Func<long, long, long> shipInSystem,
    Action<ItemChanged> notify)
{
    private const long CareerAgentType = 12;
    private const int BlueprintCategory = 9;

    // The supplies of the epic arc "Visions of Greatness" are crates: a packaged frigate and its loose modules, which the pilot opens as a crate. The client data
    // does not hold the contents; these are the ones recorded by the behaviour reference.
    private static readonly IReadOnlyDictionary<long, (int TypeId, int Quantity)[]> Crates = new Dictionary<long, (int, int)[]>
    {
        [93640] = [(597, 1), (450, 1), (533, 1), (246, 3), (439, 1), (11355, 1)],       // Punisher
        [93641] = [(603, 1), (561, 1), (222, 2000), (3586, 1), (1957, 1), (439, 1)],    // Merlin
        [93642] = [(593, 1), (561, 1), (222, 2000), (2454, 5), (1968, 1), (439, 1)],    // Tristan
        [93643] = [(587, 1), (484, 1), (185, 2000), (12709, 1), (22175, 1), (439, 1)],  // Rifter
    };

    public async Task<Action?> GrantAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AgentMissionChange change, CancellationToken cancellationToken)
    {
        if (missionOf(change.MissionId) is not { InitialAgentGiftTypeId: { } typeId } mission || agentOf(change.AgentId) is not { } agent) return null;
        if (await types.GetAsync(checked((int)typeId), cancellationToken) is not { } type) return null;

        long location;
        int flag;
        if (agent.IsInSpace)
        {
            location = agent.SolarSystemId is { } system ? shipInSystem(change.CharacterId, system) : 0;
            flag = ItemFlags.Cargo;
            if (location <= 0) throw new AgentMissionRefusedException("no_ship", "you must be in your ship at the agent to receive the mission's items");
        }
        else
        {
            location = agent.BaseLocationId ?? agent.StationId ?? 0;
            flag = ItemFlags.Hangar;
            if (location <= 0) return null;
        }

        var quantity = Math.Max(1, mission.InitialAgentGiftQuantity);
        var copy = agent.AgentTypeId == CareerAgentType && type.CategoryId == BlueprintCategory;
        var item = new NewItem(type.TypeId, change.CharacterId, location, flag, copy ? 1 : quantity, Singleton: copy, BlueprintCopy: copy,
            BlueprintRuns: copy ? checked((int)quantity) : null,
            CustomInfo: Crates.TryGetValue(typeId, out var contents)
                ? JsonSerializer.Serialize(new { crateLoot = contents.Select(entry => new { typeID = entry.TypeId, quantity = entry.Quantity }) })
                : null);
        var grant = await CreateAsync(items, connection, transaction, item, cancellationToken);
        return () => notify(grant);
    }

    internal static async Task<ItemChanged> CreateAsync(PgItemStore items, NpgsqlConnection connection,
        NpgsqlTransaction transaction, NewItem item, CancellationToken cancellationToken)
    {
        var id = await items.CreateAsync(connection, transaction, item, cancellationToken);
        var granted = new Item(id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.Quantity,
            item.Singleton, item.CustomName, item.BlueprintCopy, item.BlueprintLocked, item.BlueprintRuns,
            item.MaterialEfficiency, item.TimeEfficiency, item.CustomInfo);
        return new ItemChanged(granted, 0, 0, 0);
    }
}
