using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Agents;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

public sealed record AgentMissionAgentData(
    long AgentId,
    long AgentTypeId,
    long DivisionId,
    long Level,
    long? StationId,
    long CorporationId,
    bool IsLocatorAgent,
    bool IsInSpace,
    long? CareerId,
    bool ImportantMission,
    string MissionKind,
    string MissionTypeLabel,
    long? SpecialityId,
    long? StationTypeId,
    long? BloodlineId,
    long? SolarSystemId,
    long? DungeonId,
    long? SpawnPointId,
    long? TypeId,
    long? BaseLocationId = null,
    string? AgentName = null,
    long? FactionId = null);

public sealed record AgentMissionTravelTarget(long SolarSystemId, long? ItemId, double? X, double? Y, double? Z);

public sealed record AgentMissionRpcCallbacks(
    Func<CancellationToken, ValueTask<IReadOnlyList<AgentMissionAgentData>>>? ReadAgents = null,
    Func<CancellationToken, ValueTask<IReadOnlyList<long>>>? ReadDisabledMissions = null,
    Func<long, CancellationToken, ValueTask<IReadOnlyList<long>>>? ReadPlausibleMissionIds = null,
    Func<CancellationToken, ValueTask<JsonObject?>>? ReadEpicArcMessages = null,
    Func<long, CancellationToken, ValueTask<long?>>? ReadSolarSystemOfAgent = null,
    Func<long, long, CancellationToken, ValueTask<HeldMissionView?>>? ReadHeldMission = null,
    Func<long, long, long, CancellationToken, ValueTask<IReadOnlyDictionary<long, double>>>? ReadStandingGainsForMission = null,
    Func<long, long, CancellationToken, ValueTask>? RemoveOfferFromJournal = null,
    Func<long, long?, CancellationToken, ValueTask<PyValue?>>? ReadDungeonShipRestrictions = null,
    Func<long, long, CancellationToken, ValueTask<PyValue?>>? ReadInfoServiceDetails = null,
    Func<ClientSession, AgentMissionTravelTarget, bool, double, bool, PyValue, CancellationToken, ValueTask>? TravelToLocation = null,
    Func<ClientSession, long, CancellationToken, ValueTask>? WarpToAgentInSpace = null,
    Func<long, bool>? IsKnownMissionContent = null,
    Func<long, long, CancellationToken, Task<bool>>? AreFleetMates = null,
    Func<long, long, JsonObject, CancellationToken, ValueTask<MissionDungeonLocation?>>? ReadMissionDungeon = null,
    Func<long, CancellationToken, ValueTask<EpicMissionHistory>>? ReadEpicArcHistory = null);

