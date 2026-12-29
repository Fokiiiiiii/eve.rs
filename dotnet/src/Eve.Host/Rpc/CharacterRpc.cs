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
    private HomeStationResolver CreateHomeStationResolver() => new(
        (characterId, token) => characters.GetAsync(characterId, token), stations, catalog,
        ReadHomeStationStructureAsync, ReadHomeStationOfficeLocationsAsync);

    /// <summary>Skills, the character manager, and the online status of characters.</summary>
    private IReadOnlyList<IService> CharacterRpc()
    {
        var homeStations = CreateHomeStationResolver();
        if (spaceSessions is { } space)
            space.ResolvePodHomeAsync = async (character, token) =>
                await homeStations.ResolveHomeAsync(character, token) is { } location
                    ? new HomePlace(location.Id, location.SolarSystemId, location.ConstellationId, location.RegionId,
                        IsStructure: stations.Get(location.Id) is null)
                    : null;
        var globalAssetsInventory = HostInventoryServiceFactory.CreateInvBroker(
            items,
            itemTypes,
            stations,
            ships,
            dogma,
            now,
            spaceContainers,
            spaceDrones,
            corporations,
            characterEntryHooks,
            controlledStructureInventory: structureControlReadModel.InventoryAsync,
            officeStore: corporationOfficeStore,
            dockableAssetLocation: async (structureId, token) =>
            {
                if (await ReadHomeStationStructureAsync(structureId, token) is not { Location: { } location })
                    return null;
                return new DockableAssetLocation(location.Id, location.SolarSystemId, location.TypeId);
            },
            crystalDamage: async (itemIds, token) => (await items.GetManyAsync(itemIds, token))
                .ToDictionary(item => item.Id, Eve.Ships.CrystalDamageState.DamageOf),
            characterSessions: characterSessions);
        return [
            new SkillMgr2Service(),
            skillHandler,
            expertSystemMgr,
            new AlphaInjectorMgrService(skills, skillCatalog),
            new CharMgrService(
                characters,
                homeStations,
                charMgrReadModel.ReadRecentShipKillmailPageAsync,
                charMgrReadModel.ReadCharacterDescriptionAsync,
                charMgrReadModel.WriteCharacterDescriptionAsync,
                ReadCharacterSecurityStatusAsync,
                charMgrReadModel.ReadAsync,
                charMgrReadModel.UpdateAsync,
                charMgrReadModel.WriteActivityStatusAsync,
                charMgrReadModel.WriteLogSettingsAsync,
                async (characterId, token) => (await corporations.MemberAsync(characterId, token))?.StartedMs,
                async (memberCharacters, token) =>
                {
                    var corporationIds = memberCharacters
                        .Select(character => character.CorporationId)
                        .Where(id => id > 0)
                        .Distinct()
                        .ToArray();
                    var corporationsById = (await corporations.GetManyAsync(corporationIds, token))
                        .ToDictionary(corporation => corporation.Id);
                    var characterState = await ReadGameStoreTableAsync("characters", token);
                    return memberCharacters.ToDictionary(character => character.Id, character =>
                    {
                        var corporation = corporationsById.GetValueOrDefault(character.CorporationId);
                        var key = character.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        var row = characterState[key] as JsonObject;
                        var warFactionId = CharMgrJsonLong(row?["warFactionID"] ?? row?["militiaFactionID"]);
                        return new Eve.Services.CharacterInfo.CharMgrOrganizationInfo(
                            character.CorporationId,
                            character.AllianceId ?? corporation?.AllianceId ?? 0,
                            Math.Max(0, warFactionId));
                    });
                },
                async (characterId, token) => await characters.PaperdollStateAsync(characterId, token),
                globalAssetsInventoryCall: call => ((IService)globalAssetsInventory).CallAsync(call),
                readBalance: async (characterId, token) => (await wallets.GetAsync(characterId, token))?.Isk,
                canReadPrivateCorporationMemberInfo: async (characterId, corporationId, token) =>
                    await corporations.HasRoleAsync(characterId, corporationId, Eve.Corporations.CorporationRoles.Director, token)
                    || await corporations.HasRoleAsync(characterId, corporationId, Eve.Corporations.CorporationRoles.PersonnelManager, token),
                readMilitiaFactionId: async (character, token) =>
                {
                    if (character.DirectFactionId is { } direct && direct > 0)
                        return direct;
                    var corporation = await corporations.GetAsync(character.CorporationId, token);
                    if (corporation is null || corporation.IsNpc)
                        return null;
                    var corporationFactionId = await factionWarfare.FactionOfAsync(
                        Eve.FactionWarfare.FwStore.CorporationKind, corporation.Id, now(), token);
                    if (corporationFactionId > 0)
                        return corporationFactionId;
                    if (corporation.AllianceId is not { } allianceId || allianceId <= 0)
                        return null;
                    var allianceFactionId = await factionWarfare.FactionOfAsync(
                        Eve.FactionWarfare.FwStore.AllianceKind, allianceId, now(), token);
                    return allianceFactionId > 0 ? allianceFactionId : null;
                },
                readContactList: charMgrReadModel.ReadContactListAsync,
                readOwnerNote: charMgrReadModel.ReadOwnerNoteAsync,
                watchlistEntryAdded: (owner, observer) => onlineStatusNotifications?.WatchAdded(owner, observer))
            {
                ApproveContactNotificationCostAsync = async (call, recipient, token) =>
                    (await ApprovePlayerContactCostsAsync(call, [recipient], many: false, token)).Sum(charge => charge.Cost),
                WritePricedContactNotificationAsync = async (call, recipient, type, level, message, cost, token) =>
                {
                    var mailbox = notificationMailbox ?? throw new InvalidOperationException("The notifications mailbox is wired before character RPCs.");
                    var sender = call.Session.CharacterId!.Value;
                    var key = PlayerContactOperationKey("contact", call);
                    await mailbox.WriteNotificationsAsync(sender, type, 9, [recipient], key,
                        new JsonObject { ["level"] = level, ["message"] = message }, token,
                        charge: cost > 0
                            ? (connection, transaction, ct) => ChargePlayerContactCostsAsync(connection, transaction,
                                sender, [(recipient, cost)], key, ct)
                            : null);
                },
            },
            new Eve.Services.CharacterInfo.HomeStationService(
                homeStations,
                characters.TryChangeHomeStationAsync,
                characters.ResetRemoteHomeStationChangeTimeAsync,
                () => DateTimeOffset.FromUnixTimeMilliseconds(now()).ToFileTime(),
                DestroyDockedCloneAsync),
            new Eve.Services.CharacterInfo.OnlineStatusService(characterSessions, ReadWatchlistAsync),
            new ClientStatLoggerRpcService(),
        ];
    }

    private async Task DestroyDockedCloneAsync(ServiceCall call, Character character, HomeStationLocation home,
        long originId, long capsuleId)
    {
        var token = call.Cancellation;
        var session = call.Session;
        var oldStation = session.GetInt("stationid") ?? 0;
        var oldStructure = session.GetInt("structureid") ?? 0;
        var homeIsStructure = stations.Get(home.Id) is null;
        if (catalog.Race(character.RaceId)?.ShipTypeId is not { } rookie ||
            (homeIsStructure && !await StructureDockingAllowedAsync(character.Id, home.Id, token)))
            throw HomeStationService.SelfDestructError(SelfDestructCloneError.Unavailable);

        var capsule = await items.GetAsync(capsuleId, token);
        if (capsule is null || capsule.OwnerId != character.Id || capsule.LocationId != originId ||
            capsule.Flag != ItemFlags.Hangar)
            throw HomeStationService.SelfDestructError(SelfDestructCloneError.NotDocked);
        await dogma.EnsureTypesAsync([capsule.TypeId, rookie], token);
        if (dogma.Type(capsule.TypeId)?.GroupId != CharacterShips.CapsuleGroupId)
            throw HomeStationService.SelfDestructError(SelfDestructCloneError.NotInCapsule);

        var death = await ships.DestroyDockedCapsuleAsync(character.Id, capsuleId, originId, rookie,
            new HomePlace(home.Id, home.SolarSystemId, home.ConstellationId, home.RegionId, IsStructure: homeIsStructure),
            character.HomeStationId, token, (connection, transaction, loss, cancellation) => loss.Implants.Count == 0
                ? Task.CompletedTask
                : PublishCloneLossAsync(connection, transaction, new CloneLoss(character.Id, character.Id, loss.Capsule.Id,
                    loss.Implants.Select(implant => implant.TypeId).Order().ToArray()), cancellation));
        if (death is null)
            throw HomeStationService.SelfDestructError(SelfDestructCloneError.Unavailable);

        // Detach the old bindings before the client can bind its new hangar and ship.
        var releases = spaceSessions?.ReleasePodBindingsAsync(session, notify: true) ?? Task.CompletedTask;
        void TellChange(ItemChanged change) =>
            Eve.Services.Ships.ShipNotifications.SendItemChange(session, change,
                item => Eve.Services.Dogma.DogmaInfo.RowOf(item, dogma.Type(item.TypeId)));
        foreach (var lost in death.Held.Concat(death.Implants).Append(death.Capsule))
            TellChange(new ItemChanged(lost with { LocationId = CharacterShips.JunkLocation }, lost.LocationId, lost.Flag, lost.Quantity));
        TellChange(new ItemChanged(death.Ship, 0, death.Ship.Flag, 0));
        CharacterSessionRelocation.Docked(session, home.Id, home.SolarSystemId, home.ConstellationId, home.RegionId,
            death.Ship.Id, isStructure: homeIsStructure);
        jumpCloneSpace.DockedLocationChanged?.Invoke(session, oldStation, oldStructure);
        foreach (var item in death.Modules)
            TellChange(new ItemChanged(item, 0, item.Flag, 0));
        if (death.Implants.Count > 0)
        {
            session.SendNotification("OnServerImplantsChanged", "clientID", new PyList([]));
            session.SendNotification("OnJumpCloneCacheInvalidated", "clientID");
            await announcer.AnnounceLearningChangedAsync(character.Id, death.Training);
        }
        await releases;
        if (death.Implants.Count > 0)
            foundations.Events.Wake();
    }

    private const string CloneLostTopic = "character.jump_clone_lost";

    private sealed record CloneLoss(long CharacterId, long DestroyerId, long CloneId, int[] ImplantTypeIds, long StructureId = 0);

    private Task PublishCloneLossAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CloneLoss loss, CancellationToken token) =>
        foundations.Events.PublishInTransactionAsync(connection, transaction, CloneLostTopic, loss,
            $"jump-clone-lost:{loss.CharacterId}:{loss.CloneId}", token);

    private async Task<Eve.Services.CharacterInfo.HomeStationStructure?> ReadHomeStationStructureAsync(
        long structureId,
        CancellationToken cancellationToken)
    {
        if (structureId <= 0)
            return null;
        var rows = await structureStore.ReadHomeStationRowsAsync([structureId], cancellationToken);
        return HomeStationStructureOf(structureId, rows.GetValueOrDefault(structureId));
    }

    private HomeStationStructure? HomeStationStructureOf(long structureId, JsonObject? row)
    {
        if (row is null || !PersistenceStructureDirectoryReadModel.IsPersistentlyDeployedStructure(row, structureId))
            return null;

        var rawTypeId = CharMgrJsonLong(row["typeID"]);
        var rawSystemId = CharMgrJsonLong(row["solarSystemID"]);
        var ownerId = CharMgrJsonLong(row["ownerID"] ?? row["ownerCorpID"] ?? row["corporationID"]);
        if (rawTypeId is <= 0 or > int.MaxValue || rawSystemId is <= 0 or > int.MaxValue || ownerId <= 0 ||
            solarSystems.Get((int)rawSystemId) is not { } system)
            return null;

        var name = Text(row["itemName"] ?? row["name"] ?? row["structureName"]);
        var location = new Eve.Services.CharacterInfo.HomeStationLocation(
            structureId, (int)rawTypeId, name, (int)rawSystemId, system.ConstellationId, system.RegionId, ownerId, false);
        return new Eve.Services.CharacterInfo.HomeStationStructure(location, true, false);

        static string? Text(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    private async Task<IReadOnlyList<Eve.Services.CharacterInfo.HomeStationLocation>> ReadHomeStationOfficeLocationsAsync(
        Character character,
        CancellationToken cancellationToken)
    {
        var offices = await corporationOfficeStore.ForCorporationAsync(character.CorporationId, cancellationToken);
        var locations = new List<Eve.Services.CharacterInfo.HomeStationLocation>();
        var officeIds = offices.Select(office => office.StationId).Distinct().ToArray();
        var structures = await structureStore.ReadHomeStationRowsAsync(
            officeIds.Where(id => id > 0 && stations.Get(id) is null).ToArray(), cancellationToken);
        foreach (var stationId in officeIds)
        {
            if (stations.Get(stationId) is { } station)
                locations.Add(new(station.Id, station.TypeId, station.Name, station.SolarSystemId,
                    station.ConstellationId, station.RegionId, station.OwnerId, false));
            else if (HomeStationStructureOf(stationId, structures.GetValueOrDefault(stationId)) is { Location: { } location })
                locations.Add(location);
        }
        return locations;
    }
}
