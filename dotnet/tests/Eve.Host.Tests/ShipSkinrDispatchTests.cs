using System.Diagnostics;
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
        Assert.Equal(9_180UL, Scalar(Message(tiers[0].Bytes, 2), 1));
        foreach (var row in tiers)
        {
            var tier = (int)Scalar(Message(row.Bytes, 1), 1);
            var seconds = Scalar(Message(row.Bytes, 2), 1);
            Assert.Equal(ShipSkinrSequencingGateway.CalculateQuote(tier, 1, 15).DurationMs, (long)seconds * 1000);
        }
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
                source, skinr, null!, null!, new Dictionary<string, int>(), null!, schema,
                null!, null!, new NoticeHub(), new CharacterSessions(), cache,
                visibleShips: (_, _) => Task.FromResult<IReadOnlyList<long>>([101, 102, 103]));
            var answer = await gateway.Handlers()[Ship + "GetAllInBubbleRequest"](Request([]), CancellationToken.None);
            Assert.Equal(200u, answer.StatusCode);
            var states = Fields(answer.Payload, 1);
            Assert.Equal(new ulong[] { 101, 102 }, states.Select(state => Scalar(Message(state.Bytes, 2), 1)));
            Assert.Equal(7UL, Scalar(Message(Message(Message(states[0].Bytes, 3), 1), 1), 1));
            Assert.Equal(layout.ToArray(), Message(Message(Message(states[1].Bytes, 3), 2), 2).ToArray());

            // a ship without a skin has a state of its own; only a ship that does not exist has none
            await using var ship = source.CreateCommand($"CREATE TABLE {schema}.items (id bigint, owner_id bigint); INSERT INTO {schema}.items VALUES (103, 23)");
            await ship.ExecuteNonQueryAsync();
            Task<GatewayAnswer> StateOf(long id)
            {
                var identifier = new ProtoWriter();
                identifier.Uint(1, (ulong)id);
                var request = new ProtoWriter();
                request.Message(1, identifier.ToArray());
                return gateway.Handlers()[Ship + "GetRequest"](Request(request.ToArray()), CancellationToken.None);
            }
            var bare = await StateOf(103);
            Assert.Equal(200u, bare.StatusCode);
            var state = Message(bare.Payload, 1);
            Assert.Equal(23UL, Scalar(Message(state, 1), 1));
            Assert.Equal(103UL, Scalar(Message(state, 2), 1));
            Assert.Equal(1UL, Scalar(Message(state, 3), 3));
            Assert.Equal(404u, (await StateOf(105)).StatusCode);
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

        Assert.Single(Fields(attributes.ToArray(), 3));
        var personal = ShipSkinrGateway.EncodeAttributesResponse(draft, shared: false);
        var shared = ShipSkinrGateway.EncodeAttributesResponse(draft, shared: true);
        Assert.Equal(attributes.ToArray(), Message(personal, 2).ToArray());
        Assert.Equal(attributes.ToArray(), Message(shared, 1).ToArray());
    }

    [Theory]
    [InlineData("Apply")]
    [InlineData("Unapply")]
    public async Task License_application_reads_the_ship_sequential_identifier(string operation)
    {
        var gateway = new ShipSkinrSequencingGateway(
            null!, null!, null!, null!, new Dictionary<string, int>(), null!, "inventory",
            null!, null!, new NoticeHub(), new CharacterSessions(), null);
        var owner = new ProtoWriter();
        owner.Uint(1, 20);
        var skin = new ProtoWriter();
        skin.String(1, new string('c', 64));
        var license = new ProtoWriter();
        license.Message(1, owner.ToArray());
        license.Message(2, skin.ToArray());
        var payload = new ProtoWriter();
        payload.Message(1, license.ToArray());
        var handler = gateway.Handlers()["eve_public.cosmetic.ship.skin.thirdparty.license.api." + operation + "Request"];
        Assert.Equal(400u, (await handler(Request(payload.ToArray()), CancellationToken.None)).StatusCode);

        var ship = new ProtoWriter();
        ship.Uint(1, 4_000_000_000);
        payload.Message(2, ship.ToArray());
        var answer = await handler(Request(payload.ToArray()), CancellationToken.None);
        Assert.Equal(503u, answer.StatusCode);
        Assert.Equal("SKIN_COSMETICS_UNAVAILABLE", answer.StatusMessage);
    }

    [Fact]
    public void Skin_data_request_uses_the_identifier_from_the_saved_list()
    {
        var hex = new string('b', 64);
        var identifier = new ProtoWriter();
        identifier.String(1, hex);
        var request = new ProtoWriter();
        request.Message(1, identifier.ToArray());
        Assert.Equal(hex, ShipSkinrSequencingGateway.SkinHex(request.ToArray(), 1));
        request = new ProtoWriter();
        request.Message(1, [0x0a, 64]);
        Assert.Empty(ShipSkinrSequencingGateway.SkinHex(request.ToArray(), 1));
    }

    [Fact]
    public void Sequencing_limits_use_the_same_characters_levels_for_all_three_decisions()
    {
        Dictionary<string, int> types = new()
        {
            ["Batch Sequencing"] = 1, ["Parallel Sequencing"] = 2, ["Basic Induction"] = 3,
            ["Peak Induction Acceleration"] = 4,
        };
        Dictionary<(long, int), int> levels = new()
        {
            [(20, 1)] = 2, [(20, 2)] = 1, [(20, 3)] = 4, [(21, 4)] = 5,
        };
        Assert.Equal((10, 2, 10), ShipSkinrSequencingGateway.SequencingLimits(20, types, levels));
        Assert.Equal((1, 1, 15), ShipSkinrSequencingGateway.SequencingLimits(21, types, levels));
        Assert.Equal((1, 1, 0), ShipSkinrSequencingGateway.SequencingLimits(22, types, levels));
    }

    [PgFact]
    public async Task Sequencing_skill_policy_reads_all_configured_levels_in_one_query()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "skinr_skills_" + Guid.NewGuid().ToString("N");
        try
        {
            await PgSkillStore.MigrateAsync(source, schema);
            var skills = new PgSkillStore(source, schema);
            await using (var seed = source.CreateCommand($"""
                INSERT INTO {Sql.QuoteSchema(schema)}.character_skills (character_id, type_id, level, skill_points)
                VALUES (20, 1, 4, 45255), (20, 2, 1, 250)
                """))
                await seed.ExecuteNonQueryAsync();
            var gateway = new ShipSkinrSequencingGateway(source, null!, null!, skills,
                new Dictionary<string, int> { ["Basic Induction"] = 1, ["Induction Efficiency"] = 2 },
                null!, "inventory", null!, null!, new NoticeHub(), new CharacterSessions(), null);
            using var read = new Activity("sequencing policy").Start();
            var commands = 0;
            using var listener = new ActivityListener
            {
                ShouldListenTo = activitySource => activitySource.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity.ParentId == read.Id && activity.GetTagItem("db.query.text") is string sql &&
                        sql.Contains(".character_skills", StringComparison.Ordinal))
                        Interlocked.Increment(ref commands);
                },
            };
            ActivitySource.AddActivityListener(listener);
            var answer = await gateway.Handlers()[Sequencing + "GetTierDurationsRequest"](Request([]), CancellationToken.None);
            Assert.Equal(11UL, Scalar(answer.Payload, 2));
            Assert.Equal(1, commands);
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {Sql.QuoteSchema(schema)} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void Initiation_exposes_pending_as_a_boolean_and_keeps_the_completed_state_exclusive()
    {
        var job = new ShipSkinrSequencingGateway.SkinJob(Guid.NewGuid(), 20, new string('a', 64), 1, 1, 2,
            20_000, "pending", 10_000, null);
        var pending = Message(ShipSkinrSequencingGateway.EncodeInitiateResponse(job), 2);
        Assert.Equal(1UL, Scalar(pending, 4));
        Assert.DoesNotContain(ProtoReader.Fields(pending), field => field.Number == 7);
        var started = Message(ShipSkinrSequencingGateway.EncodeInitiateResponse(
            job with { State = "running", StartedMs = 10_000 }), 2);
        Assert.DoesNotContain(ProtoReader.Fields(started), field => field.Number == 4);
        Assert.Equal(10UL, Scalar(Message(started, 5), 1));

        var completed = Message(ShipSkinrSequencingGateway.EncodeInitiateResponse(
            job with { State = "completed", CompletedMs = 21_000 }), 2);
        Assert.DoesNotContain(ProtoReader.Fields(completed), field => field.Number == 4);
        Assert.Equal(21UL, Scalar(Message(completed, 7), 1));
        var failed = Message(ShipSkinrSequencingGateway.EncodeInitiateResponse(job with { State = "failed" }), 2);
        Assert.DoesNotContain(ProtoReader.Fields(failed), field => field.Number == 4);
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

    [Fact]
    public void Component_license_notice_uses_client_quantity_fields()
    {
        var method = typeof(ShipSkinrSequencingGateway).GetMethod("ComponentLicenseKind",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var finite = (byte[])method.Invoke(null, [42, 1, (long?)7, false])!;
        var infinite = (byte[])method.Invoke(null, [42, 1, null, true])!;

        Assert.Equal(7UL, Scalar(finite, 3));
        Assert.Equal(1UL, Scalar(infinite, 2));
        Assert.DoesNotContain(ProtoReader.Fields(finite), field => field.Number == 2);
        Assert.DoesNotContain(ProtoReader.Fields(infinite), field => field.Number == 3);
    }

    [Fact]
    public void Sequencing_reads_client_component_license_quantity_fields()
    {
        var components = new Dictionary<int, ShipSkinrCatalog.Component>
        {
            [42] = new(42, 1, 1, 1, 0, 0, new Dictionary<int, int>(), new HashSet<int>(), true),
        };
        var catalog = (ShipSkinrCatalog)Activator.CreateInstance(typeof(ShipSkinrCatalog),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null,
            [components, new Dictionary<int, IReadOnlySet<int>>(), new Dictionary<int, IReadOnlySet<int>>(),
                new Dictionary<int, int>(), new Dictionary<int, int>(), new Dictionary<int, IReadOnlyDictionary<int, int>>()], null)!;
        var gateway = new ShipSkinrSequencingGateway(
            null!, null!, catalog, null!, new Dictionary<string, int>(), null!, "inventory",
            null!, null!, new NoticeHub(), new CharacterSessions(), null);
        var id = new ProtoWriter();
        id.Uint(1, 42);
        var component = new ProtoWriter();
        component.Message(1, id.ToArray());
        var slotComponent = new ProtoWriter();
        slotComponent.Message(1, id.ToArray());
        var configuration = new ProtoWriter();
        configuration.Message(1, slotComponent.ToArray());
        var slot = new ProtoWriter();
        slot.Message(2, configuration.ToArray());
        var layout = new ProtoWriter();
        layout.Message(1, slot.ToArray());
        var parse = typeof(ShipSkinrSequencingGateway).GetMethod("SequenceComponents",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        foreach (var infinite in new[] { false, true })
        {
            var kind = new ProtoWriter();
            kind.Message(1, component.ToArray());
            if (infinite) kind.Bool(2, true);
            else kind.Uint(3, 7);
            var request = new ProtoWriter();
            request.Message(4, kind.ToArray());
            var needs = Assert.IsAssignableFrom<System.Collections.IDictionary>(
                parse.Invoke(gateway, [request.ToArray(), (ReadOnlyMemory<byte>)layout.ToArray(), 7L]));
            var need = needs[42];
            Assert.NotNull(need);
            Assert.Equal(infinite, (bool)need.GetType().GetProperty("Infinite")!.GetValue(need)!);
        }
    }

    [PgFact]
    public async Task Owned_component_identifiers_and_license_attributes_match_the_client_descriptors()
    {
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "skin_components_" + Guid.NewGuid().ToString("N");
        try
        {
            await PgShipSkinrStore.MigrateAsync(source, schema);
            var store = new PgShipSkinrStore(source, schema);
            await using var seed = source.CreateCommand(store.Q("""
                INSERT INTO {schema}.skinr_component_licenses
                    (character_id, component_id, finite_uses, infinite, first_acquired_ms, updated_ms)
                VALUES (20, 42, 7, true, 12000, 12000)
                """));
            await seed.ExecuteNonQueryAsync();
            var components = new Dictionary<int, ShipSkinrCatalog.Component>
            {
                [42] = new(42, 1, 1, 1, 0, 0, new Dictionary<int, int>(), new HashSet<int>(), true),
            };
            var catalog = (ShipSkinrCatalog)Activator.CreateInstance(typeof(ShipSkinrCatalog),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null,
                [components, new Dictionary<int, IReadOnlySet<int>>(), new Dictionary<int, IReadOnlySet<int>>(),
                    new Dictionary<int, int>(), new Dictionary<int, int>(), new Dictionary<int, IReadOnlyDictionary<int, int>>()], null)!;
            var gateway = new ShipSkinrSequencingGateway(source, store, catalog, null!, new Dictionary<string, int>(), null!, schema,
                null!, null!, new NoticeHub(), new CharacterSessions(), null);
            const string api = "eve_public.cosmetic.ship.skin.thirdparty.component.license.";
            var owned = await gateway.Handlers()[api + "api.GetOwnedRequest"](Request([]), CancellationToken.None);
            Assert.Equal(200u, owned.StatusCode);
            foreach (var field in new[] { 1, 2 })
            {
                var identifier = Assert.Single(Fields(owned.Payload, field)).Bytes;
                Assert.Equal(20UL, Scalar(Message(identifier, 1), 1));
                Assert.Equal(42UL, Scalar(Message(Message(identifier, 2), 1), 1));
            }

            var character = new ProtoWriter();
            character.Uint(1, 20);
            var componentId = new ProtoWriter();
            componentId.Uint(1, 42);
            var component = new ProtoWriter();
            component.Message(1, componentId.ToArray());
            var licenseId = new ProtoWriter();
            licenseId.Message(1, character.ToArray());
            licenseId.Message(2, component.ToArray());
            var payload = new ProtoWriter();
            payload.Message(1, licenseId.ToArray());
            var finite = await gateway.Handlers()[api + "finite.api.GetRequest"](Request(payload.ToArray()), CancellationToken.None);
            Assert.Equal(200u, finite.StatusCode);
            var finiteAttributes = Message(finite.Payload, 1);
            Assert.Equal(12UL, Scalar(Message(finiteAttributes, 1), 1));
            Assert.Equal(7UL, Scalar(finiteAttributes, 2));
            var infinite = await gateway.Handlers()[api + "infinite.api.GetRequest"](Request(payload.ToArray()), CancellationToken.None);
            Assert.Equal(200u, infinite.StatusCode);
            Assert.Equal(12UL, Scalar(Message(Message(infinite.Payload, 1), 1), 1));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA {Sql.QuoteSchema(schema)} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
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
