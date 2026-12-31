using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Data;
using Eve.Insurgency;
using Eve.Services.Core;

namespace Eve.Host.PublicGateway;

/// <summary>Read-only public gateway handlers for the Host's current client feature set.</summary>
internal static class ClientReadGateway
{
    private const string CampaignGetAllRequest = "eve_public.campaign.api.GetAllRequest";
    private const string CampaignGetAllResponse = "eve_public.campaign.api.GetAllResponse";
    private const string StructurePaintworkGetAllRequest = "eve_public.cosmetic.structure.paintwork.api.GetAllInSolarSystemRequest";
    private const string StructurePaintworkGetAllResponse = "eve_public.cosmetic.structure.paintwork.api.GetAllInSolarSystemResponse";
    private const string StructurePaintworkGetRequest = "eve_public.cosmetic.structure.paintwork.api.GetRequest";
    private const string StructurePaintworkGetResponse = "eve_public.cosmetic.structure.paintwork.api.GetResponse";
    private const string ShipEntitlementGetAllRequest = "eve_public.entitlement.character.GetAllRequest";
    private const string ShipEntitlementGetAllResponse = "eve_public.entitlement.character.GetAllResponse";

    public static IReadOnlyDictionary<string, GatewayHandler> Handlers(long clientBuild, OmegaLicenses? omegaLicenses = null, ShipLogoGateway? shipLogos = null,
        StructurePaintworkGateway? paintworks = null, InsurgencyStore? insurgency = null, string? contentSchema = null,
        NewEdenStoreCatalog? storeCatalog = null)
    {
        storeCatalog ??= NewEdenStoreCatalog.Default;
        var handlers = new Dictionary<string, GatewayHandler>(StringComparer.Ordinal)
        {
            ["eve_public.ai.assistant.chat.api.QueryRequest"] = GuidanceGateway.Query,
            ["eve_public.store.offer.api.GetAllByTagRequest"] = OffersByTag(storeCatalog),
            ["eve_public.store.offer.api.GetRequest"] = OfferDetails(storeCatalog),
            ["eve_public.payment.purchase.api.CostRequest"] = PurchaseCost(storeCatalog),
            ["eve_public.payment.token.api.GetQuickPayRequest"] = QuickPayTokens(storeCatalog),
            ["eve_public.payment.token.api.GetRequest"] = QuickPayToken(storeCatalog),
            [CampaignGetAllRequest] = (_, _) => Empty(CampaignGetAllResponse),
            [StructurePaintworkGetAllRequest] = CharacterEmpty(StructurePaintworkGetAllResponse),
            [StructurePaintworkGetRequest] = (request, _) => Task.FromResult(request.CharacterId is null
                ? new GatewayAnswer(400, "no active character", StructurePaintworkGetResponse, [])
                : new GatewayAnswer(404, "paintwork not found", StructurePaintworkGetResponse, [])),
            [ShipEntitlementGetAllRequest] = CharacterEmpty(ShipEntitlementGetAllResponse),
            ["eve_public.pirate.corruption.api.GetSystemInfoRequest"] = SystemInfo("eve_public.pirate.corruption.api.GetSystemInfoResponse", Side.Pirate, insurgency, contentSchema),
            ["eve_public.pirate.suppression.api.GetSystemInfoRequest"] = SystemInfo("eve_public.pirate.suppression.api.GetSystemInfoResponse", Side.Antipirate, insurgency, contentSchema),
            ["eve_public.pirate.suppression.api.GetStageThresholdsRequest"] = StageThresholds("eve_public.pirate.suppression.api.GetStageThresholdsResponse"),
            ["eve_public.pirate.corruption.api.GetStageThresholdsRequest"] = StageThresholds("eve_public.pirate.corruption.api.GetStageThresholdsResponse"),
            ["eve_public.sovereignty.mercenaryden.activity.api.GetAllRequest"] = CharacterEmpty("eve_public.sovereignty.mercenaryden.activity.api.GetAllResponse"),
            // The client reads a missing schedule as none: nobody here has a recurring payment.
            ["eve_public.payment.schedule.api.GetActiveByTypeRequest"] = (_, _) => Task.FromResult(
                new GatewayAnswer(404, "no active payment schedule", "eve_public.payment.schedule.api.GetActiveByTypeResponse", [])),
        };

        AddReads("eve_public.campaign.api.",
            ["GetAllForNamespace", "GetLimits", "GetAllUnredeemedRewards", "GetAllUnredeemedParticipantRewards"],
            ["Get", "GetStatus", "GetStats", "GetParticipantStats"]);
        // No public campaigns are scheduled. campaigns_messenger.py:210,235,260 and
        // track_messenger.py:35 consume a typed NOT_FOUND for an absent objective or track.
        AddReads("eve_public.campaign.objective.api.", ["GetStats"],
            ["Get", "GetStatus", "GetParticipantStatus", "Commit", "Resign", "RedeemRewards"]);
        AddReads("eve_public.campaign.track.api.", [], ["GetTickingContributionsPrediction", "RedeemParticipantRewards"]);
        AddReads("eve_public.campaign.contributionmethod.definition.api.", ["GetAll"]);
        AddReads("eve_public.campaign.trigger.eventmatch.definition.api.", ["GetAll"]);

        AddReads("eve_public.operation.recommendation.", ["Get"]);

        foreach (var (name, handler) in MapTagsGateway.Handlers(clientBuild))
            handlers[name] = handler;
        DefinitionGateway.Unavailable.Register(handlers);
        shipLogos?.Register(handlers);
        paintworks?.Register(handlers);
        if (omegaLicenses is not null)
            handlers[UserLicenseGateway.RequestType] = UserLicenseGateway.GetRequest(omegaLicenses);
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

    // newEdenStoreGatewayService.js:275-313. default_offer_card.py:248-253 requires a starter
    // identifier even when cash checkout is unavailable. NES prices come from the PLEX vault catalog.
    private const string UnavailableOffer = "local_store_disabled";

    private static IEnumerable<JsonObject> PublicOffers(NewEdenStoreCatalog catalog)
    {
        if (!catalog.StoreEnabled || catalog.Root["stores"]?["4"]?["offers"] is not JsonArray offers)
            yield break;
        foreach (var entry in offers.OfType<JsonObject>())
        {
            var id = StoredJson.Text(entry["storeOfferID"]);
            if (catalog.Root["publicOffers"]?[id] is JsonObject offer && StoredJson.Integer(offer["plexPriceInCents"]) > 0)
                yield return offer;
        }
    }

    private static GatewayHandler OffersByTag(NewEdenStoreCatalog catalog) => (request, _) =>
    {
        var kind = SkillPlanWire.VarintOf(request.Payload, 1);
        var tag = SkillPlanWire.StringOf(request.Payload, 2);
        var page = SkillPlanWire.Message(request.Payload, 3) ?? ReadOnlyMemory<byte>.Empty;
        var size = SkillPlanWire.VarintOf(page, 1);
        var token = SkillPlanWire.StringOf(page, 2);
        var response = new ProtoWriter();
        IEnumerable<string> ids = kind switch
        {
            1 => PublicOffers(catalog)
                .Where(offer => offer["tags"] is JsonArray tags && tags.Any(item => StoredJson.Text(item) == tag))
                .Select(offer => StoredJson.Text(offer["storeOfferID"])).Distinct(StringComparer.Ordinal),
            2 when tag is "omega" or "UpsellStarterPack" => [UnavailableOffer],
            _ => [],
        };
        var started = token.Length == 0;
        long sent = 0;
        foreach (var id in ids)
        {
            if (!started && id != token) continue;
            started = true;
            var identifier = new ProtoWriter();
            identifier.String(1, id);
            if (size > 0 && sent == size)
            {
                response.Message(2, identifier.ToArray());
                break;
            }
            response.Message(1, identifier.ToArray());
            sent++;
        }
        return Task.FromResult(new GatewayAnswer(200, "", "eve_public.store.offer.api.GetAllByTagResponse", response.ToArray()));
    };

    private static GatewayHandler OfferDetails(NewEdenStoreCatalog catalog) => (request, _) =>
    {
        const string responseType = "eve_public.store.offer.api.GetResponse";
        var identifier = SkillPlanWire.Message(request.Payload, 1) ?? ReadOnlyMemory<byte>.Empty;
        var id = SkillPlanWire.StringOf(identifier, 1);
        var attributes = new ProtoWriter();
        var price = new ProtoWriter();
        if (id == UnavailableOffer)
        {
            attributes.String(1, "Local Store Unavailable");
            attributes.String(2, "UpsellStarterPack");
            attributes.String(8, "Purchases are disabled on this local server.");
            var currency = new ProtoWriter();
            currency.String(1, "USD");
            price.Message(4, currency.ToArray());
            price.Bool(5, true);
        }
        else
        {
            var offer = PublicOffers(catalog).FirstOrDefault(item => StoredJson.Text(item["storeOfferID"]) == id);
            if (offer is null) return Empty(responseType);
            attributes.String(1, StoredJson.Text(offer["name"]));
            if (offer["tags"] is JsonArray tags)
                foreach (var tag in tags) attributes.String(2, StoredJson.Text(tag));
            attributes.Bool(7, true);
            price.Bool(3, true);
            price.Message(6, PlexVaultGateway.CurrencyInCents(StoredJson.Integer(offer["plexPriceInCents"])));
        }
        attributes.Bool(5, true);
        attributes.Bool(9, true);
        attributes.Message(12, price.ToArray());
        attributes.Message(13, price.ToArray());
        var response = new ProtoWriter();
        response.Message(1, attributes.ToArray());
        return Task.FromResult(new GatewayAnswer(200, "", responseType, response.ToArray()));
    };

    // newEdenStoreGatewayService.js:315-368 and store/client/payment/token/quick_pay_token.py:19,72.
    private static GatewayHandler QuickPayTokens(NewEdenStoreCatalog catalog) => (_, _) =>
    {
        var response = new ProtoWriter();
        if (catalog.Root["fastCheckout"]?["tokensByID"] is JsonObject tokens)
        {
            foreach (var (_, token) in tokens)
            {
                var id = StoredJson.Integer(token?["tokenID"]);
                if (id is > 0 and <= uint.MaxValue)
                    response.Message(1, ProtoWriter.Identifier(id));
            }
        }
        return Task.FromResult(new GatewayAnswer(200, "", "eve_public.payment.token.api.GetQuickPayResponse", response.ToArray()));
    };

    private static GatewayHandler QuickPayToken(NewEdenStoreCatalog catalog) => (request, _) =>
    {
        const string responseType = "eve_public.payment.token.api.GetResponse";
        var identifier = SkillPlanWire.Message(request.Payload, 1) ?? ReadOnlyMemory<byte>.Empty;
        var id = SkillPlanWire.VarintOf(identifier, 1);
        if (id is <= 0 or > uint.MaxValue ||
            catalog.Root["fastCheckout"]?["tokensByID"]?[id.ToString(CultureInfo.InvariantCulture)] is not JsonObject token)
            return Task.FromResult(new GatewayAnswer(404, "", responseType, []));

        var attributes = new ProtoWriter();
        if (token["creditCard"] is JsonObject card)
        {
            var creditCard = new ProtoWriter();
            creditCard.String(1, StoredJson.Text(card["alias"]));
            creditCard.String(2, StoredJson.Text(card["expiry"]));
            attributes.Message(4, creditCard.ToArray());
        }
        else if (token["payPal"] is JsonObject paypal)
        {
            var agreement = new ProtoWriter();
            agreement.String(1, StoredJson.Text(paypal["agreementID"]));
            attributes.Message(5, agreement.ToArray());
        }
        var response = new ProtoWriter();
        response.Message(1, attributes.ToArray());
        return Task.FromResult(new GatewayAnswer(200, "", responseType, response.ToArray()));
    };

    // newEdenStoreGatewayService.js:156-170 uses basis points and discards fractional cents.
    internal static GatewayHandler PurchaseCost(NewEdenStoreCatalog catalog) => (request, _) =>
    {
        var amount = checked((uint)SkillPlanWire.VarintOf(request.Payload, 1));
        var currency = SkillPlanWire.StringOf(request.Payload, 2);
        var rate = catalog.DefaultCashTaxRatePoints;
        var tax = checked((uint)((ulong)amount * rate / 10_000));
        var cost = new ProtoWriter();
        cost.Uint(1, amount);
        cost.Uint(2, tax);
        cost.Uint(3, checked(amount + tax));
        cost.Uint(4, rate);
        cost.String(5, currency.Length == 0 ? "USD" : currency);
        var response = new ProtoWriter();
        response.Message(1, cost.ToArray());
        return Task.FromResult(new GatewayAnswer(200, "", "eve_public.payment.purchase.api.CostResponse", response.ToArray()));
    };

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

    private static GatewayHandler SystemInfo(string responseType, Side side, InsurgencyStore? insurgency, string? contentSchema) => async (request, ct) =>
    {
        if (request.CharacterId is null)
            return new GatewayAnswer(400, "no active character", responseType, []);
        var system = SkillPlanWire.Message(request.Payload, 1);
        var systemId = system is { } identifier ? SkillPlanWire.VarintOf(identifier, 1) : 0;
        if (systemId is <= 0 or > int.MaxValue)
            return new GatewayAnswer(400, "invalid solar system", responseType, []);
        (ulong numerator, ulong denominator) = (0, 1);
        if (insurgency is not null)
        {
            if (contentSchema is not null)
                (numerator, denominator) = await insurgency.ReadSystemProgressAsync(systemId, side, contentSchema,
                    Eve.Services.Space.Waves.DungeonWaveDirector.WaveObjectiveName, ct);
            else if (await insurgency.IsSystemFullyScoredAsync(systemId, side, ct))
                numerator = 1;
        }
        var suppression = side == Side.Antipirate;
        var eveProgress = InsurgencyFraction(numerator, denominator);
        var payload = new ProtoWriter();
        payload.Message(1, eveProgress);
        payload.Message(suppression ? 3 : 2, eveProgress);
        payload.Message(suppression ? 4 : 3, InsurgencyFraction(false));
        var stage = (ulong)((UInt128)numerator * 5 / denominator);
        if (stage > 0)
            payload.Uint(suppression ? 2 : 4, stage);
        return new GatewayAnswer(200, "", responseType, payload.ToArray());
    };

    internal static byte[] InsurgencyFraction(bool complete) => InsurgencyFraction(complete ? 1UL : 0, 1);

    private static byte[] InsurgencyFraction(ulong numerator, ulong denominator)
    {
        var fraction = new ProtoWriter();
        if (numerator > 0)
            fraction.Uint(1, numerator);
        fraction.Uint(2, denominator);
        return fraction.ToArray();
    }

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
/// client needs a semantic-version checkpoint and a CRC-checked FlatBuffer containing three empty vectors on a cache miss.
/// </summary>
internal static class MapTagsGateway
{
    public static GatewayCdnAsset Asset { get; } = new("/elysian-eve/map-tags/latest.maptags", EmptyUniverseBuilder.Build());

    public static IReadOnlyDictionary<string, GatewayHandler> Handlers(long clientBuild)
    {
        var buildTag = clientBuild.ToString(CultureInfo.InvariantCulture);
        var checkpoint = Asset.Checkpoint("eve_public.space.api.cdn.GetUpdateResponse", buildTag: buildTag);
        var buildTagBytes = System.Text.Encoding.UTF8.GetBytes(buildTag);

        Task<GatewayAnswer> GetUpdate(GatewayRequest request, CancellationToken cancellationToken)
        {
            var specifiedVersion = ProtoReader.Fields(request.Payload)
                .LastOrDefault(field => field is { Number: 1, WireType: 2 } or { Number: 2, WireType: 0 });
            if (specifiedVersion.Number == 1)
            {
                var version = ProtoReader.Fields(specifiedVersion.Bytes);
                var build = version.Where(field => field is { Number: 5, WireType: 2 }).ToArray();
                if (version.LastOrDefault(field => field is { Number: 1, WireType: 0 }).Scalar == 1 &&
                    version.LastOrDefault(field => field is { Number: 2, WireType: 0 }).Scalar == 0 &&
                    version.LastOrDefault(field => field is { Number: 3, WireType: 0 }).Scalar == 0 &&
                    !version.Any(field => field is { Number: 4, WireType: 2 }) &&
                    build.Length == 1 && build[0].Bytes.Span.SequenceEqual(buildTagBytes))
                {
                    // A 200 without an Any tells the client to keep its cached map tags.
                    return Task.FromResult(new GatewayAnswer(200, "", "", []));
                }
            }

            return checkpoint(request, cancellationToken);
        }

        return new Dictionary<string, GatewayHandler>(StringComparer.Ordinal)
        {
            ["eve_public.space.api.cdn.GetUpdateRequest"] = GetUpdate,
            ["eve_public.space.api.cdn.requests_pb2.GetUpdateRequest"] = GetUpdate,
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
