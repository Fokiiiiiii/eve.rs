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
    private Eve.Services.Station.TradeMgrService? tradeMgrService;

    private Eve.Services.Station.TradeMgrService TradeMgrService =>
        tradeMgrService ??= new Eve.Services.Station.TradeMgrService(characterSessions, tradeAuthority, itemTypes, stations, now);

    /// <summary>Stations, trade, development indices and eject.</summary>
    private IReadOnlyList<IService> StationRpc() =>
    [
            new StationService(stations, characters, online, now, sovereigntyReadModel.ReadAllianceSystemsAsync, officeManager: officeManager, beginObserverGuestLedgerSeed: stationGuestLedger.BeginObserverGuestLedgerSeed, characterSessions: characterSessions, allAllianceSystems: sovereigntyReadModel.ReadAllAllianceSystemsAsync, solarSystems: solarSystems),
            TradeMgrService,
            new Eve.Services.Station.ReprocessingService(source, items, itemTypes, stations, new Eve.Services.Station.SdeReprocessingData(sde, adjustedPrices), foundations.Relations, skills, economyWallets, wallets, characters, dogma, now,
                corporations, corporationOfficeStore, structureStore,
                (characterId, structureId, token) => structureDirectoryReadModel.CharacterHasServiceAsync(
                    characterId, structureId, Eve.Structures.StructureServiceIds.Reprocessing, token), solarSystems,
                async (characterId, structureId, token) =>
                    await structureDirectoryReadModel.CharacterGetServiceAsync(
                        characterId, structureId, Eve.Structures.StructureServiceIds.Reprocessing, token) switch
                    {
                        PyReal real when double.IsFinite(real.Value) => real.Value,
                        PyInt integer => integer.Value,
                        PyLong integer => integer.Value,
                        _ => null,
                    }, ships, (changes, actor) => marketInventoryBroker.NotifyCorporationHangarObserversAsync(changes, actor),
                    expertSystems: clusterOptions.ExpertSystemsEnabled ? expertSystems : null),
            new Eve.Services.Station.RepairService(source, items, itemTypes, stations, dogma, modules, adjustedPrices, economyWallets, wallets, now, structureStore,
                (characterId, structureId, token) => structureDirectoryReadModel.CharacterHasSettingAsync(characterId, structureId, 19, token),
                async (characterId, shipId, token) =>
                    await ships.LoadAfterTrainingSettledAsync(characterId, token) is { } snapshot && snapshot.Ship.Id == shipId
                        ? snapshot.World.Attributes(shipId)
                        : null),
            new Eve.Host.DevIndexManagerRpcService(sovereigntyReadModel.ReadAllDevelopmentIndicesAsync, sovereigntyReadModel.ReadDevelopmentIndicesForSystemAsync),
            new Eve.Host.EjectRpcService(spaceContainers is { } ejectSpace
                ? (call, sourceId, itemId, cancellationToken) => new ValueTask(
                    ejectSpace.LaunchShipOrContainerFromWreckOrContainerAsync(call.Session, sourceId, itemId, cancellationToken))
                : null),
    ];
}
