using System.Globalization;
using Eve.GameStore;
using Eve.Host.Persistence;
using Eve.Host.PublicGateway;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Npgsql;

namespace Eve.Host.Tests;

[Collection("host-composition")]
public sealed class ShipSkinrNoticeDeliveryTests
{
    [PgFact]
    public async Task Applying_and_clearing_an_owned_first_party_skin_publishes_the_saved_ship_state()
    {
        const string api = "eve_public.cosmetic.ship.api.";
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync();
        var character = await rig.CreateCharacterAsync();
        var catalog = await ShipCosmeticsCatalog.LoadAsync(new Eve.Sde.SdeReader(rig.Source));
        var skin = catalog.Skins.Values.First(entry => entry.ShipTypeIds.Count > 0);
        var items = new PgItemStore(rig.Source, rig.InventorySchema);
        var shipIds = new long[2];
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var hull = new NewItem(skin.ShipTypeIds.Min(), character, rig.Station, 4, 1, true);
            shipIds[0] = await items.CreateAsync(connection, transaction, hull);
            await using var sequence = new NpgsqlCommand($"SELECT setval('{rig.InventorySchema}.item_ids', {int.MaxValue})", connection, transaction);
            await sequence.ExecuteNonQueryAsync();
            shipIds[1] = await items.CreateAsync(connection, transaction, hull);
            await transaction.CommitAsync();
        }
        Assert.True(shipIds[1] > int.MaxValue);

        var staff = new ClientSession { UserId = 1, CharacterId = character };
        staff.Set("accountRole", new PyLong(GameMasterRoles.Gml));
        var service = Assert.IsType<ShipCosmeticsMgrRpcService>(rig.Registry.Lookup("shipCosmeticsMgr"));
        await service.CallAsync(new ServiceCall
        {
            Method = "GiveSkin", Session = staff, Args = [new PyInt(skin.SkinId)],
        });
        var session = new ClientSession { UserId = 1, CharacterId = character };
        var subscriber = rig.Gateway.Notices.Subscribe(account: 1);
        var otherCharacter = rig.Gateway.Notices.Subscribe(account: 1);
        otherCharacter.Character = character + 2;
        var other = rig.Gateway.Notices.Subscribe(account: 2);
        other.Character = character + 1;
        await using var persistence = new PersistenceStore(rig.Source, rig.GameStoreSchema);

