using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Eve.Characters;
using Eve.FactionWarfare;
using Eve.Identity;
using Eve.Inventory;
using Eve.Sde;
using Eve.Wallet;
using Eve.Host;
using Eve.Host.PublicGateway;
using Eve.Skills;
using Eve.Services.Core;

namespace Eve.Host.Tests;

/// <summary>
/// The public protobuf gateway through the Host composition: its skill plan handlers answer over real HTTP/2 (h2c) on the listener,
/// with the envelopes the V24.01 client sends and reads (eve-logic skills/skillplan/grpc/message_bus/requestsMessenger.py: status 200 is
/// success, Requests/Send carries eve_public.Request frames). The plans are kept in PostgreSQL and survive a restart of the Host.
/// </summary>
[Collection("host-composition")]
public sealed class PublicGatewayTests
{
    private const string Plan = "eve_public.character.skill.plan.";
    private const string Milestone = "eve_public.character.skill.plan.milestone.";
    private const string UserLicenseRequestType = "eve_public.user.license.api.GetRequest";
    private const string UserLicenseResponseType = "eve_public.user.license.api.GetResponse";
    private const string OmegaLicenseType = "eve_clonestate_omega";
    private const int Gunnery = 3300;
    private const string OperatorTitleDefinition = "EAAAAFRJVEwGAAgABAAAAAgAAAAEAAAAAQAAAAwAAAAGAAgABAAAAAgAAAAEAAAAJAAAADAwMDAwMDAwLTAwMDAtMDAwMC0wMDAwLTAwMDAwMDAwMDAwNQAAAAA=";

    // Short-lived login tokens for the two accounts used by the gateway ownership checks.
    private static string UserToken => GatewayTokens.Issue(1, null, DateTimeOffset.UtcNow);
    private static string OtherUserToken => GatewayTokens.Issue(2, null, DateTimeOffset.UtcNow);

    private static readonly (string Request, string Path)[] CdnAssets =
    [
        ("eve_public.space.api.cdn.GetUpdateRequest", "/elysian-eve/map-tags/latest.maptags"),
    ];

    [Theory]
    [InlineData("h2c")]
    [InlineData("bind")]
    [InlineData("https")]
    public async Task Gateway_cdn_advertises_checkpoints_only_when_the_client_can_download(string scenario)
    {
        var routes = new PublicGatewayRoutes(ClientReadGateway.Handlers(SdeBuildPin.Standard), new NoticeHub(),
            new GatewayAuthority((_, _) => Task.FromResult<long?>(null), () => DateTimeOffset.UtcNow));
        if (scenario == "h2c")
        {
            await using var clearText = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes, cdnPort: 443);
            Assert.Null(clearText.CdnPort);
            await AssertNoCdnCheckpointsAsync(clearText.Port, tls: false);
            return;
        }

