using System.Buffers.Binary;
using System.Globalization;

namespace Eve.Host.PublicGateway;

/// <summary>Read-only client APIs whose authoritative data is empty in the Host's current feature set.</summary>
internal static class ClientReadGateway
{
    private const string CampaignGetAllRequest = "eve_public.campaign.api.GetAllRequest";
    private const string CampaignGetAllResponse = "eve_public.campaign.api.GetAllResponse";
    private const string DailyGoalGetAllWithRewardsRequest = "eve_public.dailygoal.api.GetAllWithRewardsRequest";
    private const string DailyGoalGetAllWithRewardsResponse = "eve_public.dailygoal.api.GetAllWithRewardsResponse";
    private const string StructurePaintworkGetAllRequest = "eve_public.cosmetic.structure.paintwork.api.GetAllInSolarSystemRequest";
    private const string StructurePaintworkGetAllResponse = "eve_public.cosmetic.structure.paintwork.api.GetAllInSolarSystemResponse";
    private const string StructurePaintworkGetRequest = "eve_public.cosmetic.structure.paintwork.api.GetRequest";
    private const string StructurePaintworkGetResponse = "eve_public.cosmetic.structure.paintwork.api.GetResponse";
    private const string ShipEntitlementGetAllRequest = "eve_public.entitlement.character.GetAllRequest";
    private const string ShipEntitlementGetAllResponse = "eve_public.entitlement.character.GetAllResponse";

    public static IReadOnlyDictionary<string, GatewayHandler> Handlers(long clientBuild)
    {
        var handlers = new Dictionary<string, GatewayHandler>(StringComparer.Ordinal)
        {
            [CampaignGetAllRequest] = (_, _) => Empty(CampaignGetAllResponse),
            [DailyGoalGetAllWithRewardsRequest] = CharacterEmpty(DailyGoalGetAllWithRewardsResponse),
            [StructurePaintworkGetAllRequest] = CharacterEmpty(StructurePaintworkGetAllResponse),
            [StructurePaintworkGetRequest] = (request, _) => Task.FromResult(request.CharacterId is null
                ? new GatewayAnswer(400, "no active character", StructurePaintworkGetResponse, [])
                : new GatewayAnswer(404, "paintwork not found", StructurePaintworkGetResponse, [])),
            [ShipEntitlementGetAllRequest] = CharacterEmpty(ShipEntitlementGetAllResponse),
            // These services have no authoritative progress, rewards, goals, activities or gate locks in this Host.
            ["eve_public.achievement.category.api.GetRequest"] = CharacterEmpty("eve_public.achievement.category.api.GetResponse"),
            ["eve_public.achievement.reward.api.GetUnclaimedRequest"] = CharacterEmpty("eve_public.achievement.reward.api.GetUnclaimedResponse"),
            ["eve_public.corporationgoal.api.GetMineWithRewardsRequest"] = CharacterEmpty("eve_public.corporationgoal.api.GetMineWithRewardsResponse"),
            ["eve_public.pirate.corruption.api.GetSystemInfoRequest"] = SystemInfo("eve_public.pirate.corruption.api.GetSystemInfoResponse", false),
            ["eve_public.pirate.suppression.api.GetSystemInfoRequest"] = SystemInfo("eve_public.pirate.suppression.api.GetSystemInfoResponse", true),
            ["eve_public.pirate.suppression.api.GetStageThresholdsRequest"] = StageThresholds("eve_public.pirate.suppression.api.GetStageThresholdsResponse"),
            ["eve_public.pirate.corruption.api.GetStageThresholdsRequest"] = StageThresholds("eve_public.pirate.corruption.api.GetStageThresholdsResponse"),
            ["eve_public.sovereignty.mercenaryden.activity.api.GetAllRequest"] = CharacterEmpty("eve_public.sovereignty.mercenaryden.activity.api.GetAllResponse"),
            ["eve_public.stargate.lock.api.GetRestrictedSystemsRequest"] = CharacterEmpty("eve_public.stargate.lock.api.GetRestrictedSystemsResponse"),
            // The client reads a missing character score as no progress, so an unrecorded score is 404 rather than an unregistered request.
            ["eve_public.achievement.showcase.api.GetCharacterScoreRequest"] = (_, _) => Task.FromResult(
                new GatewayAnswer(404, "character score not found", "eve_public.achievement.showcase.api.GetCharacterScoreResponse", [])),
            ["eve_public.user.license.api.GetRequest"] = (_, _) => Task.FromResult(
                new GatewayAnswer(404, "license not found", "eve_public.user.license.api.GetResponse", [])),
        };

        // Daily activity progress is recorded separately; no client goals or claimable rewards are published yet.
        AddReads("eve_public.dailygoal.api.", ["GetAllCurrent"], ["Get"]);
        AddReads("eve_public.corporationgoal.api.",
            ["GetActive", "GetInactive", "GetContributorSummariesForGoal"], ["GetMyContributorSummaryForGoal"]);
        AddReads("eve_public.goal.api.", ["GetCapacity"], ["Get"]);

        AddReads("eve_public.freelance.project.api.",
            ["GetAllBroadcasted", "GetAllActiveForCorporation", "GetAllActive", "GetAllInactive", "GetAllCommitted", "GetAllUnredeemed",
             "GetCommitLimits", "GetCreationLimits", "GetCreationPrices", "GetStats"],
            ["Get", "GetForManager", "GetParticipationDetails"]);
        AddReads("eve_public.freelance.contributionmethod.definition.api.", ["GetAllLatest", "GetAllLatestWithinMajor"]);
        AddReads("eve_public.freelance.contributionmethod.itemdelivery.api.", [], ["GetStatus"]);

        AddReads("eve_public.corporation.skill.plan.", ["GetAll", "GetShared"], ["Get"]);
        AddReads("eve_public.corporation.skill.plan.milestone.", ["GetAll"]);

        AddReads("eve_public.campaign.api.",
            ["GetAllForNamespace", "GetLimits", "GetAllUnredeemedRewards", "GetAllUnredeemedParticipantRewards"],
            ["Get", "GetStatus", "GetStats", "GetParticipantStats"]);
        AddReads("eve_public.campaign.objective.api.", ["GetStats"], ["Get", "GetStatus", "GetParticipantStatus"]);
        AddReads("eve_public.campaign.track.api.", [], ["GetTickingContributionsPrediction"]);
        AddReads("eve_public.campaign.contributionmethod.definition.api.", ["GetAll"]);
        AddReads("eve_public.campaign.trigger.eventmatch.definition.api.", ["GetAll"]);

        AddReads("eve_public.operation.recommendation.", ["Get"]);
        // The client treats 404 as no custom palette; an empty 200 would be interpreted as colors.
        AddReads("eve_public.cosmetic.corporation.palette.api.", [], ["Get", "GetOwn"]);

        foreach (var (name, handler) in MapTagsGateway.Handlers(clientBuild))
            handlers[name] = handler;
        DefinitionGateway.Register(handlers);
        return handlers;

        void AddReads(string prefix, string[] empty, string[]? missing = null)
        {
            foreach (var method in empty)
                handlers.Add(prefix + method + "Request", CharacterEmpty(prefix + method + "Response"));
            if (missing is null)
                return;
            foreach (var method in missing)
            {
                var response = prefix + method + "Response";
                handlers.Add(prefix + method + "Request", (request, _) => Task.FromResult(request.CharacterId is null
                    ? new GatewayAnswer(400, "no active character", response, [])
                    : new GatewayAnswer(404, "not found", response, [])));
            }
        }
    }

