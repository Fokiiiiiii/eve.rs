using System.IO.Compression;
using System.Text.Json;
using Eve.Agents;
using Eve.Universe;

namespace Eve.Services.Core;

/// <summary>
/// The content template of each mission, read from the client records (contentTemplate, in the client data: <see cref="ClientMissionMessages.Open"/>): the SDE carries
/// no template, and the trade and mining kinds are told apart by it. Rows without a template or with an unreadable line are skipped.
/// </summary>
public static class ClientMissionTemplates
{
    public const string TradeTemplate = "agent.missionTemplatizedContent_StorylineTradeMission";
    public const string MiningTemplate = "agent.missionTemplatizedContent_BasicMiningMission";

    public static IReadOnlyDictionary<long, string> Parse(Stream gzipped) => Parse(gzipped, out _);

    public static IReadOnlyDictionary<long, string> Parse(Stream gzipped, out IReadOnlyDictionary<long, long> fixedRewards)
    {
        var points = new Dictionary<long, long>();
        fixedRewards = points;
        var templates = new Dictionary<long, string>();
        using var reader = new StreamReader(new GZipStream(gzipped, CompressionMode.Decompress));
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("_key", out var key) ||
                    key.ValueKind != JsonValueKind.Number || !key.TryGetInt64(out var missionId)) continue;

                // The reference mission runtime uses the larger positive fixed award, even for otherwise exempt missions.
                long Amount(string field) => root.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
                    value.TryGetInt64(out var amount) ? amount : 0;
                var reward = Math.Max(Amount("fixedLpRewardAlpha"), Amount("fixedLpRewardOmega"));
                if (reward > 0) points[missionId] = reward;
                if (root.TryGetProperty("contentTemplate", out var template) && template.ValueKind == JsonValueKind.String)
                    templates[missionId] = template.GetString()!;
            }
            catch (JsonException)
            {
                // a row that is not JSON is skipped, as the client texts loader does
            }
        }
        return templates;
    }
}

/// <summary>
/// The destination is a station chosen by a seed (the mission and the character) among the stations within the level's jump range, reached by
/// stargates. Mission deadlines are persisted and enforced by <see cref="AgentMissionStore"/> and its durable expiry jobs:
/// an authored zero-minute deadline means no expiry, and missing data uses the seven-day agent mission default. Levels 1 and 2 have a 0-to-5
/// jump range, level 3 has 0-to-12, and levels 4 and 5 have 1-to-12.
/// </summary>
public static class MissionCourierRules
{
    /// <summary>The custom info that tags a courier cargo stack with its mission: consumption and take-back touch only the tagged stacks.</summary>
    public static string CargoTag(AgentMissionRecord record) => record.LegacyCargoTag
        ? $"courier:{record.Content.MissionId}"
        : $"courier:{record.MissionKey}";

    /// <summary>The jump range (min, max) of a level, or null for a level the rule does not state.</summary>
    public static (int Min, int Max)? JumpRange(long? level) => level switch
    {
        1 or 2 => (0, 5),
        3 => (0, 12),
        4 or 5 => (1, 12),
        _ => null,
    };

    /// <summary>


    /// </summary>
    public static long? CourierLevel(bool epicArcStep, long? agentLevel, long? taggedLevel) => epicArcStep ? agentLevel : taggedLevel;

    /// <summary>
    /// The destination station: the stations (other than the origin's) whose system lies within the level's range of jumps from the origin's system,
    /// in station ID order, indexed by the seed. Null when no station is in range.
    /// </summary>
    public static Station? Destination(long missionId, long characterId, long originStationId, int originSystemId, long? level,
        StargateGraph gates, IEnumerable<Station> stations)
    {
        if (JumpRange(level) is not { } range) return null;
        var jumps = gates.JumpsFrom(originSystemId);
        int? JumpsTo(int system)
        {
            if (system == originSystemId) return 0;
            return jumps.TryGetValue(system, out var count) ? count : null;
        }
        var candidates = stations
            .Where(station => station.Id != originStationId)
            .Where(station => JumpsTo(station.SolarSystemId) is { } count && count >= range.Min && count <= range.Max)
            .OrderBy(station => station.Id)
            .ToList();
        if (candidates.Count == 0) return null;
        // shortcut: the seed is missionID * 1000003 + characterID (no hash function); upgrade if the destinations must not be guessable
        var seed = unchecked(missionId * 1_000_003L + characterId);
        return candidates[(int)(((seed % candidates.Count) + candidates.Count) % candidates.Count)];
    }
}

