using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Events;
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
using Eve.Services.Ships;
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
    /// <summary>The offset of a mission dungeon from the pilot's position when it starts (metres): the rule of the eve.rs mission runtime.</summary>
    public const double MissionDungeonOffsetMetres = 20_000;
    private const int AgentMissionStandingEventTypeId = 73;
    private const double ZeroStandingChangeEpsilon = 1e-9;

    /// <summary>The wave director of the dungeons (set by the space composition, which runs first).</summary>
    private Eve.Services.Space.Waves.DungeonWaveDirector? dungeonWavesDirector;

    private const int AgentMissionDeclinedStandingEventTypeId = 75;


    private MissionDungeonRuntime? missionDungeons;

    async Task<JsonObject?> ReadCharacterGameStoreRowAsync(long characterId, CancellationToken cancellationToken)
    {
        if (characterId <= 0) return null;
        var charactersState = await ReadGameStoreTableAsync("characters", cancellationToken);
        return charactersState[characterId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject;
    }

    async Task<(JsonObject? MissionRecord, JsonObject? DungeonState, bool? InActiveDungeon)> ReadMissionTrackerContextAsync(
        long characterId, long agentId, ClientSession session, CancellationToken cancellationToken)
    {
        var missionRecord = await agentMissionService.ReadMissionRecordAsync(characterId, agentId, cancellationToken);
        if (missionRecord is null) return (null, null, false);
        var dungeonState = await ReadGameStoreTableAsync("dungeonRuntimeState", cancellationToken);
        if (spaceSessions is null) return (missionRecord, dungeonState, false);
        var shipId = spaceSessions.ShipIdOf(session);
        if (shipId is not > 0) return (missionRecord, dungeonState, null);
        var position = await spaceSessions.PositionOfAsync(session, shipId.Value, cancellationToken);
        var currentSystemId = position?.SolarSystemId ??
            session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0;
        var active = MissionTrackerGameStoreProjection.IsInActiveMissionDungeon(
            missionRecord,
            dungeonState,
            characterId,
            currentSystemId,
            shipId.Value,
            position?.X,
            position?.Y,
            position?.Z,
            spaceSessions.IsWarping(session));
        return (missionRecord, dungeonState, active);
    }

    async Task<AirNpeCharacterState?> ReadAirNpeCharacterStateAsync(long characterId, CancellationToken cancellationToken)
    {
        var character = await characters.GetAsync(characterId, cancellationToken);
        return character is null ? null : new AirNpeCharacterState(character.TutorialEntryMode, character.AirNpeState);
    }

    async ValueTask<Eve.Services.Core.ShipStanceChange?> SetShipStanceAsync(
        long shipId, int stanceId, long characterId, CancellationToken cancellationToken)
    {
        var ship = await items.GetAsync(shipId, cancellationToken);
        if (ship is null)
            return new(false, ErrorCode: "SHIP_NOT_FOUND");
        if (ship.OwnerId != characterId)
            return new(false, ErrorCode: "SHIP_NOT_OWNED");
        if (!Eve.Services.Core.ShipStanceMgrService.StanceModifiersByShipType.TryGetValue(ship.TypeId, out var stanceTypes))
            return new(false, ErrorCode: "SHIP_STANCE_UNSUPPORTED");
        if (!stanceTypes.TryGetValue(stanceId, out var modifierTypeId))
            return new(false, ErrorCode: "SHIP_STANCE_INVALID");

        await dogma.EnsureTypesAsync([ship.TypeId], cancellationToken);
        var cooldownMs = dogma.Type(ship.TypeId)?.Attributes.GetValueOrDefault(1985, 0d) ?? 0d;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var lockedShip = await items.LockAndGetAsync(connection, transaction, shipId, cancellationToken);
        if (lockedShip is null)
            return new(false, ErrorCode: "SHIP_NOT_FOUND");
        if (lockedShip.OwnerId != characterId)
            return new(false, ErrorCode: "SHIP_NOT_OWNED");
        if (lockedShip.TypeId != ship.TypeId)
            return new(false, ErrorCode: "SHIP_NOT_FOUND");

        var modifiers = await items.LockInLocationAsync(
            connection, transaction, shipId, characterId, Eve.Inventory.ItemFlags.HiddenModifiers,
            stanceTypes.Values.ToArray(), cancellationToken);
        var currentStanceId = modifiers.OrderBy(item => item.Id)
            .Select(item => stanceTypes.FirstOrDefault(pair => pair.Value == item.TypeId).Key)
            .FirstOrDefault(id => id > 0);
        if (currentStanceId <= 0)
            currentStanceId = 1;

        var exactTarget = modifiers.Count == 1 && modifiers[0].TypeId == modifierTypeId;
        var changed = currentStanceId != stanceId;
        var lastSwitchMs = modifiers.Select(ParseShipStanceSwitchTime)
            .Where(value => value.HasValue).Select(value => value!.Value).DefaultIfEmpty().Max();
        if (!changed && exactTarget)
        {
            await transaction.CommitAsync(cancellationToken);
            return new(true, currentStanceId);
        }

        var nowMs = now();
        if (changed && cooldownMs <= 0)
            return new(false, ErrorCode: "SHIP_STANCE_COOLDOWN_UNAVAILABLE");
        if (changed && lastSwitchMs > 0 && nowMs < lastSwitchMs + cooldownMs)
            return new(false, ErrorCode: "SHIP_STANCE_COOLDOWN");

        var snapshot = await ships.LoadShipAsync(characterId, shipId, cancellationToken);
        if (snapshot is not null && spaceSessions is { } space && characterSessions.Of(characterId) is { } pilot)
            await space.PrepareStanceDogmaAsync(pilot, snapshot, cancellationToken);
        await dogma.EnsureTypesAsync([modifierTypeId], cancellationToken);
        foreach (var modifier in modifiers)
            await items.DeleteAsync(connection, transaction, modifier.Id, cancellationToken);
        var switchedAt = changed ? nowMs : lastSwitchMs > 0 ? lastSwitchMs : (long?)null;
        var customInfo = switchedAt is { } timestamp
            ? $"shipStance:{stanceId}:switchedAtMs:{timestamp}"
            : $"shipStance:{stanceId}";
        var modifierId = await items.CreateAsync(connection, transaction,
            new Eve.Inventory.NewItem(modifierTypeId, characterId, shipId,
                Eve.Inventory.ItemFlags.HiddenModifiers, CustomInfo: customInfo), cancellationToken);
        var added = new Item(modifierId, modifierTypeId, characterId, shipId, ItemFlags.HiddenModifiers, 1, false, null, CustomInfo: customInfo);
        IReadOnlyList<DogmaEvent> events = snapshot is null
            ? []
            : CharacterShips.ApplyStanceModifier(snapshot, modifiers.Select(item => item.Id), added);
        await transaction.CommitAsync(cancellationToken);
        return new(true, currentStanceId, Changed: changed, SendFittingChanges: session =>
        {
            ItemRow Row(Item item) => Eve.Services.Dogma.DogmaInfo.RowOf(item, dogma.Type(item.TypeId));
            foreach (var removed in modifiers)
                ShipNotifications.SendItemChange(session, new ItemChanged(removed with { LocationId = CharacterShips.JunkLocation },
                    shipId, removed.Flag, removed.Quantity), Row);
            ShipNotifications.SendItemChange(session, new ItemChanged(added, 0, 0, 0), Row);
            ShipNotifications.SendEvents(session, characterId, shipId, events, Py.FileTimeFromUnixMs(nowMs));
        });
    }

    static long? ParseShipStanceSwitchTime(Eve.Inventory.Item item)
    {
        var parts = item.CustomInfo?.Split(':');
        return parts is { Length: 4 } && parts[0] == "shipStance" && parts[2] == "switchedAtMs" &&
               long.TryParse(parts[3], System.Globalization.NumberStyles.Integer,
                   System.Globalization.CultureInfo.InvariantCulture, out var timestamp) && timestamp >= 0
            ? timestamp
            : null;
    }

    async ValueTask<JsonObject?> ReadKillmailAsync(long killId, CancellationToken cancellationToken)
    {
        var state = await ReadGameStoreTableAsync("killmails", cancellationToken);
        var key = killId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var record = (state["records"] as JsonObject)?[key] as JsonObject;
        return record?.DeepClone() as JsonObject;
    }

    private async Task AgentMissions()
    {
        await LoadClientMissionMessagesAsync();
        // the faction of each NPC corporation (SDE npcCorporations.factionID): the access rule reads the faction standing
        npcFactions = (await sde.ReadAsync("npcCorporations", cancellationToken: CancellationToken.None))
            .Where(row => row.Doc.TryGetProperty("factionID", out var faction) && faction.ValueKind == System.Text.Json.JsonValueKind.Number)
            .ToDictionary(row => row.Key, row => row.Doc.GetProperty("factionID").GetInt64());
        agentMissionAgentById = agentMissionAgentRows.ToDictionary(agent => agent.AgentId);

        agentMissionStatic = await MissionStaticCatalog.LoadAsync(new SdeReader(source, MissionStaticCatalog.DefaultSchema));
        StorylineOffersService = new(agentMissionStore, storylineCounters, agentMissionStatic, IsTradeMission, npcFactions);
        agentMissionAnnouncer = new AgentMissionAnnouncer(agentMissionStore, characterSessions, agentMissionStatic.IsEpicArcStep);
        var epicMissionIds = agentMissionStatic.EpicArcs.SelectMany(arc => arc.Steps.Select(step => step.MissionId)).Distinct().ToArray();
        if (agentMissionStatic.IsLoaded)
        {
            Console.Error.WriteLine($"eve-host: missions: build {agentMissionStatic.Build}, {agentMissionStatic.Missions.Count} missions, {agentMissionStatic.EpicArcs.Count} epic arcs");
            var levelsByProvenance = string.Join(", ", agentMissionStatic.LevelTags.All.GroupBy(tag => tag.Provenance).OrderBy(group => group.Key).Select(group => $"{group.Key} {group.Count()}"));
            Console.Error.WriteLine($"eve-host: missions: level tags {agentMissionStatic.LevelTags.Count} ({levelsByProvenance})");
            var arcsByAvailability = string.Join(", ", agentMissionStatic.EpicArcs.GroupBy(arc => agentMissionStatic.ArcAvailability(arc.ArcId)).OrderBy(group => group.Key).Select(group => $"{group.Key} {group.Count()}"));
            Console.Error.WriteLine($"eve-host: missions: epic arcs {agentMissionStatic.EpicArcs.Count} ({arcsByAvailability}); offered {agentMissionStatic.OfferableEpicArcs.Count}" + (agentMissionStatic.IncludesUnavailableArcs ? " (EVE_MISSION_INCLUDE_UNAVAILABLE_ARCS: every arc is offered)" : " (only in-client-build arcs; EVE_MISSION_INCLUDE_UNAVAILABLE_ARCS=1 offers the rest)"));
            foreach (var (area, reason) in agentMissionStatic.Gaps())
                Console.Error.WriteLine($"eve-host: missions: not answered, {area}: {reason}");
        }
        else
        {
            Console.Error.WriteLine($"eve-host: missions: {agentMissionStatic.UnavailableReason}");
        }
        PersistenceAgentResearch? researchPort = null;
        agentMissionRpcCallbacks = new AgentMissionRpcCallbacks(
            ReadAgents: _ => ValueTask.FromResult<IReadOnlyList<AgentMissionAgentData>>(agentMissionAgentRows),
            ReadDisabledMissions: _ => ValueTask.FromResult(agentMissionStatic.DisabledMissionIds),
            ReadPlausibleMissionIds: (agentId, _) => ValueTask.FromResult(
                agentMissionStatic.PlausibleMissionIds(agentId)),
            ReadEpicArcMessages: _ => ValueTask.FromResult<JsonObject?>(clientEpicArcJournalMaps),
            ReadSolarSystemOfAgent: (agentId, _) => ValueTask.FromResult<long?>(
                agentMissionAgentById.TryGetValue(agentId, out var agent) ? agent.SolarSystemId : null),
            ReadHeldMission: ReadHeldMissionAsync,
            ReadMissionDungeon: ReadMissionDungeonAsync,
            ReadEpicArcHistory: async (characterId, ct) => AgentMissionStoreRecords.EpicHistory(agentMissionStatic,
                await agentMissionStore.ReadTransitionsAsync(characterId, epicMissionIds, ct)),
            AreFleetMates: (viewer, owner, token) => fleetStore.AreFleetMatesAsync(viewer, owner, token),
            IsKnownMissionContent: id => agentMissionStatic.Mission(id) is not null || clientMissionMessages.ContainsKey(id),
            ReadStandingGainsForMission: async (characterId, agentId, missionId, ct) =>
            {
                var mission = agentMissionStatic.Mission(missionId);
                var deltas = new SortedDictionary<long, double>();
                if (mission is null || !agentMissionAgentById.TryGetValue(agentId, out var agent)) return deltas;
                var level = agentMissionStatic.Level(missionId).Level;
                var basic = mission.Reward is null && level is { } tagged
                    ? ApproximateMissionRewardConfiguration.Default.BasicMissionRewardFor(tagged)
                    : null;
                foreach (var owner in AgentMissionStandingRules.PreviewGainsFor(mission, agent, basic, level)
                    .Where(gain => double.IsFinite(gain.Amount) && Math.Abs(gain.Amount) > ZeroStandingChangeEpsilon)
                    .GroupBy(gain => gain.EntityId))
                {
                    var current = await foundations.Relations.ValueAsync(
                        Eve.Relations.RelationKinds.Standing.Name, owner.Key, characterId, 0, cancellationToken: ct);
                    var next = owner.Aggregate(current, (value, gain) => gain.ResultingStanding(value));
                    if (next != current)
                        deltas[owner.Key] = next - current;
                }
                return deltas;
            },
            RemoveOfferFromJournal: async (characterId, agentId, ct) =>
            {
                await agentMissionStore.RemoveOfferAsync(
                    characterId, agentId, DateTimeOffset.UtcNow, ct);
            },
            ReadDungeonShipRestrictions: ReadDungeonShipRestrictionsAsync,
            ReadInfoServiceDetails: async (characterId, agentId, ct) =>
            {
                if (!agentMissionAgentById.TryGetValue(agentId, out var agent)) return null;
                var mission = await agentMissionService.ReadMissionRecordAsync(characterId, agentId, ct);
                var factionId = npcFactions.GetValueOrDefault(agent.CorporationId);
                var standings = new Eve.Services.Core.AgentStandings(
                    await foundations.Relations.ValueAsync(Eve.Relations.RelationKinds.Standing.Name, factionId, characterId, 0, cancellationToken: ct),
                    await foundations.Relations.ValueAsync(Eve.Relations.RelationKinds.Standing.Name, agent.CorporationId, characterId, 0, cancellationToken: ct),
                    await foundations.Relations.ValueAsync(Eve.Relations.RelationKinds.Standing.Name, agentId, characterId, 0, cancellationToken: ct));
                var skillIds = new[]
                {
                    Eve.Services.Core.AgentAccessRule.BonusSkill(standings.Faction, factionId),
                    Eve.Services.Core.AgentAccessRule.BonusSkill(standings.Corporation, factionId),
                    Eve.Services.Core.AgentAccessRule.BonusSkill(standings.Character, factionId),
                }.OfType<int>().Distinct().ToArray();
                var trained = new Dictionary<int, int>();
                if (skillIds.Length > 0)
                {
                    await using var connection = await source.OpenConnectionAsync(ct);
                    await using var transaction = await connection.BeginTransactionAsync(ct);
                    foreach (var skillId in skillIds)
                        trained[skillId] = await skills.LevelAsync(connection, transaction, characterId, skillId, ct);
                    await transaction.CommitAsync(ct);
                }
                var canUse = Eve.Services.Core.AgentAccessRule.CanUse(
                    agent.Level, agent.AgentTypeId, standings, factionId, skillId => trained.GetValueOrDefault(skillId));
                static KeyValuePair<PyValue, PyValue> Field(string name, PyValue value) => new(new PyStr(name), value);
                var services = new List<PyValue>
                {
                    Py.KeyVal([Field("agentServiceType", new PyStr("mission")),
                        Field("available", canUse && mission is null ? PyBool.True : PyBool.False)]),
                };
                if (agent.IsLocatorAgent)
                {
                    services.Add(Py.KeyVal([
                        Field("agentServiceType", new PyStr("locate")),
                        Field("frequency", new PyLong(3_000_000_000)),
                        Field("delays", new PyList([
                            new PyTuple([new PyInt(0), new PyInt(0), new PyInt(0)]),
                            new PyTuple([new PyInt(1), new PyInt(60), new PyInt(5_000)]),
                            new PyTuple([new PyInt(2), new PyInt(120), new PyInt(15_000)]),
                            new PyTuple([new PyInt(3), new PyInt(240), new PyInt(35_000)]),
                        ])),
                        Field("callbackID", PyNone.Instance),
                        Field("lastUsed", PyNone.Instance),
                    ]));
                }
                var fields = researchPort?.FieldsFor(agentId) ?? [];
                if (fields.Count > 0)
                {
                    var project = await researchPort!.Projects.ReadAsync(characterId, agentId, ct);
                    var now = DateTimeOffset.UtcNow;
                    services.Add(Py.KeyVal([
                        Field("agentServiceType", new PyStr("research")),
                        Field("skills", new PyList([.. fields.Select(field => (PyValue)new PyTuple([
                            new PyInt(field.SkillTypeId),
                            Py.KeyVal([Field("effectiveSkillLevel", new PyInt(agent.Level))]),
                        ]))])),
                        Field("researchData", project is null ? PyNone.Instance : Py.KeyVal([
                            Field("skillTypeID", new PyInt(project.SkillTypeId)),
                            Field("points", new PyReal(Eve.Agents.ResearchProjectStore.AccruedPoints(project, now))),
                            Field("pointsPerDay", new PyReal(project.PointsPerDay)),
                        ])),
                    ]));
                }
                return Py.KeyVal([
                    Field("agentID", new PyInt(agent.AgentId)),
                    Field("stationID", agent.StationId is > 0 and var stationId ? new PyInt(stationId) : PyNone.Instance),
                    Field("level", new PyInt(agent.Level)),
                    Field("services", new PyList(services)),
                    Field("incompatible", PyNone.Instance),
                ]);
            },
            TravelToLocation: TravelToAgentLocationAsync,
            WarpToAgentInSpace: WarpToAgentInSpaceAsync);

        researchPort = new PersistenceAgentResearch(source, agentResearchProjects, economyWallets, items, itemTypes, characterSessions,
            await PersistenceAgentResearch.LoadFieldsAsync(sde, CancellationToken.None), () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var locatorPort = new PersistenceAgentLocator(source, agentLocates, characters, characterSessions, solarSystems, economyWallets,
            foundations.Events, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        // the located notification: written by the subscriber, keyed by the event so a retry writes it once (the outbox row is the fee's)
        foundations.Events.Subscribe("agents.locate-notice", [LocateDelivered.Topic], async (context, ct) =>
        {
            var located = context.Event.Payload<LocateDelivered>()!;
            await mailSendWriter!.WriteLocateNotificationAsync(located.CharacterId, located.AgentId, located.Data, $"locate:{context.Event.Id}", ct);
        });
        new AgentMissionAcceptedEvents(foundations.Events, async (change, context, ct) =>
        {
            if (missionDungeons is { } acceptedDungeons)
                await acceptedDungeons.OnAcceptedAsync(change.CharacterId, change.AgentId, ct);
            if (agentMissionAgentById.TryGetValue(change.AgentId, out var acceptedAgent))
                await StorylineOffersService.MarkAcceptedAsync(acceptedAgent, change, context.Connection, context.Transaction, ct);
        }).Register();
        agentMissionService = new AgentMissionService(
            async (characterId, ct) =>
            {

                var character = await ReadMissionCharacterAsync(characterId, ct);
                var stored = await agentMissionStore.ReadAsync(characterId, ct);
                return character is null && stored.Count == 0 ? null : Eve.Services.Core.AgentMissionStoreRecords.Overlay(character, stored);
            },
            async (characterId, bookmarkIds, ct) =>
            {
                var state = await ReadGameStoreTableAsync("bookmarks", ct);
                var records = state["records"] as JsonObject;
                var bookmarks = new Dictionary<long, JsonObject>();
                foreach (var bookmarkId in bookmarkIds.Distinct())
                {
                    if (records?[bookmarkId.ToString(System.Globalization.CultureInfo.InvariantCulture)] is JsonObject row)
                        bookmarks[bookmarkId] = row;
                }
                return bookmarks;
            },
            async (characterId, ct) =>
            {
                var now = DateTimeOffset.FromUnixTimeMilliseconds(foundations.Scheduler.Now);
                return await AgentResearchJournalRows.ReadAsync(
                    agentResearchProjects, agentMissionAgentById, characterId, now, ct);
            },
            (characterId, agentId, session) =>
            {
                var stationId = session.GetInt("stationid");
                return stationId is { } station &&
                    (!agentLocationById.TryGetValue(agentId, out var agentStationId) || station == agentStationId);
            },
            rpcCallbacks: agentMissionRpcCallbacks,
            dialogue: new Eve.Services.Core.AgentDialogueSources(
                agentMissionStore,

                // a missing row is 0, the reference's value for an unknown standing
                async ValueTask<Eve.Services.Core.AgentStandings> (long characterId, long agentId, long corporationId, long factionId, CancellationToken ct) =>
                    new Eve.Services.Core.AgentStandings(
                        await foundations.Relations.ValueAsync(Eve.Relations.RelationKinds.Standing.Name, factionId, characterId, 0, cancellationToken: ct),
                        await foundations.Relations.ValueAsync(Eve.Relations.RelationKinds.Standing.Name, corporationId, characterId, 0, cancellationToken: ct),
                        await foundations.Relations.ValueAsync(Eve.Relations.RelationKinds.Standing.Name, agentId, characterId, 0, cancellationToken: ct)),
                // the trained level of a skill, read in its own transaction
                async ValueTask<int> (long characterId, int skillTypeId, CancellationToken ct) =>
                {
                    await using var connection = await source.OpenConnectionAsync(ct);
                    await using var transaction = await connection.BeginTransactionAsync(ct);
                    var level = await skills.LevelAsync(connection, transaction, characterId, skillTypeId, ct);
                    await transaction.CommitAsync(ct);
                    return level;
                },
                corporationId => npcFactions.GetValueOrDefault(corporationId),


                // Pick from the versioned mission catalog; the documented agent-to-mission pool is still incomplete.
                PickOfferAsync,
                () => DateTimeOffset.UtcNow,

                async (characterId, agent, atLocation, ct) =>
                {
                    if (missionDungeons is null) return;
                    var together = AtMissionConversationLocation(characterId, agent, atLocation);
                    await missionDungeons.OnConversationAsync(characterId, agent.AgentId, together, ct);
                }, researchPort, locatorPort,
                OnAccepted: async (change, token) =>
                {
                    if (missionDungeons is { } dungeons)
                        await dungeons.OnAcceptedAsync(change.CharacterId, change.AgentId, token);
                    if (agentMissionAgentById.TryGetValue(change.AgentId, out var acceptedAgent))
                        await StorylineOffersService.MarkAcceptedAsync(acceptedAgent, change, token);
                },
                OnQuit: async (characterId, agentId, token) =>
                {
                    if (missionDungeons is { } dungeons) await dungeons.OnQuitAsync(characterId, agentId, token);
                },
                OnMissionTurnIn: async (characterId, agentId, token) => missionDungeons is { } dungeons &&
                    await dungeons.OnMissionTurnInAsync(characterId, agentId, token),
                OnMissionDecline: async (characterId, agent, now, reference, token) =>
                {
                    await DeclineInTransactionAsync(source, agentMissionStore, foundations.Relations,
                        characterId, agent, now, reference, token,
                        modifications =>
                        {
                            characterSessions.Of(characterId)?.SendNotification("OnStandingsModified", "charid", modifications);
                            return Task.CompletedTask;
                        });
                },
                ReadMissionMessageId: (missionId, key) =>
                    clientMissionMessages.TryGetValue(missionId, out var messages) && messages.TryGetValue(key, out var messageId)
                        ? messageId
                        : null,
                CourierTurnInStation: record => missionDungeons?.CourierTurnInStation(record),
                OnCourierTurnIn: async (record, stationId, token) => missionDungeons is { } dungeons &&
                    await dungeons.TryDeliverCourierAsync(record, stationId, token),
                IsFetchMission: id => missionDungeons?.IsFetchMission(id) == true,
                DialogueBranches: agentMissionStatic.DialogueBranches,
                AtConversationLocation: AtMissionConversationLocation),
            nowUnixMs: () => foundations.Scheduler.Now);
        await AttachMissionDungeonsAsync();
    }

    private bool AtMissionConversationLocation(long characterId, AgentMissionAgentData agent, bool atStation) =>
        agent.IsInSpace ? agent.SolarSystemId is { } system && spaceSessions?.IsPilotInSystem(characterId, (int)system) == true : atStation;

    private async ValueTask<Eve.Marshal.PyValue?> ReadDungeonShipRestrictionsAsync(
        long dungeonId, long? gateId, CancellationToken cancellationToken)
    {
        var dungeonRows = await sde.ReadAsync("dungeons", [dungeonId], cancellationToken);
        if (dungeonRows.Count == 0) return null;
        var dungeon = dungeonRows[0];
        if (dungeon.Doc.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !dungeon.Doc.TryGetProperty("connections", out var connections) ||
            connections.ValueKind != System.Text.Json.JsonValueKind.Array || connections.GetArrayLength() == 0)
            return null;

        static int Int(System.Text.Json.JsonElement row, string name) =>
            row.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.Number &&
            value.TryGetInt32(out var number) ? number : 0;
        static HashSet<int> Ids(System.Text.Json.JsonElement row, string name) =>
            row.TryGetProperty(name, out var values) && values.ValueKind == System.Text.Json.JsonValueKind.Array
                ? values.EnumerateArray().Where(value => value.TryGetInt32(out _)).Select(value => value.GetInt32()).ToHashSet()
                : [];
        static bool Includes(System.Text.Json.JsonElement list, string name, int id) => Ids(list, name).Contains(id);

        var selected = connections.EnumerateArray()
            .Where(row => gateId is null || Int(row, "fromObjectID") == gateId.Value)
            .ToArray();
        var listIds = selected.Select(row => Int(row, "allowedShipsList")).Where(id => id > 0).Distinct().Select(id => (long)id).ToArray();
        var typeLists = (await sde.ReadAsync("typeLists", listIds, cancellationToken)).ToDictionary(row => (int)row.Key);
        var groupRows = await sde.ReadAsync("groups", cancellationToken: cancellationToken);
        var categoryByGroup = groupRows.ToDictionary(row => checked((int)row.Key), row => Int(row.Doc, "categoryID"));
        var ships = (await sde.ReadAsync("types", cancellationToken: cancellationToken))
            .Where(row => categoryByGroup.GetValueOrDefault(Int(row.Doc, "groupID")) == SavedFittingRules.CategoryShip &&
                row.Doc.TryGetProperty("published", out var published) && published.ValueKind == System.Text.Json.JsonValueKind.True)
            .OrderBy(row => row.Key)
            .ToArray();
        var shipsById = ships.ToDictionary(row => checked((int)row.Key));
        var whitelist = shipsById.Keys.ToHashSet();
        var nonDefault = false;
        foreach (var connection in selected)
        {
            var allowedList = Int(connection, "allowedShipsList");
            var races = Ids(connection, "allowedShipRaces");
            if (allowedList <= 0 && races.Count == 0) continue;
            nonDefault = true;
            System.Text.Json.JsonElement list = default;
            if (allowedList > 0)
            {
                if (!typeLists.TryGetValue(allowedList, out var typeListRow))
                {
                    whitelist.Clear();
                    continue;
                }
                list = typeListRow.Doc;
            }
            whitelist.RemoveWhere(typeId =>
            {
                var ship = shipsById[typeId];
                var groupId = Int(ship.Doc, "groupID");
                var raceId = Int(ship.Doc, "raceID");
                if (races.Count > 0 && !races.Contains(raceId)) return true;
                if (allowedList <= 0) return false;
                var included = Includes(list, "includedTypeIDs", typeId) ||
                    Includes(list, "includedGroupIDs", groupId) ||
                    Includes(list, "includedCategoryIDs", SavedFittingRules.CategoryShip);
                var excluded = Includes(list, "excludedTypeIDs", typeId) ||
                    Includes(list, "excludedGroupIDs", groupId) ||
                    Includes(list, "excludedCategoryIDs", SavedFittingRules.CategoryShip);
                return !included || excluded;
            });
        }

        if (!nonDefault)
        {
            var barredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Capsule", "Titan", "Dreadnought", "Freighter", "Carrier", "Supercarrier",
                "Capital Industrial Ship", "Jump Freighter", "Force Auxiliary", "Lancer Dreadnought", "Command Carrier",
            };
            var barredGroups = groupRows
                .Where(row => row.Doc.TryGetProperty("name", out var name) &&
                    barredNames.Contains(SdeReader.English(name)))
                .Select(row => checked((int)row.Key)).ToHashSet();
            whitelist.RemoveWhere(typeId => barredGroups.Contains(Int(shipsById[typeId].Doc, "groupID")));
        }

        static KeyValuePair<Eve.Marshal.PyValue, Eve.Marshal.PyValue> Field(string name, Eve.Marshal.PyValue value) =>
            new(new Eve.Marshal.PyStr(name), value);
        var allowed = ships.Where(row => whitelist.Contains(checked((int)row.Key))).Select(row => (Eve.Marshal.PyValue)new Eve.Marshal.PyInt(row.Key));
        var restricted = ships.Where(row => !whitelist.Contains(checked((int)row.Key))).Select(row => (Eve.Marshal.PyValue)new Eve.Marshal.PyInt(row.Key));
        return Py.KeyVal([
            Field("allowedShipTypes", new Eve.Marshal.PyList([.. allowed])),
            Field("restrictedShipTypes", new Eve.Marshal.PyList([.. restricted])),
            Field("nonDefaultShipRestrictions", nonDefault ? Eve.Marshal.PyBool.True : Eve.Marshal.PyBool.False),
        ]);
    }

    private async Task<int> MissionFormationSkillAsync(long characterId, long skillId, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        return await skills.LevelAsync(connection, transaction, characterId, checked((int)skillId), token);
    }

    private async ValueTask TravelToAgentLocationAsync(
        ClientSession session, AgentMissionTravelTarget target, bool warp, double range, bool fleet, PyValue formation, CancellationToken cancellationToken)
    {
        if (spaceSessions is null) throw new InvalidOperationException("agentMgr travel needs the space runtime");
        var currentSystem = session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0;
        if (target.SolarSystemId <= 0 || target.SolarSystemId != currentSystem) return;
        if (fleet)
        {
            if (fleetMovement is null) throw new InvalidOperationException("agentMgr fleet warp needs the fleet movement service");
            var system = checked((int)currentSystem);
            WarpCoordinates? point = target.ItemId is not > 0 && target is { X: { } px, Y: { } py, Z: { } pz }
                ? new WarpCoordinates(system, px, py, pz) : null;
            await fleetMovement.WarpFleetToLocationAsync(session, system, target.ItemId ?? 0, point, range, formation,
                cancellationToken, MissionFormationSkillAsync);
            return;
        }
        if (target.ItemId is > 0 and var itemId)
        {
            if (warp) await spaceSessions.WarpAsync(session, itemId, range, cancellationToken);
            else spaceSessions.Command(session, SimCommands.FollowBall, itemId, 0);
            return;
        }
        if (target.X is not { } x || target.Y is not { } y || target.Z is not { } z) return;
        if (warp)
        {
            await spaceSessions.WarpToPointAsync(session, x, y, z, range, cancellationToken);
            return;
        }
        var shipId = spaceSessions.ShipIdOf(session);
        if (shipId is not > 0 || await spaceSessions.PositionOfAsync(session, shipId.Value, cancellationToken) is not { } position ||
            position.SolarSystemId != currentSystem) return;
        var dx = x - position.X;
        var dy = y - position.Y;
        var dz = z - position.Z;
        var length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (length > 0 && double.IsFinite(length))
            spaceSessions.Command(session, SimCommands.GotoDirection, dx / length, dy / length, dz / length);
    }

    private async ValueTask WarpToAgentInSpaceAsync(ClientSession session, long agentId, CancellationToken cancellationToken)
    {
        if (spaceSessions is null || !agentMissionAgentById.TryGetValue(agentId, out var agent) ||
            !agent.IsInSpace || agent.SolarSystemId is not { } systemId || systemId <= 0 ||
            solarSystems.Get(checked((int)systemId)) is not { } system) return;
        var point = Eve.Services.Core.InSpaceAgentPlacement.Position(agentId, system.X, system.Y, system.Z);
        await spaceSessions.WarpToPointAsync(session, point[0], point[1], point[2], 0, cancellationToken);
    }

    /// <summary>
    /// The kill missions run their dungeons: a durable sweep starts the dungeon of an accepted kill mission when the pilot is in space in the

    /// </summary>
    private async Task AttachMissionDungeonsAsync()
    {
        if (dungeonWavesDirector is null)
        {
            Console.Error.WriteLine("eve-host: missions: kill missions cannot run dungeons: the wave director is not composed");
            return;
        }
        var host = new SpaceMissionDungeonHost(
            (characterId, systemId) => spaceSessions is not null && spaceSessions.IsPilotInSystem(characterId, systemId),
            StartMissionDungeonAsync,
            CreditMissionIskAsync,
            CompleteMissionAsync,
            GrantObjectiveItemAsync,
            HeldQuantityAsync,
            CourierDeliveryQuantityAsync,
            ActiveShipIdOf,
            (owner, tag, type, quantity, singleton, station, ct) =>
                GrantCargoAsync(source, items, owner, tag, type, quantity, singleton, station, ct),
            (owner, tag, type, ct) => TakeCargoAsync(source, items, owner, tag, type, ct));
        missionDungeons = new MissionDungeonRuntime(
            agentMissionStore,
            agentMissionStatic,
            host,
            agentId => agentMissionAgentById.TryGetValue(agentId, out var agent) && agent.SolarSystemId is { } system
                ? new MissionAgentPlace(system, agent.CorporationId, agent.BaseLocationId, agent.Level)
                : null,
            () => DateTimeOffset.UtcNow,
            (missionId, characterId, place, level) => stargateGraph is { } gates
                ? MissionCourierRules.Destination(missionId, characterId, place.BaseStationId!.Value, (int)place.SolarSystemId, level, gates, stations.All)
                : null,
            IsTradeMission, IsMiningMission,
            async (characterId, missionKind, token) =>
            {
                var skillTypeId = ApproximateMissionRewardRules.DivisionConnectionsSkillTypeId(missionKind);
                if (skillTypeId == 0) return 0;
                await using var connection = await source.OpenConnectionAsync(token);
                await using var transaction = await connection.BeginTransactionAsync(token);
                var level = await skills.LevelAsync(connection, transaction, characterId, skillTypeId, token);
                await transaction.CommitAsync(token);
                return level;
            }, systemId => solarSystems.Get(systemId) is { } system ? (decimal)system.Security : null,
            negotiationLevelOf: NegotiationLevelAsync);
        var runtime = missionDungeons;
        await agentMissionStore.ReplayLegacyCargoGrantsAsync(runtime.OnAcceptedAsync);
        if (spaceSessions is not null) spaceSessions.PilotDocked = (characterId, stationId, token) => runtime.OnDockedAsync(characterId, stationId, token);
        foundations.Scheduler.Register(MissionDungeonSweepJob, (context, token) => runtime.SweepAsync(token));
        await foundations.Scheduler.EnsureRecurringAsync(MissionDungeonSweepJob, "sweep", TimeSpan.FromSeconds(10));
        var missionExpiry = new AgentMissionExpiryJobs(agentMissionStore, foundations.Scheduler, foundations.Events);
        missionExpiry.Register();
        await missionExpiry.RestoreAsync(missionId => agentMissionStatic.Mission(missionId)?.ExpirationMinutes);
        foreach (var (topic, outcome) in new[] { ("content.dungeon.completed", "completed"), ("content.dungeon.failed", "failed"),
                     ("content.dungeon.abandoned", "abandoned"), ("content.dungeon.expired", "expired") })
        {
            var subscriber = "mission.dungeons." + outcome;
            foundations.Events.Subscribe(subscriber, [topic],
                (EventContext context, CancellationToken token) => MissionDungeonOutcomeAsync(runtime, outcome, context, token));
        }
    }

    private const string MissionDungeonSweepJob = "mission.dungeons.sweep";

    /// <summary>The localization IDs of the missions' texts from the client data (see LoadClientMissionMessagesAsync).</summary>
    private IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> clientMissionMessages = new Dictionary<long, IReadOnlyDictionary<string, long>>();
    private JsonObject clientEpicArcJournalMaps = ClientMissionMessages.EpicArcJournalMaps(
        new Dictionary<long, IReadOnlyDictionary<string, long>>());

    /// <summary>The client content template of each mission (see ClientMissionTemplates).</summary>
    private IReadOnlyDictionary<long, string> clientMissionTemplates = new Dictionary<long, string>();

    /// <summary>The storyline offer counter of the agents schema (set with the mission store).</summary>
    private Eve.Agents.StorylineCounters storylineCounters = default!;

    /// <summary>The faction of each NPC corporation (npcCorporations.factionID), read at start (the storyline counter and the offers use it).</summary>
    private IReadOnlyDictionary<long, long> npcFactions = new Dictionary<long, long>();


    private bool IsTradeMission(long missionId) => clientMissionTemplates.GetValueOrDefault(missionId) == ClientMissionTemplates.TradeTemplate;


    private bool IsMiningMission(long missionId) => clientMissionTemplates.GetValueOrDefault(missionId) == ClientMissionTemplates.MiningTemplate;

    /// <summary>
    /// Loads the client's mission text IDs and content templates (the embedded client data, or the export named by EVE_CLIENT_SDE_DIR where it holds
    /// the file) into the schema <c>client_sde</c> (replaced each start). The briefing then carries its text ID.
    /// </summary>
    private async Task LoadClientMissionMessagesAsync()
    {
        var directory = Environment.GetEnvironmentVariable(ClientStaticData.DirectoryVariable);
        var (messages, skipped) = ClientMissionMessages.Parse(ClientMissionMessages.Open(directory));
        clientMissionTemplates = ClientMissionTemplates.Parse(ClientMissionMessages.Open(directory));
        var missionIds = new List<long>();
        var keys = new List<string>();
        var ids = new List<long>();
        foreach (var (missionId, texts) in messages)
            foreach (var (key, id) in texts)
            {
                missionIds.Add(missionId);
                keys.Add(key);
                ids.Add(id);
            }
        await using var connection = await source.OpenConnectionAsync(CancellationToken.None);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken.None);
        await using (var refreshLock = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('eve-host.client-sde.mission-messages', 0))", connection, transaction))
            await refreshLock.ExecuteNonQueryAsync(CancellationToken.None);
        await using (var setup = new NpgsqlCommand("""
            CREATE SCHEMA IF NOT EXISTS client_sde;
            CREATE TABLE IF NOT EXISTS client_sde.mission_messages (
                mission_id bigint NOT NULL, message_key text NOT NULL, message_id bigint NOT NULL, PRIMARY KEY (mission_id, message_key));
            DELETE FROM client_sde.mission_messages;
            INSERT INTO client_sde.mission_messages SELECT * FROM unnest(@m::bigint[], @k::text[], @v::bigint[]);
            """, connection, transaction))
        {
            setup.Parameters.Add(new NpgsqlParameter("m", missionIds.ToArray()));
            setup.Parameters.Add(new NpgsqlParameter("k", keys.ToArray()));
            setup.Parameters.Add(new NpgsqlParameter("v", ids.ToArray()));
            await setup.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        clientMissionMessages = messages;
        clientEpicArcJournalMaps = ClientMissionMessages.EpicArcJournalMaps(messages);
        Console.Error.WriteLine($"eve-host: missions: client texts {messages.Count} missions, {ids.Count} message IDs ({skipped} rows not read)");
    }


    private async ValueTask<Eve.Services.Core.HeldMissionView?> ReadHeldMissionAsync(long characterId, long agentId, CancellationToken cancellationToken)
    {
        var record = await agentMissionStore.ReadAsync(characterId, agentId, cancellationToken);
        if (record is null || record.State is not (Eve.Agents.AgentMissionState.Offered or Eve.Agents.AgentMissionState.Accepted or Eve.Agents.AgentMissionState.Completed)) return null;
        if (agentMissionStatic.Mission(record.Content.MissionId) is not { } mission) return null;
        long? briefing = clientMissionMessages.TryGetValue(mission.MissionId, out var texts) && texts.TryGetValue(ClientMissionMessages.BriefingKey, out var id) ? id : null;
        var loyaltyAmount = await MissionLoyaltyPointsAsync(characterId, agentId, record.Content, cancellationToken);
        var character = mission.Kill?.DungeonId is not null && record.DungeonInstanceId is null
            ? await ReadMissionCharacterAsync(characterId, cancellationToken) : null;
        var storedMission = (character?["missionsByAgentID"] as JsonObject)?[agentId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject;
        var location = mission.Kill?.DungeonId is null ? null : await ReadMissionDungeonAsync(characterId, agentId,
            AgentMissionStoreRecords.Record(record, AgentMissionStoreRecords.StatusOf(record.State)!, storedMission), cancellationToken);
        return new Eve.Services.Core.HeldMissionView(mission, record, briefing, await FetchObjectiveAsync(characterId, record, cancellationToken),
            await CourierObjectiveAsync(characterId, record, cancellationToken), loyaltyAmount, location,
            mission.Reward is { RewardTypeId: MissionDungeonRuntime.IskTypeId } or { BonusRewardTypeId: MissionDungeonRuntime.IskTypeId }
                ? await NegotiationLevelAsync(characterId, cancellationToken) : 0);
    }

    private Task<JsonObject?> ReadMissionCharacterAsync(long characterId, CancellationToken token) =>
        mailStore.ReadGroupEntityAsync("missionRuntimeState", "charactersByID",
            characterId.ToString(System.Globalization.CultureInfo.InvariantCulture), token);

    private async ValueTask<MissionDungeonLocation?> ReadMissionDungeonAsync(long characterId, long agentId, JsonObject record, CancellationToken token)
    {
        if (agentMissionStatic.Mission(CharMgrJsonLong(record["missionID"]))?.Kill?.DungeonId is not { } dungeonId) return null;
        if (CharMgrJsonLong(record["dungeonInstanceID"]) is > 0 and var instanceId &&
            await foundations.Content.GetAsync(instanceId, token) is { State: "active", Kind: Eve.Services.Space.Waves.DungeonWaveDirector.Kind } instance &&
            instance.Owner == characterId && instance.Data<Eve.Services.Space.Waves.DungeonInstanceData>() is { Origin.Length: >= 3 } data &&
            data.DungeonID == dungeonId)
            return new MissionDungeonLocation(data.SolarSystemId, data.Origin[0], data.Origin[1], data.Origin[2]);
        var system = CharMgrJsonLong(record["missionSystemID"]);
        if (system <= 0) system = agentMissionAgentById.GetValueOrDefault(agentId)?.SolarSystemId ?? 0;
        var position = record["missionPosition"] as JsonObject;
        static double? Coordinate(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : null;
        return system > 0 ? new(system, Coordinate(position?["x"]), Coordinate(position?["y"]), Coordinate(position?["z"])) : null;
    }

    private async Task<int> NegotiationLevelAsync(long characterId, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var level = await skills.LevelAsync(connection, transaction, characterId, ApproximateMissionRewardRules.NegotiationSkillTypeId, token);
        await transaction.CommitAsync(token);
        return level;
    }

    private async Task<long> MissionLoyaltyPointsAsync(long characterId, long agentId, Eve.Agents.AgentMissionContent mission, CancellationToken cancellationToken)
    {
        if (mission.Important || !agentMissionAgentById.TryGetValue(agentId, out var agent) || agent.SolarSystemId is not { } systemId)
            return 0;
        var level = agentMissionStatic.Level(mission.MissionId).Level ?? (agent.Level is >= 1 and <= 5 ? (int)agent.Level : null);
        var security = solarSystems.Get((int)systemId)?.Security;
        if (level is null || security is null) return 0;
        var skillTypeId = ApproximateMissionRewardRules.DivisionConnectionsSkillTypeId(agent.MissionKind);
        var skillLevel = 0;
        if (skillTypeId != 0)
        {
            await using var connection = await source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            skillLevel = await skills.LevelAsync(connection, transaction, characterId, skillTypeId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return ApproximateMissionRewardRules.LoyaltyPoints(agent.MissionKind, level.Value, (decimal)security.Value, skillLevel);
    }

    /// <summary>

    /// same seed the runtime uses. Null when the mission carries no courier objective, or no destination is in range.
    /// </summary>
    private async ValueTask<Eve.Services.Core.CourierObjectiveView?> CourierObjectiveAsync(long characterId, Eve.Agents.AgentMissionRecord record, CancellationToken cancellationToken)
    {
        if (IsTradeMission(record.Content.MissionId)) return null;
        if (agentMissionStatic.Mission(record.Content.MissionId)?.Courier is not { ObjectiveTypeId: { } typeId, ObjectiveQuantity: > 0 } courier) return null;
        if (!agentMissionAgentById.TryGetValue(record.AgentId, out var agent) || agent.BaseLocationId is not { } pickup || agent.SolarSystemId is not { } system) return null;
        if (stations.Get(pickup) is not { SolarSystemId: > 0, TypeId: > 0 } pickupStation) return null;
        var level = Eve.Services.Core.MissionCourierRules.CourierLevel(agentMissionStatic.IsEpicArcStep(record.Content.MissionId), agent.Level, agentMissionStatic.Level(record.Content.MissionId).Level);
        if (stargateGraph is not { } gates || Eve.Services.Core.MissionCourierRules.Destination(record.Content.MissionId, characterId, pickup, (int)system, level, gates, stations.All) is not { } destination) return null;
        var type = dogma.Type((int)typeId);
        var volume = type is not null && dogma.AttributeId("volume") is { } attribute ? type.Attributes.GetValueOrDefault(attribute, 0) : 0;
        var activeShipId = FleetSessionForCharacter(characterId)?.GetInt("shipid");
        var ownedItems = await items.OwnedByAsync(characterId, cancellationToken);
        var hasCargo = HasCourierCargo(ownedItems, (int)typeId, courier.ObjectiveQuantity, activeShipId, destination.Id,
            Eve.Services.Core.MissionCourierRules.CargoTag(record));
        return new Eve.Services.Core.CourierObjectiveView((int)typeId, courier.ObjectiveQuantity, volume, hasCargo,
            new(pickupStation.Id, pickupStation.TypeId, pickupStation.SolarSystemId),
            new(destination.Id, destination.TypeId, destination.SolarSystemId), agent.CorporationId);
    }

    internal static bool HasCourierCargo(
        IReadOnlyList<Item> ownedItems,
        int typeId,
        long requiredQuantity,
        long? activeShipId,
        long dropoffStationId,
        string cargoTag)
    {
        if (requiredQuantity <= 0) return false;
        long shipCargoQuantity = 0;
        long dropoffHangarQuantity = 0;
        foreach (var item in ownedItems)
        {
            if (item.TypeId != typeId || item.CustomInfo != cargoTag) continue;
            if (activeShipId is > 0 && item.LocationId == activeShipId && item.Flag == ItemFlags.Cargo)
            {
                shipCargoQuantity += item.Quantity;
                if (shipCargoQuantity >= requiredQuantity) return true;
            }
            if (item.LocationId == dropoffStationId && item.Flag == ItemFlags.Hangar)
            {
                dropoffHangarQuantity += item.Quantity;
                if (dropoffHangarQuantity >= requiredQuantity) return true;
            }
        }
        return false;
    }

    /// <summary>


    /// </summary>
    private async ValueTask<Eve.Services.Core.FetchObjectiveView?> FetchObjectiveAsync(long characterId, Eve.Agents.AgentMissionRecord record, CancellationToken cancellationToken)
    {
        var fetched = IsTradeMission(record.Content.MissionId)
            ? agentMissionStatic.Mission(record.Content.MissionId)?.Courier is { ObjectiveTypeId: { } tradeType, ObjectiveQuantity: > 0 } trade ? (tradeType, trade.ObjectiveQuantity) : ((long, long)?)null
            : agentMissionStatic.Mission(record.Content.MissionId)?.Kill is { ObjectiveTypeId: { } killType, ObjectiveQuantity: > 0 } kill ? (killType, kill.ObjectiveQuantity) : ((long, long)?)null;
        if (fetched is not { } item) return null;
        var (typeId, quantity) = item;
        if (!agentMissionAgentById.TryGetValue(record.AgentId, out var agent) || agent.BaseLocationId is not { } station) return null;
        if (stations.Get(station) is not { SolarSystemId: > 0, TypeId: > 0 } stationData) return null;
        var type = dogma.Type((int)typeId);
        var volume = type is not null && dogma.AttributeId("volume") is { } attribute ? type.Attributes.GetValueOrDefault(attribute, 0) : 0;
        var shipId = ActiveShipIdOf(characterId);
        var held = (await items.OwnedByAsync(characterId, cancellationToken)).Where(stack => stack.TypeId == typeId &&
            (stack.LocationId == station && stack.Flag == ItemFlags.Hangar ||
             shipId > 0 && stack.LocationId == shipId && stack.Flag == ItemFlags.Cargo)).Sum(stack => stack.Quantity);
        return new Eve.Services.Core.FetchObjectiveView((int)typeId, quantity, volume, held,
            new(stationData.Id, stationData.TypeId, stationData.SolarSystemId), agent.CorporationId);
    }

    /// <summary>The SDE group of the agents in space (type 30887 "Tevis Jak's Epithal" is group 517).</summary>
    private const int AgentInSpaceGroupId = 517;

    /// <summary>The agents in space of a system go into the scene when a pilot enters it (placement: InSpaceAgentPlacement).</summary>
    private void PutInSpaceAgents(int solarSystemId)
    {
        if (spaceContainers is null || solarSystems.Get(solarSystemId) is not { } system) return;
        foreach (var agent in agentMissionAgentRows)
        {
            if (!agent.IsInSpace || agent.SolarSystemId != solarSystemId || agent.TypeId is not { } typeId) continue;
            var position = Eve.Services.Core.InSpaceAgentPlacement.Position(agent.AgentId, system.X, system.Y, system.Z);
            spaceContainers.PutAgentInSpace(solarSystemId, agent.AgentId, (int)typeId, AgentInSpaceGroupId, (int)agent.CorporationId, position);
        }
    }

    private async Task MissionDungeonOutcomeAsync(MissionDungeonRuntime runtime, string outcome, EventContext context, CancellationToken token)
    {
        using var document = JsonDocument.Parse(context.Event.PayloadJson);
        var root = document.RootElement;
        if (!root.TryGetProperty("owner", out var ownerElement) || !ownerElement.TryGetInt64(out var owner) ||
            !root.TryGetProperty("instanceId", out var instanceElement) || !instanceElement.TryGetInt64(out var instanceId) ||
            !root.TryGetProperty("definition", out var definitionElement) || definitionElement.ValueKind != JsonValueKind.String)
            return;
        if (owner <= 0) return;
        string? missionKey = null;
        long? legacyStartedAt = null;
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("missionKey", out var key))
        {
            if (key.ValueKind != JsonValueKind.String) return;
            missionKey = key.GetString();
        }
        else
        {
            // Older pocket data lacks a key. A later acceptance cannot own that pocket.
            legacyStartedAt = (await foundations.Content.GetAsync(instanceId, token))?.CreatedMs;
            if (!legacyStartedAt.HasValue) return;
        }
        await runtime.OnDungeonOutcomeAsync(outcome, owner, definitionElement.GetString()!, instanceId, token, missionKey, legacyStartedAt);
    }

    /// <summary>
    /// Starts the mission dungeon in front of the pilot: the origin is the pilot's position offset by <see cref="MissionDungeonOffsetMetres"/> along x.
    /// A pilot without a known position is refused by name.
    /// </summary>
    private async Task<string?> StartMissionDungeonAsync(long characterId, int solarSystemId, long dungeonId, Eve.Agents.AgentMissionRecord mission, CancellationToken cancellationToken)
    {
        if (dungeonWavesDirector is null || spaceSessions is null) return "the space is not running";
        var session = FleetSessionForCharacter(characterId);
        if (session is null) return "the pilot is not logged in";
        var shipId = spaceSessions.ShipIdOf(session);
        if (shipId is not > 0) return "the pilot has no ship in space";
        var position = await spaceSessions.PositionOfAsync(session, shipId.Value, cancellationToken);
        if (position is not { } at) return "the pilot's position is not known";
        var origin = new[] { at.X + MissionDungeonOffsetMetres, at.Y, at.Z };
        var start = await dungeonWavesDirector.StartAsync(characterId, solarSystemId, origin, dungeonId, cancellationToken, mission.MissionKey,
            missionDungeons?.IsFetchMission(mission.Content.MissionId) == false
                ? (connection, transaction, id, token) => agentMissionStore.BindDungeonAsync(connection, transaction, mission, id, token)
                : null);
        return start.Started ? null : start.Refusal ?? "the dungeon did not start";
    }

    /// <summary>
    /// A mission's completion, its consumed objective items and its standings in one transaction (the mission store, the items and the relations
    /// store share the database): the completion is journalled, the items leave the pilot, the standings change, and the session is told after the
    /// commit. False when the mission was not accepted or the items are short.
    /// </summary>
    private async Task<bool> CompleteMissionAsync(long characterId, long agentId, DateTimeOffset now, string reference,
        IReadOnlyList<MissionStandingGain> standings, IReadOnlyList<(int TypeId, long Quantity, string? Tag)> consume,
        long loyaltyAmount, long issuerCorporationId, CancellationToken cancellationToken,
        long deliveryStationId = 0, long activeShipId = 0, IReadOnlyList<MissionWalletReward>? walletRewards = null, MissionItemReward? itemReward = null)
    {
        var member = loyaltyAmount > 0 ? await corporations.MemberAsync(characterId, cancellationToken) : null;
        var taxCorporation = member is null ? null : await corporations.GetAsync(member.CorporationId, cancellationToken);
        var balances = new Dictionary<long, decimal>();
        return await CompleteInTransactionAsync(source, agentMissionStore, foundations.Relations, items, characterId, agentId, now, reference, standings, consume,
            cancellationToken, storylineCounters, await CountedFactionOfAsync(characterId, agentId, cancellationToken), loyaltyPoints,
            loyaltyAmount, issuerCorporationId, taxCorporation?.Id ?? 0, taxCorporation?.LoyaltyPointTaxRate ?? 0m,
            afterStandingCommit: modifications =>
            {
                characterSessions.Of(characterId)?.SendNotification("OnStandingsModified", "charid", modifications);
                return Task.CompletedTask;
            }, deliveryStationId: deliveryStationId, activeShipId: activeShipId, walletRewards: walletRewards,
            settleWalletRewards: (connection, transaction, rewards, token) => SettleMissionWalletRewardsAsync(
                connection, transaction, characterId, rewards, this.now(), balances, token),
            afterWalletCommit: () => AnnounceMissionBalances(balances), itemReward: itemReward,
            afterItemCommit: (id, reward) =>
            {
                var type = dogma.Type(reward.TypeId);
                characterSessions.Of(characterId)?.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(
                    new ItemRow(id, reward.TypeId, characterId, reward.StationId, ItemFlags.Hangar, reward.Quantity,
                        type?.GroupId ?? 0, type?.CategoryId ?? 0)), new PyDict([]), PyNone.Instance);
            });
    }

    /// <summary>Commits a decline and, for a second decline inside four hours, its direct agent and corporation losses together.</summary>
    internal static async Task<Eve.Agents.AgentMissionDecline?> DeclineInTransactionAsync(
        NpgsqlDataSource source, Eve.Agents.AgentMissionStore agentMissionStore, Eve.Relations.RelationStore relations,
        long characterId, Eve.Services.Core.AgentMissionAgentData agent, DateTimeOffset now, string reference,
        CancellationToken cancellationToken, Func<PyValue, Task>? afterStandingCommit = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Eve.Agents.AgentMissionDecline? decline;
        try
        {
            decline = await agentMissionStore.DeclineInAsync(
                connection, transaction, characterId, agent.AgentId, now, reference, cancellationToken);
        }
        catch (Eve.Agents.AgentMissionRefusedException)
        {
            return null;
        }
        if (decline is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var standingChanges = decline.Penalized
            ? Eve.Services.Core.AgentMissionStandingRules.DeclinePenaltyFor(agent, decline.Content)
            : [];
        var applicable = standingChanges.Where(change => Math.Abs(change.Amount) > ZeroStandingChangeEpsilon).ToArray();
        foreach (var ownerId in applicable.Select(change => change.EntityId).Distinct().OrderBy(ownerId => ownerId))
        {
            await Sql.ExecuteAsync(connection, transaction,
                "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", cancellationToken,
                $"mission-standing:{characterId}:{ownerId}");
        }

        var modifications = new List<PyValue>(applicable.Length);
        foreach (var change in applicable)
        {
            var kind = Eve.Relations.RelationKinds.Standing.Name;
            var current = await relations.ValueAsync(kind, change.EntityId, characterId, 0, connection, transaction, cancellationToken);
            var next = change.ResultingStanding(current);
            var rawChange = change.Diminishing || current == next
                ? change.Amount
                : (next - current) / (next > current ? 10d - current : 10d + current);
            var reason = JsonSerializer.Serialize(new
            {
                eventTypeID = AgentMissionDeclinedStandingEventTypeId,
                eventDateTime = Py.FileTimeFromUnixMs(now.ToUnixTimeMilliseconds()),
                modification = rawChange,
                msg = change.Message,
                int_1 = (int?)null,
                int_2 = (int?)null,
                int_3 = (int?)null,
            });
            await relations.SetAsync(connection, transaction, kind, change.EntityId, characterId, next, reason,
                cancellationToken: cancellationToken, recordHistoryWhenUnchanged: true);
            modifications.Add(new PyList([
                new PyInt(change.EntityId),
                new PyInt(characterId),
                Py.Number(rawChange),
                Py.Number(-10),
                Py.Number(10),
            ]));
        }

        await transaction.CommitAsync(cancellationToken);
        if (modifications.Count > 0 && afterStandingCommit is not null)
            await afterStandingCommit(new PyList(modifications));
        agentMissionStore.Announce(decline.Change);
        return decline;
    }

    /// <summary>


    /// </summary>
    private async Task<(long FactionId, long Level)?> CountedFactionOfAsync(long characterId, long agentId, CancellationToken cancellationToken)
    {
        if (!agentMissionAgentById.TryGetValue(agentId, out var agent) || agent.AgentTypeId != Eve.Services.Core.AgentMissionKindRules.TypeBasicAgent) return null;
        var level = agent.Level;
        var faction = npcFactions.GetValueOrDefault(agent.CorporationId);
        if (faction <= 0) return null;
        var record = await agentMissionStore.ReadAsync(characterId, agentId, cancellationToken);
        if (record is null) return null;
        var missionId = record.Content.MissionId;
        if (agentMissionStatic.MissionAvailability(missionId).ArcId is not null || IsTradeMission(missionId)) return null;
        return (faction, level);
    }

    /// <summary>The storyline offers of the composition (see StorylineOffers: the offer is marked made on accept).</summary>
    private Eve.Services.Core.StorylineOffers StorylineOffersService { get; set; } = null!;

    /// <summary>
    /// The completion, the consumption and the standing writes in one transaction: a write that fails rolls all of them back, so the mission stays
    /// accepted. The commit notice follows the commit.
    /// </summary>
    internal static async Task<bool> CompleteInTransactionAsync(NpgsqlDataSource source, Eve.Agents.AgentMissionStore agentMissionStore,
        Eve.Relations.RelationStore relations, Eve.Inventory.PgItemStore items, long characterId, long agentId, DateTimeOffset now, string reference,
        IReadOnlyList<MissionStandingGain> standings, IReadOnlyList<(int TypeId, long Quantity, string? Tag)> consume, CancellationToken cancellationToken,
        Eve.Agents.StorylineCounters? counters = null, (long FactionId, long Level)? counted = null,
        LoyaltyPointStore? loyalty = null, long loyaltyAmount = 0, long issuerCorporationId = 0, long taxCorporationId = 0, decimal loyaltyTaxRate = 0,
        Func<PyValue, Task>? afterStandingCommit = null, long deliveryStationId = 0, long activeShipId = 0,
        IReadOnlyList<MissionWalletReward>? walletRewards = null,
        Func<NpgsqlConnection, NpgsqlTransaction, IReadOnlyList<MissionWalletReward>, CancellationToken, Task>? settleWalletRewards = null,
        Action? afterWalletCommit = null, MissionItemReward? itemReward = null, Action<long, MissionItemReward>? afterItemCommit = null)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        Eve.Inventory.Item? dockedShip = null;
        if (deliveryStationId > 0 && activeShipId > 0 &&
            await items.LockAndGetAsync(connection, transaction, activeShipId, cancellationToken) is { } candidateShip &&
            candidateShip.OwnerId == characterId && candidateShip.LocationId == deliveryStationId && candidateShip.Flag == Eve.Inventory.ItemFlags.Hangar)
            dockedShip = candidateShip;
        // the stacks are locked before anything is written: a second turn-in waits here and then finds them gone (or short)
        var takes = new List<(Eve.Inventory.Item Stack, long Taken)>();
        foreach (var (typeId, quantity, tag) in consume)
        {
            var left = quantity;
            // a courier cargo is consumed by its tag only: the other stacks of the type belong to the pilot and stay
            foreach (var stack in (await items.LockOwnedOfTypeAsync(connection, transaction, characterId, typeId, cancellationToken))
                         .Where(candidate => (tag is null || candidate.CustomInfo == tag) &&
                             (deliveryStationId <= 0 ||
                              candidate.LocationId == deliveryStationId && candidate.Flag == Eve.Inventory.ItemFlags.Hangar ||
                              dockedShip is not null && candidate.LocationId == dockedShip.Id && candidate.Flag == Eve.Inventory.ItemFlags.Cargo)))
            {
                if (left == 0) break;
                var taken = Math.Min(left, stack.Quantity);
                takes.Add((stack, taken));
                left -= taken;
            }
            if (left > 0) return false;
        }
        Eve.Agents.AgentMissionChange? change;
        try
        {
            change = await agentMissionStore.CompleteInAsync(connection, transaction, characterId, agentId, now, reference, cancellationToken);
        }
        catch (Eve.Agents.AgentMissionRefusedException)
        {
            return false;
        }
        if (change is null) return false;

        long? rewardItemId = null;
        if (itemReward is not null)
            rewardItemId = await items.CreateAsync(connection, transaction, new NewItem(itemReward.TypeId, characterId, itemReward.StationId,
                ItemFlags.Hangar, itemReward.Quantity), cancellationToken);

        if (walletRewards is { Count: > 0 } rewards && settleWalletRewards is not null)
            await settleWalletRewards(connection, transaction, rewards, cancellationToken);

        var loyaltyChanges = new List<LoyaltyPointChange>();
        if (loyalty is not null && loyaltyAmount > 0 && issuerCorporationId > 0)
        {
            var tax = LoyaltyTax.TaxOf(loyaltyAmount, loyaltyTaxRate, taxCorporationId);
            if (loyaltyAmount - tax > 0 && await loyalty.ApplyAsync(connection, transaction,
                    new LoyaltyHolder(LoyaltyHolderKind.Character, characterId), issuerCorporationId, loyaltyAmount - tax,
                    "agent_mission", reference + ":lp-member", cancellationToken) is { } memberChange)
                loyaltyChanges.Add(memberChange);
            if (tax > 0 && await loyalty.ApplyAsync(connection, transaction,
                    new LoyaltyHolder(LoyaltyHolderKind.Corporation, taxCorporationId), issuerCorporationId, tax,
                    "agent_mission", reference + ":lp-corporation", cancellationToken) is { } corporationChange)
                loyaltyChanges.Add(corporationChange);
        }

        if (counters is not null && counted is { } countedAs)
            await counters.IncrementAsync(connection, transaction, characterId, countedAs.FactionId, countedAs.Level, cancellationToken);
        // the objective items leave with the completion
        foreach (var (stack, taken) in takes)
        {
            if (taken == stack.Quantity) await items.DeleteAsync(connection, transaction, stack.Id, cancellationToken);
            else await items.SetQuantityAsync(connection, transaction, stack.Id, stack.Quantity - taken, cancellationToken);
        }
        // Lock all affected pairs first, in a stable order, so independent mission rows read each prior committed standing.
        var standingGains = standings.Where(gain => Math.Abs(gain.Amount) > ZeroStandingChangeEpsilon).ToArray();
        foreach (var ownerId in standingGains.Select(gain => gain.EntityId).Distinct().OrderBy(ownerId => ownerId))
        {
            await Sql.ExecuteAsync(connection, transaction,
                "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", cancellationToken,
                $"mission-standing:{characterId}:{ownerId}");
        }
        var standingModifications = new List<PyValue>(standingGains.Length);
        foreach (var gain in standingGains)
        {
            var kind = Eve.Relations.RelationKinds.Standing.Name;
            var current = await relations.ValueAsync(kind, gain.EntityId, characterId, 0, connection, transaction, cancellationToken);
            var next = gain.ResultingStanding(current);
            var rawChange = gain.Diminishing || current == next
                ? gain.Amount
                : (next - current) / (next > current ? 10d - current : 10d + current);
            var reason = JsonSerializer.Serialize(new
            {
                eventTypeID = AgentMissionStandingEventTypeId,
                eventDateTime = Py.FileTimeFromUnixMs(now.ToUnixTimeMilliseconds()),
                modification = rawChange,
                msg = gain.Message,
                int_1 = (int?)null,
                int_2 = (int?)null,
                int_3 = (int?)null,
            });
            await relations.SetAsync(connection, transaction, kind, gain.EntityId, characterId, next, reason,
                cancellationToken: cancellationToken, recordHistoryWhenUnchanged: true);
            standingModifications.Add(new PyList([
                new PyInt(gain.EntityId),
                new PyInt(characterId),
                Py.Number(rawChange),
                Py.Number(-10),
                Py.Number(10),
            ]));
        }
        await transaction.CommitAsync(cancellationToken);
        if (rewardItemId is { } id && itemReward is not null) afterItemCommit?.Invoke(id, itemReward);
        afterWalletCommit?.Invoke();
        foreach (var loyaltyChange in loyaltyChanges) loyalty!.AnnounceCommitted(loyaltyChange);
        if (standingModifications.Count > 0 && afterStandingCommit is not null)
            await afterStandingCommit(new PyList(standingModifications));
        agentMissionStore.Announce(change);
        return true;
    }


    private async Task GrantObjectiveItemAsync(long characterId, int typeId, long quantity, long stationId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var held = await HeldQuantityAsync(characterId, typeId, cancellationToken);
        if (held < quantity)
            await items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(typeId, characterId, stationId, Eve.Inventory.ItemFlags.Hangar, quantity - held), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>A courier's cargo: the quantity (singletons when the data says so) created into the hangar of the station, tagged with the mission.</summary>
    internal static async Task GrantCargoAsync(NpgsqlDataSource source, PgItemStore items,
        long characterId, string cargoTag, int typeId, long quantity, bool singleton, long stationId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext($1))", connection, transaction))
        {
            gate.Parameters.AddWithValue($"agent-courier:{characterId}:{cargoTag}");
            await gate.ExecuteNonQueryAsync(cancellationToken);
        }
        var owned = await items.LockOwnedOfTypeAsync(connection, transaction, characterId, typeId, cancellationToken);
        if (owned.Any(item => item.CustomInfo == cargoTag))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        await items.CreateAsync(connection, transaction,
            new Eve.Inventory.NewItem(typeId, characterId, stationId, Eve.Inventory.ItemFlags.Hangar, quantity, Singleton: singleton,
                CustomInfo: cargoTag), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }


    internal static async Task TakeCargoAsync(NpgsqlDataSource source, PgItemStore items,
        long characterId, string cargoTag, int typeId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var stack in await items.LockOwnedOfTypeAsync(connection, transaction, characterId, typeId, cancellationToken))
        {
            if (stack.CustomInfo == cargoTag) await items.DeleteAsync(connection, transaction, stack.Id, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>The quantity of the type the pilot holds (all owned stacks).</summary>
    private async Task<long> HeldQuantityAsync(long characterId, int typeId, CancellationToken cancellationToken) =>
        (await items.OwnedByAsync(characterId, cancellationToken)).Where(item => item.TypeId == typeId).Sum(item => item.Quantity);

    private long ActiveShipIdOf(long characterId) => FleetSessionForCharacter(characterId)?.GetInt("shipid") ?? 0;

    private async Task<long> CourierDeliveryQuantityAsync(long characterId, string cargoTag, int typeId, long stationId,
        CancellationToken cancellationToken)
    {
        var activeShipId = ActiveShipIdOf(characterId);
        var owned = await items.OwnedByAsync(characterId, cancellationToken);
        var shipIsDockedAtDestination = activeShipId > 0 && owned.Any(item => item.Id == activeShipId &&
            item.OwnerId == characterId && item.LocationId == stationId && item.Flag == Eve.Inventory.ItemFlags.Hangar);
        return owned.Where(item => item.TypeId == typeId && item.CustomInfo == cargoTag &&
                (item.LocationId == stationId && item.Flag == Eve.Inventory.ItemFlags.Hangar ||
                 shipIsDockedAtDestination && item.LocationId == activeShipId && item.Flag == Eve.Inventory.ItemFlags.Cargo))
            .Sum(item => item.Quantity);
    }

    /// <summary>The ISK of a mission reward: one idempotent wallet adjustment, in its own transaction.</summary>
    private async Task CreditMissionIskAsync(long characterId, decimal amount, long counterpartyId, int refTypeId, string reason, string operationKey, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var balances = new Dictionary<long, decimal>();
        await SettleMissionWalletRewardsAsync(connection, transaction, characterId,
            [new MissionWalletReward(amount, counterpartyId, refTypeId, reason, operationKey)], now(), balances, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        AnnounceMissionBalances(balances);
    }

    private void AnnounceMissionBalances(Dictionary<long, decimal> balances)
    {
        foreach (var (walletOwner, balance) in balances)
            economyWallets.AnnounceCommitted(new(walletOwner, 1000, balance));
    }

    private async Task SettleMissionWalletRewardsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, IReadOnlyList<MissionWalletReward> rewards, long paidAt, Dictionary<long, decimal> balances,
        CancellationToken cancellationToken)
    {
        foreach (var reward in rewards)
        {
            BountyTaxTerms? terms = null;
            if (reward.RefTypeId == MissionDungeonRuntime.AgentMissionRewardRefType && reward.Amount >= NpcBounty.MinimumCorporationTax)
            {
                var member = await corporations.MemberAsync(characterId, cancellationToken);
                var corporation = member is null ? null : await corporations.GetAsync(member.CorporationId, cancellationToken);
                if (corporation is not null)
                    terms = new BountyTaxTerms(corporation.Id, corporation.IsNpc, corporation.TaxRate);
            }

            var tax = terms is null ? 0m : NpcBounty.CorporationTaxOf(reward.Amount, terms.TaxRate);
            var memberReason = tax > 0
                ? reward.Reason + "\n" + string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{NpcBounty.CorporationTaxRefType}: [{terms!.CorporationId}, {tax:0.########}]")
                : reward.Reason;
            if (reward.Amount - tax > 0)
            {
                var settlement = await economyWallets.AdjustWithReceiptAsync(connection, transaction, characterId, reward.Amount - tax, reward.CounterpartyId,
                    reward.RefTypeId, memberReason, paidAt, reward.OperationKey, cancellationToken);
                if (!settlement.Replayed)
                    balances[characterId] = settlement.Balance;
            }

            if (tax > 0 && terms is { IsNpc: false, CorporationId: > 0 })
            {
                var settlement = await economyWallets.AdjustAsync(connection, transaction, new WalletAccount(terms.CorporationId), tax, characterId, 59885,
                    "Corporation tax on agent mission rewards", paidAt, reward.OperationKey + ":corp-tax",
                    reward.OperationKey + ":corp-tax", cancellationToken);
                if (!settlement.Replayed)
                    balances[terms.CorporationId] = settlement.Entries.Single().Balance;
            }
        }
    }


    internal async ValueTask<Eve.Agents.AgentMissionContent?> PickOfferAsync(AgentMissionAgentData agent, long characterId, CancellationToken ct)
    {

        if (await StorylineOffersService.PickAsync(agent, characterId, ct) is { } storylineOffer) return storylineOffer;
        var completed = await agentMissionStore.ReadCompletedAsync(characterId, ct);
        var failed = await agentMissionStore.ReadFailedAsync(characterId, ct);
        var now = DateTimeOffset.UtcNow;
        var completedAt = completed.GroupBy(item => item.MissionId).ToDictionary(group => group.Key, group => group.Max(item => item.CompletedAt));
        if ((Eve.Services.Core.EpicArcOffers.Pick(agentMissionStatic, agent.AgentId, completed, now, failed) ??
                Eve.Services.Core.BasicKillOffers.Pick(agentMissionStatic, agent, completedAt, now,
                    dungeon => dungeonWavesDirector?.StartRefusalOf(dungeon) is null) ??
                Eve.Services.Core.BasicKillOffers.PickCourier(agentMissionStatic, agent, completedAt, now) ??
                Eve.Services.Core.BasicKillOffers.PickMining(agentMissionStatic, agent, completedAt, now,
                    dungeon => dungeonWavesDirector?.StartRefusalOf(dungeon) is null, IsMiningMission)) is not { } missionId ||
            agentMissionStatic.Mission(missionId) is not { } mission)
            return null;

        if (agentMissionStatic.IsEpicArcStep(missionId))
            mission = agentMissionStatic.SelectedBranch(mission, await agentMissionStore.ReadAsync(characterId, agent.AgentId, ct));
        return new Eve.Agents.AgentMissionContent(mission.MissionId, mission.NameId, mission.NameEn, agent.MissionKind,
            agent.ImportantMission, mission.ExpirationMinutes);
    }
}

/// <summary>The host's side of <see cref="IMissionDungeonHost"/>: the space's pilot presence, the wave director's start and the wallet.</summary>
internal sealed class SpaceMissionDungeonHost(
    Func<long, int, bool> isPilotInSystem,
    Func<long, int, long, Eve.Agents.AgentMissionRecord, CancellationToken, Task<string?>> startDungeon,
    Func<long, decimal, long, int, string, string, CancellationToken, Task> creditIsk,
    Func<long, long, DateTimeOffset, string, IReadOnlyList<MissionStandingGain>, IReadOnlyList<(int TypeId, long Quantity, string? Tag)>, long, long,
        CancellationToken, long, long, IReadOnlyList<MissionWalletReward>?, MissionItemReward?, Task<bool>> completeMission,
    Func<long, int, long, long, CancellationToken, Task> grantItem,
    Func<long, int, CancellationToken, Task<long>> heldQuantity,
    Func<long, string, int, long, CancellationToken, Task<long>> courierDeliveryQuantity,
    Func<long, long> activeShipIdOf,
    Func<long, string, int, long, bool, long, CancellationToken, Task> grantCargo,
    Func<long, string, int, CancellationToken, Task> takeCargo) : IMissionDungeonHost
{
    public bool IsPilotInSystem(long characterId, int solarSystemId) => isPilotInSystem(characterId, solarSystemId);

    public Task<string?> StartDungeonAsync(long characterId, int solarSystemId, long dungeonId, Eve.Agents.AgentMissionRecord mission, CancellationToken cancellationToken) =>
        startDungeon(characterId, solarSystemId, dungeonId, mission, cancellationToken);

    public Task CreditIskAsync(long characterId, decimal amount, long counterpartyId, int refTypeId, string reason, string operationKey, CancellationToken cancellationToken) =>
        creditIsk(characterId, amount, counterpartyId, refTypeId, reason, operationKey, cancellationToken);

    public Task<bool> CompleteMissionAsync(long characterId, long agentId, DateTimeOffset now, string reference,
        IReadOnlyList<MissionStandingGain> standings, IReadOnlyList<(int TypeId, long Quantity, string? Tag)> consume,
        long loyaltyPoints, long issuerCorporationId, CancellationToken cancellationToken,
        long deliveryStationId = 0, long activeShipId = 0, IReadOnlyList<MissionWalletReward>? walletRewards = null, MissionItemReward? itemReward = null) =>
        completeMission(characterId, agentId, now, reference, standings, consume, loyaltyPoints, issuerCorporationId,
            cancellationToken, deliveryStationId, activeShipId, walletRewards, itemReward);

    public Task GrantObjectiveItemAsync(long characterId, int typeId, long quantity, long stationId, CancellationToken cancellationToken) =>
        grantItem(characterId, typeId, quantity, stationId, cancellationToken);

    public Task<long> HeldQuantityAsync(long characterId, int typeId, CancellationToken cancellationToken) =>
        heldQuantity(characterId, typeId, cancellationToken);

    public Task<long> CourierDeliveryQuantityAsync(long characterId, string cargoTag, int typeId, long stationId,
        CancellationToken cancellationToken) => courierDeliveryQuantity(characterId, cargoTag, typeId, stationId, cancellationToken);

    public long ActiveShipIdOf(long characterId) => activeShipIdOf(characterId);

    public Task GrantCargoAsync(long characterId, string cargoTag, int typeId, long quantity, bool singleton, long stationId, CancellationToken cancellationToken) =>
        grantCargo(characterId, cargoTag, typeId, quantity, singleton, stationId, cancellationToken);

    public Task TakeCargoAsync(long characterId, string cargoTag, int typeId, CancellationToken cancellationToken) =>
        takeCargo(characterId, cargoTag, typeId, cancellationToken);
}