    private static GatewayHandler CharacterEmpty(string responseType) => (request, _) => request.CharacterId is null
        ? Task.FromResult(new GatewayAnswer(400, "no active character", responseType, []))
        : Empty(responseType);

    public static GatewayHandler PlexBalance(Func<long, CancellationToken, Task<long>> readBalance) => async (request, cancellationToken) =>
    {
        const string responseType = "eve_public.plex.vault.api.BalanceResponse";
        if (request.AuthenticatedAccountId is not { } account || account <= 0)
            return new GatewayAnswer(401, "no authenticated account", responseType, []);
        var balance = await readBalance(account, cancellationToken);
        var payload = new ProtoWriter();
        payload.Message(1, PlexVaultGateway.Currency(balance));
        return new GatewayAnswer(200, "", responseType, payload.ToArray());
    };

    private static GatewayHandler SystemInfo(string responseType, bool suppression) => (request, _) =>
    {
        if (request.CharacterId is null)
            return Task.FromResult(new GatewayAnswer(400, "no active character", responseType, []));
        var fraction = new ProtoWriter();
        fraction.Uint(2, 1);
        var payload = new ProtoWriter();
        payload.Message(1, fraction.ToArray());
        payload.Message(suppression ? 3 : 2, fraction.ToArray());
        payload.Message(suppression ? 4 : 3, fraction.ToArray());
        return Task.FromResult(new GatewayAnswer(200, "", responseType, payload.ToArray()));
    };