/// <summary>What the mission runtime needs from the space and the wallet. The host implements it.</summary>
public interface IMissionDungeonHost
{
    /// <summary>Whether the character is in space in the solar system.</summary>
    bool IsPilotInSystem(long characterId, int solarSystemId);

    /// <summary>
    /// Starts the mission's dungeon for the character in the system (the wave director's start). Returns null when the dungeon runs,
    /// or the refusal (the pilot has no known position, the content has no template, a wave cannot be planned).
    /// </summary>
    Task<string?> StartDungeonAsync(long characterId, int solarSystemId, long dungeonId, AgentMissionRecord mission, CancellationToken cancellationToken);

    /// <summary>Credits ISK once for the operation key (the wallet's idempotent adjustment, with the journal reference type).</summary>
    Task CreditIskAsync(long characterId, decimal amount, long counterpartyId, int refTypeId, string reason, string operationKey, CancellationToken cancellationToken);

    /// <summary>

    /// accepted (a replay): then nothing is written.
    /// </summary>
    /// <returns>The pilot's committed LP award, or null when the mission could not be completed.</returns>
    Task<long?> CompleteMissionAsync(long characterId, long agentId, DateTimeOffset now, string reference,
        IReadOnlyList<MissionStandingGain> standings, IReadOnlyList<(int TypeId, long Quantity, string? Tag)> consume,
        long loyaltyPoints, long issuerCorporationId, CancellationToken cancellationToken,
        long deliveryStationId = 0, long activeShipId = 0, IReadOnlyList<MissionWalletReward>? walletRewards = null,
        IReadOnlyList<MissionItemReward>? itemRewards = null, AgentMissionRecord? deliveredMission = null);

    /// <summary>

    /// items held are counted, so a replayed dungeon outcome grants nothing).
    /// </summary>
    Task GrantObjectiveItemAsync(long characterId, int typeId, long quantity, long stationId, CancellationToken cancellationToken);

    /// <summary>How many of an item type the character holds, in any location.</summary>
    Task<long> HeldQuantityAsync(long characterId, int typeId, CancellationToken cancellationToken);

    /// <summary>How much mission-tagged courier cargo is in the delivery station hangar or the ship docked there.</summary>
    Task<long> CourierDeliveryQuantityAsync(long characterId, string cargoTag, int typeId, long stationId, CancellationToken cancellationToken);

    /// <summary>The active ship in the character's session, if any.</summary>
    long ActiveShipIdOf(long characterId);

    /// <summary>Creates a courier's cargo into the hangar of the station (the pickup at acceptance): the quantity, as singletons when the data says so.</summary>
    Task GrantCargoAsync(long characterId, string cargoTag, int typeId, long quantity, bool singleton, long stationId, CancellationToken cancellationToken);

    /// <summary>Takes back the cargo a courier mission was handed over (the stacks tagged with the mission, not other items of the type).</summary>
    Task TakeCargoAsync(long characterId, string cargoTag, int typeId, CancellationToken cancellationToken);
}

public sealed record MissionItemReward(int TypeId, long Quantity, long StationId);

public sealed record MissionWalletReward(decimal Amount, long CounterpartyId, int RefTypeId, string Reason, string OperationKey);



public sealed record MissionAgentPlace(long SolarSystemId, long CorporationId, long? BaseStationId = null,
    long? AgentLevel = null, long AgentTypeId = 0, string MissionKind = "", long? FactionId = null);

/// <summary>


