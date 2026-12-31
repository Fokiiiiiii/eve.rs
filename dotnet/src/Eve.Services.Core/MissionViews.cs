using Eve.Agents;
using Eve.Marshal;

namespace Eve.Services.Core;


public sealed record HeldMissionView(MissionStatic Mission, AgentMissionRecord Record, long? BriefingMessageId, FetchObjectiveView? Fetch = null,
    CourierObjectiveView? Courier = null, long LoyaltyPoints = 0, MissionDungeonLocation? DungeonLocation = null,
    int NegotiationLevel = 0, DateTimeOffset? RewardAsOf = null, MissionRewardQuote? RewardQuote = null,
    MissionGiftView? Gift = null);

public sealed record MissionGiftView(int TypeId, long Quantity, int? BlueprintRuns);

public static class MissionGiftRules
{
    public static MissionGiftView? Resolve(MissionStatic mission, AgentMissionAgentData agent, int categoryId)
    {
        if (mission.InitialAgentGiftTypeId is not { } typeId || typeId <= 0 || typeId > int.MaxValue) return null;
        var amount = Math.Max(1, mission.InitialAgentGiftQuantity);
        var blueprintCopy = agent.AgentTypeId == 12 && categoryId == 9;
        return new MissionGiftView((int)typeId, blueprintCopy ? 1 : amount, blueprintCopy ? checked((int)amount) : null);
    }
}

public sealed record MissionDungeonLocation(long SolarSystemId, double? X = null, double? Y = null, double? Z = null);



public sealed record MissionStationLocation(long Id, int TypeId, long SolarSystemId);

public sealed record CourierObjectiveView(int TypeId, long Quantity, double Volume, bool HasCargo, MissionStationLocation Pickup, MissionStationLocation Dropoff, long CorporationId);

/// <summary>

/// station and corporation (the drop-off, where the item is handed in).
/// </summary>
public sealed record FetchObjectiveView(int TypeId, long Quantity, double Volume, long HeldQuantity, MissionStationLocation Station, long CorporationId);

/// <summary>

/// missions: dungeon, fetch and courier objectives, plus the reward quote shared by the client views.
/// </summary>
public static class MissionViews
{
    private static KeyValuePair<PyValue, PyValue> Field(string name, PyValue value) => new(new PyStr(name), value);

    private static PyValue IdOrNone(long? value) => value is > 0 ? new PyInt(value.Value) : PyNone.Instance;

    private static PyDict StationLocation(MissionStationLocation station) => new(
    [
        Field("typeID", new PyInt(station.TypeId)),
        Field("solarsystemID", new PyInt(station.SolarSystemId)),
        Field("locationID", new PyInt(station.Id)),
    ]);

    private static PyValue MissionTitle(HeldMissionView view) => view.Mission.NameId > 0
        ? new PyInt(view.Mission.NameId)
        : view.Mission.NameEn.Length > 0 ? new PyStr(view.Mission.NameEn) : PyNone.Instance;

    private static PyValue? Briefing(HeldMissionView view) => view.BriefingMessageId is > 0 and var id
        ? new PyInt(id)
        : view.Mission.EnglishMessages.TryGetValue(ClientMissionMessages.BriefingKey, out var text) && text.Length > 0
            ? new PyStr(text)
            : null;

    private static PyValue MissionImage(HeldMissionView view)
    {
        var image = AgentMissionKindRules.MissionKindOf(view.Record.Content.MissionTypeLabel) switch
        {
            "mining" => "miningmission.png",
            "courier" => "couriermission.png",
            _ => "killmission.png",
        };
        return new PyStr($"<img src=\"res:/UI/netres/mission_content/{image}\" align=center hspace=4 vspace=4>");
    }

    public static PyDict Briefing(AgentMissionAgentData agent, HeldMissionView view, DateTimeOffset now) => new(
    [
        Field("Mission Keywords", Keywords(agent, view)),
        Field("Mission Title ID", MissionTitle(view)),
        Field("ContentID", IdOrNone(view.Record.Content.MissionId)),
        Field("Mission Image", MissionImage(view)),
        Field("Decline Time", view.Record.State == AgentMissionState.Accepted
            ? PyNone.Instance
            : view.Record.Content.HasDeclineTimer && view.Record.DeclineUntil is { } declineUntil && declineUntil > now
                ? new PyLong((declineUntil - now).Ticks)
                : new PyInt(-1)),
        Field("AcceptTimestamp", view.Record.State == AgentMissionState.Accepted && view.Record.AcceptedAt is { } acceptedAt
            ? new PyLong(acceptedAt.ToFileTime())
            : PyNone.Instance),
        Field("Expiration Time", view.Record.ExpiresAt is { } expiration
            ? new PyLong(expiration.ToFileTime())
            : PyNone.Instance),
        Field("Mission Briefing ID", Briefing(view) ?? PyNone.Instance),
    ]);

