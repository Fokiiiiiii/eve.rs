using System.Text.Json.Nodes;
using Eve.Crimewatch;
using Eve.Data;
using Eve.Events;
using Eve.GameStore;
using Eve.Host;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Crimewatch;
using Npgsql;

namespace Eve.Host.Tests;

public sealed partial class CrimewatchKillRightHostTests
{
    [PgFact]
    public async Task A_new_kill_right_publishes_one_atomic_creation_event_then_persists_the_earned_notification()
    {
        const long createdAt = 1_900_000_000_000;
        var now = createdAt;
        const long owner = 92_000_001;
        const long target = 92_000_002;
        const long solarSystem = 30_000_142;
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var crimewatchSchema = "cwce_" + suffix;
        var eventSchema = "evce_" + suffix;
        var schedulerSchema = "scce_" + suffix;
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await PgCrimewatchStore.MigrateAsync(source, crimewatchSchema);
        await DurableScheduler.MigrateAsync(source, schedulerSchema);
        await EventBus.MigrateAsync(source, eventSchema);
        await using var scheduler = new DurableScheduler(source, () => now, new SchedulerOptions { Concurrency = 1 }, schedulerSchema);
        var events = new EventBus(source, scheduler, new EventBusOptions { PollMs = 5 }, eventSchema);
        var liveOrder = new List<string>();
        var liveNotificationIds = new List<long>();
        var mailSchema = "mail_" + suffix;
        await using var mailStore = new PersistenceStore(source, mailSchema);
        await mailStore.EnsureSchemaAsync();
        var mailOwner = await OwnerSession.StartAsync(mailStore, "world", $"right-{suffix}",
            new AcquireOptions(LeaseMs: 600_000), renewEvery: TimeSpan.FromHours(1));
        var cache = new GameStoreCache(mailStore, mailOwner, new GameStoreCacheOptions { ProcessRole = PersistenceRoles.World });
        await mailStore.LoadTableAsync("notifications", createIfMissing: true);
        await cache.LoadAsync("notifications");
        var mail = new Eve.Host.Persistence.Mail.PersistenceTransactionMailbox(
            source, mailStore, cache, mailOwner, new SemaphoreSlim(1, 1), () => now,
            (recipientId, arguments) =>
            {
                liveNotificationIds.Add(Assert.IsType<PyInt>(arguments[0]).Value);
                liveOrder.Add($"mail:{recipientId}:OnNotificationReceived");
                throw new InvalidOperationException("injected live notification failure after persistence");
            });
        var sessions = new CharacterSessions();
        var ownerSink = new NotificationSink(name => liveOrder.Add($"client:{owner}:{name}"));
        var targetSink = new NotificationSink(name => liveOrder.Add($"client:{target}:{name}"));
        sessions.Enter(owner, new ClientSession(ownerSink) { CharacterId = owner, SessionId = owner });
        sessions.Enter(target, new ClientSession(targetSink) { CharacterId = target, SessionId = target });
        CrimewatchKillRightEvents.Subscribe(events, mail, sessions);

        try
        {
            Assert.Equal(0, (await events.PumpAsync()).Delivered);
            var store = new PgCrimewatchStore(source, crimewatchSchema);
            var request = new KillRightGrantRequest(owner, target, solarSystem, now);
            var rightId = await CrimewatchKillRightEvents.CreateAndPublishAsync(source, store, events, request, CancellationToken.None);
            Assert.NotNull(rightId);
            Assert.Null(await CrimewatchKillRightEvents.CreateAndPublishAsync(source, store, events, request, CancellationToken.None));
            Assert.Empty(liveOrder);

            var firstDelivery = await events.PumpAsync();
            Assert.Equal(1, firstDelivery.Delivered);
            Assert.Null(firstDelivery.RetryAtMs);
            now += 1_000;
            Assert.Equal(0, (await events.PumpAsync()).Delivered);

            var right = Assert.Single(await store.KillRightsOfAsync(owner));
            Assert.Equal(createdAt + PgCrimewatchStore.KillRightLifetimeMs, right.ExpiresAtUnixMs);
            var committed = await mailStore.LoadTableAsync("notifications", createIfMissing: false);
            var persisted = committed["boxes"]![owner.ToString()]!["byID"]!.AsObject();
            var notification = Assert.Single(persisted.Select(pair => pair.Value).OfType<JsonObject>());
            Assert.Equal(KillRightNotificationTypes.Earned, notification["typeID"]!.GetValue<int>());
            Assert.Equal(KillRightNotificationTypes.MiscGroup, notification["groupID"]!.GetValue<int>());
            Assert.Equal(target, notification["senderID"]!.GetValue<long>());
            Assert.Equal(owner, notification["receiverID"]!.GetValue<long>());
            Assert.Equal($"kill-right-earned:{rightId}", notification["idempotencyKey"]!.GetValue<string>());
            Assert.Equal(target, notification["data"]!["charID"]!.GetValue<long>());

            Assert.Equal([
                $"client:{owner}:OnKillRightCreated",
                $"client:{target}:OnKillRightCreated",
                $"mail:{owner}:OnNotificationReceived",
            ], liveOrder);
            Assert.Equal(notification["notificationID"]!.GetValue<long>(), Assert.Single(liveNotificationIds));
            PyValue[] expectedCreatedArgs =
            [
                InventoryWire.Id(rightId!.Value),
                InventoryWire.Id(owner),
                InventoryWire.Id(target),
                new PyLong(Py.FileTimeFromUnixMs(right.ExpiresAtUnixMs)),
            ];
            foreach (var sink in new[] { ownerSink, targetSink })
            {
                var notes = NotificationsOf(sink);
                Assert.Single(notes);
                Assert.All(notes, note =>
                {
                    Assert.Equal("OnKillRightCreated", note.Name);
                    Assert.Equal("charid", note.IdType);
                    Assert.Equal(expectedCreatedArgs, note.Arguments);
                });
            }
        }
        finally
        {
            await cache.DisposeAsync();
            await mailOwner.DisposeAsync();
            await using var connection = await source.OpenConnectionAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS {crimewatchSchema} CASCADE; DROP SCHEMA IF EXISTS {eventSchema} CASCADE; DROP SCHEMA IF EXISTS {schedulerSchema} CASCADE; DROP SCHEMA IF EXISTS {mailSchema} CASCADE",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
