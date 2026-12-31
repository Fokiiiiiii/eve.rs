using Eve.Agents;
using Eve.Events;
using Eve.Inventory;
using Eve.Services.Space;
using Eve.Services.Space.Sites;
using Eve.Services.Space.Waves;
using Npgsql;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    internal sealed record MissionHack(int ContainerTypeId, int RewardTypeId, bool Relic, int RoomIndex, string Template);

    internal static MissionHack? HackingObjective(long dungeonId, long? objectiveTypeId) => (dungeonId, objectiveTypeId) switch
    {
        (4091, 32365) => new(32367, 32365, true, 0, "signature-4091"),
        (4092, 32366) => new(32369, 32366, false, 0, "signature-4092"),
        (3684, 30778) => new(30779, 30778, true, 0, "dungeon.hacking"),
        (_, 2595) => new(64880, 2595, false, 1, "dungeon.hacking"),
        (_, 27059) => new(27278, 27059, true, 2, "dungeon.hacking"),
        _ => null,
    };

    private async Task CompleteHackingDungeonAsync(EventContext context, CancellationToken token)
    {
        var cleared = context.Event.Json();
        if (!cleared.TryGetProperty("missionOwner", out var owner) || !owner.TryGetInt64(out var ownerId) || ownerId <= 0 ||
            !cleared.TryGetProperty("site", out var site) || !site.TryGetInt64(out var instanceId) ||
            await foundations.Content.GetForUpdateAsync(context.Connection, context.Transaction, instanceId, token) is not
                { State: "active", Kind: DungeonWaveDirector.Kind } instance ||
            instance.Owner != ownerId || instance.Data<DungeonInstanceData>()?.HasHackingObjective != true)
            return;
        await foundations.Content.CompleteAsync(context.Connection, context.Transaction, instanceId, cancellationToken: token);
    }

    private async Task RemoveHackingContainersAsync(EventContext context, long instanceId, long ownerId, CancellationToken token)
    {
        if (spaceContainers is not { SiteContainers: { } store } placement)
            return;
        var containers = await store.RetireMissionContainersAsync(context.Connection, context.Transaction, instanceId, ownerId, token);
        foreach (var container in containers)
            await ships.RemoveContainerAsync(context.Connection, context.Transaction, container.ContainerId, withContents: true, token);
        context.AfterCommit(_ =>
        {
            foreach (var container in containers)
                placement.RemoveSiteContainer(container.ContainerId);
            return Task.CompletedTask;
        });
    }

    private async Task<bool> BindHackingDungeonAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long instanceId,
        AgentMissionRecord mission, MissionHack hack, CancellationToken token)
    {
        if (spaceContainers?.SiteContainers is not { } containers || dungeonWavesDirector is not { } director ||
            await foundations.Content.GetInTransactionAsync(connection, transaction, instanceId, token) is not { } instance ||
            instance.Data<DungeonInstanceData>() is not { } data ||
            director.LayoutOf(data) is not { } layout ||
            layout.Rooms.FirstOrDefault(candidate => candidate.Index == hack.RoomIndex) is not { } room ||
            room.Index > 0 && !layout.Gates.Any(gate => gate.DestinationRoomKey == room.Key))
            return false;

        await dogma.EnsureTypesAsync([hack.ContainerTypeId], token);
        if (dogma.Type(hack.ContainerTypeId) is not { GroupId: 306 or 314 or 1207 } type ||
            !await agentMissionStore.BindDungeonAsync(connection, transaction, mission, instanceId, token))
            return false;

        var radius = dogma.AttributeId("radius") is { } attribute && type.Attributes.GetValueOrDefault(attribute) is > 0 and var value
            ? value : CosmicSiteDirector.ContainerRadiusMeters;
        var containerId = await items.CreateAsync(connection, transaction,
            new NewItem(hack.ContainerTypeId, mission.CharacterId, data.SolarSystemId, ItemFlags.InSpace, Singleton: true), token);
        await containers.InsertAsync(connection, transaction,
        [
            new SiteContainerRecord(containerId, instanceId, data.SolarSystemId, hack.Relic ? "relic" : "data",
                hack.Relic, hack.ContainerTypeId, type.GroupId, room.Anchor, radius, 1, 0, "secure", instance.ExpiresMs ?? long.MaxValue)
            {
                Template = hack.Template,
                MissionOwnerId = mission.CharacterId,
                RewardTypeId = hack.RewardTypeId,
            },
        ], token);
        return true;
    }
}