    private static PyValue DungeonLocation(HeldMissionView view)
    {
        if (view.DungeonLocation is not { SolarSystemId: > 0 } location) return PyNone.Instance;
        var fields = new List<KeyValuePair<PyValue, PyValue>>
        {
            Field("typeID", new PyInt(5)),
            Field("locationID", new PyInt(location.SolarSystemId)),
            Field("shipTypeID", PyNone.Instance),
            Field("locationType", new PyStr("dungeon")),

            Field("solarsystemID", new PyInt(location.SolarSystemId)),
            Field("agentID", new PyInt(view.Record.AgentId)),
            Field("locationNumber", new PyInt(0)),
        };
        if (location.X is { } x && location.Y is { } y && location.Z is { } z)
            fields.Insert(1, Field("coords", new PyTuple([new PyReal(x), new PyReal(y), new PyReal(z)])));
        return new PyDict(fields);
    }

    public static PyDict Objective(HeldMissionView view)
    {
        var mission = view.Mission;
        var rewardQuote = RewardFor(view);
        var completed = view.Record.ObjectiveCompleted || view.Record.State == AgentMissionState.Completed;
        var dungeons = new List<PyValue>();
        if (mission.Kill?.DungeonId is { } dungeonId)
        {
            var dungeon = new List<KeyValuePair<PyValue, PyValue>>
            {
                Field("dungeonID", new PyInt(dungeonId)),
            };
            if (Briefing(view) is { } briefing)
            {
                var contentId = new PyInt(view.Record.Content.MissionId);
                dungeon.Insert(0, Field("briefingMessage", briefing is PyInt id
                    ? new PyTuple([id, contentId])
                    : briefing));
            }
            if (completed) dungeon.Add(Field("completed", new PyInt(1)));
            dungeon.AddRange(
            [
                Field("location", DungeonLocation(view)),

                Field("objectiveCompleted", completed ? new PyInt(1) : PyNone.Instance),
                Field("ownerID", IdOrNone(mission.FactionId)),
                Field("optional", PyBool.False),
            ]);
            dungeons.Add(new PyDict(dungeon));
        }
        var objectives = new List<PyValue>();
        if (view.Fetch is { } fetch)
        {

            objectives.Add(new PyTuple([new PyStr("fetch"), new PyTuple(
            [
                new PyInt(fetch.CorporationId),
                StationLocation(fetch.Station),
                new PyDict(
                [
                    Field("volume", new PyReal(fetch.Volume * fetch.Quantity)),
                    Field("typeID", new PyInt(fetch.TypeId)),
                    Field("hasCargo", fetch.HeldQuantity >= fetch.Quantity ? PyBool.True : PyBool.False),
                    Field("quantity", new PyInt(fetch.Quantity)),
                ]),
            ])]));
        }
        if (view.Courier is { } courier)
        {

            objectives.Add(new PyTuple([new PyStr("transport"), new PyTuple(
            [
                new PyInt(courier.CorporationId),
                StationLocation(courier.Pickup),
                new PyInt(courier.CorporationId),
                StationLocation(courier.Dropoff),
                new PyDict(
                [
                    Field("volume", new PyReal(courier.Volume * courier.Quantity)),
                    Field("typeID", new PyInt(courier.TypeId)),
                    Field("hasCargo", courier.HasCargo ? PyBool.True : PyBool.False),
                    Field("quantity", new PyInt(courier.Quantity)),
                ]),
            ])]));
        }
        var rewards = new List<PyValue>();
        var rewardType = rewardQuote.RewardTypeId;
        if (rewardQuote.Terms.RewardQuantity > 0 &&
            (rewardType == MissionDungeonRuntime.IskTypeId || rewardQuote.Terms.ItemTypeId.HasValue))
            rewards.Add(new PyTuple([new PyInt(rewardType), rewardType == MissionDungeonRuntime.IskTypeId
                ? Py.Number((double)rewardQuote.RewardQuantity)
                : new PyInt(rewardQuote.Terms.RewardQuantity), PyNone.Instance]));
        var bonuses = new List<PyValue>();
        if (rewardQuote.BonusRewardTypeId is > 0 and <= int.MaxValue and { } bonusType &&
            rewardQuote.BonusRewardQuantity > 0)
        {
            var bonusQuantity = bonusType == MissionDungeonRuntime.IskTypeId
                ? Py.Number((double)rewardQuote.BonusRewardQuantity)
                : new PyInt(rewardQuote.Terms.BonusRewardQuantity);
            if (rewardQuote.BonusRemaining(view.Record.AcceptedAt,
                    view.Record.CompletedAt ?? view.RewardAsOf ?? DateTimeOffset.UtcNow) is { } remaining)
                bonuses.Add(new PyTuple([new PyLong(Math.Max(0, remaining.Ticks)), new PyInt(bonusType),
                    bonusQuantity, PyNone.Instance, new PyInt(rewardQuote.Terms.BonusIntervalMinutes!.Value)]));
            else
                rewards.Add(new PyTuple([new PyInt(bonusType), bonusQuantity, PyNone.Instance]));
        }
        return new PyDict(
        [
            Field("completionStatus", new PyInt(completed ? 1 : 0)),
            Field("collateral", new PyList([])),
            Field("dungeons", new PyList(dungeons)),
            Field("objectives", new PyList(objectives)),
            Field("locations", new PyList(MissionSystems(view))),

            Field("importantStandings", new PyInt(view.Record.Content.Important ? 1 : 0)),
            Field("contentID", IdOrNone(view.Record.Content.MissionId)),
            Field("agentGift", new PyList(view.Gift is { } gift
                ? [new PyTuple([new PyInt(gift.TypeId), new PyInt(gift.Quantity), gift.BlueprintRuns is { } runs
                    ? new PyDict([Field("blueprintInfo", new PyDict([Field("licensedProductionRunsRemaining", new PyInt(runs)),
                        Field("copy", new PyInt(1))]))]) : PyNone.Instance])]
                : [])),
            Field("normalRewards", new PyList(rewards)),
            Field("bonusRewards", new PyList(bonuses)),
            Field("researchPoints", new PyInt(0)),
            Field("missionState", new PyInt((int)view.Record.State)),
            Field("loyaltyPoints", new PyInt(view.LoyaltyPoints)),
            Field("missionTitleID", MissionTitle(view)),
        ]);
    }