// Readers return persisted character mission state, character-owned bookmark records,
// and the character's already-resolved seven-field research rows. They never write.
public sealed class AgentMissionService(
    Func<long, CancellationToken, ValueTask<JsonObject?>> readMissionState,
    Func<long, IReadOnlyList<long>, CancellationToken, ValueTask<IReadOnlyDictionary<long, JsonObject>>> readBookmarks,
    Func<long, CancellationToken, ValueTask<JsonArray?>> readResearchRows,
    Func<long, long, ClientSession, bool>? isAtAgentLocation = null,
    AgentMissionRpcCallbacks? rpcCallbacks = null,
    AgentDialogueSources? dialogue = null,
    Func<long>? nowUnixMs = null) : IService, IBoundObjectReleaseHandler
{


    private readonly AgentDialogueMachine? _dialogue = dialogue is null ? null : new AgentDialogueMachine(dialogue);
    private readonly Func<long> _nowUnixMs = nowUnixMs ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());


    private readonly ConcurrentDictionary<string, long> _agentByBoundObject = new(StringComparer.Ordinal);

    private static readonly string[] AgentColumns =
    [
        "agentID", "agentTypeID", "divisionID", "level", "stationID", "corporationID",
        "isLocatorAgent", "isInSpace", "careerID", "importantMission", "missionKind",
        "missionTypeLabel", "specialityID", "stationTypeID", "bloodlineID", "solarsystemID", "factionID",
    ];

    public string Name => "agentMgr";

    public bool HasMethod(string method) => method is
        "MachoResolveObject" or
        "MachoBindObject" or
        "DoAction" or
        "GetMissionBriefingInfo" or
        "GetMissionObjectiveInfo" or
        "GetMissionJournalInfo" or
        "GetMissionKeywords" or
        "GetStandingGainsForMission" or
        "RemoveOfferFromJournal" or
        "GetMyJournalDetails" or
        "GetAgents" or
        "GetCompletedCareerAgentIDs" or
        "GetAgentLocationWrap" or
        "GetDisabledMissions" or
        "GetMessagesForEpicArcMissions" or
        "GetMyEpicArcStatus" or
        "GetPlausibleMissionIDs" or
        "GetSolarSystemOfAgent" or
        "GetDungeonShipRestrictions" or
        "GetEntryPoint" or
        "GetInfoServiceDetails" or
        "GetReplayTimestamp" or
        "GotoLocation" or
        "IsCheatingWithAgent" or
        "ShouldAlwaysAllowReplay" or
        "WarpToAgentInSpace" or
        "WarpToLocation" or
        "GetStaticBlob";

    public void OnBoundObjectReleased(string oid, ClientSession? session) => _agentByBoundObject.TryRemove(oid, out _);


    public long BoundAgentId(ServiceCall call) =>
        call.BoundObjectId is { } oid && _agentByBoundObject.TryGetValue(oid, out var agentId) ? agentId : 0;

    public ValueTask<PyValue> CallAsync(ServiceCall call) => call.Method switch
    {
        "MachoResolveObject" => ValueTask.FromResult<PyValue>(new PyInt(MachoMessage.ProxyNodeId)),
        "MachoBindObject" => BindAsync(call),
        "DoAction" => DoActionAsync(call),
        "GetMyJournalDetails" => ReadAsync(call),
        "GetAgents" => ReadAgentsAsync(call),
        "GetCompletedCareerAgentIDs" => ReadCompletedCareerAgentIdsAsync(call),
        "GetDisabledMissions" => ReadDisabledMissionsAsync(call),
        "GetMessagesForEpicArcMissions" => ReadEpicArcMessagesAsync(call),
        "GetMyEpicArcStatus" => ReadMyEpicArcStatusAsync(call),
        "GetPlausibleMissionIDs" => ReadPlausibleMissionIdsAsync(call),
        "GetSolarSystemOfAgent" => ReadSolarSystemOfAgentAsync(call),
        "GetDungeonShipRestrictions" => ReadDungeonShipRestrictionsAsync(call),
        "GetEntryPoint" => ReadEntryPointAsync(call),
        "GetInfoServiceDetails" => ReadInfoServiceDetailsAsync(call),
        // Declining affects standing penalties, but does not delay the next offer.
        "GetReplayTimestamp" => ValueTask.FromResult<PyValue>(PyNone.Instance),
        "GotoLocation" => TravelToLocationAsync(call, warp: false),
        "IsCheatingWithAgent" => ValueTask.FromResult<PyValue>(PyBool.False),
        "ShouldAlwaysAllowReplay" => ValueTask.FromResult<PyValue>(PyBool.False),
        "WarpToAgentInSpace" => WarpToAgentInSpaceAsync(call),
        "WarpToLocation" => TravelToLocationAsync(call, warp: true),
        "GetStaticBlob" => ValueTask.FromResult<PyValue>(new PyStr("")),
        "GetAgentLocationWrap" => ReadAgentLocationWrapAsync(call),
        "GetMissionBriefingInfo" => ReadMissionBriefingInfoAsync(call),
        "GetMissionObjectiveInfo" => ReadHeldMissionAsync(call, MissionViews.Objective),
        "GetMissionJournalInfo" => ReadHeldMissionAsync(call, MissionViews.JournalInfo),
        "GetMissionKeywords" => ReadMissionKeywordsAsync(call),
        "GetStandingGainsForMission" => ReadStandingGainsForMissionAsync(call),
        "RemoveOfferFromJournal" => RemoveOfferFromJournalAsync(call),
        _ => throw MachoErrors.ThrowUserError("CustomInfo",
            ("info", new PyStr($"The agent service method {call.Method} is not available on this server yet."))),
    };

    /// <summary>


    /// </summary>
    private async ValueTask<PyValue> ReadAgentLocationWrapAsync(ServiceCall call)
    {
        var agent = await BoundAgentAsync(call);
        return AgentLocationWrap(agent);
    }


    private async ValueTask<PyValue> ReadHeldMissionAsync(ServiceCall call, Func<HeldMissionView, PyDict> answer)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var characterId = Positive(call.Session.Get("charid"));
        var agentId = BoundAgentId(call);
        if (characterId == 0 || agentId == 0 || rpcCallbacks?.ReadHeldMission is not { } readHeld) return PyNone.Instance;
        var requested = call.Arg(0);
        if (requested is PyNone)
            requested = call.Kwarg("charID") ?? PyNone.Instance;
        var ownerId = requested switch
        {
            PyNone => characterId,
            _ when JsSemantics.StringValue(requested) is { } text && text.All(char.IsAsciiDigit) => PositiveString(text),
            _ => Positive(requested),
        };
        if (ownerId == 0 || (ownerId != characterId &&
            (rpcCallbacks.AreFleetMates is not { } areFleetMates || !await areFleetMates(characterId, ownerId, call.Cancellation))))
            return PyNone.Instance;
        var content = call.Kwarg("contentID") ?? call.Arg(1);
        var contentId = JsSemantics.StringValue(content) is { } contentText ? PositiveString(contentText) : Positive(content);
        if (content is not PyNone && contentId == 0)
            return PyNone.Instance;

        var view = await readHeld(ownerId, agentId, call.Cancellation);
        return view is not null && (content is PyNone || view.Record.Content.MissionId == contentId)
            ? answer(view)
            : PyNone.Instance;
    }

    private async ValueTask<PyValue> ReadMissionBriefingInfoAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var characterId = Positive(call.Session.Get("charid"));
        var agentId = BoundAgentId(call);
        if (characterId == 0 || agentId == 0 || rpcCallbacks?.ReadHeldMission is not { } readHeld)
            return PyNone.Instance;
        var mission = await readHeld(characterId, agentId, call.Cancellation);
        call.Cancellation.ThrowIfCancellationRequested();
        if (mission is null || rpcCallbacks?.ReadAgents is not { } readAgents) return PyNone.Instance;
        var agent = (await readAgents(call.Cancellation)).FirstOrDefault(item => item.AgentId == agentId);
        call.Cancellation.ThrowIfCancellationRequested();
        return agent is null ? PyNone.Instance : MissionViews.Briefing(agent, mission, DateTimeOffset.UtcNow);
    }

    private async ValueTask<PyValue> ReadMissionKeywordsAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var characterId = Positive(call.Session.Get("charid"));
        var agentId = BoundAgentId(call);
        if (characterId == 0 || agentId == 0) return new PyDict([]);
        var agent = rpcCallbacks?.ReadAgents is { } readAgents
            ? (await readAgents(call.Cancellation)).FirstOrDefault(item => item.AgentId == agentId)
            : null;
        call.Cancellation.ThrowIfCancellationRequested();
        if (agent is null) return new PyDict([]);
        var mission = rpcCallbacks?.ReadHeldMission is { } readHeld
            ? await readHeld(characterId, agentId, call.Cancellation)
            : null;
        call.Cancellation.ThrowIfCancellationRequested();
        if (mission is not null) return MissionViews.Keywords(agent, mission);
        var content = call.Args.Count > 0 ? call.Arg(0) : null;
        var contentId = Positive(content);
        if (contentId > 0 && rpcCallbacks?.IsKnownMissionContent?.Invoke(contentId) == true &&
            agent.SolarSystemId is > 0)
            return MissionViews.DungeonKeywords(agent.SolarSystemId.Value);
        var missionName = MissionContentName(content);
        return MissionViews.Keywords(agent, missionName);
    }

    private async ValueTask<PyValue> ReadDungeonShipRestrictionsAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var dungeonId = Positive(call.Args.Count > 0 ? call.Arg(0) : null);
        if (dungeonId == 0 || rpcCallbacks?.ReadDungeonShipRestrictions is not { } readRestrictions)
            return PyNone.Instance;
        var gateId = Positive(call.Args.Count > 1 ? call.Arg(1) : null);
        return await readRestrictions(dungeonId, gateId > 0 ? gateId : null, call.Cancellation)
            ?? PyNone.Instance;
    }

    private async ValueTask<PyValue> ReadEntryPointAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var target = await ResolveMissionLocationTargetAsync(call, "dungeon", 0);
        return target is { X: { } x, Y: { } y, Z: { } z }
            ? new PyList([new PyReal(x), new PyReal(y), new PyReal(z)])
            : PyNone.Instance;
    }

    private async ValueTask<PyValue> ReadInfoServiceDetailsAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var characterId = Positive(call.Session.Get("charid"));
        var agentId = BoundAgentId(call);
        if (characterId == 0 || agentId == 0 || rpcCallbacks?.ReadInfoServiceDetails is not { } readDetails)
            return PyNone.Instance;
        return await readDetails(characterId, agentId, call.Cancellation) ?? PyNone.Instance;
    }

    private async ValueTask<PyValue> TravelToLocationAsync(ServiceCall call, bool warp)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var role = call.Args.Count > 0 ? (JsSemantics.StringValue(call.Arg(0)) ?? "").Trim().ToLowerInvariant() : "";
        role = role switch
        {
            "objective.source" => "source",
            "objective.destination" => "destination",
            "objective" or "dungeon" or "agenthomebase" => role,
            _ => "",
        };
        var agentId = BoundAgentId(call);
        var referringIndex = warp ? 4 : 2;
        var referringAgentId = Positive(call.Args.Count > referringIndex ? call.Arg(referringIndex) : null);
        var target = role.Length == 0 ? null : await ResolveMissionLocationTargetAsync(call, role, referringAgentId);
        if (target is null) return PyNone.Instance;
        if (rpcCallbacks?.TravelToLocation is not { } travel)
            throw new InvalidOperationException("agentMgr travel is not wired to the space runtime");
        var range = warp && call.Args.Count > 2 ? Number(call.Arg(2)) : 0d;
        await travel(call.Session, target, warp, double.IsFinite(range) ? range : 0d,
            warp && JsSemantics.Truthy(call.Arg(3)), call.Arg(5), call.Cancellation);
        return PyNone.Instance;
    }

    private async ValueTask<PyValue> WarpToAgentInSpaceAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var agentId = Positive(call.Args.Count > 0 ? call.Arg(0) : null);
        if (agentId == 0) agentId = BoundAgentId(call);
        if (agentId == 0) return PyNone.Instance;
        if (rpcCallbacks?.WarpToAgentInSpace is not { } warp)
            throw new InvalidOperationException("agentMgr agent warp is not wired to the space runtime");
        await warp(call.Session, agentId, call.Cancellation);
        return PyNone.Instance;
    }

    private async ValueTask<AgentMissionTravelTarget?> ResolveMissionLocationTargetAsync(
        ServiceCall call, string role, long referringAgentId)
    {
        var characterId = Positive(call.Session.Get("charid"));
        var boundAgentId = BoundAgentId(call);
        if (characterId == 0 || boundAgentId == 0) return null;
        var agentId = referringAgentId > 0 ? referringAgentId : boundAgentId;
        var state = await readMissionState(characterId, call.Cancellation);
        call.Cancellation.ThrowIfCancellationRequested();
        var mission = state?["missionsByAgentID"]?[agentId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject;

        if (role == "dungeon" && mission is not null && rpcCallbacks?.ReadMissionDungeon is { } readDungeon &&
            await readDungeon(characterId, agentId, mission, call.Cancellation) is { X: { } x, Y: { } y, Z: { } z } site)
            return new AgentMissionTravelTarget(site.SolarSystemId, null, x, y, z);

        if (mission?["bookmarkIDsByRole"] is JsonObject roleBookmarks &&
            Positive(roleBookmarks[role]) is > 0 and var bookmarkId)
        {
            var rows = await readBookmarks(characterId, [bookmarkId], call.Cancellation);
            call.Cancellation.ThrowIfCancellationRequested();
            if (rows.TryGetValue(bookmarkId, out var bookmark) &&
                string.Equals(Text(bookmark["metadata"]?["role"]), role, StringComparison.OrdinalIgnoreCase) &&
                Positive(bookmark["metadata"]?["agentID"]) == agentId)
            {
                if (TravelTarget(bookmark, bookmark["metadata"] as JsonObject) is { } bookmarkTarget)
                {
                    if (role != "dungeon")
                        return bookmarkTarget;
                    // Dungeon bookmarks can name the system as their location; only coordinates identify the entry.
                    if (bookmarkTarget is { X: not null, Y: not null, Z: not null })
                        return bookmarkTarget with { ItemId = null };
                }
            }
        }

        if (role == "dungeon")
        {
            var point = mission?["missionPosition"] as JsonObject;
            return TravelPoint(point, Positive(mission?["missionSystemID"]));
        }
        if (role == "source" && mission?["pickupLocation"] is JsonObject pickup)
            return TravelTarget(pickup, null);
        if (role is "destination" or "objective" && mission?["dropoffLocation"] is JsonObject dropoff)
            return TravelTarget(dropoff, null);
        if (role is "agenthomebase" or "objective")
        {
            var agent = rpcCallbacks?.ReadAgents is { } readAgents
                ? (await readAgents(call.Cancellation)).FirstOrDefault(item => item.AgentId == agentId)
                : null;
            call.Cancellation.ThrowIfCancellationRequested();
            if (agent is not null && agent.StationId is > 0 and var stationId)
                return new AgentMissionTravelTarget(agent.SolarSystemId ?? 0, stationId, null, null, null);
        }
        return null;
    }

    private static AgentMissionTravelTarget? TravelTarget(JsonObject location, JsonObject? metadata)
    {
        var itemId = Positive(location["itemID"]);
        if (itemId == 0) itemId = Positive(location["locationID"]);
        var systemId = Positive(metadata?["solarsystemID"]);
        if (systemId == 0) systemId = Positive(location["solarsystemID"]);
        if (TryNumber(location["x"], out var x) && TryNumber(location["y"], out var y) && TryNumber(location["z"], out var z))
            return new AgentMissionTravelTarget(systemId, itemId > 0 ? itemId : null, x, y, z);
        return itemId > 0 ? new AgentMissionTravelTarget(systemId, itemId, null, null, null) : null;
    }

    private static AgentMissionTravelTarget? TravelPoint(JsonObject? point, long systemId) =>
        point is not null && TryNumber(point["x"], out var x) && TryNumber(point["y"], out var y) &&
        TryNumber(point["z"], out var z)
            ? new AgentMissionTravelTarget(systemId, null, x, y, z)
            : null;

    private async ValueTask<PyValue> ReadStandingGainsForMissionAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var characterId = Positive(call.Session.Get("charid"));
        var agentId = BoundAgentId(call);
        var contentId = Positive(call.Args.Count > 0 ? call.Arg(0) : null);
        if (characterId == 0 || agentId == 0 || contentId == 0 ||
            rpcCallbacks?.ReadStandingGainsForMission is not { } readGains)
            return new PyDict([]);
        var gains = await readGains(characterId, agentId, contentId, call.Cancellation);
        call.Cancellation.ThrowIfCancellationRequested();
        return new PyDict(
        [
            .. gains.Where(pair => pair.Key > 0 && double.IsFinite(pair.Value))
                .OrderBy(pair => pair.Key)
                .Select(pair => new KeyValuePair<PyValue, PyValue>(new PyInt(pair.Key), new PyReal(pair.Value))),
        ]);
    }

    private async ValueTask<PyValue> RemoveOfferFromJournalAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var characterId = Positive(call.Session.Get("charid"));
        var agentId = BoundAgentId(call);
        if (characterId == 0 || agentId == 0) return PyNone.Instance;
        if (rpcCallbacks?.RemoveOfferFromJournal is not { } removeOffer)
            throw MachoErrors.ThrowUserError("CustomInfo",
                ("info", new PyStr("The agent mission store is not available on this server.")));
        try
        {
            await removeOffer(characterId, agentId, call.Cancellation);
        }
        catch (AgentMissionRefusedException refused) when (refused.Reason == "not_offered")
        {
            // The journal can still show an offer after that mission has advanced.
        }
        catch (AgentMissionRefusedException refused)
        {
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr(refused.Message)));
        }
        call.Cancellation.ThrowIfCancellationRequested();
        return PyNone.Instance;
    }

    private async ValueTask<AgentMissionAgentData> BoundAgentAsync(ServiceCall call)
    {
        var agentId = BoundAgentId(call);
        if (agentId == 0)
        {
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("This call is not on a bound agent.")));
        }
        var agents = rpcCallbacks?.ReadAgents is { } readAgents
            ? await readAgents(call.Cancellation)
            : Array.Empty<AgentMissionAgentData>();
        return agents.FirstOrDefault(agent => agent.AgentId == agentId)
            ?? throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("That agent is not known.")));
    }


    public static PyDict AgentLocationWrap(AgentMissionAgentData agent)
    {
        static KeyValuePair<PyValue, PyValue> Field(string name, PyValue value) => new(new PyStr(name), value);
        static PyValue Id(long? value) => value is > 0 ? new PyInt(value.Value) : PyNone.Instance;
        if (agent.IsInSpace && agent.SolarSystemId is { } system)
        {
            return new PyDict(new List<KeyValuePair<PyValue, PyValue>>
            {
                Field("locationID", new PyInt(system)),
                Field("typeID", new PyInt(5)),
                Field("solarsystemID", new PyInt(system)),
                Field("locationType", new PyStr("agentinspace")),
                Field("agentInSpaceTypeID", Id(agent.TypeId)),
                Field("dungeonID", Id(agent.DungeonId)),
                Field("spawnPointID", Id(agent.SpawnPointId)),
                Field("source", new PyStr("sde:agentsInSpace")),
            });
        }
        if (agent.StationId is { } station)
        {
            return new PyDict(new List<KeyValuePair<PyValue, PyValue>>
            {
                Field("typeID", new PyInt(agent.StationTypeId is > 0 ? agent.StationTypeId.Value : 1531)),
                Field("solarsystemID", new PyInt(agent.SolarSystemId ?? 0)),
                Field("locationID", new PyInt(station)),
            });
        }
        return new PyDict(new List<KeyValuePair<PyValue, PyValue>>
        {
            Field("locationID", new PyInt(agent.SolarSystemId ?? 0)),
            Field("typeID", new PyInt(5)),
            Field("solarsystemID", new PyInt(agent.SolarSystemId ?? 0)),
            Field("locationType", new PyStr("solarsystem")),
        });
    }

    /// <summary>


    /// </summary>
    private async ValueTask<PyValue> BindAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var parameter = call.Arg(0) switch
        {
            PyTuple { Items.Count: > 0 } tuple => tuple.Items[0],
            PyList { Items.Count: > 0 } list => list.Items[0],
            var scalar => scalar,
        };
        var agentId = Positive(parameter);
        var agents = rpcCallbacks?.ReadAgents is { } readAgents
            ? await readAgents(call.Cancellation)
            : Array.Empty<AgentMissionAgentData>();
        if (agentId == 0 || agents.All(agent => agent.AgentId != agentId))
        {
            throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("That agent is not known.")));
        }

        var nestedMethod = call.Arg(1) is PyTuple { Items.Count: > 0 } pending ? JsSemantics.StringValue(pending.Items[0]) : null;
        if (nestedMethod is not null && (nestedMethod == "MachoBindObject" || !HasMethod(nestedMethod)))
        {
            throw new InvalidOperationException($"agentMgr has no bound method {nestedMethod}");
        }

        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        _agentByBoundObject[oid] = agentId;
        var bound = new PySubStruct(new PySubStream(Py.Tuple(
            new PyStr(oid),
            new PyLong(Py.FileTimeFromUnixMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())))));
        PyValue result = PyNone.Instance;
        if (call.Arg(1) is PyTuple { Items.Count: > 0 } nested && JsSemantics.StringValue(nested.Items[0]) is { } method)
        {
            var args = nested.Items.Count > 1
                ? nested.Items[1] switch { PyTuple tuple => tuple.Items, PyList list => list.Items, _ => [] }
                : [];
            result = await CallAsync(new ServiceCall
            {
                Method = method,
                Args = args,
                Kwargs = nested.Items.Count > 2 ? nested.Items[2] : PyNone.Instance,
                Session = call.Session,
                CallId = call.CallId,
                BoundObjectId = oid,
                BoundObjectParameters = call.Arg(0),
                Cancellation = call.Cancellation,
            });
        }
        return Py.Tuple(bound, result);
    }

    /// <summary>


    /// </summary>
    private async ValueTask<PyValue> DoActionAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var agentId = BoundAgentId(call);
        var characterId = Positive(call.Session.Get("charid"));
        if (_dialogue is null || agentId == 0 || characterId == 0)
        {
            throw new InvalidOperationException("DoAction needs a bound agent, a character and the dialogue sources");
        }
        var agents = rpcCallbacks?.ReadAgents is { } readAgents
            ? await readAgents(call.Cancellation)
            : Array.Empty<AgentMissionAgentData>();
        var agent = agents.FirstOrDefault(candidate => candidate.AgentId == agentId)
            ?? throw MachoErrors.ThrowUserError("CustomInfo", ("info", new PyStr("That agent is not known.")));
        var atLocation = isAtAgentLocation?.Invoke(characterId, agentId, call.Session) == true;
        var step = await _dialogue.StepAsync(
            characterId, agent, call.Args.Count > 0 ? call.Args[0] : PyNone.Instance, atLocation, call.Cancellation,
            call.Session.DockedLocationId ?? 0);
        if (step.Reply is { } reply) return reply.ToWire();
        // The client is asked first: the window gets the provisional answer now, and the reply when the client has answered.
        var prompt = step.Prompt!;
        return new PyDeferred(context =>
        {
            context.Provisional();
            Ask(prompt, context);
            return Task.CompletedTask;
        });
    }


    private static void Ask(AgentDialoguePrompt prompt, DeferredContext context)
    {
        if (!context.Session.SendClientCall("agents", prompt.Method, prompt.Args, answer => _ = Answer(prompt, answer, context), prompt.Kwargs))
            _ = Answer(prompt, null, context);
    }


    private static async Task Answer(AgentDialoguePrompt prompt, PyValue? answer, DeferredContext context)
    {
        try
        {
            var step = await prompt.Then(answer);
            if (step.Prompt is { } next)
            {
                Ask(next, context);
                return;
            }
            context.Reply(step.Reply!.ToWire());
        }
        catch (Exception)
        {
            context.Reply(AgentDialogueMachine.FailureReply().ToWire());
        }
    }

    private async ValueTask<PyValue> ReadAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var characterId = Positive(call.Session.Get("charid"));
        if (characterId == 0) return EmptyJournal();
        var boundAgentId = BoundAgentId(call);

        var state = await readMissionState(characterId, call.Cancellation);
        call.Cancellation.ThrowIfCancellationRequested();
        var missions = state?["missionsByAgentID"] as JsonObject;
        var entries = missions is null
            ? []
            : missions
                .Select(pair => (AgentId: PositiveString(pair.Key), Record: pair.Value as JsonObject))
                .Where(entry => entry.AgentId > 0 && entry.Record is { } record &&
                    !string.Equals(
                        Text(record["runtimeStatus"]), "completed", StringComparison.OrdinalIgnoreCase) &&
                    (boundAgentId == 0 || entry.AgentId == boundAgentId))
                .OrderBy(entry => entry.AgentId)
                .ToArray();

        var agents = entries.Length > 0 && rpcCallbacks?.ReadAgents is { } readAgents
            ? await readAgents(call.Cancellation)
            : Array.Empty<AgentMissionAgentData>();
        call.Cancellation.ThrowIfCancellationRequested();
        var agentsById = agents.ToDictionary(agent => agent.AgentId);

        var bookmarkIds = entries
            .SelectMany(entry => BookmarkIds(entry.Record!))
            .ToArray();
        var bookmarkRecords = bookmarkIds.Length == 0
            ? new Dictionary<long, JsonObject>()
            : await readBookmarks(characterId, bookmarkIds.Distinct().ToArray(), call.Cancellation);
        call.Cancellation.ThrowIfCancellationRequested();

        var missionRows = new List<PyValue>(entries.Length);
        foreach (var entry in entries)
        {
            IReadOnlyList<PyValue> runtimeBookmarks = [];
            if (rpcCallbacks?.ReadMissionDungeon is { } readDungeon)
            {
                var record = entry.Record!;
                if (record.ContainsKey("dungeonInstanceID") &&
                    (Positive(record["dungeonInstanceID"]) > 0 || record["missionPosition"] is JsonObject))
                {
                    var site = await readDungeon(characterId, entry.AgentId, record, call.Cancellation);
                    var created = Positive(record["offeredAtFileTime"] ?? record["acceptedAtFileTime"]);
                    runtimeBookmarks = MissionViews.Bookmarks(characterId, entry.AgentId,
                        created > 0 ? created : DateTimeOffset.UnixEpoch.ToFileTime(), site).Items;
                }
            }
            else if (rpcCallbacks?.ReadHeldMission is { } readHeld &&
                await readHeld(characterId, entry.AgentId, call.Cancellation) is { } mission)
                runtimeBookmarks = MissionViews.Bookmarks(mission).Items;
            call.Cancellation.ThrowIfCancellationRequested();
            agentsById.TryGetValue(entry.AgentId, out var agent);
            if (MissionRow(entry.AgentId, entry.Record!, call.Session, characterId, bookmarkRecords, runtimeBookmarks, agent) is { } row)
                missionRows.Add(row);
        }

        var research = await readResearchRows(characterId, call.Cancellation);
        call.Cancellation.ThrowIfCancellationRequested();
        var researchRows = research is null
            ? []
            : research
                .Where(row => boundAgentId == 0 ||
                    row is JsonArray values && values.Count > 0 && Integer(values[0]) == boundAgentId)
                .Select(row => (PyValue)Tuple(row as JsonArray))
                .ToArray();
        return new PyTuple([new PyList(missionRows), new PyList(researchRows)]);
    }

    public async ValueTask<PyValue?> ReadMissionInfoItemsAsync(
        long characterId,
        long agentId,
        ClientSession session,
        CancellationToken cancellationToken)
    {
        if (characterId <= 0 || agentId <= 0) return null;
        var state = await readMissionState(characterId, cancellationToken);
        var record = state?["missionsByAgentID"]?[agentId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject;
        if (record is null || !string.Equals(Text(record["runtimeStatus"]), "accepted", StringComparison.OrdinalIgnoreCase))
            return null;

        var bookmarkIds = BookmarkIds(record).Distinct().ToArray();
        var bookmarkRecords = bookmarkIds.Length == 0
            ? new Dictionary<long, JsonObject>()
            : await readBookmarks(characterId, bookmarkIds, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return MissionRow(agentId, record, session, characterId, bookmarkRecords) is PyTuple row
            ? new PyList(row.Items)
            : null;
    }

    public async ValueTask<JsonObject?> ReadMissionRecordAsync(
        long characterId,
        long agentId,
        CancellationToken cancellationToken)
    {
        if (characterId <= 0 || agentId <= 0) return null;
        var state = await readMissionState(characterId, cancellationToken);
        return state?["missionsByAgentID"]?[agentId.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject;
    }
    private async ValueTask<PyValue> ReadAgentsAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var agents = rpcCallbacks?.ReadAgents is { } readAgents
            ? await readAgents(call.Cancellation)
            : Array.Empty<AgentMissionAgentData>();
        call.Cancellation.ThrowIfCancellationRequested();
        return Py.Rowset(AgentColumns, agents.OrderBy(agent => agent.AgentId).Select(AgentRow));
    }

    private async ValueTask<PyValue> ReadCompletedCareerAgentIdsAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var characterId = Positive(call.Session.Get("charid"));
        var state = characterId > 0 ? await readMissionState(characterId, call.Cancellation) : null;
        call.Cancellation.ThrowIfCancellationRequested();
        var completed = state?["completedCareerAgentIDs"] as JsonObject;
        return new PyDict(
        [
            .. PositiveIds(call.Args.Count > 0 ? call.Args[0] : null).Select(agentId =>
                new KeyValuePair<PyValue, PyValue>(
                    new PyInt(agentId),
                    IsTrue(completed?[agentId.ToString(System.Globalization.CultureInfo.InvariantCulture)])
                        ? PyBool.True
                        : PyBool.False)),
        ]);
    }

    private async ValueTask<PyValue> ReadDisabledMissionsAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        IReadOnlyList<long> missionIds = rpcCallbacks?.ReadDisabledMissions is { } readDisabled
            ? await readDisabled(call.Cancellation)
            : Array.Empty<long>();
        call.Cancellation.ThrowIfCancellationRequested();
        return new PyList([.. missionIds.Where(id => id > 0).Select(id => (PyValue)new PyInt(id))]);
    }

    private async ValueTask<PyValue> ReadEpicArcMessagesAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var messages = rpcCallbacks?.ReadEpicArcMessages is { } readMessages
            ? await readMessages(call.Cancellation)
            : null;
        call.Cancellation.ThrowIfCancellationRequested();
        var result = new PyDict(
        [
            .. (messages ?? new JsonObject()).Select(pair =>
                new KeyValuePair<PyValue, PyValue>(
                    new PyStr(pair.Key),
                    NumericJsonDictionary(pair.Value as JsonObject))),
        ]);
        return ObjectCaching.MethodResult(result, _nowUnixMs(), "never");
    }

    private async ValueTask<PyValue> ReadMyEpicArcStatusAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var characterId = Positive(call.Session.Get("charid"));
        var state = characterId > 0 ? await readMissionState(characterId, call.Cancellation) : null;
        call.Cancellation.ThrowIfCancellationRequested();
        var history = characterId > 0 && rpcCallbacks?.ReadEpicArcHistory is { } readHistory
            ? await readHistory(characterId, call.Cancellation) : null;
        return EpicArcStatusPayload(state, history);
    }

    private async ValueTask<PyValue> ReadPlausibleMissionIdsAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var agentId = Positive(call.Args.Count > 0 ? call.Args[0] : null);
        IReadOnlyList<long> missionIds = agentId > 0 && rpcCallbacks?.ReadPlausibleMissionIds is { } readMissions
            ? await readMissions(agentId, call.Cancellation)
            : Array.Empty<long>();
        call.Cancellation.ThrowIfCancellationRequested();
        return new PyList([.. missionIds.Where(id => id > 0).Select(id => (PyValue)new PyInt(id))]);
    }

    private async ValueTask<PyValue> ReadSolarSystemOfAgentAsync(ServiceCall call)
    {
        call.Cancellation.ThrowIfCancellationRequested();
        var agentId = Positive(call.Args.Count > 0 ? call.Args[0] : null);
        long? solarSystemId = null;
        if (agentId > 0 && rpcCallbacks?.ReadSolarSystemOfAgent is { } readSolarSystem)
        {
            solarSystemId = await readSolarSystem(agentId, call.Cancellation);
        }
        else if (agentId > 0 && rpcCallbacks?.ReadAgents is { } readAgents)
        {
            solarSystemId = (await readAgents(call.Cancellation))
                .FirstOrDefault(agent => agent.AgentId == agentId)?.SolarSystemId;
        }
        call.Cancellation.ThrowIfCancellationRequested();
        return solarSystemId is > 0 and var id ? new PyInt(id) : PyNone.Instance;
    }

    private static PyList AgentRow(AgentMissionAgentData agent) => new(
    [
        new PyInt(agent.AgentId),
        new PyInt(agent.AgentTypeId),
        new PyInt(agent.DivisionId),
        new PyInt(agent.Level > 0 ? agent.Level : 1),
        OptionalPositive(agent.StationId),
        new PyInt(agent.CorporationId),
        agent.IsLocatorAgent ? PyBool.True : PyBool.False,
        agent.IsInSpace ? PyBool.True : PyBool.False,
        OptionalPositive(agent.CareerId),
        agent.ImportantMission ? PyBool.True : PyBool.False,
        new PyStr(agent.MissionKind ?? ""),
        new PyStr(AgentMissionKindRules.ClientMissionTypeLabel(
            agent.AgentTypeId, agent.MissionKind ?? "", agent.MissionTypeLabel)),
        OptionalPositive(agent.SpecialityId),
        OptionalPositive(agent.StationTypeId),
        OptionalPositive(agent.BloodlineId),
        OptionalPositive(agent.SolarSystemId),
        OptionalPositive(agent.FactionId),
    ]);

    private static IEnumerable<long> PositiveIds(PyValue? value)
    {
        var values = value switch
        {
            PyList list => list.Items,
            PyTuple tuple => tuple.Items,
            _ => [],
        };
        var seen = new HashSet<long>();
        foreach (var item in values)
        {
            var id = Positive(item);
            if (id > 0 && seen.Add(id)) yield return id;
        }
    }

    private static PyValue OptionalPositive(long? value) =>
        value is > 0 and var id ? new PyInt(id) : PyNone.Instance;

    private static PyDict NumericJsonDictionary(JsonObject? value)
    {
        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        if (value is not null)
        {
            foreach (var pair in value)
            {
                var id = PositiveString(pair.Key);
                if (id > 0)
                    entries.Add(new KeyValuePair<PyValue, PyValue>(new PyInt(id), Payload(pair.Value)));
            }
        }
        return new PyDict(entries);
    }

    private static PyValue EpicArcStatusPayload(JsonObject? state, EpicMissionHistory? history)
    {
        var statusByArcId = new SortedDictionary<long, SortedDictionary<long, JsonObject>>();
        var progress = state?["epicArcProgress"] as JsonObject;
        if (progress?["missionStatusByArcID"] is JsonObject missionStatusByArcId)
        {
            foreach (var arc in missionStatusByArcId)
            {
                var arcId = PositiveString(arc.Key);
                if (arcId == 0 || arc.Value is not JsonObject missions) continue;
                foreach (var mission in missions)
                {
                    var missionId = PositiveString(mission.Key);
                    if (missionId > 0 && mission.Value is JsonObject status)
                        AddEpicArcStatus(statusByArcId, arcId, missionId, status);
                }
            }
        }

        if (progress?["completedArcsByID"] is JsonObject completedArcs)
        {
            foreach (var completion in completedArcs.Select(pair => pair.Value).OfType<JsonObject>())
            {
                var arcId = Positive(completion["epicArcID"]);
                var missionId = Positive(completion["completedMissionID"]);
                if (arcId == 0 || missionId == 0) continue;
                var status = new JsonObject
                {
                    ["completedDate"] = completion["completedAtFileTime"]?.DeepClone(),
                };
                AddEpicArcStatus(statusByArcId, arcId, missionId, status);
            }
        }

        if (state?["missionsByAgentID"] is JsonObject missionRecords)
        {
            foreach (var missionRecord in missionRecords.Select(pair => pair.Value).OfType<JsonObject>())
            {
                var clientMission = missionRecord["clientMissionRecord"] as JsonObject;
                var isEpicArc = BooleanValue(clientMission?["isEpicArc"]) == true ||
                    string.Equals(Text(clientMission?["missionFlavor"]), "epicArc", StringComparison.OrdinalIgnoreCase) ||
                    Positive(clientMission?["epicArcID"]) > 0;
                if (!isEpicArc) continue;
                var arcId = Positive(clientMission?["epicArcID"]);
                var missionId = Positive(clientMission?["missionID"]);
                if (missionId == 0) missionId = Positive(missionRecord["missionID"]);
                if (missionId == 0) missionId = Positive(missionRecord["contentID"]);
                if (arcId == 0 || missionId == 0) continue;

                var runtimeStatus = Text(missionRecord["runtimeStatus"]);
                var status = new JsonObject
                {
                    ["acceptedDate"] = string.Equals(runtimeStatus, "accepted", StringComparison.OrdinalIgnoreCase)
                        ? missionRecord["acceptedAtFileTime"]?.DeepClone()
                        : JsonValue.Create(""),
                    ["completedDate"] = string.Equals(runtimeStatus, "completed", StringComparison.OrdinalIgnoreCase)
                        ? missionRecord["completedAtFileTime"]?.DeepClone()
                        : JsonValue.Create(""),
                    ["quitDate"] = missionRecord["quitDate"]?.DeepClone() ?? JsonValue.Create(""),
                    ["nameID"] = Positive(missionRecord["missionNameID"]) is > 0 and var nameId
                        ? JsonValue.Create(nameId)
                        : clientMission?["nameID"]?.DeepClone(),
                };
                AddEpicArcStatus(statusByArcId, arcId, missionId, status);
            }
        }

        if (history is not null)
        {
            foreach (var arcId in history.RestartedArcs) statusByArcId.Remove(arcId);
            foreach (var (arc, steps) in history.StepsByArc)
            {
                if (steps is not JsonObject records) continue;
                var arcId = PositiveString(arc);
                foreach (var (step, data) in records)
                {
                    if (data is JsonObject status)
                        AddEpicArcStatus(statusByArcId, arcId, PositiveString(step), status);
                    else if (statusByArcId.TryGetValue(arcId, out var current))
                        current.Remove(PositiveString(step));
                }
            }
        }

        return new PyDict(
        [
            .. statusByArcId.Select(arc =>
                new KeyValuePair<PyValue, PyValue>(
                    new PyInt(arc.Key),
                    new PyDict(
                    [
                        .. arc.Value.Select(mission =>
                            new KeyValuePair<PyValue, PyValue>(
                                new PyInt(mission.Key),
                                EpicArcMissionStatus(mission.Value))),
                    ]))),
        ]);
    }

    private static void AddEpicArcStatus(
        SortedDictionary<long, SortedDictionary<long, JsonObject>> statusByArcId,
        long arcId,
        long missionId,
        JsonObject status)
    {
        if (!statusByArcId.TryGetValue(arcId, out var missions))
            statusByArcId[arcId] = missions = [];
        var merged = missions.TryGetValue(missionId, out var current)
            ? (JsonObject)current.DeepClone()
            : new JsonObject();
        foreach (var field in status)
            merged[field.Key] = field.Value?.DeepClone();
        missions[missionId] = merged;
    }

    private static PyValue EpicArcMissionStatus(JsonObject status) => Py.KeyVal(
        ("acceptedDate", FileTimeValue(status["acceptedDate"])),
        ("completedDate", FileTimeValue(status["completedDate"])),
        ("quitDate", FileTimeValue(status["quitDate"])),
        ("nameID", OptionalPositive(status["nameID"])));

    private static PyValue FileTimeValue(JsonNode? value) =>
        Integer(value) is > 0 and var fileTime ? Py.FileTimeLong(fileTime) : PyNone.Instance;

    private static PyTuple EmptyJournal() => new([new PyList([]), new PyList([])]);

    private PyValue? MissionRow(
        long agentId,
        JsonObject record,
        ClientSession session,
        long characterId,
        IReadOnlyDictionary<long, JsonObject> bookmarkRecords,
        IReadOnlyList<PyValue>? runtimeBookmarks = null,
        AgentMissionAgentData? agent = null)
    {
        var status = Text(record["runtimeStatus"]).ToLowerInvariant() switch
        {
            "accepted" => 2,
            "completed" => 4,
            _ => 1,
        };
        var missionName = Positive(record["missionNameID"]) is > 0 and var nameId
            ? (PyValue)new PyInt(nameId)
            : Text(record["missionTitle"]) is { Length: > 0 } title
                ? new PyStr(title)
                : null;
        var missionType = Text(record["missionTypeLabel"]);
        var clientMissionType = AgentMissionKindRules.ClientMissionTypeLabel(
            agent?.AgentTypeId ?? 0,
            missionType.Length > 0 ? missionType : agent?.MissionKind ?? "",
            agent?.MissionTypeLabel);
        if (missionName is null || clientMissionType.Length == 0) return null;

        var clientMission = record["clientMissionRecord"] as JsonObject;
        var objectiveMode = Text(record["objectiveMode"]);
        var explicitOfferable = BooleanValue(clientMission?["remoteOfferable"]);
        var remoteOfferable = explicitOfferable ??
            (objectiveMode != "agent" && Positive(clientMission?["initialAgentGiftTypeID"]) == 0 && objectiveMode != "transport");
        var explicitCompletable = BooleanValue(record["remoteCompletable"]) ?? BooleanValue(clientMission?["remoteCompletable"]) ?? false;
        var remoteCompletable = explicitCompletable &&
            (isAtAgentLocation?.Invoke(characterId, agentId, session) != true);
        var bookmarks = BookmarkIds(record)
            .Where(bookmarkRecords.ContainsKey)
            .Select(id => (PyValue)Bookmark(bookmarkRecords[id]))
            .Concat(runtimeBookmarks ?? [])
            .ToArray();

        return Tuple(
            new PyInt(status),
            new PyInt(BooleanValue(record["importantMission"]) == true ? 1 : 0),
            new PyStr(clientMissionType),
            missionName,
            new PyInt(agentId),
            Py.FileTimeLong(Integer(record["expiresAtFileTime"])),
            new PyList(bookmarks),
            new PyInt(remoteOfferable ? 1 : 0),
            new PyInt(remoteCompletable ? 1 : 0),
            MissionContentId(record["contentID"]));
    }

    private static PyValue Bookmark(JsonObject record)
    {
        var metadata = record["metadata"] as JsonObject;
        var role = Text(metadata?["role"]).ToLowerInvariant();
        var x = 0d;
        var y = 0d;
        var z = 0d;
        var coordinates = TryNumber(record["x"], out x) &&
            TryNumber(record["y"], out y) &&
            TryNumber(record["z"], out z);
        if (!coordinates) (x, y, z) = (0, 0, 0);
        var fields = new List<(string, PyValue)>
        {
            ("itemID", OptionalPositive(record["itemID"])),
            ("typeID", new PyInt(Positive(record["typeID"]) is > 0 and var typeId ? typeId : 5)),
            ("agentID", OptionalPositive(metadata?["agentID"])),
            ("hint", new PyStr(Text(metadata?["hint"]))),
            ("locationType", new PyStr(Text(metadata?["locationType"]))),
            ("memo", new PyStr("")),
            ("isAgentBase", new PyInt(BooleanValue(metadata?["isAgentBase"]) == true ? 1 : 0)),
            ("locationNumber", new PyInt(role == "agenthomebase" ? -1 : 0)),
        };
        if (BooleanValue(metadata?["deadspace"]) == true) fields.Add(("deadspace", PyBool.True));
        fields.Add(("created", Py.FileTimeLong(Integer(record["created"]))));
        fields.Add(("flag", PyNone.Instance));
        fields.Add(("locationID", new PyInt(Positive(record["locationID"]))));
        fields.Add(("ownerID", OptionalPositive(record["creatorID"])));
        fields.Add(("y", coordinates ? new PyReal(y) : new PyInt(0)));
        fields.Add(("x", coordinates ? new PyReal(x) : new PyInt(0)));
        fields.Add(("solarsystemID", new PyInt(Positive(metadata?["solarsystemID"]) is > 0 and var systemId
            ? systemId : Positive(record["locationID"]))));
        fields.Add(("z", coordinates ? new PyReal(z) : new PyInt(0)));
        return Py.KeyVal([.. fields]);
    }

    private static IEnumerable<long> BookmarkIds(JsonObject record) =>
        record["bookmarkIDsByRole"] is JsonObject roles
            ? roles.Select(pair => Positive(pair.Value)).Where(id => id > 0)
            : [];

    private static PyTuple Tuple(JsonArray? row) =>
        new(row is null ? [] : [.. row.Select(Payload)]);

    private static PyTuple Tuple(params PyValue[] values) => new(values);

    private static PyValue Payload(JsonNode? value) => value switch
    {
        null => PyNone.Instance,
        JsonObject obj => new PyDict([.. obj.Select(pair => new KeyValuePair<PyValue, PyValue>(new PyStr(pair.Key), Payload(pair.Value)))]),
        JsonArray array => new PyList([.. array.Select(Payload)]),
        _ => value.GetValueKind() switch
        {
            JsonValueKind.String => new PyStr(value.GetValue<string>()),
            JsonValueKind.True => PyBool.True,
            JsonValueKind.False => PyBool.False,
            JsonValueKind.Number => TryInteger(value, out var number) ? new PyInt(number) : new PyReal(Number(value)),
            _ => PyNone.Instance,
        },
    };

    private static PyValue MissionContentId(JsonNode? value) =>
        value is JsonValue json && json.GetValueKind() == JsonValueKind.String &&
        long.TryParse(json.GetValue<string>(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? new PyInt(id)
            : Payload(value);

    private static PyValue OptionalPositive(JsonNode? value) =>
        Positive(value) is > 0 and var id ? new PyInt(id) : PyNone.Instance;

    private static long Positive(PyValue? value) =>
        value switch
        {
            PyInt integer when integer.Value > 0 => integer.Value,
            PyLong integer when integer.Value > 0 => integer.Value,
            _ => 0,
        };

    private static long Positive(JsonNode? value) =>
        Integer(value) is > 0 and var number ? number : 0;

    private static long PositiveString(string value) =>
        long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : 0;

    private static long Integer(JsonNode? value) => TryInteger(value, out var number) ? number : 0;

    private static bool TryInteger(JsonNode? value, out long number) =>
        long.TryParse(value?.ToString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out number);

    private static bool TryNumber(JsonNode? value, out double number)
    {
        if (double.TryParse(value?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out number) && double.IsFinite(number))
            return true;
        number = 0;
        return false;
    }

    private static double Number(JsonNode? value) => TryNumber(value, out var number) ? number : 0;

    private static string MissionContentName(PyValue? value)
    {
        if (value is PyInt integer) return integer.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (value is PyLong longInteger) return longInteger.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (value is PyReal real && double.IsFinite(real.Value))
            return ((long)Math.Truncate(real.Value)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var text = (JsSemantics.StringValue(value ?? PyNone.Instance) ?? "").Trim();
        if (text.Length == 0) return "Placeholder Mission";
        return long.TryParse(text, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : text;
    }

    private static double Number(PyValue? value) => value switch
    {
        PyInt integer => integer.Value,
        PyLong integer => integer.Value,
        PyReal real => real.Value,
        _ => 0,
    };

    private static bool IsTrue(JsonNode? value) =>
        value is JsonValue json && json.GetValueKind() == JsonValueKind.True;

    private static bool? BooleanValue(JsonNode? value) => value?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when Integer(value) is 1 => true,
        JsonValueKind.Number when Integer(value) is 0 => false,
        _ => null,
    };

    private static string Text(JsonNode? value) =>
        value is JsonValue json && json.GetValueKind() == JsonValueKind.String ? json.GetValue<string>().Trim() : "";

}