        using var key = System.Security.Cryptography.RSA.Create(2048);
        var certificateRequest = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var created = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        if (scenario == "bind")
        {
            // Binding the ports does not require a TLS handshake or a persisted private key.
            var canBindClientPort = CanBindClientCdnPort();
            await using var standardPort = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes, certificate: created, cdnPort: 443);
            if (canBindClientPort)
                Assert.Equal(443, standardPort.CdnPort);
            await using var alternateListener = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes, certificate: created, cdnPort: 0);
            Assert.NotNull(alternateListener.CdnPort);
            Assert.NotEqual(alternateListener.Port, alternateListener.CdnPort);
            await using var blockedPort = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes,
                certificate: created, cdnPort: standardPort.CdnPort ?? alternateListener.CdnPort);
            Assert.Null(blockedPort.CdnPort);
            using var connection = new TcpClient();
            await connection.ConnectAsync(IPAddress.Loopback, blockedPort.Port);
            return;
        }

        using var certificate = LoadedAsTheHostLoadsIt(created);
        using var http = new HttpClient(GatewayTestTransport(tls: true))
        {
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(10),
        };

        await using var standard = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes, certificate: certificate, cdnPort: 443);
        if (standard.CdnPort is not null)
        {
            foreach (var (request, path) in CdnAssets)
            {
                var answer = await SendOneAsync(standard.Port, request, null, Varint(2, 1), UserToken, tls: true);
                Assert.Equal(200u, answer.Status);
                var checkpoint = SkillPlanWire.Message(answer.Payload, 1)!.Value;
                var url = SkillPlanWire.StringOf(checkpoint, 1);
                Assert.Equal("https://127.0.0.1" + path, url);
                using var download = await http.GetAsync(url);
                Assert.Equal(HttpVersion.Version11, download.Version);
                Assert.Equal(HttpStatusCode.OK, download.StatusCode);
                Assert.Equal("application/octet-stream", download.Content.Headers.ContentType?.MediaType);
                var asset = await download.Content.ReadAsByteArrayAsync();
                Assert.NotEmpty(asset);
                Assert.Equal((long)Crc32(asset), SkillPlanWire.VarintOf(SkillPlanWire.Message(checkpoint, 3)!.Value, 1));
            }
        }
        else
        {
            await AssertNoCdnCheckpointsAsync(standard.Port, tls: true);
        }

        await using var alternate = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes, certificate: certificate, cdnPort: 0);
        var alternatePort = alternate.CdnPort!.Value;
        Assert.NotEqual(alternate.Port, alternatePort);
        Assert.NotEqual(443, alternatePort);
        foreach (var (_, path) in CdnAssets)
        {
            using var download = await http.GetAsync($"https://127.0.0.1:{alternatePort}{path}");
            Assert.Equal(HttpVersion.Version11, download.Version);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.NotEmpty(await download.Content.ReadAsByteArrayAsync());
        }
        await AssertNoCdnCheckpointsAsync(alternate.Port, tls: true);

        await using var occupied = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes,
            certificate: certificate, cdnPort: standard.CdnPort ?? alternatePort);
        Assert.Null(occupied.CdnPort);
        await AssertNoCdnCheckpointsAsync(occupied.Port, tls: true);
    }

    private static bool CanBindClientCdnPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 443);
        try
        {
            probe.Start();
            return true;
        }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            return false;
        }
        finally
        {
            probe.Stop();
        }
    }

    private static async Task AssertNoCdnCheckpointsAsync(int port, bool tls)
    {
        foreach (var (request, _) in CdnAssets)
        {
            var answer = await SendOneAsync(port, request, null, Varint(2, 1), UserToken, tls: tls);
            Assert.Equal(503u, answer.Status);
            Assert.Equal(request, answer.TypeName);
            Assert.Empty(answer.Payload);
        }
    }

    [Fact]
    public async Task Unavailable_cdn_does_not_block_other_requests_on_the_stream()
    {
        var routes = new PublicGatewayRoutes(ClientReadGateway.Handlers(SdeBuildPin.Standard), new NoticeHub(),
            new GatewayAuthority((_, _) => Task.FromResult<long?>(null), () => DateTimeOffset.UtcNow));
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes);
        using var http = new HttpClient(GatewayTestTransport(tls: false)) { Timeout = TimeSpan.FromSeconds(10) };
        var checkpoint = CdnAssets[0].Request;
        const string other = "eve_public.campaign.api.GetAllRequest";
        var body = GatewayEnvelope.Frame(RequestFrame(checkpoint, null, Varint(2, 1)))
            .Concat(GatewayEnvelope.Frame(RequestFrame(other, null, []))).ToArray();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{server.Port}/eve_public.gateway.Requests/Send")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+proto");
        request.Headers.TryAddWithoutValidation("authorization", UserToken);
        using var response = await http.SendAsync(request);
        var frames = GatewayEnvelope.TakeFrames((await response.Content.ReadAsByteArrayAsync()).ToList());
        Assert.Equal(2, frames.Count);
        var unavailable = Decode(frames[0]);
        Assert.Equal(503u, unavailable.Status);
        Assert.Equal(checkpoint, unavailable.TypeName);
        var next = Decode(frames[1]);
        Assert.Equal(200u, next.Status);
        Assert.Equal("eve_public.campaign.api.GetAllResponse", next.TypeName);
    }

    [Theory]
    [InlineData("eve_public.achievement.definition.api.cdn")]
    [InlineData("eve_public.cosmetic.character.title.definition.api")]
    public async Task Missing_definition_assets_preserve_the_client_cache(string prefix)
    {
        var handler = ClientReadGateway.Handlers(SdeBuildPin.Standard)[prefix + ".GetLatestRequest"];
        var request = new GatewayRequest([], prefix + ".GetLatestRequest", Varint(2, 1), null, "gateway.example");
        var answer = await handler(request, CancellationToken.None);
        Assert.Equal(503u, answer.StatusCode);
        Assert.Equal(prefix + ".GetLatestResponse", answer.ResponseTypeName);
        Assert.Empty(answer.Payload);
    }

    [Fact]
    public async Task Missing_definition_assets_return_the_clients_current_version_without_content()
    {
        const string prefix = "eve_public.cosmetic.character.title.definition.api";
        var version = new ProtoWriter();
        version.Uint(1, 2);
        version.Uint(2, 5);
        version.Uint(3, 1);
        version.String(5, "3396210");
        var requestPayload = new ProtoWriter();
        requestPayload.Message(1, version.ToArray());
        requestPayload.String(3, "en");
        var handler = ClientReadGateway.Handlers(SdeBuildPin.Standard)[prefix + ".GetLatestRequest"];

        var answer = await handler(new GatewayRequest([], prefix + ".GetLatestRequest", requestPayload.ToArray(), null, "gateway.example"), CancellationToken.None);

        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal(prefix + ".GetLatestResponse", answer.ResponseTypeName);
        var checkpoint = Assert.Single(ProtoReader.Fields(answer.Payload), field => field.Number == 1);
        var echoedVersion = Assert.Single(ProtoReader.Fields(checkpoint.Bytes), field => field.Number == 2);
        Assert.Equal(version.ToArray(), echoedVersion.Bytes.ToArray());
    }

    [Fact]
    public async Task Faction_activity_uses_the_requested_system_and_encodes_the_terrain_floor()
    {
        const long warzoneSystem = 30_000_142;
        const long otherSystem = 30_000_143;
        var handler = FactionActivityGateway.ReadScores((id, _) =>
            Task.FromResult<(FwSystem?, IReadOnlyDictionary<long, int>?)>(id == warzoneSystem
                ? (new FwSystem(id, FwWarzones.CaldariGallente, FwFactions.GallenteFederation, 123, 456, 0),
                    new Dictionary<long, int> { [FwFactions.CaldariState] = 10_000 })
                : (null, null)));
        const string requestType = "eve_public.faction.activity.GetSolarSystemScoresRequest";
        var request = new GatewayRequest([], requestType, Message(1, Varint(1, warzoneSystem)), 90000001);
        var answer = await handler(request, CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal("eve_public.faction.activity.GetSolarSystemScoresResponse", answer.ResponseTypeName);
        var scores = ProtoReader.Fields(answer.Payload).Where(field => field.Number == 2).ToArray();
        Assert.Equal(2, scores.Length);
        Assert.Equal(FwFactions.GallenteFederation, SkillPlanWire.VarintOf(SkillPlanWire.Message(scores[0].Bytes, 1)!.Value, 1));
        Assert.Equal(FwFactions.CaldariState, SkillPlanWire.VarintOf(SkillPlanWire.Message(scores[1].Bytes, 1)!.Value, 1));
        Assert.Equal(10_000, SkillPlanWire.VarintOf(scores[1].Bytes, 3));

        var other = await handler(request with { Payload = Message(1, Varint(1, otherSystem)) }, CancellationToken.None);
        Assert.Equal(200u, other.StatusCode);
        AssertActivityScores(other.Payload, otherSystem);

        Assert.Equal(400u, (await handler(request with { CharacterId = null }, CancellationToken.None)).StatusCode);
        Assert.Equal(400u, (await handler(request with { Payload = [] }, CancellationToken.None)).StatusCode);
    }

    private static void AssertActivityScores(byte[] payload, long systemId, params long[] factions)
    {
        var system = SkillPlanWire.Message(payload, 1)!.Value;
        Assert.Equal(systemId, SkillPlanWire.VarintOf(system, 1));
        var scores = ProtoReader.Fields(payload).Where(field => field.Number == 2).ToArray();
        Assert.Equal(factions.Length, scores.Length);
        for (var index = 0; index < factions.Length; index++)
        {
            var score = scores[index].Bytes;
            Assert.Equal(factions[index], SkillPlanWire.VarintOf(SkillPlanWire.Message(score, 1)!.Value, 1));
            Assert.Equal(0L, SkillPlanWire.VarintOf(score, 2));
        }
    }

    [Theory]
    [InlineData("eve_public.sovereignty.mercenaryden.activity.api.GetAllRequest", "eve_public.sovereignty.mercenaryden.activity.api.GetAllResponse")]
    public async Task Client_read_requests_return_empty_typed_messages_for_an_active_character(string requestType, string responseType)
    {
        var handler = ClientReadGateway.Handlers(3724492)[requestType];
        var answer = await handler(new GatewayRequest([], requestType, [], 90000001), CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal(responseType, answer.ResponseTypeName);
        Assert.Empty(answer.Payload);

        var missingCharacter = await handler(new GatewayRequest([], requestType, [], null), CancellationToken.None);
        Assert.Equal(400u, missingCharacter.StatusCode);
    }

    [Fact]
    public async Task Stargate_gateway_reports_restricted_systems_and_the_current_characters_unexpired_arrival_lock()
    {
        const string prefix = "eve_public.stargate.lock.api.";
        const int system = 30_100_000;
        const long gate = 50_000_123;
        const long character = 90_000_001;
        const long enteredAt = 1_800_000_000_125;
        var now = enteredAt;
        var currentSystem = system;
        var locks = new Eve.Services.Space.Gates.EmanationLocks();
        locks.Entered(character, system, gate, now);
        var handlers = StargateLockGateway.Handlers(id => locks.Active(id, currentSystem, now));

        Task<GatewayAnswer> Call(string method, long? id) =>
            handlers[prefix + method](new GatewayRequest([], prefix + method, [], id), CancellationToken.None);

        var restricted = await Call("GetRestrictedSystemsRequest", character);
        Assert.Equal(200u, restricted.StatusCode);
        Assert.Equal(prefix + "GetRestrictedSystemsResponse", restricted.ResponseTypeName);
        Assert.Equal(system, SkillPlanWire.VarintOf(SkillPlanWire.Message(restricted.Payload, 1)!.Value, 1));
        Assert.Equal(400u, (await Call("GetRestrictedSystemsRequest", null)).StatusCode);

        var active = await Call("GetRequest", character);
        Assert.Equal(200u, active.StatusCode);
        Assert.Equal(prefix + "GetResponse", active.ResponseTypeName);
        Assert.Equal(gate, SkillPlanWire.VarintOf(SkillPlanWire.Message(active.Payload, 1)!.Value, 1));
        var expiry = SkillPlanWire.Message(active.Payload, 2)!.Value;
        var expiresAt = enteredAt + Eve.Services.Space.Gates.EmanationLocks.DurationMs;
        Assert.Equal(expiresAt / 1000, SkillPlanWire.VarintOf(expiry, 1));
        Assert.Equal(125_000_000L, SkillPlanWire.VarintOf(expiry, 2));
        Assert.Equal(404u, (await Call("GetRequest", character + 1)).StatusCode);
        currentSystem++;
        Assert.Equal(404u, (await Call("GetRequest", character)).StatusCode);
        currentSystem = system;
        now = expiresAt;
        Assert.Equal(404u, (await Call("GetRequest", character)).StatusCode);
    }

    [Theory]
    [InlineData(true, "ActivatedNotice")]
    [InlineData(false, "DeactivatedNotice")]
    public void Stargate_lock_notices_send_the_gate_and_system_to_the_affected_character(bool activated, string notice)
    {
        const long character = 90_000_001;
        var gateLock = new Eve.Services.Space.Gates.EmanationLocks.Lock(30_100_000, 50_000_123, 1_800_000_000_125);
        var notices = new NoticeHub();
        var target = notices.Subscribe(account: 1);
        target.Character = character;
        var other = notices.Subscribe(account: 1);
        other.Character = character + 1;

        StargateLockGateway.Publish(notices, character, gateLock, activated);

        Assert.False(other.Frames.Reader.TryRead(out _));
        Assert.True(target.Frames.Reader.TryRead(out var frame));
        var envelope = Assert.Single(GatewayEnvelope.TakeFrames(frame!.ToList()));
        var any = SkillPlanWire.Message(envelope, 5)!.Value;
        Assert.EndsWith("/eve_public.stargate.lock.api." + notice, SkillPlanWire.StringOf(any, 1));
        var payload = SkillPlanWire.Message(any, 2)!.Value;
        Assert.Equal(gateLock.SolarSystemId, SkillPlanWire.VarintOf(SkillPlanWire.Message(payload, 1)!.Value, 1));
        Assert.Equal(gateLock.GateId, SkillPlanWire.VarintOf(SkillPlanWire.Message(payload, 2)!.Value, 1));
        var expiry = SkillPlanWire.Message(payload, 3);
        if (activated)
            Assert.Equal(gateLock.ExpiresMs / 1_000, SkillPlanWire.VarintOf(expiry!.Value, 1));
        else
            Assert.Null(expiry);
    }

    [Fact]
    public async Task Neocom_gateway_reads_distinguish_empty_collections_from_missing_entities()
    {
        const long character = 90_000_001;
        const string campaign = "eve_public.campaign.api.";
        var routes = new PublicGatewayRoutes(ClientReadGateway.Handlers(SdeBuildPin.Standard), new NoticeHub(),
            new GatewayAuthority((id, _) => Task.FromResult<long?>(id == character ? 1 : null), () => DateTimeOffset.UtcNow));
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes);

        var id = IdentifierField(1, Guid.NewGuid());
        var page = Message(1, Varint(1, 25));
        (string Method, byte[] Payload, uint Status)[] reads =
        [
            (campaign + "GetAllForNamespace", Message(1, Str(1, "eve")), 200),
            (campaign + "GetAllUnredeemedRewards", page, 200),
            (campaign + "GetAllUnredeemedParticipantRewards", Message(1, Str(1, "eve")), 200),
            (campaign + "GetLimits", [], 200),
            (campaign + "Get", id, 404),
            (campaign + "GetStatus", id, 404),
            (campaign + "GetStats", id, 404),
            (campaign + "GetParticipantStats", id, 404),
            ("eve_public.campaign.objective.api.GetStats", id, 200),
            ("eve_public.campaign.objective.api.Get", id, 404),
            ("eve_public.campaign.objective.api.GetStatus", id, 404),
            ("eve_public.campaign.objective.api.GetParticipantStatus", id, 404),
            ("eve_public.campaign.track.api.GetTickingContributionsPrediction", id, 404),
            ("eve_public.campaign.contributionmethod.definition.api.GetAll", [], 200),
            ("eve_public.campaign.trigger.eventmatch.definition.api.GetAll", [], 200),
            ("eve_public.operation.recommendation.Get", Varint(1, 3), 200),
        ];
        foreach (var (method, payload, status) in reads)
        {
            var answer = await SendOneAsync(server.Port, method + "Request", character, payload);
            Assert.Equal(method + "Response", answer.TypeName);
            Assert.Equal(status, answer.Status);
            Assert.Empty(answer.Payload);
        }
    }

    [Fact]
    public async Task Public_offer_tags_page_through_the_purchasable_catalog_and_resolve_prices()
    {
        const string api = "eve_public.store.offer.api.";
        var handlers = ClientReadGateway.Handlers(SdeBuildPin.Standard);
        Task<GatewayAnswer> Send(string method, byte[] payload)
        {
            var type = api + method + "Request";
            return handlers[type](new GatewayRequest([], type, payload, null) { AuthenticatedAccountId = 1 }, default);
        }

        async Task<GatewayAnswer> Page(string token) => await Send("GetAllByTag",
            Concat(Varint(1, 1), Str(2, "skills"), Message(3, Concat(Varint(1, 1), Str(2, token)))));
        var first = await Page("");
        Assert.Equal(api + "GetAllByTagResponse", first.ResponseTypeName);
        var firstId = Assert.Single(SkillPlanWire.Messages(first.Payload, 1));
        Assert.Equal("skill_extractor_single", SkillPlanWire.StringOf(firstId, 1));
        var token = SkillPlanWire.StringOf(Assert.Single(SkillPlanWire.Messages(first.Payload, 2)), 1);
        var last = await Page(token);
        Assert.Equal("daily_alpha_injector_single", SkillPlanWire.StringOf(Assert.Single(SkillPlanWire.Messages(last.Payload, 1)), 1));
        Assert.Empty(SkillPlanWire.Messages(last.Payload, 2));
        var detail = await Send("Get", Message(1, firstId.ToArray()));
        Assert.Equal(api + "GetResponse", detail.ResponseTypeName);
        var attributes = Assert.Single(SkillPlanWire.Messages(detail.Payload, 1));
        Assert.Equal("Skill Extractor", SkillPlanWire.StringOf(attributes, 1));
        Assert.Equal(1, SkillPlanWire.VarintOf(attributes, 7));
        foreach (var field in new[] { 12, 13 })
        {
            var price = Assert.Single(SkillPlanWire.Messages(attributes, field));
            // plex.Currency.total_in_cents is sint64. 70 PLEX = 7000 cents, zigzag 14000.
            Assert.Equal(14000, SkillPlanWire.VarintOf(Assert.Single(SkillPlanWire.Messages(price, 6)), 1));
        }
        Assert.Empty((await Send("GetAllByTag", Concat(Varint(1, 1), Str(2, "unlisted")))).Payload);
        Assert.Empty((await Send("Get", Message(1, Str(1, "unknown")))).Payload);
    }

    [Fact]
    public async Task Starter_card_can_load_the_reference_unavailable_offer_without_a_purchase()
    {
        const string api = "eve_public.store.offer.api.";
        var handlers = ClientReadGateway.Handlers(SdeBuildPin.Standard);
        var list = new GatewayRequest([], api + "GetAllByTagRequest", Concat(Varint(1, 2), Str(2, "UpsellStarterPack")), null);
        var page = await handlers[list.TypeName](list, default);
        var id = Assert.Single(SkillPlanWire.Messages(page.Payload, 1));
        Assert.Equal("local_store_disabled", SkillPlanWire.StringOf(id, 1));
        var get = new GatewayRequest([], api + "GetRequest", Message(1, id.ToArray()), null);
        var detail = await handlers[get.TypeName](get, default);
        var fields = Assert.Single(SkillPlanWire.Messages(detail.Payload, 1));
        Assert.Equal("Local Store Unavailable", SkillPlanWire.StringOf(fields, 1));
        Assert.Equal("Purchases are disabled on this local server.", SkillPlanWire.StringOf(fields, 8));
        Assert.Equal(0, SkillPlanWire.VarintOf(fields, 7));
        Assert.Empty(SkillPlanWire.Messages(page.Payload, 2));
    }

    [Theory]
    [InlineData("objective", "Commit")]
    [InlineData("objective", "Resign")]
    [InlineData("objective", "RedeemRewards")]
    [InlineData("track", "RedeemParticipantRewards")]
    public async Task Missing_campaign_targets_return_the_typed_not_found_response(string scope, string method)
    {
        var name = $"eve_public.campaign.{scope}.api.{method}";
        var request = new GatewayRequest([], name + "Request", IdentifierField(1, Guid.NewGuid()), 90_000_001);
        var answer = await ClientReadGateway.Handlers(SdeBuildPin.Standard)[request.TypeName](request, default);
        Assert.Equal(404u, answer.StatusCode);
        Assert.Equal(name + "Response", answer.ResponseTypeName);
        Assert.Empty(answer.Payload);
    }

    [Fact]
    public async Task Store_price_quote_uses_the_requested_currency_and_catalog_cents()
    {
        const string type = "eve_public.payment.purchase.api.CostRequest";
        var handler = ClientReadGateway.Handlers(SdeBuildPin.Standard)[type];
        var request = new GatewayRequest([], type, Concat(Varint(1, 1099), Str(2, "EUR")), null) { AuthenticatedAccountId = 1 };
        var answer = await handler(request, CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal("eve_public.payment.purchase.api.CostResponse", answer.ResponseTypeName);
        Assert.Equal(Message(1, Concat(Varint(1, 1099), Varint(3, 1099), Str(5, "EUR"))), answer.Payload);
        var zero = await handler(request with { Payload = [] }, CancellationToken.None);
        Assert.Equal(Message(1, Str(5, "USD")), zero.Payload);

        var catalog = NewEdenStoreCatalog.Parse("""
            {"meta":{"schema":"eve.rs.new-eden-store.v1"},"config":{"defaultCashTaxRatePoints":825},
             "stores":{},"publicOffers":{},"fastCheckout":{"offers":[]}}
            """);
        var taxed = await ClientReadGateway.PurchaseCost(catalog)(request, CancellationToken.None);
        // 1099 * 825 / 10000 = 90.6675 cents, truncated to 90.
        Assert.Equal(Message(1, Concat(Varint(1, 1099), Varint(2, 90), Varint(3, 1189), Varint(4, 825), Str(5, "EUR"))),
            taxed.Payload);
    }

    [Theory]
    [InlineData("AIR tutorial", "Operations")]
    [InlineData("How do I dock at a station after warp?", "Dock")]
    [InlineData("ＷＡＲＰ!", "Warp To")]
    [InlineData("CPU", "Fitting")]
    [InlineData("mining", "asteroid belt")]
    [InlineData("combat", "target")]
    [InlineData("exploration", "Probe Scanner")]
    [InlineData("skills", "training queue")]
    [InlineData("undocking", "Ask about")]
    public async Task Guidance_answers_the_query_with_a_formatted_local_fallback(string question, string expected)
    {
        const string type = "eve_public.ai.assistant.chat.api.QueryRequest";
        var handler = ClientReadGateway.Handlers(SdeBuildPin.Standard)[type];
        var request = new GatewayRequest([], type, Str(1, question), 42) { AuthenticatedAccountId = 1 };
        var answer = await handler(request, CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal("eve_public.ai.assistant.chat.api.QueryResponse", answer.ResponseTypeName);
        // auraguidance/client/messenger.py:24-27 consumes formatted_response and fallback.
        Assert.Equal(1, SkillPlanWire.VarintOf(answer.Payload, 2));
        var formatted = SkillPlanWire.Message(answer.Payload, 3)!.Value;
        var text = SkillPlanWire.StringOf(formatted, 1);
        Assert.Contains(expected, text);
        Assert.Equal(text, SkillPlanWire.StringOf(answer.Payload, 1));
    }

    [Fact]
    public async Task Guidance_requires_a_character_and_rejects_invalid_message_bytes()
    {
        const string type = "eve_public.ai.assistant.chat.api.QueryRequest";
        var handler = ClientReadGateway.Handlers(SdeBuildPin.Standard)[type];
        var request = new GatewayRequest([], type, [], 42) { AuthenticatedAccountId = 1 };
        Assert.Equal(401u, (await handler(request with { CharacterId = null }, CancellationToken.None)).StatusCode);
        Assert.Equal(401u, (await handler(request with { AuthenticatedAccountId = null }, CancellationToken.None)).StatusCode);
        Assert.Equal(400u, (await handler(request with { Payload = [10, 1, 255] }, CancellationToken.None)).StatusCode);
        Assert.Equal(400u, (await handler(request with { Payload = [8, 1] }, CancellationToken.None)).StatusCode);
        Assert.Equal(400u, (await handler(request with { Payload = [10, 2] }, CancellationToken.None)).StatusCode);
    }

    [Fact]
    public void Corporation_palette_preserves_black_and_the_optional_color_choices()
    {
        // corp_colors.py:51-62 and palette_pb2.py:13. A present empty RGB is black.
        byte[] attributes = [10, 0, 24, 1, 34, 5, 8, 255, 1, 24, 9];
        var colors = CorporationPaletteGateway.Decode(Message(1, attributes));
        Assert.Equal(new Eve.Corporations.CorporationColor(0, 0, 0), colors.Main);
        Assert.Null(colors.Secondary);
        Assert.Equal(new Eve.Corporations.CorporationColor(255, 0, 9), colors.Tertiary);
        var palette = new Eve.Corporations.CorporationPalette(colors, 42, 1234);
        Assert.Equal(Message(1, attributes), CorporationPaletteGateway.Encode(palette, own: false));
        Assert.Equal(Concat(Message(1, attributes), Message(2, Varint(1, 42)),
            Message(3, Concat(Varint(1, 1), Varint(2, 234_000_000)))), CorporationPaletteGateway.Encode(palette, own: true));
    }

    [PgFact]
    public async Task Corporation_palette_follows_membership_and_survives_restart()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var manager = await rig.CreateCharacterAsync();
        var member = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(manager);
        await rig.AddCorporationMemberAsync(member);
        var corporation = (await rig.Characters.GetAsync(manager))!.CorporationId;
        var target = Message(1, Message(1, Varint(1, corporation)));
        var first = Message(1, Concat(Message(1, Varint(1, 31)), Message(2, Varint(2, 72)), Varint(5, 1)));
        var second = Message(1, Concat(Message(1, Varint(3, 255)), Varint(3, 1), Varint(5, 1)));
        Assert.Equal(404u, (await Send("GetOwn", member, [])).StatusCode);
        Assert.Equal(404u, (await Send("Get", member, target)).StatusCode);
        Assert.Equal(403u, (await Send("Set", member, first)).StatusCode);
        await Grant(Eve.Corporations.CorporationRoles.BrandManager);
        Assert.Equal(200u, (await Send("Set", manager, first)).StatusCode);
        Assert.Equal(first, (await Send("Get", member, target)).Payload);
        await Grant(Eve.Corporations.CorporationRoles.Director);
        Assert.Equal(200u, (await Send("Set", manager, second)).StatusCode);
        await Grant(0);
        Assert.Equal(403u, (await Send("Set", manager, first)).StatusCode);
        await rig.RestartAsync();
        var own = await Send("GetOwn", member, []);
        Assert.Equal(200u, own.StatusCode);
        Assert.Equal(second, Message(1, SkillPlanWire.Message(own.Payload, 1)!.Value.ToArray()));
        Assert.Equal(manager, SkillPlanWire.VarintOf(SkillPlanWire.Message(own.Payload, 2)!.Value, 1));
        Assert.True(SkillPlanWire.VarintOf(SkillPlanWire.Message(own.Payload, 3)!.Value, 1) > 0);
        await rig.Characters.SetCorporationAsync(member, await rig.FirstNpcCorporationIdAsync());
        Assert.Equal(404u, (await Send("GetOwn", member, [])).StatusCode);
        Assert.Equal(second, (await Send("Get", member, target)).Payload);

        async Task Grant(long roles)
        {
            await using var command = rig.Source.CreateCommand(
                $"UPDATE {rig.CorporationsSchema}.members SET roles = $2 WHERE character_id = $1");
            command.Parameters.AddWithValue(manager);
            command.Parameters.AddWithValue(roles);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        async Task<GatewayAnswer> Send(string method, long actor, byte[] payload)
        {
            const string prefix = "eve_public.cosmetic.corporation.palette.api.";
            var type = prefix + method + "Request";
            var answer = await rig.Gateway.Handlers[type](new GatewayRequest([], type, payload, actor), CancellationToken.None);
            Assert.Equal(prefix + method + "Response", answer.ResponseTypeName);
            return answer;
        }
    }

    [Theory]
    [InlineData("suppression", 2, 3, 4)]
    [InlineData("corruption", 4, 2, 3)]
    public async Task Pirate_system_info_returns_zero_stage_and_valid_fractions(string kind, int stage, int eve, int vanguard)
    {
        var requestType = $"eve_public.pirate.{kind}.api.GetSystemInfoRequest";
        var handler = ClientReadGateway.Handlers(3724492)[requestType];
        var payload = Message(1, Varint(1, 30_000_001));
        var answer = await handler(new GatewayRequest([], requestType, payload, 90000001), CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal($"eve_public.pirate.{kind}.api.GetSystemInfoResponse", answer.ResponseTypeName);
        var fields = ProtoReader.Fields(answer.Payload);
        Assert.Equal(0L, SkillPlanWire.VarintOf(answer.Payload, stage));
        Assert.Equal(3, fields.Count);
        foreach (var number in new[] { 1, eve, vanguard })
        {
            var fraction = Assert.Single(fields, field => field.Number == number);
            Assert.Equal(2, fraction.WireType);
            Assert.Equal(0L, SkillPlanWire.VarintOf(fraction.Bytes, 1));
            Assert.Equal(1L, SkillPlanWire.VarintOf(fraction.Bytes, 2));
        }
        Assert.Equal(400u, (await handler(new GatewayRequest([], requestType, [], null), CancellationToken.None)).StatusCode);
    }

    [PgFact]
    public async Task Pirate_system_info_reads_progress_for_the_requested_system_and_side()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var schema = "system_info_" + Guid.NewGuid().ToString("N");
        var contentSchema = schema + "_content";
        await Eve.Insurgency.InsurgencyStore.MigrateAsync(rig.Source, schema);
        await Eve.Content.ContentRuntime.MigrateAsync(rig.Source, contentSchema);
        try
        {
            const long system = 30_000_001;
            const long other = 30_000_002;
            var store = new Eve.Insurgency.InsurgencyStore(rig.Source, schema);
            await using var connection = await rig.Source.OpenConnectionAsync();
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                var active = Eve.Insurgency.CampaignMachine.Start(500010, 1, system, [system, other], 0, 1000, 2, 2)
                    with { State = Eve.Insurgency.CampaignStates.Active };
                var campaign = await store.InsertAsync(connection, transaction, active);
                Assert.True(await store.TryScorePointAsync(connection, transaction, campaign.CampaignId, system, Eve.Insurgency.Side.Pirate, 2000));
                Assert.True(await store.TryScorePointAsync(connection, transaction, campaign.CampaignId, other, Eve.Insurgency.Side.Antipirate, 2000));
                var content = Eve.Data.Sql.QuoteSchema(contentSchema);
                await using var site = new Npgsql.NpgsqlCommand($"""
                    INSERT INTO {content}.instances (kind, definition, owner, order_mode, created_ms)
                    VALUES ('dungeon', 'insurgency', $1, 'sequential', 1000) RETURNING id
                    """, connection, transaction);
                site.Parameters.AddWithValue(system);
                var instance = (long)(await site.ExecuteScalarAsync())!;
                await using var wave = new Npgsql.NpgsqlCommand($"""
                    INSERT INTO {content}.objectives (instance_id, idx, id, type, scope_id, target, progress, state)
                    VALUES ($1, 0, 'wave1', 'dungeon.wave', $1, 5, 2, 'active')
                    """, connection, transaction);
                wave.Parameters.AddWithValue(instance);
                await wave.ExecuteNonQueryAsync();
                await store.RecordSiteAsync(connection, transaction, campaign.CampaignId, system, 14211, instance, Eve.Insurgency.Side.Antipirate);
                await transaction.CommitAsync();
            }

            var routes = ClientReadGateway.Handlers(3724492, insurgency: new Eve.Insurgency.InsurgencyStore(rig.Source, schema), contentSchema: contentSchema);
            await Check("corruption", system, 4, 2, 3, 1, 1, 5);
            await Check("corruption", other, 4, 2, 3, 0, 1, 0);
            await Check("suppression", system, 2, 3, 4, 2, 5, 2);
            await Check("suppression", other, 2, 3, 4, 1, 1, 5);

            async Task Check(string side, long id, int stage, int eve, int vanguard, long progress, long denominator, long expectedStage)
            {
                var type = $"eve_public.pirate.{side}.api.GetSystemInfoRequest";
                var answer = await routes[type](new GatewayRequest([], type, Message(1, Varint(1, id)), 90000001), default);
                Assert.Equal(200u, answer.StatusCode);
                Assert.Equal(expectedStage, SkillPlanWire.VarintOf(answer.Payload, stage));
                foreach (var field in new[] { 1, eve, vanguard })
                {
                    var fraction = SkillPlanWire.Message(answer.Payload, field)!.Value;
                    Assert.Equal(field == vanguard ? 0L : progress, SkillPlanWire.VarintOf(fraction, 1));
                    Assert.Equal(field == vanguard ? 1L : denominator, SkillPlanWire.VarintOf(fraction, 2));
                }
            }
        }
        finally
        {
            await using var drop = rig.Source.CreateCommand(
                $"DROP SCHEMA IF EXISTS {Eve.Data.Sql.QuoteSchema(schema)}, {Eve.Data.Sql.QuoteSchema(contentSchema)} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData("suppression")]
    [InlineData("corruption")]
    public async Task Pirate_stage_thresholds_return_five_fractions(string kind)
    {
        var requestType = $"eve_public.pirate.{kind}.api.GetStageThresholdsRequest";
        var handler = ClientReadGateway.Handlers(3724492)[requestType];
        var answer = await handler(new GatewayRequest([], requestType, [], 90000001), CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal($"eve_public.pirate.{kind}.api.GetStageThresholdsResponse", answer.ResponseTypeName);
        var thresholds = ProtoReader.Fields(answer.Payload);
        Assert.Equal(5, thresholds.Count);
        for (var i = 0; i < thresholds.Count; i++)
        {
            Assert.Equal(1, thresholds[i].Number);
            Assert.Equal(2, thresholds[i].WireType);
            var fraction = ProtoReader.Fields(thresholds[i].Bytes);
            Assert.Equal(2, fraction.Count);
            Assert.Equal(1, fraction[0].Number);
            Assert.Equal((ulong)i + 1, fraction[0].Scalar);
            Assert.Equal(2, fraction[1].Number);
            Assert.Equal(5ul, fraction[1].Scalar);
        }
        var missingCharacter = await handler(new GatewayRequest([], requestType, [], null), CancellationToken.None);
        Assert.Equal(400u, missingCharacter.StatusCode);
    }

    [Fact]
    public async Task Plex_purchase_reads_the_public_offer_and_keeps_the_full_request_identity()
    {
        var purchases = new List<PlexVaultOrder>();
        var handler = PlexVaultGateway.Purchase((order, _) =>
        {
            purchases.Add(order);
            if (order.Quantity == 3)
                throw new InsufficientFundsException(42);
            return ValueTask.FromResult(true);
        });

        GatewayRequest Request(string id, uint quantity, long? recipient = null)
        {
            var offer = new ProtoWriter();
            offer.String(1, id);
            var payload = new ProtoWriter();
            payload.Message(1, offer.ToArray());
            payload.Uint(2, quantity);
            if (recipient is { } target)
            {
                var gift = new ProtoWriter();
                gift.Message(3, ProtoWriter.Identifier(target));
                payload.Message(3, gift.ToArray());
            }
            else
                payload.Bool(4, true);
            return new GatewayRequest(Guid.NewGuid().ToByteArray(), "eve_public.plex.vault.api.PurchaseRequest",
                payload.ToArray(), null) { AuthenticatedAccountId = 42 };
        }

        var request = Request("skill_extractor_single", 2);
        var answer = await handler(request, CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal("eve_public.plex.vault.api.PurchaseResponse", answer.ResponseTypeName);
        Assert.Empty(answer.Payload);
        var order = Assert.Single(purchases);
        Assert.Equal(42, order.AccountId);
        Assert.Null(order.CharacterId);
        Assert.Null(order.RecipientId);
        Assert.Equal(2, order.Quantity);
        Assert.Equal("skill_extractor_single", order.Offer["storeOfferID"]!.GetValue<string>());
        Assert.Equal(70, order.Offer["offerPricings"]![0]!["price"]!.GetValue<int>());
        Assert.Equal(Convert.ToHexString(request.CorrelationUuid), order.CorrelationId);

        var giftRequest = Request("omega_30_days", 1, 987) with { CharacterId = 123 };
        Assert.Equal(200u, (await handler(giftRequest, CancellationToken.None)).StatusCode);
        Assert.Equal(123L, purchases[1].CharacterId);
        Assert.Equal(987L, purchases[1].RecipientId);
        Assert.Equal(402u, (await handler(Request("omega_30_days", 3), CancellationToken.None)).StatusCode);
        Assert.Equal(404u, (await handler(Request("cash_plex_100_usd", 1), CancellationToken.None)).StatusCode);
        Assert.Equal(404u, (await handler(Request("unknown", 1), CancellationToken.None)).StatusCode);
        Assert.Equal(3, purchases.Count);
    }

    [Fact]
    public async Task Quick_pay_lists_only_catalog_tokens_and_resolves_the_selected_payment_method()
    {
        const string api = "eve_public.payment.token.api.";
        var request = new GatewayRequest([], api + "GetQuickPayRequest", [], null) { AuthenticatedAccountId = 12 };
        var defaults = ClientReadGateway.Handlers(3724492);
        var empty = await defaults[request.TypeName](request, default);
        Assert.Equal(200u, empty.StatusCode);
        Assert.Equal(api + "GetQuickPayResponse", empty.ResponseTypeName);
        Assert.Empty(empty.Payload);

        var catalog = NewEdenStoreCatalog.Parse("""
            {"meta":{"schema":"eve.rs.new-eden-store.v1"},"config":{},"stores":{},"publicOffers":{},
             "fastCheckout":{"offers":[],"tokensByID":{
               "7":{"tokenID":7,"creditCard":{"alias":"test","expiry":"12/30"}},
               "8":{"tokenID":8,"payPal":{"agreementID":"example"}}}}}
            """);
        var handlers = ClientReadGateway.Handlers(3724492, storeCatalog: catalog);
        var list = await handlers[request.TypeName](request, default);
        Assert.Equal(new long[] { 7, 8 }, SkillPlanWire.Messages(list.Payload, 1).Select(id => SkillPlanWire.VarintOf(id, 1)));

        Task<GatewayAnswer> Get(long id)
        {
            var payload = new ProtoWriter();
            payload.Message(1, ProtoWriter.Identifier(id));
            return handlers[api + "GetRequest"](request with { TypeUrl = api + "GetRequest", Payload = payload.ToArray() }, default);
        }

        var card = await Get(7);
        Assert.Equal(api + "GetResponse", card.ResponseTypeName);
        var attributes = Assert.Single(ProtoReader.Fields(card.Payload)).Bytes;
        var creditCard = Assert.Single(SkillPlanWire.Messages(attributes, 4));
        Assert.Equal("test", SkillPlanWire.StringOf(creditCard, 1));
        Assert.Equal("12/30", SkillPlanWire.StringOf(creditCard, 2));
        var paypal = Assert.Single(ProtoReader.Fields((await Get(8)).Payload)).Bytes;
        Assert.Equal("example", SkillPlanWire.StringOf(Assert.Single(SkillPlanWire.Messages(paypal, 5)), 1));
        Assert.Equal(404u, (await Get(9)).StatusCode);
    }

    [Fact]
    public async Task Plex_balance_uses_authenticated_account_and_encodes_cents()
    {
        var seen = 0L;
        var handler = ClientReadGateway.PlexBalance((account, _) => { seen = account; return Task.FromResult(37L); });
        var request = new GatewayRequest([], "eve_public.plex.vault.api.BalanceRequest", [], null)
            { AuthenticatedAccountId = 42 };
        var answer = await handler(request, CancellationToken.None);
        Assert.Equal(42, seen);
        Assert.Equal(200u, answer.StatusCode);
        var currency = Assert.Single(ProtoReader.Fields(answer.Payload));
        var cents = Assert.Single(ProtoReader.Fields(currency.Bytes));
        Assert.Equal(7400ul, cents.Scalar); // sint64 zigzag encoding of 3700 cents
        Assert.Equal(401u, (await handler(request with { AuthenticatedAccountId = null }, CancellationToken.None)).StatusCode);
    }

    [Fact]
    public void Ship_skin_state_encodes_persisted_third_party_design()
    {
        var layout = new ProtoWriter();
        layout.Uint(1, 123);
        var payload = ShipSkinrSequencingGateway.EncodeShipSkinState(8001, 9001, 0, "abc", layout.ToArray());
        var state = ProtoReader.Fields(Assert.Single(ProtoReader.Fields(payload)).Bytes);
        Assert.Equal(9001ul, Assert.Single(ProtoReader.Fields(state[0].Bytes)).Scalar);
        Assert.Equal(8001ul, Assert.Single(ProtoReader.Fields(state[1].Bytes)).Scalar);
        var skin = Assert.Single(ProtoReader.Fields(state[2].Bytes));
        Assert.Equal(2, skin.Number);
        var thirdParty = ProtoReader.Fields(skin.Bytes);
        var id = Assert.Single(ProtoReader.Fields(thirdParty[0].Bytes));
        Assert.Equal("abc", System.Text.Encoding.UTF8.GetString(id.Bytes.Span));
        Assert.Equal(123ul, Assert.Single(ProtoReader.Fields(thirdParty[1].Bytes)).Scalar);
    }

    [Fact]
    public async Task User_license_returns_the_stored_omega_expiry_as_client_unix_seconds()
    {
        var directory = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        var (accountId, createdAt) = await CreateUserLicenseAccountAsync(directory, "license-primary");
        var now = DateTimeOffset.FromUnixTimeSeconds(4_000_000_000);
        var handler = UserLicenseHandler(directory, now.ToUnixTimeMilliseconds());
        var request = UserLicenseRequest(OmegaLicenseType);

        var answer = await handler(UserLicenseGatewayRequest(request, accountId), CancellationToken.None);

        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal(UserLicenseResponseType, answer.ResponseTypeName);
        Assert.Equal(4_102_444_800UL, UserLicenseTimestampSeconds(answer.Payload, attributeField: 2));
        Assert.Equal((ulong)createdAt.ToUnixTimeSeconds(), UserLicenseTimestampSeconds(answer.Payload, attributeField: 3));
        var repeated = await handler(UserLicenseGatewayRequest(request, accountId), CancellationToken.None);
        Assert.Equal(answer.Payload, repeated.Payload);
    }

    [Fact]
    public async Task User_license_is_not_found_after_the_stored_expiry()
    {
        var directory = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        var (accountId, _) = await CreateUserLicenseAccountAsync(directory, "license-lapsed");
        var now = DateTimeOffset.FromUnixTimeSeconds(4_000_000_000);
        directory.SetSubscriptionEndsAt(accountId, now.AddSeconds(-1), now.AddSeconds(-2));
        var handler = UserLicenseHandler(directory, now.ToUnixTimeMilliseconds());

        var answer = await handler(UserLicenseGatewayRequest(UserLicenseRequest(OmegaLicenseType), accountId), CancellationToken.None);

        Assert.Equal(404u, answer.StatusCode);
        Assert.Equal(UserLicenseResponseType, answer.ResponseTypeName);
        Assert.Empty(answer.Payload);
    }

    [Fact]
    public async Task User_license_is_not_found_for_another_license_type()
    {
        var directory = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        var (accountId, _) = await CreateUserLicenseAccountAsync(directory, "license-other-type");
        var handler = UserLicenseHandler(directory, 4_000_000_000_000L);

        var answer = await handler(UserLicenseGatewayRequest(UserLicenseRequest("eve_clonestate_mct"), accountId), CancellationToken.None);

        Assert.Equal(404u, answer.StatusCode);
        Assert.Equal(UserLicenseResponseType, answer.ResponseTypeName);
        Assert.Empty(answer.Payload);
    }

    [Fact]
    public async Task User_license_rejects_an_empty_identifier()
    {
        var directory = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        var (accountId, _) = await CreateUserLicenseAccountAsync(directory, "license-empty-id");
        var handler = UserLicenseHandler(directory, 4_000_000_000_000L);
        var request = new ProtoWriter();
        request.Message(1, []);

        var answer = await handler(UserLicenseGatewayRequest(request.ToArray(), accountId), CancellationToken.None);

        Assert.Equal(400u, answer.StatusCode);
        Assert.Equal(UserLicenseResponseType, answer.ResponseTypeName);
    }

    [Fact]
    public async Task User_license_rejects_malformed_protobuf()
    {
        var directory = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        var (accountId, _) = await CreateUserLicenseAccountAsync(directory, "license-malformed");
        var handler = UserLicenseHandler(directory, 4_000_000_000_000L);

        var answer = await handler(UserLicenseGatewayRequest([0x0a, 0x02, 0x0a], accountId), CancellationToken.None);

        Assert.Equal(400u, answer.StatusCode);
        Assert.Equal(UserLicenseResponseType, answer.ResponseTypeName);
    }

    [Fact]
    public async Task User_license_is_not_found_for_an_unknown_authenticated_account()
    {
        var directory = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        var handler = UserLicenseHandler(directory, 4_000_000_000_000L);

        var answer = await handler(UserLicenseGatewayRequest(UserLicenseRequest(OmegaLicenseType), 999_999), CancellationToken.None);

        Assert.Equal(404u, answer.StatusCode);
        Assert.Equal(UserLicenseResponseType, answer.ResponseTypeName);
        Assert.Empty(answer.Payload);
    }

    [Fact]
    public async Task User_license_requires_an_authenticated_account()
    {
        var directory = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        var handler = UserLicenseHandler(directory, 4_000_000_000_000L);

        var answer = await handler(UserLicenseGatewayRequest(UserLicenseRequest(OmegaLicenseType), null), CancellationToken.None);

        Assert.Equal(401u, answer.StatusCode);
        Assert.Equal(UserLicenseResponseType, answer.ResponseTypeName);
        Assert.Empty(answer.Payload);
    }

    [Fact]
    public async Task User_license_uses_the_authenticated_account_instead_of_request_data()
    {
        var directory = new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true });
        var (firstAccountId, _) = await CreateUserLicenseAccountAsync(directory, "license-first-account");
        var (secondAccountId, _) = await CreateUserLicenseAccountAsync(directory, "license-second-account");
        var now = DateTimeOffset.FromUnixTimeSeconds(4_000_000_000);
        var secondExpiry = DateTimeOffset.FromUnixTimeSeconds(4_102_531_200);
        directory.SetSubscriptionEndsAt(secondAccountId, secondExpiry, now);
        var handler = UserLicenseHandler(directory, now.ToUnixTimeMilliseconds());
        var request = UserLicenseRequest(OmegaLicenseType, secondAccountId);

        var first = await handler(UserLicenseGatewayRequest(request, firstAccountId), CancellationToken.None);
        var second = await handler(UserLicenseGatewayRequest(request, secondAccountId), CancellationToken.None);

        Assert.Equal(4_102_444_800UL, UserLicenseTimestampSeconds(first.Payload, attributeField: 2));
        Assert.Equal((ulong)secondExpiry.ToUnixTimeSeconds(), UserLicenseTimestampSeconds(second.Payload, attributeField: 2));
        Assert.False(first.Payload.SequenceEqual(second.Payload));
    }

    [Theory]
    [InlineData(4_100_000_000L, 4_200_000_000L, "ExpiryDateExtendedNotice")]
    [InlineData(4_100_000_000L, 4_050_000_000L, "ExpiryDateReducedNotice")]
    [InlineData(4_100_000_000L, 3_900_000_000L, "ExpiryDateReducedNotice;ExpiredNotice")]
    [InlineData(3_900_000_000L, 4_100_000_000L, "ActivatedNotice")]
    [InlineData(null, 4_100_000_000L, "CreatedNotice")]
    public void User_license_transition_uses_the_matching_lifecycle_notice(
        long? previousEndSeconds, long newEndSeconds, string expectedNotice)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(4_000_000_000);
        var previousEnd = previousEndSeconds is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null;

        var notices = UserLicenseGateway.ForSubscriptionTransition(
            previousEnd, DateTimeOffset.FromUnixTimeSeconds(newEndSeconds), now, now);

        var noticeNames = notices.Select(notice => notice.TypeName[(notice.TypeName.LastIndexOf('.') + 1)..]);
        Assert.Equal(expectedNotice.Split(';'), noticeNames);
    }

    private static GatewayHandler UserLicenseHandler(IAccountSubscriptions subscriptions, long nowUnixMs) =>
        ClientReadGateway.Handlers(3724492, new OmegaLicenses(new AccountOmegaStore(subscriptions), () => nowUnixMs))[UserLicenseRequestType];

    private static GatewayRequest UserLicenseGatewayRequest(byte[] payload, long? accountId) =>
        new([], UserLicenseRequestType, payload, null) { AuthenticatedAccountId = accountId };

    private static byte[] UserLicenseRequest(string licenseType, long? accountHint = null)
    {
        var identifier = new ProtoWriter();
        identifier.String(1, licenseType);
        var request = new ProtoWriter();
        request.Message(1, identifier.ToArray());
        if (accountHint is { } hint)
            request.Uint(2, checked((ulong)hint));
        return request.ToArray();
    }

    private static async Task<(uint AccountId, DateTimeOffset CreatedAt)> CreateUserLicenseAccountAsync(
        InMemoryAccountDirectory directory, string userName)
    {
        var login = Assert.IsType<LoggedIn>(await directory.LoginAsync(
            new LoginAttempt(userName, new byte[] { 1 }, "EN", "127.0.0.1"), CancellationToken.None));
        var info = await directory.FindAsync(login.AccountId, CancellationToken.None);
        Assert.NotNull(info);
        return (login.AccountId, info!.CreatedAt);
    }

    private static ulong UserLicenseTimestampSeconds(byte[] response, int attributeField)
    {
        var attributes = ProtoReader.Fields(Assert.Single(ProtoReader.Fields(response), field => field.Number == 1).Bytes);
        var timestamp = ProtoReader.Fields(Assert.Single(attributes, field => field.Number == attributeField).Bytes);
        return Assert.Single(timestamp, field => field.Number == 1).Scalar;
    }

    [Theory]
    [InlineData("eve_public.achievement.api.Get")]
    [InlineData("eve_public.achievement.category.api.Get")]
    [InlineData("eve_public.achievement.reward.api.GetUnclaimed")]
    [InlineData("eve_public.achievement.reward.api.Claim")]
    [InlineData("eve_public.achievement.showcase.api.GetCharacterScore")]
    public async Task Without_achievement_definitions_a_character_has_no_progress(string type)
    {
        var handler = new AchievementGateway(null, null!, null!, null!, new HashSet<Guid>(), null,
            new Dictionary<Guid, int>(), () => 0).Handlers()[type + "Request"];
        var answer = await handler(new GatewayRequest([], type + "Request", [], 90_000_001), CancellationToken.None);
        Assert.Equal(type.EndsWith("GetUnclaimed") ? 200u : 404u, answer.StatusCode);
        Assert.Equal(type + "Response", answer.ResponseTypeName);
        Assert.Empty(answer.Payload);
    }

    private sealed class AbortedBody : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException("The request stream was aborted.");
    }

    [Fact]
    public async Task A_client_dropping_its_notice_stream_is_not_a_failure()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Body = new AbortedBody();
        var notices = new NoticeHub();
        var authority = new GatewayAuthority((_, _) => Task.FromResult<long?>(null), () => DateTimeOffset.UtcNow);

        await PublicGatewayServer.IdentifyAsync(context, notices.Subscribe(7), authority, new GatewayTokenIdentity(7, null));
    }

    [Fact]
    public async Task A_client_abort_is_not_reported_by_gateway_guard()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var guard = typeof(PublicGatewayServer).GetMethod("Guard", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var task = (Task)guard.Invoke(null, [context, (Func<Task>)(() => Task.FromException(new IOException("The request stream was aborted.")))])!;

        await task;
    }

    [Fact]
    public async Task A_real_gateway_io_failure_is_still_reported_by_guard()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var guard = typeof(PublicGatewayServer).GetMethod("Guard", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var task = (Task)guard.Invoke(null, [context, (Func<Task>)(() => Task.FromException(new IOException("connection reset")))])!;

        var error = await Assert.ThrowsAsync<IOException>(() => task);
        Assert.Equal("connection reset", error.Message);
    }

    [Fact]
    public void A_token_the_client_made_itself_is_taken_only_when_asked_and_only_from_this_machine()
    {
        static string Part(string json) =>
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        static string Token(string tier) => Part("""{"alg":"HS256","typ":"JWT"}""") + "."
            + Part($$"""{"tier":"{{tier}}","region":"local","sub":"USER:EVE:7","tenant":"x"}""") + ".c2ln";
        static Task<long?> NoCharacter(long character, CancellationToken token) => Task.FromResult<long?>(null);
        var asked = new GatewayAuthority(NoCharacter, () => DateTimeOffset.UtcNow, acceptClientDevTokens: true);

        Assert.Equal(new GatewayTokenIdentity(7, null), asked.IdentityOf("Bearer " + Token("dev"), IPAddress.Loopback));
        Assert.Equal(new GatewayTokenIdentity(7, null), asked.IdentityOf(Token("dev"), IPAddress.IPv6Loopback));
        Assert.Null(asked.IdentityOf(Token("dev"), IPAddress.Parse("192.0.2.1")));
        Assert.Null(asked.IdentityOf(Token("dev")));
        Assert.Null(asked.IdentityOf(Token("prod"), IPAddress.Loopback));
        Assert.Null(asked.IdentityOf("a.b.c", IPAddress.Loopback));
        Assert.Null(new GatewayAuthority(NoCharacter, () => DateTimeOffset.UtcNow).IdentityOf(Token("dev"), IPAddress.Loopback));
    }

    [Fact]
    public async Task User_tokens_verify_signature_expiry_and_character_scope()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var token = GatewayTokens.Issue(71, 90000001, now);
        var authority = new GatewayAuthority(
            (character, _) => Task.FromResult<long?>(character is 90000001 or 90000002 ? 71 : null),
            () => now);

        Assert.Equal(71, authority.AccountOf(token));
        var signatureStart = token.LastIndexOf('.') + 1;
        var changedSignature = token[..signatureStart] + (token[signatureStart] == 'A' ? "B" : "A") + token[(signatureStart + 1)..];
        Assert.Null(authority.AccountOf(changedSignature));
        Assert.Null(new GatewayAuthority((_, _) => Task.FromResult<long?>(null), () => now.AddMinutes(11)).AccountOf(token));

        var identity = authority.IdentityOf(token);
        Assert.Null(await authority.RefusalAsync(identity, 90000001, CancellationToken.None));
        Assert.Equal(403u, (await authority.RefusalAsync(identity, 90000002, CancellationToken.None))?.StatusCode);
    }


    /// <summary>The certificate through the Host's own loading of EVE_PUBLIC_GATEWAY_CERT_PATH, which TLS on Windows depends on.</summary>
    private static System.Security.Cryptography.X509Certificates.X509Certificate2 LoadedAsTheHostLoadsIt(
        System.Security.Cryptography.X509Certificates.X509Certificate2 created)
    {
        var path = Path.GetTempFileName();
        var previous = Environment.GetEnvironmentVariable("EVE_PUBLIC_GATEWAY_CERT_PATH");
        try
        {
            File.WriteAllBytes(path, created.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12));
            Environment.SetEnvironmentVariable("EVE_PUBLIC_GATEWAY_CERT_PATH", path);
            return Eve.Host.HostConfiguration.PublicGatewayCertificate()!;
        }
        finally
        {
            Environment.SetEnvironmentVariable("EVE_PUBLIC_GATEWAY_CERT_PATH", previous);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Gateway_serves_http2_over_tls_with_a_local_certificate()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=localhost",
            key,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var certificate = LoadedAsTheHostLoadsIt(created);
        var routes = new PublicGatewayRoutes(
            new Dictionary<string, GatewayHandler>(),
            new NoticeHub(),
            new GatewayAuthority((_, _) => Task.FromResult<long?>(1), () => DateTimeOffset.UtcNow));
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes, certificate: certificate);

        using var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var http = new HttpClient(handler)
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(10),
        };
        using var requestMessage = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://127.0.0.1:{server.Port}/eve_public.gateway.Requests/Ping")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(GatewayEnvelope.Frame(ReadOnlySpan<byte>.Empty)),
        };
        requestMessage.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+proto");

        using var response = await http.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpVersion.Version20, response.Version);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(GatewayEnvelope.Frame(ReadOnlySpan<byte>.Empty), await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("0", Assert.Single(response.TrailingHeaders.GetValues("grpc-status")));
    }

    [Fact]
    public async Task Durable_notice_is_acknowledged_only_after_the_http2_stream_flushes_it()
    {
        const long accountId = 90_000_001;
        const long characterId = 90_000_002;
        var now = DateTimeOffset.UtcNow;
        var notices = new NoticeHub();
        var routes = new PublicGatewayRoutes(
            new Dictionary<string, GatewayHandler>(),
            notices,
            new GatewayAuthority((character, _) => Task.FromResult<long?>(character == characterId ? accountId : null), () => now));
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes);
        using var http = new HttpClient(new SocketsHttpHandler())
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var content = new ByteArrayContent(GatewayEnvelope.Frame(RequestFrame("eve_public.test.IdentifyRequest", characterId, [])));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+proto");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{server.Port}/eve_public.gateway.Notices/Consume")
        {
            Content = content,
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.TryAddWithoutValidation("authorization", GatewayTokens.Issue(accountId, null, now));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!notices.PublishDurable("durable-test", 0, "eve_public.test.DurableNotice", [], characterId))
            await Task.Delay(1, timeout.Token);

        var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var message = await ReadFrameAsync(stream, timeout.Token);
        var any = SkillPlanWire.Message(message, 5) ?? throw new InvalidOperationException("no payload in durable notice");
        var typeUrl = SkillPlanWire.StringOf(any, 1);
        Assert.Equal("eve_public.test.DurableNotice", typeUrl[(typeUrl.LastIndexOf('/') + 1)..]);
        Assert.True(notices.IsDelivered("durable-test", 0));
    }

    [Fact]
    public async Task Durable_notice_waits_for_every_matching_open_stream_to_flush()
    {
        const long characterId = 90_000_003;
        var notices = new NoticeHub();
        var first = notices.Subscribe(account: 90_000_001);
        first.Character = characterId;
        var second = notices.Subscribe(account: 90_000_001);
        second.Character = characterId;

        Assert.True(notices.PublishDurable("two-streams", 0, "eve_public.test.DurableNotice", [], characterId));
        var firstFrame = await first.Frames.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        var secondFrame = await second.Frames.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        notices.Acknowledge(first, firstFrame);

        Assert.False(notices.IsDelivered("two-streams", 0));
        notices.Acknowledge(second, secondFrame);
        Assert.True(notices.IsDelivered("two-streams", 0));

        notices.Unsubscribe(first);
        notices.Unsubscribe(second);
        notices.Forget("two-streams");
    }

    [Fact]
    public void Arbitrary_gateway_frame_buffers_never_escape_the_format_error_contract()
    {
        var random = new Random(0x51a7);
        for (var round = 0; round < 20_000; round++)
        {
            var buffer = new List<byte>(random.Next(0, 513));
            for (var index = 0; index < buffer.Capacity; index++)
                buffer.Add((byte)random.Next(0, 256));

            try
            {
                var frames = GatewayEnvelope.TakeFrames(buffer);
                Assert.All(frames, frame => Assert.InRange(frame.Length, 0, GatewayEnvelope.MaxFrameLength));
                Assert.True(buffer.Count < 5 || (buffer[0] == 0 &&
                    BinaryPrimitives.ReadUInt32BigEndian(buffer.Skip(1).Take(4).ToArray()) <= GatewayEnvelope.MaxFrameLength));
            }
            catch (FormatException)
            {
                // Invalid compression flags and oversized declared lengths are protocol errors.
            }
        }
    }

    [Fact]
    public async Task Sensitive_request_bytes_are_not_written_to_host_logs()
    {
        const string sentinel = "ACCOUNT-SECRET-123";
        var routes = new PublicGatewayRoutes(
            new Dictionary<string, GatewayHandler>(),
            new NoticeHub(),
            new GatewayAuthority((_, _) => Task.FromResult<long?>(null), () => DateTimeOffset.UtcNow));
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes);
        using var http = new HttpClient(new SocketsHttpHandler())
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        using var content = new ByteArrayContent(GatewayEnvelope.Frame(System.Text.Encoding.ASCII.GetBytes(sentinel)));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+proto");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{server.Port}/eve_public.gateway.Requests/Send")
        {
            Content = content,
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        var previousError = Console.Error;
        using var log = new StringWriter();
        try
        {
            Console.SetError(log);
            try
            {
                using var response = await http.SendAsync(request);
            }
            catch (HttpRequestException)
            {
                // The malformed protobuf resets this stream.
            }
        }
        finally
        {
            Console.SetError(previousError);
        }

        Assert.DoesNotContain(sentinel, log.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(System.Text.Encoding.ASCII.GetBytes(sentinel)), log.ToString(), StringComparison.Ordinal);
    }

    [PgFact]
    public async Task Campaign_get_all_answers_over_the_host_gateway_with_an_empty_campaign_list()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

        var response = await SendOneAsync(server.Port, "eve_public.campaign.api.GetAllRequest", character, []);

        Assert.Equal(200u, response.Status);
        Assert.Equal("eve_public.campaign.api.GetAllResponse", response.TypeName);
        Assert.Empty(response.Payload);
    }

    [PgFact]
    public async Task Daily_goal_unclaimed_rewards_answer_over_the_host_gateway_with_no_unclaimed_ids()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);
        var page = Message(1, Varint(1, 25));

        var response = await SendOneAsync(server.Port, "eve_public.dailygoal.api.GetAllWithRewardsRequest", character, page);

        Assert.Equal(200u, response.Status);
        Assert.Equal("eve_public.dailygoal.api.GetAllWithRewardsResponse", response.TypeName);
        Assert.Empty(response.Payload);
    }

    [PgFact]
    public async Task Structure_paintworks_answer_over_the_host_gateway_with_no_local_paintworks()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

        var response = await SendOneAsync(server.Port,
            "eve_public.cosmetic.structure.paintwork.api.GetAllInSolarSystemRequest", character, []);

        Assert.Equal(200u, response.Status);
        Assert.Equal("eve_public.cosmetic.structure.paintwork.api.GetAllInSolarSystemResponse", response.TypeName);
        Assert.Empty(response.Payload);
    }

    [PgFact]
    public async Task Unpainted_structure_returns_not_found_over_the_host_gateway()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

        var response = await SendOneAsync(server.Port, "eve_public.cosmetic.structure.paintwork.api.GetRequest", character,
            [.. Message(1, Varint(1, 8_710_001)), .. Message(2, Varint(1, 30_000_142))]);

        Assert.Equal(404u, response.Status);
        Assert.Equal("eve_public.cosmetic.structure.paintwork.api.GetResponse", response.TypeName);
        Assert.Empty(response.Payload);
    }

    [PgFact]
    public async Task Owned_ship_cosmetic_entitlements_answer_over_the_host_gateway_with_no_local_entitlements()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

        var response = await SendOneAsync(server.Port, "eve_public.entitlement.character.GetAllRequest", character, []);

        Assert.Equal(200u, response.Status);
        Assert.Equal("eve_public.entitlement.character.GetAllResponse", response.TypeName);
        Assert.Empty(response.Payload);
    }

    [PgFact]
    public async Task Host_gateway_reads_faction_activity_and_omits_checkpoints_without_TLS()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        var systemId = FwWarzones.SystemsOf(FwWarzones.AmarrMinmatar)[0];
        var store = new FwStore(rig.Source, rig.FactionWarfareSchema);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await store.SeedSystemsAsync(connection, transaction,
                [new FwSystem(systemId, FwWarzones.AmarrMinmatar, FwFactions.AmarrEmpire, 0, 0, 0)]);
            await store.SetOccupierAsync(connection, transaction, systemId, FwFactions.MinmatarRepublic, rig.NowUnixMs);
            await transaction.CommitAsync();
        }

        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);
        var scores = await SendOneAsync(server.Port, "eve_public.faction.activity.GetSolarSystemScoresRequest",
            character, Message(1, Varint(1, systemId)));
        Assert.Equal(200u, scores.Status);
        Assert.Equal("eve_public.faction.activity.GetSolarSystemScoresResponse", scores.TypeName);
        AssertActivityScores(scores.Payload, systemId, FwFactions.MinmatarRepublic, FwFactions.AmarrEmpire);

        await AssertNoCdnCheckpointsAsync(server.Port, tls: false);
    }

    [Fact]
    public async Task Map_tags_with_the_current_cached_version_need_no_cdn_checkpoint()
    {
        const string requestType = "eve_public.space.api.cdn.GetUpdateRequest";
        var handler = ClientReadGateway.Handlers(SdeBuildPin.Standard)[requestType];
        var version = new ProtoWriter();
        version.Uint(1, 1);
        version.String(5, SdeBuildPin.Standard.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var response = await handler(new GatewayRequest([], requestType, Message(1, version.ToArray()), null), CancellationToken.None);

        Assert.Equal(200u, response.StatusCode);
        var envelope = GatewayEnvelope.EncodeResponse([], response.StatusCode, response.StatusMessage,
            response.ResponseTypeName, response.Payload, DateTimeOffset.UnixEpoch);
        Assert.DoesNotContain(ProtoReader.Fields(envelope), field => field.Number == 5);

        var coldCache = await handler(new GatewayRequest([], requestType, Varint(2, 1), null), CancellationToken.None);
        Assert.Equal(503u, coldCache.StatusCode);
    }


    [Fact]
    public async Task Map_tag_update_uses_local_cache_before_selection_and_after_reconnect()
    {
        const string requestType = "eve_public.space.api.cdn.GetUpdateRequest";
        const long characterId = 90_000_041;
        var now = DateTimeOffset.UtcNow;
        var authority = new GatewayAuthority(
            (id, _) => Task.FromResult<long?>(id == characterId ? 1 : null),
            () => now);
        var routes = new PublicGatewayRoutes(ClientReadGateway.Handlers(SdeBuildPin.Standard), new NoticeHub(), authority);
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes);

        var coldRequest = Varint(2, 1);
        var firstLogin = await SendOneAsync(server.Port, requestType, null, coldRequest, GatewayTokens.Issue(1, null, now));
        Assert.Equal(503u, firstLogin.Status);
        Assert.Equal(requestType, firstLogin.TypeName);
        Assert.Empty(firstLogin.Payload);

        var version = new ProtoWriter();
        version.Uint(1, 1);
        version.String(5, SdeBuildPin.Standard.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var cachedRequest = Message(1, version.ToArray());
        var accountToken = GatewayTokens.Issue(1, null, now);
        var beforeCharacterSelection = await SendOneAsync(server.Port, requestType, null, cachedRequest, accountToken);
        Assert.Equal(200u, beforeCharacterSelection.Status);
        Assert.Equal(string.Empty, beforeCharacterSelection.TypeName);
        Assert.Empty(beforeCharacterSelection.Payload);

        var afterReconnect = await SendOneAsync(
            server.Port, requestType, characterId, cachedRequest, GatewayTokens.Issue(1, characterId, now));
        Assert.Equal(200u, afterReconnect.Status);
        Assert.Equal(string.Empty, afterReconnect.TypeName);
        Assert.Empty(afterReconnect.Payload);

        var missingToken = await SendOneAsync(server.Port, requestType, null, coldRequest, null);
        Assert.Equal(401u, missingToken.Status);
        Assert.Equal(string.Empty, missingToken.TypeName);
        Assert.Empty(missingToken.Payload);
    }

    [Fact]
    public async Task Map_tag_checkpoint_keeps_the_client_build_and_empty_universe()
    {
        const string requestType = "eve_public.space.api.cdn.GetUpdateRequest";
        var handler = ClientReadGateway.Handlers(SdeBuildPin.Standard)[requestType];
        var response = await handler(new GatewayRequest([], requestType, Varint(2, 1), null, "127.0.0.1"), CancellationToken.None);

        Assert.Equal(200u, response.StatusCode);
        Assert.Equal("eve_public.space.api.cdn.GetUpdateResponse", response.ResponseTypeName);
        var checkpoint = SkillPlanWire.Message(response.Payload, 1) ?? throw new InvalidOperationException("no map-tag checkpoint");
        var url = SkillPlanWire.StringOf(checkpoint, 1);
        Assert.Equal("https://127.0.0.1/elysian-eve/map-tags/latest.maptags", url);
        var version = SkillPlanWire.Message(checkpoint, 2) ?? throw new InvalidOperationException("no checkpoint version");
        Assert.Equal(1L, SkillPlanWire.VarintOf(version, 1));
        Assert.Equal(new[] { SdeBuildPin.Standard.ToString(System.Globalization.CultureInfo.InvariantCulture) }, ProtoReader.Fields(version).Where(field => field.Number == 5)
            .Select(field => System.Text.Encoding.UTF8.GetString(field.Bytes.Span)));
        var checksum = SkillPlanWire.Message(checkpoint, 3) ?? throw new InvalidOperationException("no checkpoint checksum");
        Assert.Equal(2739352333L, SkillPlanWire.VarintOf(checksum, 1));

        var asset = MapTagsGateway.Asset.Content.ToArray();
        Assert.Equal(44, asset.Length);
        Assert.Equal(2739352333u, Crc32(asset));
        Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(asset));
        var root = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(asset));
        var vtable = root - BinaryPrimitives.ReadInt32LittleEndian(asset.AsSpan(root));
        Assert.Equal(10, BinaryPrimitives.ReadUInt16LittleEndian(asset.AsSpan(vtable)));
        Assert.Equal(16, BinaryPrimitives.ReadUInt16LittleEndian(asset.AsSpan(vtable + 2)));
        for (var field = 0; field < 3; field++)
        {
            var fieldOffset = BinaryPrimitives.ReadUInt16LittleEndian(asset.AsSpan(vtable + 4 + field * 2));
            var vector = root + fieldOffset + checked((int)BinaryPrimitives.ReadUInt32LittleEndian(asset.AsSpan(root + fieldOffset)));
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(asset.AsSpan(vector)));
        }
    }

    [PgFact]
    public async Task Character_scoped_empty_read_routes_require_an_identity_and_map_tags_require_a_user_token()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

        var noDailyGoalIdentity = await SendOneAsync(server.Port,
            "eve_public.dailygoal.api.GetAllWithRewardsRequest", null, Message(1, Varint(1, 25)));
        var noPaintworkIdentity = await SendOneAsync(server.Port,
            "eve_public.cosmetic.structure.paintwork.api.GetAllInSolarSystemRequest", null, []);
        var noEntitlementIdentity = await SendOneAsync(server.Port,
            "eve_public.entitlement.character.GetAllRequest", null, []);
        var noMapTagsUser = await SendOneAsync(server.Port,
            "eve_public.space.api.cdn.GetUpdateRequest", null, Varint(2, 1), authorization: null);

        Assert.Equal(400u, noDailyGoalIdentity.Status);
        Assert.Equal("eve_public.dailygoal.api.GetAllWithRewardsResponse", noDailyGoalIdentity.TypeName);
        Assert.Equal(400u, noPaintworkIdentity.Status);
        Assert.Equal("eve_public.cosmetic.structure.paintwork.api.GetAllInSolarSystemResponse", noPaintworkIdentity.TypeName);
        Assert.Equal(400u, noEntitlementIdentity.Status);
        Assert.Equal("eve_public.entitlement.character.GetAllResponse", noEntitlementIdentity.TypeName);
        Assert.Equal(401u, noMapTagsUser.Status);

        var validCampaignRequest = await SendOneAsync(server.Port, "eve_public.campaign.api.GetAllRequest", character, []);
        Assert.Equal(200u, validCampaignRequest.Status);
        Assert.Equal("eve_public.campaign.api.GetAllResponse", validCampaignRequest.TypeName);
    }

    [Fact]
    public void A_frame_with_a_declared_length_above_the_host_limit_is_rejected_before_its_body_arrives()
    {
        var frame = new List<byte> { 0, 0x01, 0, 0, 1 };

        var error = Assert.Throws<FormatException>(() => GatewayEnvelope.TakeFrames(frame));

        Assert.Contains(GatewayEnvelope.MaxFrameLength.ToString(), error.Message);
    }

    [PgFact]
    public async Task Skill_plans_are_created_read_changed_activated_and_deleted_through_the_gateway_and_survive_a_restart()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

        // CreateRequest (skill_plan 1: name 1, skill_requirements 2, description 3) answers CreateResponse (skill_plan 1: uuid 1)
        var created = await SendOneAsync(server.Port, Plan + "CreateRequest", character, Attributes("Gunnery", "Guns", (Gunnery, 4)));
        Assert.Equal(200u, created.Status);
        Assert.Equal(Plan + "CreateResponse", created.TypeName);
        var plan = IdOf(created.Payload);
        Assert.NotEqual(Guid.Empty, plan);

        // GetAllResponse lists the identifiers; GetResponse carries the attributes the client reads
        Assert.Equal(new[] { plan }, (await SendOneAsync(server.Port, Plan + "GetAllRequest", character, [])).Ids());
        var read = await SendOneAsync(server.Port, Plan + "GetRequest", character, IdentifierField(1, plan));
        Assert.Equal(200u, read.Status);
        var attributes = Plans(read.Payload);
        // the plan keeps the reference's canonical form: every level of the skill, one entry each
        Assert.Equal("Gunnery", attributes.Name);
        Assert.Equal("Guns", attributes.Description);
        Assert.Equal(Levels(Gunnery, 4), attributes.Requirements);

        // SetNameRequest (skill_plan 1, name 2) and SetSkillRequirementsRequest (skill_plan 1, requirements 2) change the plan
        Assert.Equal(200u, (await SendOneAsync(server.Port, Plan + "SetNameRequest", character, Concat(IdentifierField(1, plan), Str(2, "Gunnery II")))).Status);
        Assert.Equal(200u, (await SendOneAsync(server.Port, Plan + "SetSkillRequirementsRequest", character,
            Concat(IdentifierField(1, plan), Requirement(2, Gunnery, 5)))).Status);
        var changed = Plans((await SendOneAsync(server.Port, Plan + "GetRequest", character, IdentifierField(1, plan))).Payload);
        Assert.Equal("Gunnery II", changed.Name);
        Assert.Equal(Levels(Gunnery, 5), changed.Requirements);

        // a milestone of the plan: train to a type (milestone.CreateRequest, milestone 1: skill_plan 1, train_to_type 2)
        var train = new ProtoWriter();
        train.Message(1, IdentifierBytes(plan));
        train.Message(2, TypeId(Gunnery));
        var milestone = await SendOneAsync(server.Port, Milestone + "CreateRequest", character, Concat(Message(1, train.ToArray())));
        Assert.Equal(200u, milestone.Status);
        var milestones = await SendOneAsync(server.Port, Milestone + "GetAllRequest", character, IdentifierField(1, plan));
        Assert.Single(milestones.Messages(1));

        // SetActiveRequest, then GetActiveResponse names it with its attributes; the plan's activation trains nothing
        Assert.Equal(200u, (await SendOneAsync(server.Port, Plan + "SetActiveRequest", character, IdentifierField(1, plan))).Status);
        var active = await SendOneAsync(server.Port, Plan + "GetActiveRequest", character, []);
        Assert.Equal(plan, IdOf(active.Payload));
        Assert.Equal("Gunnery II", Plans(active.Payload, 2).Name);

        // a restart of the Host keeps the plan, its milestone and the active choice
        await rig.RestartAsync();
        await using var restarted = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);
        Assert.Equal(new[] { plan }, (await SendOneAsync(restarted.Port, Plan + "GetAllRequest", character, [])).Ids());
        Assert.Single((await SendOneAsync(restarted.Port, Milestone + "GetAllRequest", character, IdentifierField(1, plan))).Messages(1));
        Assert.Equal(plan, IdOf((await SendOneAsync(restarted.Port, Plan + "GetActiveRequest", character, [])).Payload));

        // DeleteRequest removes the plan (and its milestone); a missing plan is 404 and nothing else changes
        Assert.Equal(200u, (await SendOneAsync(restarted.Port, Plan + "DeleteRequest", character, IdentifierField(1, plan))).Status);
        Assert.Empty((await SendOneAsync(restarted.Port, Plan + "GetAllRequest", character, [])).Ids());
        Assert.Equal(404u, (await SendOneAsync(restarted.Port, Plan + "GetRequest", character, IdentifierField(1, plan))).Status);
        Assert.Equal(Guid.Empty, IdOf((await SendOneAsync(restarted.Port, Plan + "GetActiveRequest", character, [])).Payload));
    }

    [PgFact]
    public async Task A_plan_limit_a_request_without_a_character_and_an_unknown_namespace_are_refused_with_the_reference_status()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

        for (var i = 0; i < PgSkillPlanStore.MaxPlans; i++)
            Assert.Equal(200u, (await SendOneAsync(server.Port, Plan + "CreateRequest", character, Attributes($"Plan {i}", "", (Gunnery, 1)))).Status);
        // the eleventh plan is refused with the reference's bad request (the client shows SkillPlansErrorBadRequest)
        var refused = await SendOneAsync(server.Port, Plan + "CreateRequest", character, Attributes("Plan 10", "", (Gunnery, 1)));
        Assert.Equal(400u, refused.Status);
        Assert.Equal(Plan + "CreateResponse", refused.TypeName);

        // a request with no active identity is refused; a request type the gateway does not serve is 404
        Assert.Equal(400u, (await SendOneAsync(server.Port, Plan + "GetAllRequest", null, [])).Status);
        Assert.Equal(404u, (await SendOneAsync(server.Port, "eve_public.character.skill.plan.NoSuchRequest", character, [])).Status);
    }

    [PgFact]
    public async Task Personal_skill_plan_links_read_the_plan_without_granting_owner_access()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var owner = await rig.CreateCharacterAsync();
        var viewer = await rig.CreateCharacterAsync(accountId: 2);
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);
        var created = await SendOneAsync(server.Port, Plan + "CreateRequest", owner, Attributes("Gunnery", "Training plan", (Gunnery, 2)));
        Assert.Equal(200u, created.Status);
        var id = IdentifierField(1, IdOf(created.Payload));
        Assert.Equal(200u, (await SendOneAsync(server.Port, Milestone + "CreateRequest", owner,
            Message(1, Concat(id, Message(2, TypeId(Gunnery)))))).Status);

        var shared = await SendOneAsync(server.Port, Plan + "GetSharedRequest", viewer, id, OtherUserToken);
        Assert.Equal(200u, shared.Status);
        Assert.Equal(Plan + "GetSharedResponse", shared.TypeName);
        var attributes = Plans(shared.Payload);
        Assert.Equal("Gunnery", attributes.Name);
        Assert.Equal("Training plan", attributes.Description);
        Assert.Equal(Levels(Gunnery, 2), attributes.Requirements);
        Assert.Equal(404u, (await SendOneAsync(server.Port, Plan + "GetRequest", viewer, id, OtherUserToken)).Status);
        Assert.Equal(404u, (await SendOneAsync(server.Port, Plan + "DeleteRequest", viewer, id, OtherUserToken)).Status);
        Assert.Single((await SendOneAsync(server.Port, Milestone + "GetAllRequest", owner, id)).Messages(1));
        var milestones = await SendOneAsync(server.Port, Milestone + "GetAllRequest", viewer, id, OtherUserToken);
        Assert.Equal(200u, milestones.Status);
        Assert.Empty(milestones.Messages(1));

        Assert.Equal(200u, (await SendOneAsync(server.Port, Plan + "DeleteRequest", owner, id)).Status);
        var deleted = await SendOneAsync(server.Port, Plan + "GetSharedRequest", viewer, id, OtherUserToken);
        Assert.Equal(200u, deleted.Status);
        Assert.Null(SkillPlanWire.Message(deleted.Payload, 1));
    }

    [PgFact]
    public async Task An_authenticated_selection_screen_reads_the_named_characters_equipped_title()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var first = await rig.CreateCharacterAsync();
        var second = await rig.CreateCharacterAsync();
        const string titleApi = "eve_public.cosmetic.character.title.api.";
        var identifier = Guid.NewGuid();
        var titles = new CharacterTitleStore(rig.Source, rig.CharactersSchema);
        await titles.GrantAsync(first, identifier, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Assert.True(await titles.EquipAsync(first, identifier));
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

        var worn = await SendOneAsync(server.Port, titleApi + "GetEquippedForCharacterRequest", null, Message(1, Varint(1, first)));
        Assert.Equal(200u, worn.Status);
        Assert.Equal(titleApi + "GetEquippedForCharacterResponse", worn.TypeName);
        Assert.Equal(identifier, IdOf(worn.Payload));
        var empty = await SendOneAsync(server.Port, titleApi + "GetEquippedForCharacterRequest", null, Message(1, Varint(1, second)));
        Assert.Equal(200u, empty.Status);
        Assert.Equal(1L, SkillPlanWire.VarintOf(empty.Payload, 2));

        Assert.Equal(400u, (await SendOneAsync(server.Port, titleApi + "GetEquippedForCharacterRequest", null, [])).Status);
        Assert.Equal(401u, (await SendOneAsync(server.Port, titleApi + "GetEquippedForCharacterRequest", null, Message(1, Varint(1, first)), authorization: null)).Status);
        Assert.Equal(400u, (await SendOneAsync(server.Port, titleApi + "EquipRequest", null, IdentifierField(1, identifier))).Status);
        Assert.Equal(400u, (await SendOneAsync(server.Port, titleApi + "UnequipRequest", null, [])).Status);
        Assert.Equal(identifier, await titles.EquippedAsync(first));
    }

    [PgFact]
    public async Task Character_titles_are_listed_worn_and_taken_off_through_the_gateway_and_survive_a_restart()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        const string titleApi = "eve_public.cosmetic.character.title.api.";
        var battlecruiserSmith = Guid.Parse("00851de7-b7ca-5136-871e-d07429563c06"); // SDE characterTitles
        var starkmanChampion = Guid.Parse("04ae6e1f-d39a-5f5b-b9f4-7a2b3e426a38"); // SDE characterTitles
        var notOwned = Guid.Parse("0c231769-621e-53d5-bd49-ce07a7b4a544"); // an SDE title the character was not granted
        var titles = new CharacterTitleStore(rig.Source, rig.CharactersSchema);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await titles.GrantAsync(character, battlecruiserSmith, now);
        await titles.GrantAsync(character, starkmanChampion, now + 1);
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

        // GetOwnedRequest pages: size 1, then the next token (the offset) gives the second title and no next page
        var first = await SendOneAsync(server.Port, titleApi + "GetOwnedRequest", character, Message(1, Varint(1, 1)));
        Assert.Equal(200u, first.Status);
        Assert.Equal(new[] { battlecruiserSmith }, first.Ids());
        var next = SkillPlanWire.Message(first.Payload, 2) ?? throw new InvalidOperationException("no next page");
        var token = SkillPlanWire.StringOf(next, 1);
        Assert.Equal("1", token);
        var second = await SendOneAsync(server.Port, titleApi + "GetOwnedRequest", character, Message(1, Concat(Varint(1, 1), Str(2, token))));
        Assert.Equal(new[] { starkmanChampion }, second.Ids());
        Assert.Null(SkillPlanWire.Message(second.Payload, 2));

        // nothing is worn yet: GetEquippedForCharacterResponse answers no_title (2)
        var none = await SendOneAsync(server.Port, titleApi + "GetEquippedForCharacterRequest", character, []);
        Assert.Equal(1L, SkillPlanWire.VarintOf(none.Payload, 2));

        // EquipRequest (title 1) wears an owned title; a title the character does not own is refused with 409
        Assert.Equal(200u, (await SendOneAsync(server.Port, titleApi + "EquipRequest", character, IdentifierField(1, battlecruiserSmith))).Status);
        var worn = await SendOneAsync(server.Port, titleApi + "GetEquippedForCharacterRequest", character, []);
        Assert.Equal(battlecruiserSmith, SkillPlanWire.IdentifierOf(SkillPlanWire.Message(worn.Payload, 1) ?? ReadOnlyMemory<byte>.Empty));
        Assert.Equal(409u, (await SendOneAsync(server.Port, titleApi + "EquipRequest", character, IdentifierField(1, notOwned))).Status);
        Assert.Equal(battlecruiserSmith, await titles.EquippedAsync(character));

        // UnequipRequest takes it off; a restart keeps the owned titles, and the worn one is kept as well
        Assert.Equal(200u, (await SendOneAsync(server.Port, titleApi + "UnequipRequest", character, [])).Status);
        Assert.Null(await titles.EquippedAsync(character));
        Assert.Equal(200u, (await SendOneAsync(server.Port, titleApi + "EquipRequest", character, IdentifierField(1, starkmanChampion))).Status);
        await rig.RestartAsync();
        await using var restarted = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);
        Assert.Equal(starkmanChampion, await new CharacterTitleStore(rig.Source, rig.CharactersSchema).EquippedAsync(character));
        var afterRestart = await SendOneAsync(restarted.Port, titleApi + "GetOwnedRequest", character, []);
        Assert.Equal(new[] { battlecruiserSmith, starkmanChampion }, afterRestart.Ids());
    }

    [PgFact]
    public async Task Owned_titles_from_operator_definitions_can_be_equipped()
    {
        const string setting = "EVE_TITLE_DEFINITIONS";
        const string titleApi = "eve_public.cosmetic.character.title.api.";
        var previous = Environment.GetEnvironmentVariable(setting);
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, Convert.FromBase64String(OperatorTitleDefinition));
            Environment.SetEnvironmentVariable(setting, path);
            await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
            var character = await rig.CreateCharacterAsync();
            var titleId = Guid.Parse("00000000-0000-0000-0000-000000000005");
            var titles = new CharacterTitleStore(rig.Source, rig.CharactersSchema);
            Assert.True(await titles.GrantAsync(character, titleId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

            Assert.Equal(200u, (await SendOneAsync(server.Port, titleApi + "EquipRequest", character,
                IdentifierField(1, titleId))).Status);
            Assert.Equal(titleId, await titles.EquippedAsync(character));
        }
        finally
        {
            Environment.SetEnvironmentVariable(setting, previous);
            File.Delete(path);
        }
    }

    [PgFact]
    public async Task A_request_without_a_token_or_with_a_mismatched_account_or_character_is_refused()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);
        var validToken = GatewayTokens.Issue(1, null, DateTimeOffset.UtcNow);
        var mismatchedCharacterToken = GatewayTokens.Issue(1, character + 1, DateTimeOffset.UtcNow);
        var expiredToken = GatewayTokens.Issue(1, null, DateTimeOffset.UtcNow.AddMinutes(-11));
        var token = GatewayTokens.Issue(1, null, DateTimeOffset.UtcNow);
        var signatureStart = token.LastIndexOf('.') + 1;
        var forgedToken = token[..signatureStart] + (token[signatureStart] == 'A' ? "B" : "A") + token[(signatureStart + 1)..];

        // Missing, forged, and expired credentials are refused before dispatch; ownership and a scoped-character mismatch are also refused.
        Assert.Equal(401u, (await SendOneAsync(server.Port, Plan + "GetAllRequest", character, [], authorization: null)).Status);
        Assert.Equal(401u, (await SendOneAsync(server.Port, Plan + "GetAllRequest", character, [], authorization: forgedToken)).Status);
        Assert.Equal(401u, (await SendOneAsync(server.Port, Plan + "GetAllRequest", character, [], authorization: expiredToken)).Status);
        Assert.Equal(403u, (await SendOneAsync(server.Port, Plan + "GetAllRequest", character, [], authorization: OtherUserToken)).Status);
        Assert.Equal(403u, (await SendOneAsync(server.Port, Plan + "GetAllRequest", character, [], authorization: mismatchedCharacterToken)).Status);
        Assert.Equal(200u, (await SendOneAsync(server.Port, Plan + "GetAllRequest", character, [], authorization: validToken)).Status);

        // An unknown method does not let an unauthenticated caller distinguish registered from unregistered handlers.
        Assert.Equal(401u, (await SendOneAsync(server.Port, "eve_public.test.MissingRequest", character, [], authorization: null)).Status);
        Assert.Equal(404u, (await SendOneAsync(server.Port, "eve_public.test.MissingRequest", character, [], authorization: validToken)).Status);
    }

    [Fact]
    public async Task Gateway_request_logs_never_include_a_bearer_token()
    {
        var token = GatewayTokens.Issue(7, null, DateTimeOffset.UtcNow);
        var routes = new PublicGatewayRoutes(
            new Dictionary<string, GatewayHandler>
            {
                ["eve_public.test.ThrowRequest"] = (_, _) =>
                    Task.FromException<GatewayAnswer>(new InvalidOperationException(token)),
            },
            new NoticeHub(),
            new GatewayAuthority((_, _) => Task.FromResult<long?>(7), () => DateTimeOffset.UtcNow));
        var originalError = Console.Error;
        using var logs = new StringWriter();
        Console.SetError(logs);
        try
        {
            await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, routes);
            var answer = await SendOneAsync(server.Port, "eve_public.test.ThrowRequest", null, [], authorization: token);
            Assert.Equal(500u, answer.Status);
            var missing = await SendOneAsync(server.Port, "eve_public.test.MissingRequest", null, [], authorization: token);
            Assert.Equal(404u, missing.Status);
        }
        finally
        {
            Console.SetError(originalError);
        }
        Assert.DoesNotContain(token, logs.ToString(), StringComparison.Ordinal);
        Assert.Contains("eve_public.test.ThrowRequest failed: System.InvalidOperationException", logs.ToString(), StringComparison.Ordinal);
        Assert.Contains("eve_public.test.MissingRequest", logs.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A request body as the game client sends it on its streams: the first frame, and then the body stays open without a byte.</summary>
    private sealed class OpenBody(byte[] first, CancellationToken closed) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(first);
            await stream.FlushAsync();
            await Task.Delay(Timeout.Infinite, closed).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task A_silent_notice_stream_is_not_reset()
    {
        const long character = 1001;
        var identified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notices = new NoticeHub();
        var authority = new GatewayAuthority((id, _) =>
        {
            identified.TrySetResult();
            return Task.FromResult<long?>(id == character ? 1 : null);
        }, () => DateTimeOffset.UtcNow);
        await using var server = await PublicGatewayServer.StartAsync(
            IPAddress.Loopback, 0, new PublicGatewayRoutes(new Dictionary<string, GatewayHandler>(), notices, authority));
        using var closed = new CancellationTokenSource();
        using var http = new HttpClient(new SocketsHttpHandler());
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{server.Port}/eve_public.gateway.Notices/Consume")
        {
            Content = new OpenBody(GatewayEnvelope.Frame(RequestFrame("eve_public.gateway.Notices.Consume", character, [])), closed.Token),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+proto");
        request.Headers.TryAddWithoutValidation("authorization", "Bearer " + GatewayTokens.Issue(1, null, DateTimeOffset.UtcNow));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var stream = await response.Content.ReadAsStreamAsync();
        await identified.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // longer than the grace period of the server's default minimum body rate (5 s), which its timer checks once a second
        await Task.Delay(TimeSpan.FromSeconds(8));

        Assert.True(notices.Publish("eve_public.test.Notice", [], character));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.NotEmpty(await ReadFrameAsync(stream, deadline.Token));
        await closed.CancelAsync();
    }

    [Fact]
    public async Task A_request_of_a_character_identifies_the_notice_stream_of_its_connection()
    {
        const long character = 1001;
        var notices = new NoticeHub();
        var authority = new GatewayAuthority((id, _) => Task.FromResult<long?>(id == character ? 1 : null), () => DateTimeOffset.UtcNow);
        await using var server = await PublicGatewayServer.StartAsync(
            IPAddress.Loopback, 0, new PublicGatewayRoutes(new Dictionary<string, GatewayHandler>(), notices, authority));
        using var closed = new CancellationTokenSource();
        using var http = new HttpClient(new SocketsHttpHandler());
        // the client opens its notice stream before it has chosen a character, and says nothing on it
        using var consume = Post("Notices/Consume", new OpenBody([], closed.Token));
        using var response = await http.SendAsync(consume, HttpCompletionOption.ResponseHeadersRead);
        using var stream = await response.Content.ReadAsStreamAsync();
        Assert.False(notices.Publish("eve_public.test.Notice", [], character));

        using var send = Post("Requests/Send", new ByteArrayContent(GatewayEnvelope.Frame(RequestFrame("eve_public.test.Request", character, []))));
        using var answer = await http.SendAsync(send);

        Assert.True(notices.Publish("eve_public.test.Notice", [], character));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.NotEmpty(await ReadFrameAsync(stream, deadline.Token));
        await closed.CancelAsync();

        HttpRequestMessage Post(string method, HttpContent body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{server.Port}/eve_public.gateway.{method}")
            {
                Content = body,
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+proto");
            request.Headers.TryAddWithoutValidation("authorization", "Bearer " + GatewayTokens.Issue(1, null, DateTimeOffset.UtcNow));
            return request;
        }
    }

    [PgFact]
    public async Task Title_equip_grant_and_revoke_notifications_reach_the_authenticated_notice_stream()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        const string titleApi = "eve_public.cosmetic.character.title.api.";
        var battlecruiserSmith = Guid.Parse("00851de7-b7ca-5136-871e-d07429563c06"); // SDE characterTitles
        var starkmanChampion = Guid.Parse("04ae6e1f-d39a-5f5b-b9f4-7a2b3e426a38"); // SDE characterTitles
        var titles = new CharacterTitleStore(rig.Source, rig.CharactersSchema);
        await titles.GrantAsync(character, battlecruiserSmith, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await using var server = await PublicGatewayServer.StartAsync(IPAddress.Loopback, 0, rig.Gateway);

        // Notices/Consume stays open after its initial identity frame and streams notices for that authenticated character.
        using var http = new HttpClient(new SocketsHttpHandler())
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        var identity = new ByteArrayContent(GatewayEnvelope.Frame(RequestFrame(Plan + "GetAllRequest", character, [])));
        identity.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+proto");
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{server.Port}/eve_public.gateway.Notices/Consume")
        {
            Content = identity,
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.TryAddWithoutValidation("authorization", UserToken);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var notices = await response.Content.ReadAsStreamAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // Consume acknowledges response headers before reading the initial active-character frame.
        await Task.Delay(500);

        // Equipping emits SetNotice with the selected title.
        Assert.Equal(200u, (await SendOneAsync(server.Port, titleApi + "EquipRequest", character, IdentifierField(1, battlecruiserSmith))).Status);
        var setNotice = await ReadFrameAsync(notices, deadline.Token);
        var setAny = SkillPlanWire.Message(setNotice, 5) ?? throw new InvalidOperationException("no payload in SetNotice");
        var setTypeUrl = SkillPlanWire.StringOf(setAny, 1);
        Assert.Equal(titleApi + "SetNotice", setTypeUrl[(setTypeUrl.LastIndexOf('/') + 1)..]);
        Assert.Equal(battlecruiserSmith, SkillPlanWire.IdentifierOf(SkillPlanWire.Message(SkillPlanWire.Message(setAny, 2) ?? ReadOnlyMemory<byte>.Empty, 2) ?? ReadOnlyMemory<byte>.Empty));

        // The host reward service changes persistent ownership and emits the client's GrantedNotice.
        var rewards = rig.Gateway.CharacterTitleRewards ?? throw new InvalidOperationException("the Host did not register title rewards");
        Assert.True(await rewards.GrantAsync(character, starkmanChampion));
        Assert.Contains(starkmanChampion, await titles.OwnedAsync(character, 0, 10));
        var grantedNotice = await ReadFrameAsync(notices, deadline.Token);
        var grantedAny = SkillPlanWire.Message(grantedNotice, 5) ?? throw new InvalidOperationException("no payload in GrantedNotice");
        var grantedTypeUrl = SkillPlanWire.StringOf(grantedAny, 1);
        Assert.Equal(titleApi + "GrantedNotice", grantedTypeUrl[(grantedTypeUrl.LastIndexOf('/') + 1)..]);
        Assert.Equal(starkmanChampion, IdOf((SkillPlanWire.Message(grantedAny, 2) ?? ReadOnlyMemory<byte>.Empty).ToArray()));

        // Revoking an equipped owned title removes it from both persistent ownership and the worn slot, then emits RevokedNotice.
        Assert.Equal(200u, (await SendOneAsync(server.Port, titleApi + "EquipRequest", character, IdentifierField(1, starkmanChampion))).Status);
        _ = await ReadFrameAsync(notices, deadline.Token); // SetNotice from equip
        Assert.True(await rewards.RevokeAsync(character, starkmanChampion));
        Assert.DoesNotContain(starkmanChampion, await titles.OwnedAsync(character, 0, 10));
        Assert.Null(await titles.EquippedAsync(character));
        var revokedNotice = await ReadFrameAsync(notices, deadline.Token);
        var revokedAny = SkillPlanWire.Message(revokedNotice, 5) ?? throw new InvalidOperationException("no payload in RevokedNotice");
        var revokedTypeUrl = SkillPlanWire.StringOf(revokedAny, 1);
        Assert.Equal(titleApi + "RevokedNotice", revokedTypeUrl[(revokedTypeUrl.LastIndexOf('/') + 1)..]);
        Assert.Equal(starkmanChampion, IdOf((SkillPlanWire.Message(revokedAny, 2) ?? ReadOnlyMemory<byte>.Empty).ToArray()));
        Assert.False(await rewards.RevokeAsync(character, starkmanChampion));
    }

    [PgFact]
    public async Task Corporation_skill_plans_follow_current_membership_and_publish_to_open_members()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var manager = await rig.CreateCharacterAsync();
        var member = await rig.CreateCharacterAsync();
        var remainingMember = await rig.CreateCharacterAsync();
        await rig.AddCorporationMemberAsync(manager);
        await rig.AddCorporationMemberAsync(member);
        await rig.AddCorporationMemberAsync(remainingMember);
        var npc = await rig.FirstNpcCorporationIdAsync();
        await using (var grant = rig.Source.CreateCommand(
            $"UPDATE {rig.CorporationsSchema}.members SET roles = $2 WHERE character_id = $1"))
        {
            grant.Parameters.AddWithValue(manager);
            grant.Parameters.AddWithValue(Eve.Corporations.CorporationRoles.SkillPlanManager);
            await grant.ExecuteNonQueryAsync();
        }

        const string prefix = "eve_public.corporation.skill.plan.";
        var subscription = rig.Gateway.Notices.Subscribe(1);
        subscription.Character = member;
        var category = Guid.NewGuid();
        var attributes = Message(1, Concat(Str(1, "Doctrine"), Str(2, "Training"),
            Message(3, SkillPlanWire.EncodeRequirement(Gunnery, 2)), IdentifierField(4, category)));
        Assert.Equal(403u, (await Send("Create", member, attributes)).StatusCode);
        var created = await Send("Create", manager, attributes);
        Assert.Equal(200u, created.StatusCode);
        var id = IdOf(created.Payload);
        var plan = IdentifierField(1, id);
        Assert.Equal(200u, (await Send("Get", member, plan)).StatusCode);
        var summary = Assert.Single(SkillPlanWire.Messages((await Send("GetAll", member, [])).Payload, 1));
        Assert.Equal(id, SkillPlanWire.IdentifierOf(SkillPlanWire.Message(summary, 1)!.Value));
        Assert.True(subscription.Frames.Reader.TryRead(out var frame));
        var any = SkillPlanWire.Message(frame!.AsMemory(5), 5)!.Value;
        Assert.EndsWith(".CreatedNotice", SkillPlanWire.StringOf(any, 1));
        var details = SkillPlanWire.Message(SkillPlanWire.Message(any, 2)!.Value, 2)!.Value;
        Assert.Equal(category, SkillPlanWire.IdentifierOf(SkillPlanWire.Message(details, 4)!.Value));
        Assert.Equal(2, SkillPlanWire.Messages(details, 3).Count);
        Assert.Equal(403u, (await Send("Delete", member, plan)).StatusCode);

        await using (var transfer = rig.Source.CreateCommand($"""
            WITH moved AS (UPDATE {rig.CharactersSchema}.characters SET corporation_id = $2 WHERE id = $1)
            UPDATE {rig.CorporationsSchema}.members SET corporation_id = $2 WHERE character_id = $1
            """))
        {
            transfer.Parameters.AddWithValue(member);
            transfer.Parameters.AddWithValue(npc);
            await transfer.ExecuteNonQueryAsync();
        }
        Assert.Empty((await Send("GetAll", member, [])).Payload);
        Assert.NotEmpty((await Send("GetShared", member, plan)).Payload);
        Assert.Equal(200u, (await Send("SetCategory", manager, Concat(plan, IdentifierField(2, Guid.Empty)))).StatusCode);
        Assert.False(subscription.Frames.Reader.TryRead(out _));
        var managerNotices = rig.Gateway.Notices.Subscribe(1);
        managerNotices.Character = manager;
        var remainingNotices = rig.Gateway.Notices.Subscribe(1);
        remainingNotices.Character = remainingMember;

        Assert.Equal(404u, (await Send("SetActive", member, plan, Plan)).StatusCode);
        Assert.Equal(200u, (await Send("SetActive", remainingMember, plan, Plan)).StatusCode);
        Assert.Equal(id, IdOf((await Send("GetActive", remainingMember, [], Plan)).Payload));
        Assert.Equal(200u, (await Send("Delete", manager, plan)).StatusCode);
        Assert.True(remainingNotices.Frames.Reader.TryRead(out var deletedFrame));
        var deletedNotice = SkillPlanWire.Message(deletedFrame!.AsMemory(5), 5)!.Value;
        Assert.Equal(GatewayEnvelope.TypeUrlPrefix + prefix + "DeletedNotice", SkillPlanWire.StringOf(deletedNotice, 1));
        Assert.Equal(id, IdOf(SkillPlanWire.Message(deletedNotice, 2)!.Value.ToArray()));
        Assert.False(managerNotices.Frames.Reader.TryRead(out _));
        Assert.False(subscription.Frames.Reader.TryRead(out _));
        Assert.Equal(Guid.Empty, IdOf((await Send("GetActive", remainingMember, [], Plan)).Payload));
        Assert.Equal(404u, (await Send("Get", remainingMember, plan)).StatusCode);
        Assert.Empty((await Send("GetShared", member, plan)).Payload);

        Task<GatewayAnswer> Send(string method, long actor, byte[] payload, string requestPrefix = prefix)
        {
            var type = requestPrefix + method + "Request";
            return rig.Gateway.Handlers[type](new GatewayRequest([], type, payload, actor), CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("achievement.api.admin.Reset")]
    [InlineData("achievement.api.admin.ResetAll")]
    [InlineData("achievement.category.api.admin.Reset")]
    public async Task Achievement_resets_require_the_active_qa_role_before_accessing_state(string method)
    {
        var type = "eve_public." + method;
        var gateway = new AchievementGateway(null, null!, null!, null!, new HashSet<Guid>(), null,
            new Dictionary<Guid, int>(), () => 0);
        var handler = gateway.Handlers()[type + "Request"];
        var answer = await handler(new GatewayRequest([], type + "Request", [], 42), default);
        Assert.Equal(403u, answer.StatusCode);
        Assert.Equal(type + "Response", answer.ResponseTypeName);
        Assert.Empty(answer.Payload);
    }

    [Theory]
    [InlineData("achievement.api.admin.Reset")]
    [InlineData("achievement.category.api.admin.Reset")]
    public async Task Unknown_reset_targets_leave_the_tracker_untouched(string method)
    {
        var type = "eve_public." + method;
        var gateway = new AchievementGateway(new AchievementCatalog([], []), null!, null!, null!, new HashSet<Guid>(),
            null, new Dictionary<Guid, int>(), () => 0, hasQaRole: id => id == 42);
        var answer = await gateway.Handlers()[type + "Request"](
            new GatewayRequest([], type + "Request", IdentifierField(1, Guid.NewGuid()), 42), default);
        Assert.Equal(404u, answer.StatusCode);
        Assert.Equal(type + "Response", answer.ResponseTypeName);
    }

    [PgFact]
    public async Task Achievement_resets_scope_progress_to_one_definition_a_category_tree_or_the_whole_character()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        var tracker = new AchievementTrackerStore(rig.Source, rig.CharactersSchema);
        var titles = new CharacterTitleStore(rig.Source, rig.CharactersSchema);
        var root = Guid.NewGuid();
        var child = Guid.NewGuid();
        var other = Guid.NewGuid();
        var warp = Guid.NewGuid();
        var legacy = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        var title = Guid.NewGuid();
        var catalog = new AchievementCatalog(
            [new(warp, child, 0, 0, []), new(legacy, child, 0, 0, []), new(unrelated, other, 0, 0, [])],
            [new(root, null, true, []), new(child, root, true, []), new(other, null, true, [])]);
        var gateway = new AchievementGateway(catalog, tracker, titles, null!, new HashSet<Guid>(), warp,
            new Dictionary<Guid, int> { [legacy] = 9, [unrelated] = 10 }, () => 800, hasQaRole: id => id == character);
        var handlers = gateway.Handlers();
        Task<GatewayAnswer> Reset(string method, Guid? id = null)
        {
            var type = "eve_public.achievement." + method + "Request";
            return handlers[type](new GatewayRequest([], type, id is { } value ? IdentifierField(1, value) : [], character), default);
        }

        await tracker.WriteAsync(character, [(9, 134273341290000000L), (10, 134273362100000000L)], [("client_openMap", 3)], 100);
        await tracker.RecordWarpAsync(character, 200);
        Assert.True(await titles.ClaimAchievementRewardsAsync(character, 1, legacy, Guid.NewGuid(), [Guid.NewGuid()], true,
            async (connection, transaction, _, ct) => { await titles.GrantAsync(connection, transaction, character, title, 300, ct); }));
        Assert.Equal(404u, (await Reset("api.admin.Reset", Guid.NewGuid())).StatusCode);
        Assert.Equal(404u, (await Reset("category.api.admin.Reset", Guid.NewGuid())).StatusCode);
        Assert.Equal(200u, (await Reset("api.admin.Reset", legacy)).StatusCode);
        Assert.Equal(10, Assert.Single((await tracker.ReadAsync(character))!.Completed).AchievementId);
        Assert.True(await tracker.HasEverWarpedAsync(character));
        Assert.Equal(200u, (await Reset("category.api.admin.Reset", root)).StatusCode);
        Assert.Null(await tracker.FirstWarpAtAsync(character));
        Assert.True(await tracker.HasEverWarpedAsync(character));
        Assert.Equal(1L, await titles.OwnedCountAsync(character));
        Assert.Single(await titles.ClaimedAchievementRewardsAsync(character));
        Assert.Single((await tracker.ReadAsync(character))!.EventCounts);
        Assert.True(await tracker.RecordWarpAsync(character, 400));
        Assert.Equal(200u, (await Reset("api.admin.ResetAll")).StatusCode);
        var restored = new AchievementTrackerStore(rig.Source, rig.CharactersSchema);
        Assert.False(await restored.HasEverWarpedAsync(character));
        Assert.Empty((await restored.ReadAsync(character))!.Completed);
        Assert.Empty((await restored.ReadAsync(character))!.EventCounts);
        Assert.Empty(await titles.ClaimedAchievementRewardsAsync(character));
        Assert.Equal(0L, await titles.OwnedCountAsync(character));
    }

    [PgFact]
    public async Task A_recorded_warp_unlocks_milestone_rewards_and_concurrent_claims_grant_each_once()
    {
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        var tracker = new AchievementTrackerStore(rig.Source, rig.CharactersSchema);
        var titles = new CharacterTitleStore(rig.Source, rig.CharactersSchema);
        var notices = new NoticeHub();
        var subscriber = notices.Subscribe(1);
        subscriber.Character = character;
        var achievement = Guid.NewGuid();
        var category = Guid.NewGuid();
        var milestone = Guid.NewGuid();
        var categoryMilestone = Guid.NewGuid();
        var reward = Guid.NewGuid();
        var iskReward = Guid.NewGuid();
        var skillReward = Guid.NewGuid();
        var itemReward = Guid.NewGuid();
        var unsupported = Guid.NewGuid();
        var title = Guid.NewGuid();
        var catalog = new AchievementCatalog(
            [new(achievement, category, 0, 0, [new(milestone, 1, 5,
                [new(reward, title, false), new(iskReward, null, false, AchievementRewardKind.Isk, 500),
                    new(skillReward, null, false, AchievementRewardKind.SkillPoints, 300),
                    new(itemReward, null, false, AchievementRewardKind.Item, 2, 34),
                    new(unsupported, null, false, AchievementRewardKind.Unsupported)])])],
            [new(category, null, true, [new(categoryMilestone, 5, 0, [])])]);
        const long now = 1_800_000_000_123;
        var known = new HashSet<Guid> { title };
        var service = new CharacterTitleRewardService(titles, known, notices);
        var characters = new PgCharacterStore(rig.Source, rig.CharactersSchema);
        var wallets = new PgWalletStore(rig.Source, rig.WalletSchema);
        var skills = new PgSkillStore(rig.Source, rig.SkillsSchema);
        var items = new PgItemStore(rig.Source, rig.InventorySchema);
        var grants = new AchievementRewardGrants(characters, new WalletTransactions(rig.Source, rig.WalletSchema),
            skills, items, new ItemTypeCatalog(new SdeReader(rig.Source)), null);
        var station = (await characters.GetAsync(character))!.StationId;
        var iskBefore = (await wallets.GetAsync(character))?.Isk ?? 0;
        var spBefore = await skills.FreeSkillPointsAsync(character);
        var itemsBefore = await ItemsAtStation();
        var gateway = new AchievementGateway(catalog, tracker, titles, service, known, achievement,
            new Dictionary<Guid, int> { [achievement] = 23 }, () => now, otherGrants: grants);
        var handlers = gateway.Handlers();
        const string get = "eve_public.achievement.api.GetRequest";
        const string categoryGet = "eve_public.achievement.category.api.GetRequest";
        const string claim = "eve_public.achievement.reward.api.ClaimRequest";
        const string unclaimed = "eve_public.achievement.reward.api.GetUnclaimedRequest";
        var claimPayload = Concat(Message(1, Concat(IdentifierField(1, achievement), IdentifierField(2, milestone))), Varint(3, 1));

        await tracker.WriteAsync(character, [(23, DateTimeOffset.FromUnixTimeMilliseconds(now).ToFileTime())], [], now);
        Assert.Equal(404u, (await Send(claim, claimPayload)).StatusCode);

        await gateway.RecordWarpAsync(character, notices, CancellationToken.None);
        await gateway.RecordWarpAsync(character, notices, CancellationToken.None);
        Assert.Equal(new[]
        {
            "eve_public.achievement.category.api.ProgressedNotice",
            "eve_public.achievement.category.milestone.api.ReachedNotice",
            "eve_public.achievement.api.ProgressedNotice",
            "eve_public.achievement.milestone.api.ReachedNotice",
            "eve_public.achievement.api.CompletedNotice",
        }, Enumerable.Range(0, 5).Select(_ =>
        {
            Assert.True(subscriber.Frames.Reader.TryRead(out var emitted));
            var payload = SkillPlanWire.Message(emitted!.AsMemory(5), 5)!.Value;
            return SkillPlanWire.StringOf(payload, 1).Split('/')[^1];
        }));
        Assert.False(subscriber.Frames.Reader.TryRead(out _));
        var progress = await Send(get, IdentifierField(1, achievement));
        Assert.Equal(200u, progress.StatusCode);
        Assert.Equal(now / 1000, SkillPlanWire.VarintOf(SkillPlanWire.Message(progress.Payload, 1)!.Value, 1));
        var score = await Send(categoryGet, IdentifierField(1, category));
        Assert.Equal(5L, SkillPlanWire.VarintOf(score.Payload, 1));
        var row = Assert.Single(SkillPlanWire.Messages((await Send(unclaimed, [])).Payload, 1));
        Assert.Equal(new[] { reward, iskReward, skillReward, itemReward },
            SkillPlanWire.Messages(row, 3).Select(SkillPlanWire.IdentifierOf));

        var outcomes = await Task.WhenAll(Send(claim, claimPayload), Send(claim, claimPayload));
        Assert.Equal(new[] { 200u, 410u }, outcomes.Select(result => result.StatusCode).Order());
        Assert.Single(await titles.OwnedAsync(character, 0, 10));
        Assert.Equal(iskBefore + 500, (await wallets.GetAsync(character))!.Isk);
        Assert.Equal(spBefore + 300, await skills.FreeSkillPointsAsync(character));
        Assert.Equal(itemsBefore + 2, await ItemsAtStation());
        Assert.Empty((await Send(unclaimed, [])).Payload);
        var frames = Assert.IsType<byte[]>(subscriber.Frames.Reader.TryRead(out var frame) ? frame : null);
        var any = SkillPlanWire.Message(frames.AsMemory(5), 5)!.Value;
        Assert.EndsWith(".GrantedNotice", SkillPlanWire.StringOf(any, 1));
        Assert.Equal(title, IdOf(SkillPlanWire.Message(any, 2)!.Value.ToArray()));
        Assert.False(subscriber.Frames.Reader.TryRead(out _));
        Assert.True(await service.RevokeAsync(character, title));
        Assert.True(subscriber.Frames.Reader.TryRead(out var revoke));
        var revokeAny = SkillPlanWire.Message(revoke!.AsMemory(5), 5)!.Value;
        Assert.EndsWith(".RevokedNotice", SkillPlanWire.StringOf(revokeAny, 1));
        Assert.Equal(410u, (await Send(claim, claimPayload)).StatusCode);

        async Task<long> ItemsAtStation() => (await items.OwnedByAsync(character))
            .Where(item => item.TypeId == 34 && item.LocationId == station && item.Flag == ItemFlags.Hangar)
            .Sum(item => item.Quantity);

        Task<GatewayAnswer> Send(string type, byte[] payload) =>
            handlers[type](new GatewayRequest([], type, payload, character), CancellationToken.None);
    }

    [Fact]
    public void Achievement_catalog_reads_the_client_flatbuffer_hierarchy_and_title_reward()
    {
        // Synthetic ACHV with one category, one achievement, one milestone and one title reward.
        var asset = Convert.FromBase64String("""
            GAAAAEFDSFYOAAwABAAAAAAACAAAAAAAEAAAACQAAAA4AAAAAAAAABIADAAEAAAAAAAAAAAAAAAIAAAAAAAAABgAAAAkAAAA
            TAAAAAAAAAAAAAAAAAAAAAEAAAAIAAAABAAEAAQAAAAkAAAAMDAwMDAwMDAtMDAwMC0wMDAwLTAwMDAtMDAwMDAwMDAwMDAx
            AAAAAAEAAAAgAAAAAAAAABQADAAEAAAAAAAAAAAAAAAAAAgAAAAAABgAAAAMAAAANAAAAAAAAAAkAAAAMDAwMDAwMDAtMDAw
            MC0wMDAwLTAwMDAtMDAwMDAwMDAwMDAyAAAAAAEAAAAgAAAAAAAAAAwAGAAEAAgAEAAUAAAAAAAAAAAAAAAAABgAAAAUAAAA
            AQAAAAAAAAAHAAAANAAAACQAAAAwMDAwMDAwMC0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDMAAAAAAAAAAAEAAAAcAAAA
            AAAAAAoAEAAEAAgADAAAAAAAAAAAAAAAFAAAABQAAAAEAAAATAAAAAAAAAAAAAAAJAAAADAwMDAwMDAwLTAwMDAtMDAwMC0w
            MDAwLTAwMDAwMDAwMDAwNAAAAAAAAAAAAAAAAAAAAAAGAAgABAAAAAgAAAAEAAAAJAAAADAwMDAwMDAwLTAwMDAtMDAwMC0w
            MDAwLTAwMDAwMDAwMDAwNQA=
            """);
        var catalog = AchievementCatalog.Read(asset);
        var category = Assert.Single(catalog.Categories.Values);
        var achievement = Assert.Single(catalog.Achievements.Values);
        Assert.Equal(category.Id, achievement.CategoryId);
        var milestone = Assert.Single(achievement.Milestones);
        Assert.Equal(1UL, milestone.Target);
        Assert.Equal(7u, milestone.Points);
        var reward = Assert.Single(milestone.Rewards);
        Assert.Equal(Guid.Parse("00000000-0000-0000-0000-000000000005"), reward.TitleId);
        var titleAsset = Convert.FromBase64String(OperatorTitleDefinition);
        Assert.Equal(reward.TitleId, Assert.Single(AchievementCatalog.ReadTitleIds(titleAsset)));
        Assert.Throws<InvalidDataException>(() => AchievementCatalog.ReadTitleIds(titleAsset[..40]));
        Assert.Throws<InvalidDataException>(() => AchievementCatalog.Read(asset[..24]));
    }

    [Fact]
    public void Corporation_plan_summaries_and_details_use_the_corporation_contract()
    {
        var category = Guid.NewGuid();
        var plan = new SkillPlanRecord(Guid.NewGuid(), "Doctrine", "Description", [new(Gunnery, 1)], category);
        var details = SkillPlanWire.EncodeCorporationPlan(plan);
        Assert.Equal("Doctrine", SkillPlanWire.StringOf(details, 1));
        Assert.Equal("Description", SkillPlanWire.StringOf(details, 2));
        Assert.Equal(new SkillPlanRequirement(Gunnery, 1),
            SkillPlanWire.DecodeRequirement(Assert.Single(SkillPlanWire.Messages(details, 3))));
        Assert.Equal(category, SkillPlanWire.IdentifierOf(SkillPlanWire.Message(details, 4)!.Value));

        var summary = SkillPlanWire.EncodeCorporationPlan(plan with { CategoryId = Guid.Empty }, summary: true);
        var categoryField = SkillPlanWire.Message(summary, 3);
        Assert.NotNull(categoryField);
        Assert.Equal(16, Assert.Single(ProtoReader.Fields(categoryField!.Value)).Bytes.Length);
        Assert.Null(SkillPlanWire.Message(summary, 4));
    }

    // ---- encoding of the test requests (the client's messages, by field number) ------------------------------------------

    /// <summary>The canonical requirements of one skill: its levels 1 to <paramref name="level"/>, one entry each.</summary>
    private static (int TypeId, int Level)[] Levels(int typeId, int level) => Enumerable.Range(1, level).Select(i => (typeId, i)).ToArray();

    /// <summary>One gRPC message frame read from a stream (the length after the compression flag).</summary>
    private static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1, 4));
        var message = new byte[length];
        await stream.ReadExactlyAsync(message, cancellationToken);
        return message;
    }

    /// <summary>The request envelope of a request type for a character (its identity), without the gRPC framing.</summary>
    private static byte[] RequestFrame(string requestName, long? character, byte[] payload)
    {
        var request = new ProtoWriter();
        request.Bytes(2, Guid.NewGuid().ToByteArray(bigEndian: true));
        var any = new ProtoWriter();
        any.String(1, "type.evetech.net/" + requestName);
        any.Bytes(2, payload);
        request.Message(3, any.ToArray());
        if (character is { } id)
        {
            var identifier = new ProtoWriter();
            identifier.Uint(1, (ulong)id);
            var active = new ProtoWriter();
            active.Message(1, identifier.ToArray());
            var context = new ProtoWriter();
            context.Message(10, active.ToArray());
            request.Message(6, context.ToArray());
        }
        return request.ToArray();
    }

    private sealed record Answer(uint Status, string TypeName, byte[] Payload)
    {
        public List<ReadOnlyMemory<byte>> Messages(int field) => SkillPlanWire.Messages(Payload, field);
        public IReadOnlyList<Guid> Ids() => Messages(1).Select(SkillPlanWire.IdentifierOf).ToList();
    }

    private static byte[] Attributes(string name, string description, (int TypeId, int Level) requirement)
    {
        var writer = new ProtoWriter();
        writer.String(1, name);
        writer.Message(2, RequirementBody(requirement.TypeId, requirement.Level));
        writer.String(3, description);
        return Message(1, writer.ToArray());
    }

    private static byte[] RequirementBody(int typeId, int level)
    {
        var writer = new ProtoWriter();
        writer.Message(1, TypeId(typeId));
        writer.Uint(2, (ulong)level);
        return writer.ToArray();
    }

    private static byte[] Requirement(int field, int typeId, int level) => Message(field, RequirementBody(typeId, level));

    private static byte[] TypeId(int typeId)
    {
        var writer = new ProtoWriter();
        writer.Uint(1, (ulong)typeId);
        return writer.ToArray();
    }

    private static byte[] IdentifierBytes(Guid id) => SkillPlanWire.EncodeIdentifier(id);

    private static byte[] IdentifierField(int field, Guid id) => Message(field, SkillPlanWire.EncodeIdentifier(id));

    private static byte[] Str(int field, string value)
    {
        var writer = new ProtoWriter();
        writer.String(field, value);
        return writer.ToArray();
    }

    private static byte[] Message(int field, byte[] message)
    {
        var writer = new ProtoWriter();
        writer.Message(field, message);
        return writer.ToArray();
    }

    private static byte[] Varint(int number, long value)
    {
        var writer = new ProtoWriter();
        writer.Uint(number, (ulong)value);
        return writer.ToArray();
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(part => part).ToArray();

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
        }
        return ~crc;
    }

    private static Guid IdOf(byte[] payload) => SkillPlanWire.IdentifierOf(SkillPlanWire.Message(payload, 1) ?? ReadOnlyMemory<byte>.Empty);

    /// <summary>The attributes of a plan message at a field (1 for GetResponse, 2 for GetActiveResponse's info).</summary>
    private static (string Name, string Description, (int TypeId, int Level)[] Requirements) Plans(byte[] payload, int field = 1)
    {
        var attributes = SkillPlanWire.Message(payload, field) ?? throw new InvalidOperationException("no plan in the answer");
        var (name, description, requirements) = SkillPlanWire.DecodePlan(attributes);
        return (name, description, requirements.Select(requirement => (requirement.SkillTypeId, requirement.Level)).ToArray());
    }

    /// <summary>Sends one request frame on a new HTTP/2 connection and reads its answer frame and the gRPC status trailer.</summary>
    private static Task<Answer> SendOneAsync(int port, string requestName, long? character, byte[] payload) =>
        SendOneAsync(port, requestName, character, payload, UserToken);

    private static SocketsHttpHandler GatewayTestTransport(bool tls)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        if (tls)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        return handler;
    }

    private static async Task<Answer> SendOneAsync(int port, string requestName, long? character, byte[] payload, string? authorization, bool tls = false)
    {
        using var http = new HttpClient(GatewayTestTransport(tls))
        {
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        var body = GatewayEnvelope.Frame(RequestFrame(requestName, character, payload));
        using var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc+proto");
        var scheme = tls ? "https" : "http";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{scheme}://127.0.0.1:{port}/eve_public.gateway.Requests/Send")
        {
            Content = content,
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        if (authorization is not null)
            request.Headers.TryAddWithoutValidation("authorization", authorization);
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpVersion.Version20, response.Version);
        Assert.Equal("0", response.TrailingHeaders.GetValues("grpc-status").Single());
        var bytes = (await response.Content.ReadAsByteArrayAsync()).ToList();
        var frames = GatewayEnvelope.TakeFrames(bytes);
        var answer = Assert.Single(frames);
        return Decode(answer);
    }

    private static Answer Decode(byte[] response)
    {
        var status = (uint)SkillPlanWire.VarintOf(response, 3);
        var any = SkillPlanWire.Message(response, 5);
        if (any is null)
            return new Answer(status, "", []);
        var typeUrl = SkillPlanWire.StringOf(any.Value, 1);
        var value = ProtoReader.Fields(any.Value).FirstOrDefault(field => field.Number == 2).Bytes.ToArray();
        return new Answer(status, typeUrl[(typeUrl.LastIndexOf('/') + 1)..], value);
    }
}
