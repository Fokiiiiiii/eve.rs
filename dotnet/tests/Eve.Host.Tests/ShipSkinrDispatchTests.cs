using System.Text.Json.Nodes;
using Eve.Data;
using Eve.GameStore;
using Eve.Host.Persistence;
using Eve.Host.PublicGateway;
using Eve.Services;
using Eve.Skills;
using Npgsql;

namespace Eve.Host.Tests;

public sealed class ShipSkinrDispatchTests
{
    private const string Draft = "eve_public.cosmetic.ship.skin.thirdparty.draft.api.";
    private const string Sequencing = "eve_public.cosmetic.ship.skin.thirdparty.sequencing.api.";
    private const string Job = "eve_public.cosmetic.ship.skin.thirdparty.sequencing.job.api.";
    private const string Ship = "eve_public.cosmetic.ship.api.";

    [Fact]
    public async Task V24_skinr_routes_expose_the_called_methods_and_tier_rows()
    {
        var draftHandlers = ShipSkinrGateway.DraftHandlers(
            null!, null!, null!, null!, new Dictionary<string, int>());
        Assert.Equal(new[]
        {
            Draft + "DeleteRequest",
            Draft + "GetAllSavedRequest",
            Draft + "GetRequest",
            Draft + "GetSaveCapacityRequest",
            Draft + "GetSharedRequest",
            Draft + "SaveRequest",
            Draft + "UpdateRequest",
        }, draftHandlers.Keys.Order(StringComparer.Ordinal));

        var gateway = new ShipSkinrSequencingGateway(
            null!, null!, null!, null!, new Dictionary<string, int>(), null!, "inventory",
            null!, null!, new NoticeHub(), new CharacterSessions(), null);
        var handlers = gateway.Handlers();
        Assert.Equal(new[]
        {
            Ship + "GetAllInBubbleRequest",
            Ship + "GetRequest",
            "eve_public.cosmetic.ship.skin.thirdparty.api.GetRequest",
            "eve_public.cosmetic.ship.skin.thirdparty.component.license.api.GetOwnedRequest",
            "eve_public.cosmetic.ship.skin.thirdparty.component.license.finite.api.GetRequest",
            "eve_public.cosmetic.ship.skin.thirdparty.component.license.infinite.api.GetRequest",
            "eve_public.cosmetic.ship.skin.thirdparty.component.license.item.api.ConsumeRequest",
            "eve_public.cosmetic.ship.skin.thirdparty.license.api.ActivateRequest",
            "eve_public.cosmetic.ship.skin.thirdparty.license.api.ApplyRequest",
            "eve_public.cosmetic.ship.skin.thirdparty.license.api.GetOwnedRequest",
            "eve_public.cosmetic.ship.skin.thirdparty.license.api.GetRequest",
            "eve_public.cosmetic.ship.skin.thirdparty.license.api.UnapplyRequest",
            Job + "GetAllActiveRequest",
            Job + "GetRequest",
            Job + "InitiateRequest",
            Sequencing + "GetTierDurationsRequest",
            Sequencing + "GetTierPricingRequest",
        }.Order(StringComparer.Ordinal).ToArray(), handlers.Keys.Order(StringComparer.Ordinal).ToArray());

        var request = Request([]);
        var pricing = await handlers[Sequencing + "GetTierPricingRequest"](request, CancellationToken.None);
        Assert.Equal(200u, pricing.StatusCode);
        Assert.Equal(Sequencing + "GetTierPricingResponse", pricing.ResponseTypeName);
        var prices = Fields(pricing.Payload, 1);
        Assert.Equal(18, prices.Count);
        Assert.Equal(1UL, Scalar(Message(prices[0].Bytes, 1), 1));
        Assert.Equal(18UL, Scalar(Message(prices[^1].Bytes, 1), 1));
        foreach (var row in prices)
        {
            var tier = (int)Scalar(Message(row.Bytes, 1), 1);
            var wire = Scalar(Message(row.Bytes, 2), 1);
            var cents = (long)(wire >> 1) ^ -(long)(wire & 1);
            Assert.Equal(ShipSkinrSequencingGateway.CalculateQuote(tier, 1, 0).PlexCost * 100, cents);
        }

        Assert.Contains(Sequencing + "GetTierDurationsRequest", handlers.Keys);
        var durations = ShipSkinrSequencingGateway.TierDurations(discountPercentageApplied: 15);
        var tiers = Fields(durations, 1);
        Assert.Equal(18, tiers.Count);
        Assert.Equal(15UL, Scalar(durations, 2));
        Assert.Equal(10800UL, Scalar(Message(tiers[0].Bytes, 2), 1));
        Assert.Equal(1_915_200UL, Scalar(Message(tiers[^1].Bytes, 2), 1));
    }