    private static List<PyValue> MissionSystems(HeldMissionView view)
    {
        if (view.Courier is { } courier)
            return [new PyInt(courier.Pickup.SolarSystemId), new PyInt(courier.Dropoff.SolarSystemId)];
        var systems = new List<PyValue>();
        if (view.Fetch is { } fetch) systems.Add(new PyInt(fetch.Station.SolarSystemId));
        if (view.Mission.Kill?.DungeonId is not null && view.DungeonLocation is { SolarSystemId: > 0 } dungeon)
            systems.Add(new PyInt(dungeon.SolarSystemId));
        return systems;
    }

    public static PyDict JournalInfo(HeldMissionView view) => new(
    [
        Field("missionNameID", MissionTitle(view)),
        Field("contentID", IdOrNone(view.Record.Content.MissionId)),
        Field("briefingTextID", Briefing(view) ?? PyNone.Instance),
        Field("missionImage", MissionImage(view)),
        Field("expirationTime", view.Record.ExpiresAt is { } expires ? new PyLong(expires.ToFileTime()) : PyNone.Instance),
        Field("missionState", new PyInt((int)view.Record.State)),
        Field("objectives", Objective(view)),
        Field("bookmarks", Bookmarks(view)),
        Field("iconID", view.Courier is not null ? new PyInt(16) : PyNone.Instance),
    ]);

    /// <summary>
    /// The client turns these mission bookmark keyvals into synthetic bookmarks (bookmarkSvc.py:122-137). A kill mission has
    /// a warpable objective only after its dungeon runtime has a real origin; before that, do not invent coordinates.
    /// </summary>
    public static PyList Bookmarks(HeldMissionView view)
    {
        if (view.Mission.Kill?.DungeonId is null)
            return new PyList([]);
        var createdAt = view.Record.OfferedAt ?? view.Record.AcceptedAt ?? DateTimeOffset.UnixEpoch;
        return Bookmarks(view.Record.CharacterId, view.Record.AgentId, createdAt.ToFileTime(), view.DungeonLocation);
    }

    public static PyList Bookmarks(long characterId, long agentId, long createdAt, MissionDungeonLocation? location)
    {
        if (location is not { SolarSystemId: > 0, X: { } x, Y: { } y, Z: { } z })
            return new PyList([]);
        return new PyList(
        [
            Py.KeyVal(
            [
                Field("itemID", new PyInt(location.SolarSystemId)),
                Field("typeID", new PyInt(5)),
                Field("agentID", new PyInt(agentId)),
                Field("hint", new PyStr("UI/Agents/Bookmarks/Encounter/Encounter")),
                Field("locationType", new PyStr("dungeon")),
                Field("memo", new PyStr("")),
                Field("isAgentBase", new PyInt(0)),
                Field("locationNumber", new PyInt(0)),
                Field("created", Py.FileTimeLong(createdAt)),
                Field("flag", PyNone.Instance),
                Field("locationID", new PyInt(location.SolarSystemId)),
                Field("ownerID", new PyInt(characterId)),
                Field("y", new PyReal(y)),
                Field("x", new PyReal(x)),
                Field("solarsystemID", new PyInt(location.SolarSystemId)),
                Field("z", new PyReal(z)),
            ]),
        ]);
    }

