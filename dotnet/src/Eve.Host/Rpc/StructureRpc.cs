using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Structures;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    /// <summary>Structures: directory, moon extractions, travel, control, asset safety, settings and skyhooks.</summary>
    private async Task<JsonObject?> ReadMoonExtractionsAsync() => await moonExtractionStore.ReadLegacyAsync();

    internal static StructureTravelRpcService CreateStructureJumpBridgeTravelService(
        NpgsqlDataSource database,
        StructureStore structures,
        PgItemStore items,
        DogmaStatic dogma,
        PersistenceStructureDirectoryReadModel directory,
        SpaceSessions? space,
        SolarSystemCatalog systems,
        WalletTransactions wallets,
        Eve.Events.EventBus events,
        Func<long> now,
        Eve.Scheduler.DurableScheduler scheduler,
        Func<long, CancellationToken, Task<long?>>? fuelReturnStation = null,
        Func<CancellationToken, Task<SdeTypeList?>>? readShipRestrictions = null,
        Lazy<Task<double[]?>>? zoneMultipliers = null,
        Func<long, CancellationToken, Task<int?>>? readCapitalSystem = null)
    {
        var travel = new StructureJumpBridgeTravel(database, structures, items, dogma, directory, space, systems,
            wallets, events, scheduler, fuelReturnStation, readShipRestrictions, zoneMultipliers, readCapitalSystem);
        travel.RegisterRecovery();
        return new("structureJumpBridgeMgr", travel.TravelAsync,
            jumpBridgeDestination: directory.GetJbStructureDestinationAsync,
            linkedStructure: directory.GetLinkedStructureAsync);
    }

    private async Task<SdeTypeList?> ReadAnsiblexShipRestrictionsAsync(CancellationToken token)
    {
        // The V24.02 Ansiblex component uses this exclusion list. The V24.01 SDE has no such list.
        const int restrictionListId = 1000;
        var rows = await sde.ReadAsync("typeLists", [restrictionListId], token);
        return rows.SingleOrDefault() is { } list ? SdeTypeList.Of(list.Doc) : null;
    }

    private readonly Lazy<Task<double[]?>> ansiblexZoneMultipliers = new(() =>
        ClientStaticData.JumpBridgeZoneMultipliersAsync(Environment.GetEnvironmentVariable(ClientStaticData.DirectoryVariable)));

    private async Task<int?> ReadAnsiblexCapitalSystemAsync(long allianceId, CancellationToken token)
    {
        var sovereignSystems = await ReadAllianceSovSnapshotAsync(allianceId, token);
        var ownership = Eve.Services.Corporations.AllianceRegistryService.CapitalOwnership(sovereignSystems, allianceId);
        var capital = await corporations.AllianceCapitalSystemAsync(allianceId, ownership?.SoleSystemId, token, ownership);
        return capital.CurrentSystemId is { } systemId ? checked((int)systemId) : null;
    }

    private async Task<long?> AnsiblexFuelReturnStationAsync(long corporationId, CancellationToken token) =>
        await corporations.GetAsync(corporationId, token) is { } corporation
            ? stations.Get(corporation.StationId)?.Id
            : null;

    internal static async ValueTask<bool> CanJettisonStructureFuelAsync(
        Eve.Corporations.CorporationStore corporations, long characterId, long corporationId, CancellationToken token)
    {
        var member = await corporations.MemberAsync(characterId, token);
        return member?.CorporationId == corporationId &&
            (await corporations.HasRoleAsync(characterId, corporationId, Eve.Corporations.CorporationRoles.StationManager, token) ||
             await corporations.HasRoleAsync(characterId, corporationId, Eve.Corporations.CorporationRoles.StarbaseCaretaker, token));
    }

    private ValueTask JettisonStructureFuelAsync(ServiceCall call, long structureId, IReadOnlyList<long> itemIds)
    {
        if (sim is null)
            throw new InvalidOperationException("The simulation provider for structure fuel jettison is missing.");
        var backend = new StructureFuelJettisonBackend(source, structureStore, items, dogma, sim, spaceItemStore,
            foundations.Events,
            (characterId, corporationId, token) => CanJettisonStructureFuelAsync(corporations, characterId, corporationId, token), now,
            message => Console.Error.WriteLine($"eve-host: structure fuel jettison: {message}"));
        return backend.JettisonAsync(call, structureId, itemIds);
    }

    private IReadOnlyList<IService> StructureRpc() =>
    [
            new Eve.Services.Core.StructureDirectoryService(structureDirectoryReadModel),
            new Eve.Services.Core.StructureMonikerService(JettisonStructureFuelAsync, now),
            // Mutation needs structure-control/drill authority and the space timer/settlement backend.
            new Eve.Services.Core.MoonExtractionsRpcService(
                readState: ReadMoonExtractionsAsync,
                mutationBackend: call => structureMoon.CallAsync(call),
                readAccess: structureMoon.ValidateReadAccessAsync),
            new Eve.Services.Space.AutoMoonMiningRpcService(
                ReadAutoMoonMiningDetailsAsync,
                ReadAutoMoonMiningCycleOutputAsync),
            CreateStructureJumpBridgeTravelService(source, structureStore, items, dogma,
                structureDirectoryReadModel, spaceSessions, solarSystems, economyWallets,
                foundations.Events, now, foundations.Scheduler, AnsiblexFuelReturnStationAsync,
                ReadAnsiblexShipRestrictionsAsync, ansiblexZoneMultipliers, ReadAnsiblexCapitalSystemAsync),
            new Eve.Services.Core.StructureRpcService("structureCargoDelivery", structureRpcCallbacks),
            new Eve.Services.Core.StructureRpcService("structureCompressionMgr", structureRpcCallbacks),
            new Eve.Services.Core.StructureRpcService("structureControl", structureRpcCallbacks),
            new Eve.Services.Core.StructureRpcService("structureDeliveries", structureRpcCallbacks),
            new Eve.Services.Core.StructureRpcService("structureDeployment", structureRpcCallbacks),
            new Eve.Services.Core.StructureRpcService("structureDocking", structureRpcCallbacks),
            new Eve.Services.Core.StructureRpcService("structureHangarViewMgr", structureRpcCallbacks),
            new Eve.Services.Core.StructureRpcService("structureProfiles", structureRpcCallbacks),
            new Eve.Services.Core.StructureRpcService("structureVulnerability", structureRpcCallbacks),
            new Eve.Services.Core.StructureAssetSafetyService(structureAssetSafetyReadModel, NotifyAssetSafetyOwner),
            structureSettingsService,
            skyhookResourceMgrService,
    ];
}