        foreach (var (shipId, skinId) in shipIds.SelectMany(id => new[] { (id, (long)skin.SkinId), (id, 0L) }))
        {
            var ship = new ProtoWriter();
            ship.Uint(1, (ulong)shipId);
            var payload = new ProtoWriter();
            payload.Message(1, ship.ToArray());
            var request = new GatewayRequest([], GatewayEnvelope.TypeUrlPrefix + api + "GetRequest", payload.ToArray(), character);
            Assert.IsType<PyNone>(await service.CallAsync(new ServiceCall
            {
                Method = "ApplySkinToShip", Session = session,
                Args = [new PyLong(shipId), skinId > 0 ? new PyInt(skinId) : PyNone.Instance],
            }));
            var response = await rig.Gateway.Handlers[api + "GetRequest"](request, CancellationToken.None);
            Assert.Equal(200u, response.StatusCode);
            Assert.Equal(api + "GetResponse", response.ResponseTypeName);
            var state = Message(response.Payload, 1);
            Assert.Equal((ulong)character, Scalar(Message(state, 1), 1));
            Assert.Equal((ulong)shipId, Scalar(Message(state, 2), 1));
            var activeSkin = Message(state, 3);
            if (skinId > 0)
                Assert.Equal((ulong)skinId, Scalar(Message(Message(activeSkin, 1), 1), 1));
            else
                Assert.Equal(1UL, Scalar(activeSkin, 3));

            Assert.True(subscriber.Frames.Reader.TryRead(out var frame));
            Assert.Equal(api + "SetNotice", NoticeType(frame));
            Assert.Equal((ulong)character, NoticeCharacter(frame));
            Assert.Equal(response.Payload, NoticePayload(frame).ToArray());
            Assert.False(other.Frames.Reader.TryRead(out _));
            Assert.False(otherCharacter.Frames.Reader.TryRead(out _));

            var persisted = await persistence.LoadTableAsync("shipCosmetics");
            var row = Assert.IsType<System.Text.Json.Nodes.JsonObject>(
                persisted["ships"]?[shipId.ToString(CultureInfo.InvariantCulture)]);
            Assert.Equal(skinId > 0 ? (long?)skinId : null, row["skinID"]?.GetValue<long>());
        }
    }

    [PgFact]
    public async Task Custom_skin_receipt_and_appearance_survive_without_a_cache_flush()
    {
        const long character = 20;
        const string hex = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var skinSchema = "skin_atomic_" + suffix;
        var itemSchema = "skin_items_" + suffix;
        var gameSchema = "skin_game_" + suffix;
        try
        {
            await PgShipSkinrStore.MigrateAsync(source, skinSchema);
            await PgItemStore.MigrateAsync(source, itemSchema);
            await using var persistence = new PersistenceStore(source, gameSchema);
            await persistence.EnsureSchemaAsync();
            await using var owner = await OwnerSession.StartAsync(persistence, PersistenceRoles.World, "skin-atomic");
            await using var cache = new GameStoreCache(persistence, owner,
                new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World, FlushDelay = TimeSpan.FromHours(1) });
            await cache.RecoverAsync();
            await cache.LoadAsync("shipCosmetics");
            var items = new PgItemStore(source, itemSchema);
            long shipId;
            await using (var connection = await source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                shipId = await items.CreateAsync(connection, transaction, new NewItem(100, character, 600, 4, 1, true));
                await transaction.CommitAsync();
            }
            var hull = new ProtoWriter(); hull.Uint(1, 100);
            var layout = new ProtoWriter(); layout.Message(2, hull.ToArray());
            var store = new PgShipSkinrStore(source, skinSchema);
            await using (var seed = source.CreateCommand(store.Q("""
                INSERT INTO {schema}.skinr_ship_licenses
                    (character_id, skin_hex, ship_type_id, layout, editor_configurations, name, line_name,
                     activated, first_acquired_ms, updated_ms)
                VALUES (20, $1, 100, $2, ''::bytea, 'Fixture', '', true, 1000, 1000)
                """)))
            {
                seed.Parameters.Add(new NpgsqlParameter { Value = hex });
                seed.Parameters.Add(new NpgsqlParameter { Value = layout.ToArray() });
                await seed.ExecuteNonQueryAsync();
            }
            var catalog = (ShipSkinrCatalog)Activator.CreateInstance(typeof(ShipSkinrCatalog),
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null,
                [new Dictionary<int, ShipSkinrCatalog.Component>(), new Dictionary<int, IReadOnlySet<int>> { [100] = new HashSet<int>() },
                    new Dictionary<int, IReadOnlySet<int>>(), new Dictionary<int, int> { [100] = 200 }, new Dictionary<int, int>(),
                    new Dictionary<int, IReadOnlyDictionary<int, int>> { [200] = new Dictionary<int, int> { [1] = 0 } }], null)!;
            var pilot = new ClientSession { UserId = 1, CharacterId = character };
            pilot.Set("stationid", new PyLong(600));
            var sessions = new CharacterSessions(); sessions.Enter(character, pilot);
            var notices = new NoticeHub();
            var stream = notices.Subscribe(1); stream.Character = character;
            var gateway = new ShipSkinrSequencingGateway(source, store, catalog, null!, new Dictionary<string, int>(), items, itemSchema,
                null!, null!, notices, sessions, cache, cosmeticsStore: persistence, cosmeticsOwner: owner);
            var characterId = new ProtoWriter(); characterId.Uint(1, character);
            var skin = new ProtoWriter(); skin.String(1, hex);
            var license = new ProtoWriter(); license.Message(1, characterId.ToArray()); license.Message(2, skin.ToArray());
            var ship = new ProtoWriter(); ship.Uint(1, (ulong)shipId);
            var payload = new ProtoWriter(); payload.Message(1, license.ToArray()); payload.Message(2, ship.ToArray());
            var id = Guid.NewGuid().ToByteArray(bigEndian: true);
            const string api = "eve_public.cosmetic.ship.skin.thirdparty.license.api.";
            var request = new GatewayRequest(id, GatewayEnvelope.TypeUrlPrefix + api + "ApplyRequest", payload.ToArray(), character);
            var applied = await gateway.Handlers()[api + "ApplyRequest"](request, CancellationToken.None);
            Assert.Equal(200u, applied.StatusCode);
            Assert.True(stream.Frames.Reader.TryRead(out var frame));
            Assert.Equal("eve_public.cosmetic.ship.api.SetNotice", NoticeType(frame));
            var state = Message(NoticePayload(frame), 1);
            Assert.Equal(layout.ToArray(), Message(Message(Message(state, 3), 2), 2).ToArray());
            var persisted = await persistence.ReadGroupEntityAsync("shipCosmetics", "ships", shipId.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(hex, persisted?["skinHex"]?.GetValue<string>());
            await using var restarted = new GameStoreCache(persistence, owner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
            await restarted.LoadAsync("shipCosmetics");
            Assert.Equal(hex, restarted.Read("shipCosmetics", $"/ships/{shipId}").Data?["skinHex"]?.GetValue<string>());
            var restartedGateway = new ShipSkinrSequencingGateway(source, store, catalog, null!, new Dictionary<string, int>(),
                items, itemSchema, null!, null!, notices, sessions, restarted);
            await restartedGateway.LoadVisibleLayoutsAsync();
            var viewer = new ClientSession { UserId = 2, CharacterId = 21 };
            var viewerStream = notices.Subscribe(2);
            viewerStream.Character = 21;
            restartedGateway.PrimeVisibleShip(viewer, shipId);
            Assert.True(viewerStream.Frames.Reader.TryRead(out var visibilityFrame));
            Assert.Equal("eve_public.cosmetic.ship.api.SetNotice", NoticeType(visibilityFrame));
            Assert.Equal(NoticePayload(frame).ToArray(), NoticePayload(visibilityFrame).ToArray());
            Assert.False(stream.Frames.Reader.TryRead(out _));
            Assert.Equal(200u, (await gateway.Handlers()[api + "ApplyRequest"](request, CancellationToken.None)).StatusCode);
            var unapply = new GatewayRequest(Guid.NewGuid().ToByteArray(bigEndian: true), GatewayEnvelope.TypeUrlPrefix + api + "UnapplyRequest", payload.ToArray(), character);
            Assert.Equal(200u, (await gateway.Handlers()[api + "UnapplyRequest"](unapply, CancellationToken.None)).StatusCode);
            var cleared = await persistence.ReadGroupEntityAsync("shipCosmetics", "ships", shipId.ToString(CultureInfo.InvariantCulture));
            Assert.Null(cleared?["skinHex"]);
            Assert.Equal(200u, (await gateway.Handlers()[api + "UnapplyRequest"](unapply, CancellationToken.None)).StatusCode);
            var firstParty = new ShipCosmeticsMgrRpcService(cache, items: items);
            var anotherApply = new GatewayRequest(Guid.NewGuid().ToByteArray(bigEndian: true), GatewayEnvelope.TypeUrlPrefix + api + "ApplyRequest", payload.ToArray(), character);
            var customTask = gateway.Handlers()[api + "ApplyRequest"](anotherApply, CancellationToken.None);
            var firstPartyTask = firstParty.CallAsync(new ServiceCall
            {
                Method = "ApplySkinToShip", Session = pilot, Args = [new PyLong(shipId), PyNone.Instance],
            }).AsTask();
            await Task.WhenAll(customTask, firstPartyTask);
            Assert.Equal(200u, (await customTask).StatusCode);
            var finalSaved = await persistence.ReadGroupEntityAsync("shipCosmetics", "ships", shipId.ToString(CultureInfo.InvariantCulture));
            var finalCached = cache.Read("shipCosmetics", $"/ships/{shipId}").Data;
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(finalSaved, finalCached));
        }
        finally
        {
            foreach (var schema in new[] { skinSchema, itemSchema, gameSchema })
            {
                await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {Eve.Data.Sql.QuoteSchema(schema)} CASCADE");
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task Custom_skin_state_is_published_only_to_the_pilot_and_visible_observers()
    {
        var notices = new NoticeHub();
        var connected = new ConnectedSessions();
        var pilot = new ClientSession { UserId = 1, CharacterId = 20 };
        pilot.Set("shipid", new PyLong(100));
        var observer = new ClientSession { UserId = 2, CharacterId = 21 };
        var distant = new ClientSession { UserId = 3, CharacterId = 22 };
        connected.Add(pilot);
        connected.Add(observer);
        connected.Add(distant);
        var ownerStream = notices.Subscribe(1); ownerStream.Character = 20;
        var observerStream = notices.Subscribe(2); observerStream.Character = 21;
        var distantStream = notices.Subscribe(3); distantStream.Character = 22;
        var layout = new byte[] { 8, 1 };
        await ShipSkinrSequencingGateway.PublishShipSkinStateAsync(notices, connected, pilot, 20, 100,
            new string('a', 64), layout, (_, _) => Task.FromResult<Func<ClientSession, bool>>(session => ReferenceEquals(session, observer)), CancellationToken.None);
        Assert.True(ownerStream.Frames.Reader.TryRead(out var ownerFrame));
        Assert.True(observerStream.Frames.Reader.TryRead(out var observerFrame));
        Assert.False(distantStream.Frames.Reader.TryRead(out _));
        Assert.Equal("eve_public.cosmetic.ship.api.SetNotice", NoticeType(ownerFrame));
        Assert.Equal(NoticePayload(ownerFrame).ToArray(), NoticePayload(observerFrame).ToArray());
        var state = Message(NoticePayload(ownerFrame), 1);
        Assert.Equal(100UL, Scalar(Message(state, 2), 1));
        Assert.Equal(layout, Message(Message(Message(state, 3), 2), 2).ToArray());
        await ShipSkinrSequencingGateway.PublishShipSkinStateAsync(notices, connected, pilot, 20, 100,
            null, null, (_, _) => Task.FromResult<Func<ClientSession, bool>>(session => ReferenceEquals(session, observer)), CancellationToken.None);
        Assert.True(ownerStream.Frames.Reader.TryRead(out var cleared));
        Assert.True(observerStream.Frames.Reader.TryRead(out _));
        Assert.Equal(1UL, Scalar(Message(Message(NoticePayload(cleared), 1), 3), 3));
    }

    [Fact]
    public async Task Sequencing_response_is_written_before_its_start_follow_up()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        var observed = false;
        await PublicGatewayServer.WriteAnswerAsync(pipe.Writer, [1, 2, 3], () =>
        {
            observed = pipe.Reader.TryRead(out var result) && result.Buffer.Length > 0;
            if (observed) pipe.Reader.AdvanceTo(result.Buffer.End);
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.True(observed);
        await pipe.Reader.CompleteAsync();
        await pipe.Writer.CompleteAsync();
    }

    [PgFact]
    public async Task Sequencing_start_migration_preserves_existing_pending_jobs()
    {
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        var schema = "skin_upgrade_" + Guid.NewGuid().ToString("N");
        var job = Guid.NewGuid();
        try
        {
            await Eve.Data.Migrations.ApplyAsync(source, schema, PgShipSkinrStore.MigrationSet().Where(migration => !migration.Name.StartsWith("0005_", StringComparison.Ordinal)).ToArray());
            await using (var insert = source.CreateCommand($"""
                INSERT INTO {Eve.Data.Sql.QuoteSchema(schema)}.skinr_sequencing_jobs
                    (job_id, character_id, request_id, request_fingerprint, skin_hex, name, line_name, ship_type_id,
                     tier, licenses, plex_cost, due_ms, state, layout, editor_configurations, created_ms)
                VALUES ($1, 20, $2, 'fixture', $3, 'Fixture', '', 100, 1, 1, 1, 8000, 'pending', ''::bytea, ''::bytea, 2000)
                """))
            {
                insert.Parameters.Add(new NpgsqlParameter { Value = job });
                insert.Parameters.Add(new NpgsqlParameter { Value = Guid.NewGuid() });
                insert.Parameters.Add(new NpgsqlParameter { Value = new string('a', 64) });
                await insert.ExecuteNonQueryAsync();
            }
            await PgShipSkinrStore.MigrateAsync(source, schema);
            await using var query = source.CreateCommand($"SELECT state, started_ms, due_ms, licenses FROM {Eve.Data.Sql.QuoteSchema(schema)}.skinr_sequencing_jobs WHERE job_id = $1");
            query.Parameters.Add(new NpgsqlParameter { Value = job });
            await using var row = await query.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal("running", row.GetString(0));
            Assert.Equal(2000L, row.GetInt64(1));
            Assert.Equal(8000L, row.GetInt64(2));
            Assert.Equal(1, row.GetInt32(3));
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {Eve.Data.Sql.QuoteSchema(schema)} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PgFact]
    public async Task Sequencing_start_is_persisted_and_announced_after_the_pending_response()
    {
        const long now = 1_800_000_000_000;
        const long character = 90_000_001;
        var jobId = Guid.NewGuid();
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync(nowUnixMs: now);
        // The background runner could claim the start or notice before the subscriber exists,
        // or while the explicit RunDueAsync calls are contending for the same jobs. With the
        // manual clock held at now, an early delivery attempt would wait for a future retry.
        await rig.Scheduler.StopAsync();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var insert = new NpgsqlCommand($"""
                INSERT INTO {rig.SkinrSchema}.skinr_sequencing_jobs
                    (job_id, character_id, request_id, request_fingerprint, skin_hex, name, line_name,
                     ship_type_id, tier, licenses, plex_cost, due_ms, state, layout, editor_configurations, created_ms)
                VALUES ($1, $2, $3, 'fixture', $4, 'Fixture', '', 587, 1, 1, 1, $5, 'pending', ''::bytea, ''::bytea, $6)
                """, connection, transaction);
            insert.Parameters.Add(new NpgsqlParameter { Value = jobId });
            insert.Parameters.Add(new NpgsqlParameter { Value = character });
            insert.Parameters.Add(new NpgsqlParameter { Value = Guid.NewGuid() });
            insert.Parameters.Add(new NpgsqlParameter { Value = new string('a', 64) });
            insert.Parameters.Add(new NpgsqlParameter { Value = now + 60_000 });
            insert.Parameters.Add(new NpgsqlParameter { Value = now });
            await insert.ExecuteNonQueryAsync();
            await rig.Scheduler.ScheduleAsync(connection, transaction, new Eve.Scheduler.JobSpec(ShipSkinrSequenceJobs.StartKind, now)
            { Key = jobId.ToString("N"), OnDuplicate = Eve.Scheduler.OnDuplicate.Keep });
            await transaction.CommitAsync();
        }
        var subscriber = rig.Gateway.Notices.Subscribe(1); subscriber.Character = character;
        Assert.False(subscriber.Frames.Reader.TryPeek(out _));
        var sequenceKey = jobId.ToString("N");
        Assert.True(await rig.Scheduler.RunNowAsync(ShipSkinrSequenceJobs.StartKind, sequenceKey));
        Assert.Null(await rig.Scheduler.FindAsync(ShipSkinrSequenceJobs.StartKind, sequenceKey));
        var completion = await rig.Scheduler.FindAsync(ShipSkinrSequenceJobs.Kind, sequenceKey);
        Assert.NotNull(completion);
        Assert.Equal(now + 60_000, completion.RunAtMs);
        Assert.False(subscriber.Frames.Reader.TryPeek(out _));
        Assert.True(await rig.Scheduler.RunNowAsync(GatewayNoticeDelivery.Kind, $"skinr:{jobId:N}:started"));
        Assert.True(subscriber.Frames.Reader.TryRead(out var frame));
        Assert.Equal("eve_public.cosmetic.ship.skin.thirdparty.sequencing.job.api.StartedNotice", NoticeType(frame));
        Assert.Equal(jobId.ToByteArray(bigEndian: true), Message(Message(NoticePayload(frame), 1), 1).ToArray());
        await rig.RestartAsync();
        await using var verify = rig.Source.CreateCommand($"SELECT state, started_ms, due_ms FROM {rig.SkinrSchema}.skinr_sequencing_jobs WHERE job_id = $1");
        verify.Parameters.Add(new NpgsqlParameter { Value = jobId });
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("running", reader.GetString(0));
        Assert.Equal(now, reader.GetInt64(1));
        Assert.Equal(now + 60_000, reader.GetInt64(2));
    }

    [PgFact]
    public async Task Completion_notices_survive_a_restart_before_the_stream_writes_the_queued_frames()
    {
        const long now = 1_800_000_000_000;
        const long characterId = 90_000_001;
        const string skinHex = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await using var rig = await CharacterHostTests.CharacterHostRig.CreateAsync(nowUnixMs: now);
        var jobId = Guid.NewGuid();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var insert = new NpgsqlCommand($"""
                INSERT INTO {rig.SkinrSchema}.skinr_sequencing_jobs
                    (job_id, character_id, request_id, request_fingerprint, skin_hex, name, line_name,
                     ship_type_id, tier, licenses, plex_cost, due_ms, state, layout,
                     editor_configurations, created_ms)
                VALUES ($1, $2, $3, 'test', $4, 'Test skin', 'Test line', 587, 1, 2, 1, $5,
                        'pending', '\x'::bytea, '\x'::bytea, $5)
                """, connection, transaction);
            insert.Parameters.Add(new NpgsqlParameter { Value = jobId });
            insert.Parameters.Add(new NpgsqlParameter { Value = characterId });
            insert.Parameters.Add(new NpgsqlParameter { Value = Guid.NewGuid() });
            insert.Parameters.Add(new NpgsqlParameter { Value = skinHex });
            insert.Parameters.Add(new NpgsqlParameter { Value = now });
            await insert.ExecuteNonQueryAsync();
            await rig.Scheduler.ScheduleAsync(connection, transaction,
                new Eve.Scheduler.JobSpec(ShipSkinrSequenceJobs.Kind, now)
                {
                    Key = jobId.ToString("N"),
                    OnDuplicate = Eve.Scheduler.OnDuplicate.Keep,
                });
            await transaction.CommitAsync();
        }

        // The Host's registered sequence handler performs the state change and publishes
        // its completion event. The event subscriber stores both ordered gateway notices.
        await rig.Scheduler.RunDueAsync();
        await rig.Events.PumpAsync();
        await rig.Scheduler.RunDueAsync();

        await using (var verify = await rig.Source.OpenConnectionAsync())
        {
            await using var job = new NpgsqlCommand(
                $"SELECT state, completed_ms FROM {rig.SkinrSchema}.skinr_sequencing_jobs WHERE job_id = $1", verify);
            job.Parameters.Add(new NpgsqlParameter { Value = jobId });
            await using var row = await job.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal("completed", row.GetString(0));
            Assert.Equal(now, row.GetInt64(1));
            await row.DisposeAsync();

            await using var license = new NpgsqlCommand(
                $"SELECT unactivated FROM {rig.SkinrSchema}.skinr_ship_licenses WHERE character_id = $1 AND skin_hex = $2", verify);
            license.Parameters.Add(new NpgsqlParameter { Value = characterId });
            license.Parameters.Add(new NpgsqlParameter { Value = skinHex });
            Assert.Equal(2L, await license.ExecuteScalarAsync());
        }

        // Let the real Host scheduler observe that no recipient stream exists. Its two
        // persistent notice jobs must remain pending for a later reconnect.
        await rig.Scheduler.RunDueAsync();
        await rig.RestartAsync();
        rig.AdvanceTo(now + 5_000);

        // The first recipient connects, but the process stops before its stream loop writes
        // either queued frame. A persisted delivery must still be retried after this restart.
        var interrupted = rig.Gateway.Notices.Subscribe(account: 900_000_001);
        interrupted.Character = characterId;
        await rig.Scheduler.RunDueAsync();
        Assert.True(interrupted.Frames.Reader.TryPeek(out _));
        rig.Gateway.Notices.Unsubscribe(interrupted);
        await rig.RestartAsync();
        rig.AdvanceTo(now + 10_000);

        var subscriber = rig.Gateway.Notices.Subscribe(account: 900_000_001);
        subscriber.Character = characterId;
        await rig.Scheduler.RunDueAsync();
        var completedFrame = await subscriber.Frames.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        var licenseFrame = await subscriber.Frames.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        rig.Gateway.Notices.Acknowledge(subscriber, completedFrame);
        rig.Gateway.Notices.Acknowledge(subscriber, licenseFrame);

        Assert.Equal("eve_public.cosmetic.ship.skin.thirdparty.sequencing.job.api.CompletedNotice", NoticeType(completedFrame));
        Assert.Equal("eve_public.cosmetic.ship.skin.thirdparty.license.api.UpdatedNotice", NoticeType(licenseFrame));
        Assert.Equal(characterId, checked((long)NoticeCharacter(completedFrame)));
        Assert.Equal(characterId, checked((long)NoticeCharacter(licenseFrame)));
        var completedPayload = NoticePayload(completedFrame);
        Assert.Equal(jobId.ToByteArray(bigEndian: true),
            Message(Message(completedPayload, 1), 1).ToArray());
        var licensePayload = NoticePayload(licenseFrame);
        Assert.Equal(characterId, checked((long)LicenseCharacter(licensePayload)));
        Assert.Equal(skinHex, LicenseSkin(licensePayload));
        Assert.Equal(2UL, Scalar(Message(licensePayload, 2), 2));
        Assert.Equal(0UL, ScalarOrDefault(Message(licensePayload, 3), 2));
        rig.AdvanceTo(now + 15_000);
        await rig.Scheduler.RunDueAsync();
        Assert.False(subscriber.Frames.Reader.TryRead(out _));
        rig.Gateway.Notices.Unsubscribe(subscriber);
    }

    private static string NoticeType(byte[] frame)
    {
        var message = GatewayEnvelope.TakeFrames(frame.ToList()).Single();
        var any = Message(message, 5);
        return System.Text.Encoding.UTF8.GetString(Message(any, 1).Span)[GatewayEnvelope.TypeUrlPrefix.Length..];
    }

    private static ReadOnlyMemory<byte> NoticePayload(byte[] frame)
    {
        var message = GatewayEnvelope.TakeFrames(frame.ToList()).Single();
        return Message(Message(message, 5), 2);
    }

    private static ulong NoticeCharacter(byte[] frame) =>
        Scalar(Message(GatewayEnvelope.TakeFrames(frame.ToList()).Single(), 6), 4);

    private static ulong LicenseCharacter(ReadOnlyMemory<byte> payload)
    {
        var identifier = Message(payload, 1);
        var character = Message(identifier, 1);
        return ProtoReader.Fields(character).Single(field => field.Number == 1 && field.WireType == 0).Scalar;
    }

    private static string LicenseSkin(ReadOnlyMemory<byte> payload)
    {
        var identifier = Message(payload, 1);
        var skin = Message(identifier, 2);
        return System.Text.Encoding.UTF8.GetString(Message(skin, 1).Span);
    }

    private static ulong Scalar(ReadOnlyMemory<byte> payload, int number) =>
        Assert.Single(ProtoReader.Fields(payload), field => field.Number == number && field.WireType == 0).Scalar;

    private static ulong ScalarOrDefault(ReadOnlyMemory<byte> payload, int number) =>
        ProtoReader.Fields(payload).Where(field => field.Number == number && field.WireType == 0)
            .Select(field => field.Scalar).DefaultIfEmpty().Single();

    private static ReadOnlyMemory<byte> Message(ReadOnlyMemory<byte> payload, int number) =>
        Assert.Single(ProtoReader.Fields(payload), field => field.Number == number && field.WireType == 2).Bytes;
}
