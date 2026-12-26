using Eve.Crimewatch;
using Eve.Dungeons;
using Eve.Npc;
using Eve.Services.Space;
using Eve.Services.Space.Gates;
using Eve.Services.Space.Homefront;
using Eve.Services.Space.Sites;
using Eve.Services.Space.Waves;
using Eve.Universe;

namespace Eve.Host;

/// <summary>The Homefront operations as the scanner lists them, and where a pilot warps to for one.</summary>
internal sealed class HomefrontAnomalies(
    HomefrontDirector operations, HomefrontCatalog catalog, DungeonCatalog dungeons, IReadOnlyDictionary<long, double> gateRadii,
    Func<int, long, long, double, double[], CancellationToken, Task> placeGate)
    : GatedSiteAnomalies(placeGate, _ => Task.FromResult<IReadOnlyDictionary<long, long>>(catalog.Operations.ToDictionary(operation => operation.DungeonId, operation => operation.DungeonNameId)))
{
    protected override async Task<List<Entrance>> EntrancesAsync(long system, long siteId, CancellationToken cancellationToken) =>
        [.. from site in await operations.ActiveAsync(system, cancellationToken)
            where siteId == 0 || site.InstanceId == siteId
            let found = dungeons.GetDungeon(site.State.DungeonId) as DungeonFound
            where found is not null
            select EntranceOf(site.InstanceId, site.State.SolarSystemId, operations.EmpireOf(site.State), found.Dungeon, site.State.Origin, gateRadii)];
}

internal sealed partial class CharacterServicesComposition
{
    /// <summary>The client's journal type of a group reward (<c>refRewardManager</c>).</summary>
    private const int GroupRewardRefType = 99;

    private HomefrontDirector? homefront;
    private HomefrontAnomalies? homefrontAnomalies;

    private async Task StartHomefrontAsync(SpaceSessions space, SpaceContainers containers, ISiteAnchors anchors, IReadOnlyDictionary<long, double> gateRadii, NpcAuthority npcAuthority)
    {
        var catalog = HomefrontCatalog.Load();
        var dungeons = DungeonCatalog.LoadEmbedded();
        homefront = new HomefrontDirector(source, foundations.Content, foundations.Scheduler, foundations.Events, catalog, dungeons, solarSystems, anchors,
            new NpcSelector(npcAuthority), new SpaceDungeonNpcs(space), new HomefrontSpace(space, containers, characterSessions, () => abyssalCatalog),
            message => Console.Error.WriteLine($"eve-host: {message}"))
        {
            GroupRewards = groupRewards,
            GateRadii = gateRadii,
            PayAsync = async (connection, transaction, payment, token) =>
            {
                var settlement = await economyWallets.AdjustAsync(connection, transaction, new Eve.Wallet.WalletAccount(payment.CharacterId), payment.Amount,
                    payment.CorporationId, GroupRewardRefType, "DESC: " + System.Text.Json.JsonSerializer.Serialize(payment.Reason),
                    payment.AtMs, payment.OperationKey, HomefrontDirector.Kind, token,
                    referenceId: payment.SolarSystemId);
                return () => economyWallets.AnnounceSettlements(settlement);
            },
            FleetOfAsync = (characterId, token) => space.FleetIdOfAsync?.Invoke(characterId, token) ?? Task.FromResult<long?>(null),
            ForbidsSuspectActAsync = async (characterId, token) => await crimewatchStore.SafetyOfAsync(characterId, token) == SafetyLevel.Full,
            FlagSuspectAsync = async (characterId, system, token) =>
            {
                await using (var connection = await source.OpenConnectionAsync(token))
                await using (var transaction = await connection.BeginTransactionAsync(token))
                {
                    await crimewatchStore.FlagAsSuspectAsync(connection, transaction, characterId, system, now(), token);
                    await transaction.CommitAsync(token);
                }
                await crimewatchRuntime.SyncAsync(characterId, token);
            },
        };
        space.HomefrontRepairInstance = homefront.RepairInstance;
        await homefront.AttachAsync();
        if (space.NpcWrecks is { } wrecks)
            wrecks.CargoOf = homefront.CargoOfAsync;
        homefrontAnomalies = new HomefrontAnomalies(homefront, catalog, dungeons, gateRadii, containers.PlaceAccelerationGateAsync);
    }

    /// <summary>The rooms with gates that are in space: those of the running dungeons and those of the Homefront operations.</summary>
    private async Task<IReadOnlyList<DungeonPocket>> GatedPocketsAsync(CancellationToken cancellationToken) =>
        [.. await dungeonWavesDirector!.ActivePocketsAsync(cancellationToken), .. homefront is { } operations ? await operations.PocketsAsync(cancellationToken) : []];

    private async Task<IReadOnlySet<string>> ClearedRoomsAsync(long instanceId, CancellationToken cancellationToken) =>
        (homefront is { } operations ? await operations.OpenRoomsAsync(instanceId, cancellationToken) : null)
            ?? await dungeonWavesDirector!.ClearedRoomKeysAsync(instanceId, cancellationToken);

    /// <summary>The sites with gates the anomaly list shows, in a system (0: in every system).</summary>
    private async Task<IReadOnlyList<System.Text.Json.Nodes.JsonObject>> ReadGatedSitesAsync(long system, CancellationToken cancellationToken) =>
        [.. fwComplexAnomalies is { } complexes ? await complexes.ReadAsync(system, cancellationToken) : [],
            .. homefrontAnomalies is { } operations ? await operations.ReadAsync(system, cancellationToken) : []];

    private async Task<AnomalyWarpTarget?> ResolveGatedSiteAsync(int system, long siteId, string? targetCode, CancellationToken cancellationToken) =>
        (fwComplexAnomalies is { } complexes ? await complexes.ResolveAsync(system, siteId, targetCode, cancellationToken) : null)
            ?? (homefrontAnomalies is { } operations ? await operations.ResolveAsync(system, siteId, targetCode, cancellationToken) : null);

    private async Task<IReadOnlyDictionary<long, long>> DungeonNameIdsAsync(CancellationToken cancellationToken) =>
        (await dungeonReadModel.ReadEditorCatalogAsync(cancellationToken)).Dungeons
            .Where(dungeon => dungeon.DungeonNameId is > 0)
            .ToDictionary(dungeon => dungeon.DungeonId, dungeon => dungeon.DungeonNameId!.Value);
}