    [Fact]
    public async Task Bubble_without_visible_ships_returns_a_typed_empty_response()
    {
        var gateway = new ShipSkinrSequencingGateway(
            null!, null!, null!, null!, new Dictionary<string, int>(), null!, "inventory",
            null!, null!, new NoticeHub(), new CharacterSessions(), null,
            visibleShips: (actor, _) =>
            {
                Assert.Equal(20, actor);
                return Task.FromResult<IReadOnlyList<long>>([]);
            });

        var answer = await gateway.Handlers()[Ship + "GetAllInBubbleRequest"](Request([]), CancellationToken.None);
        Assert.Equal(200u, answer.StatusCode);
        Assert.Equal(Ship + "GetAllInBubbleResponse", answer.ResponseTypeName);
        Assert.Empty(Fields(answer.Payload, 1));
    }

    [PgFact]
    public async Task Bubble_returns_only_visible_applied_skins_including_custom_layouts()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "skin_bubble_" + Guid.NewGuid().ToString("N");
        var persistence = new PersistenceStore(source, schema);
        try
        {
            await persistence.EnsureSchemaAsync();
            await PgShipSkinrStore.MigrateAsync(source, schema);
            var skinr = new PgShipSkinrStore(source, schema);
            await using var owner = await OwnerSession.StartAsync(persistence, PersistenceRoles.World, "skin-bubble");
            await using var cache = new GameStoreCache(persistence, owner,
                new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World, FlushDelay = TimeSpan.FromHours(1) });
            await cache.RecoverAsync();
            await cache.LoadAsync("shipCosmetics");
            var hex = new string('a', 64);
            var layout = new ProtoWriter();
            layout.Message(1, [8, 1]);
            await using var seed = source.CreateCommand(skinr.Q("""
                INSERT INTO {schema}.skinr_ship_licenses
                    (character_id, skin_hex, ship_type_id, layout, editor_configurations, name, line_name,
                     activated, first_acquired_ms, updated_ms)
                VALUES (21, $1, 1, $2, ''::bytea, 'Test skin', '', true, 1, 1)
                """));
            seed.Parameters.Add(new NpgsqlParameter { Value = hex });
            seed.Parameters.Add(new NpgsqlParameter { Value = layout.ToArray() });
            await seed.ExecuteNonQueryAsync();

            void Apply(long ship, long character, long? firstParty = null, string? custom = null) =>
                Assert.True(cache.Write("shipCosmetics", $"/ships/{ship}", new JsonObject
                {
                    ["characterID"] = character,
                    ["shipID"] = ship,
                    ["ownerID"] = character,
                    ["typeID"] = 1,
                    ["skinID"] = firstParty is { } skinId ? JsonValue.Create(skinId) : null,
                    ["skinHex"] = custom,
                }).Success);
            Apply(101, 20, firstParty: 7);
            Apply(102, 21, custom: hex);
            Apply(104, 22, firstParty: 8); // Not in the observer's ballpark.