    private static GatewayHandler StageThresholds(string responseType) => (request, _) =>
    {
        if (request.CharacterId is null)
            return Task.FromResult(new GatewayAnswer(400, "no active character", responseType, []));

        // The exact fractions are not known; use the reference server's five equal fifths.
        var payload = new ProtoWriter();
        for (ulong stage = 1; stage <= 5; stage++)
        {
            var fraction = new ProtoWriter();
            fraction.Uint(1, stage);
            fraction.Uint(2, 5);
            payload.Message(1, fraction.ToArray());
        }
        return Task.FromResult(new GatewayAnswer(200, "", responseType, payload.ToArray()));
    };

    private static Task<GatewayAnswer> Empty(string responseType) =>
        Task.FromResult(new GatewayAnswer(200, "", responseType, []));
}

/// <summary>
/// EveJS v0.12.9's mapTagsAuthority is explicitly bootstrapped empty because no public SDE map-tag source exists. The
/// client still needs its semantic-version checkpoint and a real, CRC-checked FlatBuffer containing three empty vectors.
/// </summary>
internal static class MapTagsGateway
{
    public static GatewayCdnAsset Asset { get; } = new("/elysian-eve/map-tags/latest.maptags", EmptyUniverseBuilder.Build());

    public static IReadOnlyDictionary<string, GatewayHandler> Handlers(long clientBuild)
    {
        var handler = Asset.Checkpoint("eve_public.space.api.cdn.GetUpdateResponse",
            buildTag: clientBuild.ToString(CultureInfo.InvariantCulture));

        return new Dictionary<string, GatewayHandler>(StringComparer.Ordinal)
        {
            ["eve_public.space.api.cdn.GetUpdateRequest"] = handler,
            ["eve_public.space.api.cdn.requests_pb2.GetUpdateRequest"] = handler,
        };
    }

    /// <summary>Builds the empty eve_public.map.Universe root with its regions, constellations and systems vectors.</summary>
    private sealed class EmptyUniverseBuilder
    {
        private readonly List<byte> _bytes = [];
        private int _minimumAlignment = 1;
        private int _vectorLength;
        private int[] _fields = [];
        private int _objectStart;

        private int Offset => _bytes.Count;

        public static byte[] Build()
        {
            var builder = new EmptyUniverseBuilder();
            var systems = builder.EmptyVector();
            var constellations = builder.EmptyVector();
            var regions = builder.EmptyVector();
            builder.StartObject(3);
            builder.OffsetField(2, systems);
            builder.OffsetField(1, constellations);
            builder.OffsetField(0, regions);
            return builder.Finish(builder.EndObject());
        }

        private int EmptyVector()
        {
            Prep(4, 0);
            Prep(4, 0);
            _vectorLength = 0;
            PrependUInt32((uint)_vectorLength);
            return Offset;
        }

        private void StartObject(int fields)
        {
            _fields = new int[fields];
            _objectStart = Offset;
        }

        private void OffsetField(int field, int target)
        {
            PrependOffset(target);
            _fields[field] = Offset;
        }

        private int EndObject()
        {
            PrependInt32(0);
            var objectOffset = Offset;
            for (var field = _fields.Length - 1; field >= 0; field--)
                PrependUInt16(_fields[field] == 0 ? (ushort)0 : checked((ushort)(objectOffset - _fields[field])));
            PrependUInt16(checked((ushort)(objectOffset - _objectStart)));
            PrependUInt16(checked((ushort)((_fields.Length + 2) * 2)));
            var vtableOffset = Offset;
            var tableIndex = _bytes.Count - objectOffset;
            var displacement = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(displacement, vtableOffset - objectOffset);
            for (var index = 0; index < displacement.Length; index++)
                _bytes[tableIndex + index] = displacement[index];
            return objectOffset;
        }

        private byte[] Finish(int root)
        {
            Prep(_minimumAlignment, sizeof(uint));
            PrependOffset(root);
            return [.. _bytes];
        }

        private void PrependOffset(int target)
        {
            Prep(sizeof(uint), 0);
            PrependUInt32(checked((uint)(Offset - target + sizeof(uint))));
        }

        private void PrependUInt32(uint value)
        {
            Prep(sizeof(uint), 0);
            var bytes = new byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            _bytes.InsertRange(0, bytes);
        }

        private void PrependInt32(int value)
        {
            Prep(sizeof(int), 0);
            var bytes = new byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            _bytes.InsertRange(0, bytes);
        }

        private void PrependUInt16(ushort value)
        {
            var bytes = new byte[sizeof(ushort)];
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
            _bytes.InsertRange(0, bytes);
        }

        private void Prep(int size, int additional)
        {
            _minimumAlignment = Math.Max(_minimumAlignment, size);
            var padding = (-(Offset + additional)) & (size - 1);
            if (padding > 0)
                _bytes.InsertRange(0, new byte[padding]);
        }
    }
}