    public static PyDict Keywords(AgentMissionAgentData agent, string missionName) => new(
    [
        Field("agentName", new PyStr(agent.AgentName is { Length: > 0 } name ? name : "Unknown Agent")),
        Field("missionName", new PyStr(missionName)),
        Field("missionTypeLabel", new PyStr(AgentMissionKindRules.ClientMissionTypeLabel(
            agent.AgentTypeId, agent.MissionKind, agent.MissionTypeLabel))),
    ]);

    public static PyDict DungeonKeywords(long systemId) => new(
    [
        Field("dungeonSolarSystemID", new PyInt(systemId)),
        Field("dungeonLocationID", new PyInt(systemId)),
        Field("rewardTypeID", new PyInt(29)),
        Field("rewardQuantity", new PyInt(0)),
    ]);

    public static PyDict Keywords(AgentMissionAgentData agent, HeldMissionView view)
    {
        var fields = new List<KeyValuePair<PyValue, PyValue>>
        {
            Field("agentName", new PyStr(agent.AgentName is { Length: > 0 } name ? name : "Unknown Agent")),
            Field("missionName", new PyStr(view.Record.Content.Title.Length > 0 ? view.Record.Content.Title : view.Mission.NameEn)),
            Field("missionTypeLabel", new PyStr(AgentMissionKindRules.ClientMissionTypeLabel(
                agent.AgentTypeId, agent.MissionKind, agent.MissionTypeLabel))),
        };
        if (view.Courier is { } courier)
        {
            fields.Add(Field("location", new PyInt(courier.Pickup.Id)));
            fields.Add(Field("objectiveLocationID", new PyInt(courier.Pickup.Id)));
            fields.Add(Field("objectiveLocationSystemID", new PyInt(courier.Pickup.SolarSystemId)));
            fields.Add(Field("objectiveDestinationID", new PyInt(courier.Dropoff.Id)));
            fields.Add(Field("objectiveDestinationSystemID", new PyInt(courier.Dropoff.SolarSystemId)));
            fields.Add(Field("quantity", new PyInt(courier.Quantity)));
            fields.Add(Field("objectiveQuantity", new PyInt(courier.Quantity)));
            fields.Add(Field("typeID", new PyInt(courier.TypeId)));
            fields.Add(Field("objectiveTypeID", new PyInt(courier.TypeId)));
        }
        else if (view.Fetch is { } fetch)
        {
            fields.Add(Field("location", new PyInt(fetch.Station.Id)));
            fields.Add(Field("objectiveLocationID", new PyInt(fetch.Station.Id)));
            fields.Add(Field("objectiveLocationSystemID", new PyInt(fetch.Station.SolarSystemId)));
            fields.Add(Field("objectiveDestinationID", new PyInt(fetch.Station.Id)));
            fields.Add(Field("quantity", new PyInt(fetch.Quantity)));
            fields.Add(Field("objectiveQuantity", new PyInt(fetch.Quantity)));
            fields.Add(Field("typeID", new PyInt(fetch.TypeId)));
            fields.Add(Field("objectiveTypeID", new PyInt(fetch.TypeId)));
        }
        var systemId = view.DungeonLocation?.SolarSystemId ?? agent.SolarSystemId;
        if (view.Courier is null && (view.Fetch is null || view.Mission.Kill?.DungeonId is > 0) && systemId is > 0)
        {
            fields.Add(Field("dungeonSolarSystemID", new PyInt(systemId.Value)));
            fields.Add(Field("dungeonLocationID", new PyInt(systemId.Value)));
        }
        var rewardQuote = RewardFor(view);
        fields.Add(Field("rewardTypeID", new PyInt(rewardQuote.RewardTypeId)));
        fields.Add(Field("rewardQuantity", rewardQuote.RewardTypeId == MissionDungeonRuntime.IskTypeId
            ? Py.Number((double)rewardQuote.RewardQuantity)
            : new PyInt(rewardQuote.Terms.RewardQuantity)));
        return new PyDict(fields);
    }

    private static MissionRewardQuote RewardFor(HeldMissionView view)
    {
        if (view.Record.Content.Rewards is { } rewards)
            return MissionRewardQuote.FromSnapshot(rewards);
        return view.RewardQuote ??
            ApproximateMissionRewardRules.Resolve(view.Mission.Reward, 0, "", null, false, view.NegotiationLevel);
    }
}