            var gateway = new ShipSkinrSequencingGateway(
                source, skinr, null!, null!, new Dictionary<string, int>(), null!, "inventory",
                null!, null!, new NoticeHub(), new CharacterSessions(), cache,
                visibleShips: (_, _) => Task.FromResult<IReadOnlyList<long>>([101, 102, 103]));
            var answer = await gateway.Handlers()[Ship + "GetAllInBubbleRequest"](Request([]), CancellationToken.None);
            Assert.Equal(200u, answer.StatusCode);
            var states = Fields(answer.Payload, 1);
            Assert.Equal(new ulong[] { 101, 102 }, states.Select(state => Scalar(Message(state.Bytes, 2), 1)));
            Assert.Equal(7UL, Scalar(Message(Message(Message(states[0].Bytes, 3), 1), 1), 1));
            Assert.Equal(layout.ToArray(), Message(Message(Message(states[1].Bytes, 3), 2), 2).ToArray());
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA {Sql.QuoteSchema(schema)} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void Draft_save_and_read_responses_keep_the_v24_row_shape()
    {
        var id = Guid.NewGuid();
        var hex = new string('a', 64);
        var editorConfig = new ProtoWriter();
        editorConfig.Message(1, new ProtoWriter().ToArray());
        var editorConfigurations = new ProtoWriter();
        editorConfigurations.Message(1, editorConfig.ToArray());
        var draft = new ShipSkinrDraft(20, id, "Blue Nova", "Nova Line", 587, [], editorConfigurations.ToArray(),
            hex, 1_800_000_000_000, 1_800_000_000_100);

        var saved = ShipSkinrGateway.EncodeSavedDraft(draft);
        var savedFields = ProtoReader.Fields(saved).ToArray();
        Assert.Equal(new[] { 1, 2 }, savedFields.Select(field => field.Number));
        var identifier = Message(saved, 1);
        Assert.Equal(id.ToByteArray(bigEndian: true), Message(identifier, 1).ToArray());
        var attributes = Message(saved, 2);
        var savedSkin = Message(attributes, 1);
        Assert.Equal(hex, System.Text.Encoding.UTF8.GetString(Message(savedSkin, 1).Span));

        var read = ShipSkinrGateway.EncodeAttributesResponse(draft, 1);
        Assert.Equal(new[] { 1 }, ProtoReader.Fields(read).Select(field => field.Number));
        var readSkin = Message(Message(read, 1), 1);
        Assert.Equal(hex, System.Text.Encoding.UTF8.GetString(Message(readSkin, 1).Span));
        Assert.Single(Fields(Message(read, 1).ToArray(), 3));
    }

    [Fact]
    public void Batch_quantity_multiplies_plex_cost_but_keeps_tier_time()
    {
        var one = ShipSkinrSequencingGateway.CalculateQuote(tier: 8, quantity: 1, durationBonusPercent: 15);
        var five = ShipSkinrSequencingGateway.CalculateQuote(tier: 8, quantity: 5, durationBonusPercent: 15);

        Assert.Equal(90, one.PlexCost);
        Assert.Equal(450, five.PlexCost);
        Assert.Equal(229_500_000L, one.DurationMs);
        Assert.Equal(one.DurationMs, five.DurationMs);
    }

    [Fact]
    public async Task Invalid_v24_requests_keep_their_response_types_without_touching_state()
    {
        var gateway = new ShipSkinrSequencingGateway(
            null!, null!, null!, null!, new Dictionary<string, int>(), null!, "inventory",
            null!, null!, new NoticeHub(), new CharacterSessions(), null);
        var handlers = gateway.Handlers();

        var invalidSequence = await handlers[Job + "InitiateRequest"](Request([]), CancellationToken.None);
        Assert.Equal(400u, invalidSequence.StatusCode);
        Assert.Equal(Job + "InitiateResponse", invalidSequence.ResponseTypeName);

        var invalidComponent = await handlers["eve_public.cosmetic.ship.skin.thirdparty.component.license.item.api.ConsumeRequest"](
            Request([]), CancellationToken.None);
        Assert.Equal(400u, invalidComponent.StatusCode);
        Assert.Equal("eve_public.cosmetic.ship.skin.thirdparty.component.license.item.api.ConsumeResponse",
            invalidComponent.ResponseTypeName);

        var draftHandlers = ShipSkinrGateway.DraftHandlers(
            null!, null!, null!, null!, new Dictionary<string, int>());
        var invalidSave = await draftHandlers[Draft + "SaveRequest"](Request([]), CancellationToken.None);
        Assert.Equal(400u, invalidSave.StatusCode);
        Assert.Equal(Draft + "SaveResponse", invalidSave.ResponseTypeName);

        var invalidRead = await draftHandlers[Draft + "GetRequest"](Request([]), CancellationToken.None);
        Assert.Equal(400u, invalidRead.StatusCode);
        Assert.Equal(Draft + "GetResponse", invalidRead.ResponseTypeName);
    }

    private static GatewayRequest Request(byte[] payload) =>
        new(Guid.NewGuid().ToByteArray(bigEndian: true), "type.evetech.net/test", payload, 20);

    private static IReadOnlyList<ProtoField> Fields(byte[] payload, int number) =>
        ProtoReader.Fields(payload).Where(field => field.Number == number && field.WireType == 2).ToArray();

    private static ReadOnlyMemory<byte> Message(ReadOnlyMemory<byte> payload, int number) =>
        ProtoReader.Fields(payload).First(field => field.Number == number && field.WireType == 2).Bytes;

    private static ulong Scalar(ReadOnlyMemory<byte> payload, int number) =>
        ProtoReader.Fields(payload).First(field => field.Number == number && field.WireType == 0).Scalar;
}
