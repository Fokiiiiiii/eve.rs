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
    private async Task<IReadOnlySet<long>> ReadOfficeItemVisibilityAsync(
        ClientSession session, IReadOnlyList<Item> candidates, CancellationToken token)
    {
        var visible = new HashSet<long>();
        var corporationId = session.GetInt("corporationID") ?? session.GetInt("corpid") ?? 0;
        if (session.CharacterId is not { } characterId || session.DockedLocationId is not { } locationId ||
            corporationId <= 0 ||
            await corporationOfficeStore.ActiveAtStationAsync(corporationId, locationId, token) is not { } office)
            return visible;

        var authorize = HostInventoryServiceFactory.HangarAccessOf(corporations);
        foreach (var division in candidates.Where(item => item.OwnerId == corporationId &&
                     office.HoldsLocation(item.LocationId) && ItemFlags.IsCorporationHangar(item.Flag)).GroupBy(item => item.Flag))
        {
            if (await authorize(characterId, corporationId, locationId, division.Key, CorporationHangarOperation.Query, token))
                visible.UnionWith(division.Select(item => item.Id));
        }
        return visible;
    }

    /// <summary>Character select, lookup, security, faction warfare, fighters, ess and resource services, ship kill counter.</summary>
    /// <summary>The fighter provider: a pilot that enters space takes up the squadrons its character has out there (a restart leaves them in space).</summary>
    private Eve.Services.Space.SpaceFighters FighterProvider()
    {
        var fighters = new Eve.Services.Space.SpaceFighters(sim, ships, dogma, session => spaceSessions?.IsStructureObserver(session) == true
            ? (int?)session.GetInt("structureControlSystemId") : spaceSessions?.SolarSystemOf(session), message => Console.Error.WriteLine($"eve-host: fighters: {message}"),
            systemId => spaceSessions?.SecurityOfSystem(systemId), session => spaceSessions?.RequirePublicMoveSettled(session), characterSessions.Of,
            structureHostOf: StructureFighterHostOf, structureRecoveryOf: StructureFighterRecoveryOf,
            sessionOfStructure: id => spaceSessions?.StructureFighterPilotOf(id),
            prepareFlightDogma: spaceSessions is null ? null : spaceSessions.PrepareFlownShipDogmaAsync);
        if (spaceSessions is not null)
        {
            spaceSessions.PilotEntered = fighters.RebuildAsync;
            spaceSessions.StructureFightersEntered = fighters.RebuildAsync;
            spaceSessions.StructureDamageFighterOwnerOf = fighters.DamageOwnerOf;
            spaceSessions.TournamentFighterFlightsOf = fighters.TournamentFlights;
        }
        return fighters;
    }

    private FighterHostResolver? StructureFighterHostOf(ClientSession session)
    {
        if (session.GetInt("shipid") is not { } structureId
            || session.GetInt("structureid") != structureId && spaceSessions?.IsStructureObserver(session) != true)
            return null;
        return async (connection, transaction, token) =>
        {
            if (session.IsClosed || session.CharacterId is not { } characterId || session.GetInt("shipid") != structureId
                || session.GetInt("structureid") != structureId || spaceSessions?.IsStructureObserver(session) != true)
                return null;
            var structure = await structureStore.GetAsync(connection, transaction, structureId, true, token);
            if (structure is null || structure.Snapshot.DestroyedMs > 0 || structure.OwnerCorporationId <= 0
                || (session.GetInt("corpid") ?? session.GetInt("corporationID")) != structure.OwnerCorporationId)
                return null;
            var pilot = await structurePilots.GetBySessionAsync(connection, transaction, session.SessionId, token, forUpdate: true);
            if (pilot is null || pilot.CharacterId != characterId || pilot.StructureId != structureId
                || pilot.Version != session.GetInt("structureControlLeaseGeneration"))
                return null;
            if (await ships.LoadAsync(characterId, token) is not { } personal
                || await structureControlReadModel.DogmaAsync(session, personal, token) is not { } snapshot)
                return null;

            return new FighterHost(structureId, structure.OwnerCorporationId, structure.SolarSystemId,
                attribute => snapshot.World.Get(structureId, attribute),
                CharacterShips.StructureFighterBayCapacity(dogma, structure.TypeId), IsStructure: true, Snapshot: snapshot,
                CanLaunch: structure.Snapshot.Upkeep == Eve.Structures.UpkeepState.FullPower);
        };
    }

    private FighterHostResolver StructureFighterRecoveryOf(long structureId, long ownerId, int system) =>
        async (connection, transaction, token) =>
        {
            var structure = await structureStore.GetAsync(connection, transaction, structureId, true, token);
            return structure is { Snapshot.DestroyedMs: 0 } && structure.OwnerCorporationId == ownerId
                && structure.SolarSystemId == system
                ? new FighterHost(structureId, ownerId, system, _ => 0, 0, IsStructure: true)
                : null;
        };

    /// <summary>The clone grades the multi-login check reads: the same stored subscription state as every other answer.</summary>
    private SubscriptionMgrService? _cloneGradeSource;

    private SubscriptionMgrService CloneGradeSource => _cloneGradeSource ??= new SubscriptionMgrService(omega);

    private PersistenceLookupDirectory? _lookupDirectory;

    private PersistenceLookupDirectory LookupDirectory =>
        _lookupDirectory ??= new PersistenceLookupDirectory(characters, corporations, sde, stations, ReadWarEligibilityBatchAsync);

    /// <summary>
    /// Who is in each solar system now. The cap is <c>EVE_SYSTEM_POPULATION_CAP</c> characters per system (a positive
    /// whole number), or <see cref="SystemPopulation.DefaultCapacity"/>.
    /// </summary>
    private SystemPopulation? _systemPopulation;

    private Eve.Services.Corporations.WarsInfoMgrService? _warsInfoMgrService;

    private Eve.Services.Corporations.WarsInfoMgrService CharacterWarsInfo =>
        _warsInfoMgrService ??= new Eve.Services.Corporations.WarsInfoMgrService(foundations.Relations, now);

    private SystemPopulation SystemPopulationModel => _systemPopulation ??= new SystemPopulation(
        characterSessions, solarSystems,
        int.TryParse(Environment.GetEnvironmentVariable("EVE_SYSTEM_POPULATION_CAP"), out var cap) && cap > 0
            ? cap
            : SystemPopulation.DefaultCapacity);

    private HostCharacterDeletionPurge CreateCharacterDeletionPurge()
    {
        var privateState = new CharacterPrivateStatePurge(mailCache,
            Environment.GetEnvironmentVariable("EVE_AGENTS_SCHEMA") ?? Eve.Agents.AgentMissionStore.DefaultSchema,
            Environment.GetEnvironmentVariable("EVE_BOOKMARKS_SCHEMA") ?? Eve.Bookmarks.BookmarkStore.DefaultSchema,
            Environment.GetEnvironmentVariable("EVE_SPACE_SCHEMA") ?? Eve.Ships.PgProbeStore.DefaultSchema,
            Environment.GetEnvironmentVariable("EVE_SKILLS_SCHEMA") ?? Eve.Skills.PgSkillStore.DefaultSchema,
            Environment.GetEnvironmentVariable("EVE_CHARACTERS_SCHEMA") ?? Eve.Characters.PgCharacterStore.DefaultSchema);
        foundations.Events.Subscribe(CharacterBiomassEvents.PrivateStateTopic, [CharacterBiomassEvents.PrivateStateTopic],
            (context, token) => privateState.PurgeGameStoreAsync(context.Event.Payload<CharacterBiomassPrivateState>()!.CharacterId, token),
            Eve.Events.StartAt.Beginning);
        return new HostCharacterDeletionPurge(source, items, skills, characters, fittingSchema,
            async (corporationId, token) => await corporations.GetAsync(corporationId, token) is { IsNpc: true },
            privateState, corporationOfficeStore, economyWallets, foundations.Events,
            (connection, transaction, corporationId, token) =>
                corporations.ActiveMemberCharacterIdsAsync(connection, transaction, corporationId, token),
            async (connection, transaction, characterId, token) =>
            {
                await marketTrading.CloseOfDeletedPilotAsync(connection, transaction, characterId, token);
                if (raffles is not null)
                    await raffles.EndOfOwnerAsync(connection, transaction, characterId, now(), token);
            });
    }

    private IReadOnlyList<IService> CoreRpc(RWManagerService resourceWars) =>
    [
            new CharUnboundMgrService(
                accounts, characters, items, training, wallets, creation, catalog, online, characterEntryHooks, Random.Shared,
                newCharacterExperienceMode == "tutorial",
                sendWelcomeMailAsync: SendNewCharacterWelcomeMailAsync,
                unreadMailCount: ReadUnreadMailCount,
                securityStatusOf: securityStatusOf,
                population: SystemPopulationModel,
                deletionPurge: CreateCharacterDeletionPurge(),
                isCorporationCeo: async (characterId, corporationId, cancellationToken) =>
                    await corporations.GetAsync(corporationId, cancellationToken) is { IsNpc: false, Deleted: false } corporation &&
                    corporation.CeoId == characterId,
                readCharacterSelectionWarsAsync: async (selectedCharacters, cancellationToken) =>
                    await CharacterWarsInfo.GetCharacterSelectionWarsAsync(
                        [.. selectedCharacters.Select(character => (character.Id, character.CorporationId, character.AllianceId))], cancellationToken),
                warFactionOfAsync: WarFactionOfAsync,
                announceSubscriptionTime: CloneGradeSource.AnnounceSubscriptionTime,
                readActiveTrainingSlots: storeRuntime.GetActiveSlotsAsync,
                readSelectionLocation: spaceSessions is { } space ? space.ReadSelectionLocationAsync : null),
            new MultiLoginBlockerService(session => CloneGradeSource.CloneGradeOf(session.Get("userid"))),
            new PopulationCapService(characters, SystemPopulationModel, items.GetAsync,
                async (character, system, token) =>
                {
                    if (characterSessions.Of(character.Id) is not null)
                        return false;
                    var gate = system.Gates.FirstOrDefault();
                    var move = await ships.RelocateAsync(character.Id, system.Id, system.ConstellationId, system.RegionId, token,
                        character, gate is null ? null : (gate.X, gate.Y, gate.Z, gate.Radius));
                    return move.Moved is not null;
                }),
            new Eve.Services.CharacterInfo.ConfigService(characters, corporations, stations, solarSystems,
                ct => market.LatestAverageSalesAsync(ct), items, dogma,
                agentOwners: agentOwnerById,
                readAdjustedPrices: adjustedPrices.GetAllAsync,
                readStructureNames: async (ids, cancellationToken) =>
                {
                    var structures = await structureStore.SearchNamesAsync(cancellationToken, ids);
                    return structures
                        .Where(entry => !string.IsNullOrWhiteSpace(entry.Name))
                        .ToDictionary(entry => entry.Id, entry => entry.Name);
                },
                readOfficeItemVisibility: ReadOfficeItemVisibilityAsync),
            Eve.Services.Core.CoreServices.CreateLookupService(LookupDirectory),
            new Eve.Services.Core.SearchQueryService(LookupDirectory,
                agentMissionAgentRows.Where(agent => agentOwnerById.ContainsKey(agent.AgentId))
                    .Select(agent => new LookupAgent(agent.AgentId, agentOwnerById[agent.AgentId].Name)).ToArray(),
                async token => (await structureStore.SearchNamesAsync(token))
                    .Select(row => new LookupStructure(row.Id, row.TypeId, row.Name)).ToArray()),
            new Eve.Services.Core.SecurityMgrService(),
            resourceWars,
            new Eve.Services.Core.FwCharacterEnlistmentMgrService(new Eve.Services.Core.FwCharacterEnlistmentRpcCallbacks(
                ReadCharacterStateAsync: async (characterId, cancellationToken) =>
                {
                    var character = await characters.GetAsync(characterId, cancellationToken);
                    return character is null
                        ? null
                        : new Eve.Services.Core.FwCharacterWarfareState(
                            Eve.FactionWarfare.FwFactions.FactionOfMilitiaCorporation(character.CorporationId) > 0 ? null : character.DirectFactionId,
                            character.DirectEnlistmentCooldownFileTime);
                },
                ReadDirectEnlistmentDateAsync: fwCharacterAffiliations.ReadDirectEnlistmentDateAsync,
                ReadCorporationFactionIdAsync: ReadCorporationWarFactionAsync,
                ReadPendingCorporationFactionIdAsync: ReadPendingCorporationWarFactionAsync,
                ReadAllowedFactionsAsync: async (corporationId, cancellationToken) =>
                    await corporations.GetAsync(corporationId, cancellationToken) is { } corporation
                        ? Eve.Services.Corporations.CorporationWire.AllowedEnlistmentFactions(corporation)
                            ?? Eve.FactionWarfare.FwFactions.DirectEnlistment
                        : [],
                SetAllowedFactionsAsync: async (characterId, corporationId, factions, cancellationToken) =>
                    await corporations.SetFactionWarfareAllowedEnlistmentFactionsAsync(characterId, corporationId, factions, cancellationToken),
                SaveCharacterStateAsync: async (characterId, factionId, cooldown, cancellationToken) =>
                    await fwCharacterAffiliations.SaveAsync(characterId, factionId, cooldown, cancellationToken),
                ReadStandingAsync: async (characterId, factionId, cancellationToken) =>
                    await foundations.Relations.ValueAsync("standing", factionId, characterId, 0, cancellationToken: cancellationToken))),
            new Eve.Services.Core.FwVictoryPointMgrService(new Eve.Services.Core.FwVictoryPointRpcCallbacks(VictoryPointStatesAsync), fwVictoryPointCache),
            new Eve.Services.Core.FacWarMgrService(factionWarfare, new Eve.Services.Core.FacWarMgrCallbacks(
                FactionMembersAsync: FactionMembersAsync,
                AffiliationsAsync: AffiliationsAsync,
                ReadCharacterAsync: async (characterId, cancellationToken) =>
                {
                    var character = await characters.GetAsync(characterId, cancellationToken);
                    return character is null
                        ? null
                        : new Eve.Services.Core.FwCharacterWarfareState(character.DirectFactionId, character.DirectEnlistmentCooldownFileTime);
                },
                SaveCharacterAsync: async (characterId, factionId, cooldown, cancellationToken) =>
                    await fwCharacterAffiliations.SaveAsync(characterId, factionId, cooldown, cancellationToken),
                ReadStandingAsync: async (subjectId, factionOrCorporationId, cancellationToken) =>
                    await foundations.Relations.ValueAsync("standing", factionOrCorporationId, subjectId, 0, cancellationToken: cancellationToken),
                CanActAsCorporationDirectorAsync: async (characterId, corporationId, cancellationToken) =>
                    await corporations.HasRoleAsync(characterId, corporationId, Eve.Corporations.CorporationRoles.Director, cancellationToken),
                CanActAsAllianceExecutorDirectorAsync: async (characterId, allianceId, cancellationToken) =>
                    await corporations.CanActAsAllianceExecutorDirectorAsync(characterId, allianceId, cancellationToken),
                ReadWarFactionAsync: WarFactionOfAsync,
                ReadControlBunkerIdAsync: ReadControlBunkerIdAsync,
                PrepareEnlistmentNoticeAsync: PrepareOrganizationEnlistmentNoticeAsync,
                ReadCorporationAllianceEligibilityAsync: ReadCorporationAllianceEligibilityAsync,
                NowMs: now,
                JoinMilitiaCorporationAsync: async (characterId, militiaCorporationId, cancellationToken) =>
                {
                    await corporations.LeaveAsync(characterId, militiaCorporationId, cancellationToken);
                    return true;
                })),
            new Eve.Services.Core.InsurgencySolarsystemService(new Eve.Services.Core.InsurgencySolarsystemRpcCallbacks(ReadInsurgencyCampaignsAsync)),
            new Eve.Services.Core.AlertService(),
            new Eve.Services.Core.FighterMgrService { Provider = FighterProvider() },
            EssMgr,
            new Eve.Services.Space.DynamicResourceCacheMgrService(readSystem: ReadEssSystemAsync, listSystems: ListEssSystemsAsync,
                quadrantOf: EssQuadrantOf, listDbsSystems: ListDynamicBountyMapAsync,
                isEssOnline: (systemId, token) => Ess.IsOnlineAsync(systemId, token)),
            new Eve.Services.Core.ShipKillCounterService(ct => ReadGameStoreTableAsync("shipKillCounters", ct)),
    ];
}