/// </summary>
public sealed record MissionStandingGain(long EntityId, double Amount, bool Diminishing, string Message = "Agent mission standing",
    long? DerivedFromCorporationId = null)
{
    public double DeltaFrom(double current) => Diminishing
        ? (Amount < 0 ? 10 + current : 10 - current) * Amount
        : Amount;

    public double ResultingStanding(double current) =>
        Math.Clamp(Math.Floor((current + DeltaFrom(current)) * 1000d + 0.5d) / 1000d, -10d, 10d);
}

/// <summary>


/// and a replayed outcome pays nothing twice. Rewards: the official base ISK of <c>missionRewards.reward</c> when its type is ISK (29), plus the
/// configured approximate loyalty-point rule; SDE ISK time bonuses use the accepted mission's minute interval and wallet reference type 34.
/// </summary>
public sealed class MissionDungeonRuntime(
    AgentMissionStore store,
    MissionStaticCatalog catalog,
    IMissionDungeonHost host,
    Func<long, MissionAgentPlace?> agentPlaceOf,
    Func<DateTimeOffset> now,
    Func<long, long, MissionAgentPlace, long?, Station?>? courierDestination = null,
    Func<long, bool>? isTrade = null,
    Func<long, bool>? isMining = null,
    Func<long, string, CancellationToken, Task<int>>? divisionConnectionsLevelOf = null,
    Func<int, decimal?>? systemSecurityOf = null,
    ApproximateMissionRewardConfiguration? missionRewardConfiguration = null,
    Func<long, CancellationToken, Task<int>>? negotiationLevelOf = null,
    IReadOnlyDictionary<long, long>? fixedLoyaltyPoints = null,
    Func<long, CancellationToken, Task<int>>? socialLevelOf = null)
{
    /// <summary>The ISK type ID (EVE item type 29 "ISK" in the SDE reward records).</summary>
    public const long IskTypeId = 29;


    public const int AgentMissionRewardRefType = 33;
    public const int AgentMissionBonusRefType = 34;

    /// <summary>The mission dungeon's content definition is named <c>dungeon.{id}</c> (<c>DungeonWaveDirector.DefinitionOf</c>).</summary>
    public const string DefinitionPrefix = "dungeon.";

    /// <summary>

    /// the next sweep asks again. Returns the number of dungeons started.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        var started = 0;
        foreach (var record in await store.ReadAcceptedAsync(cancellationToken))
        {
            var needsDelivery = NeedsContainerDelivery(record);
            if ((!needsDelivery && record.ObjectiveCompleted) ||
                record.DungeonInstanceId.HasValue && (!needsDelivery || record.DeliveryContainerId.HasValue) ||
                catalog.Mission(record.Content.MissionId)?.Kill?.DungeonId is not { } dungeonId) continue;
            if (agentPlaceOf(record.AgentId) is not { } place) continue;
            if (!host.IsPilotInSystem(record.CharacterId, (int)place.SolarSystemId)) continue;

            if (!needsDelivery && FetchOf(record.Content.MissionId) is { } fetched &&
                await host.HeldQuantityAsync(record.CharacterId, (int)fetched.TypeId, cancellationToken) >= fetched.Quantity)
                continue;
            if (await host.StartDungeonAsync(record.CharacterId, (int)place.SolarSystemId, dungeonId, record, cancellationToken) is null) started++;
        }
        return started;
    }


    /// <summary>
    /// Whether the acceptance a dungeon was started for (its <see cref="AgentMissionRecord.MissionKey"/>) is still accepted: a quit, expired, failed, completed or
    /// re-accepted mission no longer needs its pocket. A key this runtime did not make is kept.
    /// </summary>
    public async Task<bool> MissionStillNeedsDungeonAsync(long owner, string missionKey, CancellationToken cancellationToken = default)
    {
        var needed = await MissionKeysStillNeededAsync([(owner, missionKey)], cancellationToken);
        return needed.Contains((owner, missionKey));
    }

    public async Task<IReadOnlySet<(long Owner, string MissionKey)>> MissionKeysStillNeededAsync(
        IReadOnlyList<(long Owner, string MissionKey)> missionKeys, CancellationToken cancellationToken = default)
    {
        var requests = new List<(long Owner, string MissionKey, long? AgentId)>(missionKeys.Count);
        var pairs = new HashSet<(long CharacterId, long AgentId)>();
        foreach (var (owner, missionKey) in missionKeys)
        {
            var parts = missionKey.Split(':');
            long? agentId = parts.Length == 3 && long.TryParse(parts[1], System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parsedAgentId) ? parsedAgentId : null;
            requests.Add((owner, missionKey, agentId));
            if (owner > 0 && agentId is > 0) pairs.Add((owner, agentId.Value));
        }

        var records = await store.ReadManyAsync(pairs, cancellationToken);
        var byAgent = records.ToDictionary(record => (record.CharacterId, record.AgentId));
        return requests.Where(request => request.AgentId is null ||
                request.Owner > 0 && request.AgentId is > 0 &&
                byAgent.TryGetValue((request.Owner, request.AgentId.Value), out var record) &&
                record.State == AgentMissionState.Accepted && record.MissionKey == request.MissionKey)
            .Select(request => (request.Owner, request.MissionKey))
            .ToHashSet();
    }

    public async Task OnAcceptedAsync(long owner, long agentId, CancellationToken cancellationToken = default)
    {
        var record = await store.ReadAsync(owner, agentId, cancellationToken);
        if (record is null || record.State != AgentMissionState.Accepted) return;
        if (CourierOf(record.Content.MissionId) is not { ObjectiveTypeId: { } typeId, ObjectiveQuantity: > 0 } courier) return;
        if (agentPlaceOf(agentId)?.BaseStationId is not { } station) return;
        await host.GrantCargoAsync(owner, MissionCourierRules.CargoTag(record), (int)typeId, courier.ObjectiveQuantity, courier.Singleton, station, cancellationToken);
    }

    /// <summary>
    /// The pilot docked at a station: an accepted courier mission whose destination this station is completes when the cargo is held. The cargo is
    /// consumed with the completion, and the mission pays as a basic mission of its level does (see <see cref="CompleteWithRewardAsync"/>).
    /// </summary>
    public async Task OnDockedAsync(long owner, long stationId, CancellationToken cancellationToken = default)
    {
        foreach (var record in await store.ReadAcceptedAsync(cancellationToken, owner))
            await TryDeliverCourierAsync(record, stationId, cancellationToken);
    }

    public long? CourierTurnInStation(AgentMissionRecord record) =>
        CourierOf(record.Content.MissionId) is { ObjectiveTypeId: not null, ObjectiveQuantity: > 0 }
            ? CourierDestinationOf(record)?.Id
            : null;

    public async ValueTask<long?> TryDeliverCourierAsync(AgentMissionRecord record, long stationId, CancellationToken cancellationToken)
    {
        var missionId = record.Content.MissionId;
        if (record is not { State: AgentMissionState.Accepted, AcceptedAt: { } acceptedAt } ||
            CourierOf(missionId) is not { ObjectiveTypeId: { } typeId, ObjectiveQuantity: > 0 } courier ||
            CourierDestinationOf(record)?.Id != stationId)
            return null;
        var owner = record.CharacterId;
        if (await host.CourierDeliveryQuantityAsync(owner, MissionCourierRules.CargoTag(record), (int)typeId, stationId, cancellationToken) < courier.ObjectiveQuantity)
            return null;
        var reference = $"delivery:{missionId}:{record.AgentId}:{acceptedAt.ToUnixTimeMilliseconds()}";
        return await CompleteWithRewardAsync(owner, record, reference, reference,
            cancellationToken, [((int)typeId, courier.ObjectiveQuantity, MissionCourierRules.CargoTag(record))], stationId);
    }

    /// <summary>

    /// </summary>
    public async Task OnQuitAsync(long owner, long agentId, CancellationToken cancellationToken = default)
    {
        var record = await store.ReadAsync(owner, agentId, cancellationToken);
        if (record is null) return;
        await OnQuitAsync(record, cancellationToken);
    }

    public async Task OnQuitAsync(AgentMissionRecord record, CancellationToken cancellationToken = default)
    {
        if (record.State is not (AgentMissionState.Quit or AgentMissionState.Failed)) return;
        if (CourierOf(record.Content.MissionId)?.ObjectiveTypeId is not { } cargoType) return;
        await host.TakeCargoAsync(record.CharacterId, MissionCourierRules.CargoTag(record), (int)cargoType, cancellationToken);
    }

    /// <summary>

    /// met, and it pays what a completion pays (the ISK, the standings and the basic mission's gains). A consumed objective is not taken from the hold. False,

    /// </summary>
    public async Task<bool> GmCompleteAsync(long owner, long agentId, CancellationToken cancellationToken = default)
    {
        var record = await store.ReadAsync(owner, agentId, cancellationToken);
        if (record is not { State: AgentMissionState.Accepted, AcceptedAt: { } acceptedAt }) return false;
        var sequence = acceptedAt.ToUnixTimeMilliseconds();
        return await CompleteWithRewardAsync(owner, record, $"gm:{record.Content.MissionId}:{sequence}",
            $"gm:{owner}:{record.Content.MissionId}:{agentId}:{sequence}", cancellationToken) is not null;
    }


    private MissionStaticCourier? CourierOf(long missionId) => isTrade?.Invoke(missionId) == true ? null : catalog.Mission(missionId)?.Courier;

    private Station? CourierDestinationOf(AgentMissionRecord record) =>
        agentPlaceOf(record.AgentId) is { BaseStationId: not null } place && courierDestination is not null
            ? courierDestination(record.Content.MissionId, record.CharacterId, place,
                MissionCourierRules.CourierLevel(catalog.IsEpicArcStep(record.Content.MissionId), place.AgentLevel, catalog.Level(record.Content.MissionId).Level))
            : null;

    /// <summary>

    /// A completed kill dungeon records the objective; the agent must still be visited to claim the reward.
    /// </summary>
    public async Task OnDungeonOutcomeAsync(string outcome, long owner, string definition, long instanceId, CancellationToken cancellationToken = default, string? missionKey = null,
        long? legacyStartedAt = null, bool objectiveFromContainer = false)
    {
        if (!definition.StartsWith(DefinitionPrefix, StringComparison.Ordinal) ||
            !long.TryParse(definition.AsSpan(DefinitionPrefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var dungeonId))
            return;
        var matches = (await store.ReadAcceptedAsync(cancellationToken, owner)).Where(item =>
            catalog.Mission(item.Content.MissionId)?.Kill?.DungeonId == dungeonId &&
            (missionKey is null || item.MissionKey == missionKey) &&
            (!legacyStartedAt.HasValue || item.AcceptedAt?.ToUnixTimeMilliseconds() <= legacyStartedAt) &&
            (item.DungeonInstanceId is null || item.DungeonInstanceId == instanceId)).Take(2).ToArray();
        // An older pocket has no mission key. Only attribute its outcome if it is unambiguous.
        if (matches.Length != 1) return;
        var record = matches[0];
        var needsDelivery = NeedsContainerDelivery(record);
        if (record.ObjectiveCompleted && !needsDelivery) return;

        if (needsDelivery && outcome is "completed" or "abandoned")
        {
            await store.ReleaseDungeonAsync(record, instanceId, cancellationToken, reopenUndelivered: true);
            return;
        }

        if (outcome == "completed")
        {
            if (!objectiveFromContainer && FetchOf(record.Content.MissionId) is { } fetch)
            {


                if (isMining?.Invoke(record.Content.MissionId) != true && agentPlaceOf(record.AgentId)?.BaseStationId is { } station)
                {
                    await host.GrantObjectiveItemAsync(owner, (int)fetch.TypeId, fetch.Quantity, station, cancellationToken);
                }
                await store.ReleaseDungeonAsync(record, instanceId, cancellationToken);
                return;
            }
            await store.MarkObjectiveCompletedAsync(owner, record.AgentId, now(), $"objective:{instanceId}", cancellationToken, record.AcceptedAt);
        }
        else if (outcome == "abandoned")
        {
            // the pilot left the system and the pocket was taken down: the mission runs on until its own expiry, and the sweep makes the pocket again at the return
            await store.ReleaseDungeonAsync(record, instanceId, cancellationToken);
        }
        else
        {
            await TransitionAsync(() => store.FailAsync(owner, record.AgentId, now(), $"fail:{instanceId}:{outcome}", cancellationToken, record.AcceptedAt));
        }
    }

    public async Task<long?> OnMissionTurnInAsync(long characterId, long agentId, CancellationToken cancellationToken = default)
    {
        var record = await store.ReadAsync(characterId, agentId, cancellationToken);
        if (record is not { State: AgentMissionState.Accepted, AcceptedAt: { } acceptedAt })
            return null;
        if (NeedsContainerDelivery(record)) return null;
        var sequence = acceptedAt.ToUnixTimeMilliseconds();
        var fetch = FetchOf(record.Content.MissionId);
        var station = fetch.HasValue ? agentPlaceOf(agentId)?.BaseStationId : null;
        if (fetch.HasValue && station is not > 0 || !fetch.HasValue && !record.ObjectiveCompleted) return null;
        return await CompleteWithRewardAsync(characterId, record,
            $"turnin:{record.Content.MissionId}:{sequence}",
            $"turnin:{record.Content.MissionId}:{agentId}:{sequence}",
            cancellationToken, fetch is { } item ? [(checked((int)item.TypeId), item.Quantity, null)] : null,
            station ?? 0, deliveredMission: record.ContainerDelivered ? record : null);
    }

    /// <summary>


    /// </summary>
    public async Task OnConversationAsync(long characterId, long agentId, bool together, CancellationToken cancellationToken = default)
    {
        if (!together) return;
        foreach (var record in (await store.ReadAsync(characterId, cancellationToken)).Where(item => item.State == AgentMissionState.Accepted))
        {
            if (record.AcceptedAt is not { } acceptedAt) continue;
            var sequence = acceptedAt.ToUnixTimeMilliseconds();
            var missionId = record.Content.MissionId;
            if (FetchOf(missionId) is not null) continue;
            if (!catalog.IsTalkStep(missionId) || !catalog.NextAgentsOf(missionId).Contains(agentId)) continue;
            if (record.ChosenSuccessorId is null && catalog.DialogueBranches(missionId, agentId).Count > 0) continue;
            await CompleteWithRewardAsync(characterId, record, $"talk:{missionId}:{sequence}", $"talk:{missionId}:{agentId}:{sequence}", cancellationToken);
        }
    }

    // The ISK base of a basic level 4 or 5 security mission, which the official build does not give (its reward is null): the security scale of

    // are the behaviour reference's numbers. shortcut: the timed bonus uses the SDE interval without EveJS's 1.23x estimate; revisit if a better base source is recorded.

    // shortcut: EveJS's numbers, not a CCP table; EveJS puts the corporation gain above the agent gain, a 2012 forum count the other way round.
    /// <summary>

    /// use the same field; eve.rs offers no mining mission, so it is read here as a fetch.
    /// </summary>
    public bool IsFetchMission(long missionId) => FetchOf(missionId).HasValue;

    private bool NeedsContainerDelivery(AgentMissionRecord record) =>
        !record.ContainerDelivered && catalog.ContainerDelivery(record.Content.MissionId) is not null;

    private (long TypeId, long Quantity)? FetchOf(long missionId)
    {
        if (catalog.Mission(missionId)?.Kill is { ObjectiveTypeId: { } typeId, ObjectiveQuantity: > 0 } kill) return (typeId, kill.ObjectiveQuantity);

        if (isTrade?.Invoke(missionId) == true && catalog.Mission(missionId)?.Courier is { ObjectiveTypeId: { } tradeType, ObjectiveQuantity: > 0 } trade) return (tradeType, trade.ObjectiveQuantity);
        return null;
    }

    public Task<AgentMissionRewards> QuoteOfferAsync(long characterId, long agentId, AgentMissionContent content,
        CancellationToken cancellationToken) =>
        ApproximateMissionRewardRules.QuoteOfferAsync(catalog, content, agentPlaceOf(agentId), characterId,
            negotiationLevelOf, divisionConnectionsLevelOf, systemSecurityOf, fixedLoyaltyPoints,
            missionRewardConfiguration, cancellationToken);

    private async Task<long?> CompleteWithRewardAsync(long owner, AgentMissionRecord record, string rewardKey, string reference, CancellationToken cancellationToken,
        IReadOnlyList<(int TypeId, long Quantity, string? Tag)>? consume = null, long deliveryStationId = 0,
        AgentMissionRecord? deliveredMission = null)
    {
        var mission = catalog.Mission(record.Content.MissionId)!;
        var place = agentPlaceOf(record.AgentId);
        var level = catalog.Level(record.Content.MissionId).Level;
        var settings = missionRewardConfiguration ?? ApproximateMissionRewardConfiguration.Default;
        var basic = mission.Reward is null && level is { } tagged ? settings.BasicMissionRewardFor(tagged) : null;
        var rewards = record.Content.Rewards ?? await store.FreezeRewardsAsync(record,
            await QuoteOfferAsync(owner, record.AgentId, record.Content, cancellationToken), cancellationToken);
        if (rewards is null) return null;

        var completedAt = now();
        var paysBonus = MissionRewardQuote.FromSnapshot(rewards).BonusRemaining(record.AcceptedAt, completedAt)
            is not { } remaining || record.AcceptedAt.HasValue && remaining > TimeSpan.Zero;
        var walletRewards = new List<MissionWalletReward>(2);
        if (place is not null && rewards.RewardTypeId == IskTypeId && rewards.RewardQuantity > 0)
            walletRewards.Add(new(rewards.RewardQuantity, place.CorporationId,
                AgentMissionRewardRefType, $"Agent mission reward: {mission.NameEn}",
                $"agent-mission:{owner}:{record.Content.MissionId}:{rewardKey}"));
        if (place is not null && paysBonus && rewards.BonusRewardTypeId == IskTypeId && rewards.BonusRewardQuantity > 0)
            walletRewards.Add(new(rewards.BonusRewardQuantity, place.CorporationId,
                AgentMissionBonusRefType, $"Agent mission time bonus: {mission.NameEn}",
                $"agent-mission:{owner}:{record.Content.MissionId}:{rewardKey}:bonus"));

        var socialLevel = place is not null && mission.ExtraStandings.Count == 0 && (mission.HasStandingRewards || basic is not null)
            && socialLevelOf is { } readSocial ? await readSocial(owner, cancellationToken) : 0;
        var gains = AgentMissionStandingRules.CompletionGainsFor(mission, record.AgentId, place?.CorporationId, basic,
            level, AgentMissionStandingRules.OrdinaryFaction(place?.AgentTypeId ?? 0, record.Content.Important, place?.FactionId), socialLevel);
        var issuerCorporationId = place?.CorporationId ?? 0;
        var activeShipId = deliveryStationId > 0 ? host.ActiveShipIdOf(owner) : 0;
        var rewardStation = deliveryStationId > 0 ? deliveryStationId : place?.BaseStationId;
        var itemRewards = new List<MissionItemReward>(2);
        AddItemReward(rewards.RewardTypeId, rewards.RewardQuantity);
        if (paysBonus) AddItemReward(rewards.BonusRewardTypeId, rewards.BonusRewardQuantity);
        return await host.CompleteMissionAsync(owner, record.AgentId, completedAt, reference, gains, consume ?? [],
            rewards.LoyaltyPoints, issuerCorporationId, cancellationToken, deliveryStationId, activeShipId, walletRewards, itemRewards, deliveredMission);

        void AddItemReward(long? typeId, decimal quantity)
        {
            if (typeId is > 0 and <= int.MaxValue and not IskTypeId && quantity > 0 && rewardStation is > 0)
                itemRewards.Add(new((int)typeId.Value, (long)quantity, rewardStation.Value));
        }
    }

    private static async Task<AgentMissionChange?> TransitionAsync(Func<Task<AgentMissionChange?>> transition)
    {
        try
        {
            return await transition();
        }
        catch (AgentMissionRefusedException)
        {
            // the mission changed since it was read (a replay): nothing to do
            return null;
        }
    }
}
