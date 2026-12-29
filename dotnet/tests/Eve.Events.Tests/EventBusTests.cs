using Eve.Data;
using Eve.Scheduler;

namespace Eve.Events.Tests;

public class EventBusTests
{
    private sealed record Killed(long Ship, int Type);

    private sealed class DelayedFailureException : Exception
    {
        private readonly TaskCompletionSource<bool> _messageRead;
        private readonly ManualResetEventSlim _release;

        public DelayedFailureException(TaskCompletionSource<bool> messageRead, ManualResetEventSlim release)
        {
            _messageRead = messageRead;
            _release = release;
        }

        public override string Message
        {
            get
            {
                _messageRead.TrySetResult(true);
                _release.Wait();
                return "delayed failure";
            }
        }
    }

    private static DomainEventHandler Collect(List<string> into) => (ctx, _) => { into.Add(ctx.Event.Topic + ":" + ctx.Event.Key); return Task.CompletedTask; };

    [PgFact]
    public async Task A_handler_that_waits_holds_up_only_its_own_lane()
    {
        await using var rig = await Rig.Create();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var game = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Bus.Subscribe("slow", ["tick"], async (_, _) => { entered.TrySetResult(); await release.Task; slow.TrySetResult(); }, lane: "mod:slow");
        rig.Bus.Subscribe("game", ["tick"], (_, _) => { game.TrySetResult(); return Task.CompletedTask; });
        await rig.Bus.StartAsync();
        try
        {
            await rig.Bus.PublishAsync("tick", null);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await game.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(slow.Task.IsCompleted);

            // a lane that comes after the start is served as well
            rig.Bus.Subscribe("late", ["tick"], (_, _) => { late.TrySetResult(); return Task.CompletedTask; }, StartAt.Beginning, "mod:late");
            await late.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            release.SetResult();
        }
        await slow.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await rig.Bus.StopAsync();
    }

    [PgFact]
    public async Task Pending_entity_lookup_matches_nested_and_direct_ship_ids_only()
    {
        await using var rig = await Rig.Create();
        rig.Bus.Subscribe("settle", ["space.npc.destroyed"], (_, _) => Task.CompletedTask);
        rig.Bus.Subscribe("guard", ["npc.killed"], (_, _) => Task.CompletedTask);
        await rig.Bus.PumpAsync();
        await rig.Publish("space.npc.destroyed", new { kill = new { shipId = 101L } });
        await rig.Publish("space.npc.destroyed", new { kill = new { shipId = 999L } });
        await rig.Publish("npc.killed", new { shipId = 102L });
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var pending = await rig.Bus.PendingEntityIdsAsync(connection, transaction,
            [("settle", "space.npc.destroyed", "kill.shipId"), ("guard", "npc.killed", "shipId")],
            [101, 102, 103], CancellationToken.None);
        Assert.Equal(new long[] { 101, 102 }, pending.Order().ToArray());
        await Sql.ExecuteAsync(connection, transaction,
            $"INSERT INTO {rig.EventsSchema}.dead_letters (subscriber, event_id, topic, payload, occurred_ms, error, failed_ms) VALUES ($1, $2, $3, $4::text::jsonb, $5, $6, $7)",
            CancellationToken.None, "settle", 999L, "space.npc.destroyed", "{\"kill\":{\"shipId\":103}}", 1L, "failed", 1L);
        var withDeadLetters = await rig.Bus.PendingEntityIdsAsync(connection, transaction,
            [("settle", "space.npc.destroyed", "kill.shipId"), ("guard", "npc.killed", "shipId")],
            [101, 102, 103], CancellationToken.None, includeDeadLetters: true);
        Assert.Equal(new long[] { 101, 102, 103 }, withDeadLetters.Order().ToArray());
        await transaction.CommitAsync();
    }

    [PgFact]
    public async Task Idle_pump_issues_no_subscriber_writes_and_resumes_in_subscription_order()
    {
        await using var rig = await Rig.Create();
        var seen = new List<string>();
        foreach (var name in new[] { "second", "first" })
            rig.Bus.Subscribe(name, ["match"], (ctx, _) =>
            {
                seen.Add($"{name}:{ctx.Event.Key}");
                return Task.CompletedTask;
            });
        await rig.Bus.PumpAsync();
        var skipped = await rig.Bus.PublishAsync("unmatched", null);
        Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered);
        Assert.All(await rig.Bus.StatusAsync(), row => Assert.Equal(skipped, row.CursorId));

        // Statement triggers also see INSERTs that conflict and UPDATEs that match no rows.
        await using var audit = rig.Source.CreateCommand($"""
            CREATE FUNCTION {rig.EventsSchema}.audit_write() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                INSERT INTO {rig.EventsSchema}.effects VALUES (TG_OP);
                RETURN NULL;
            END; $$;
            CREATE TRIGGER audit_write AFTER INSERT OR UPDATE ON {rig.EventsSchema}.subscribers
            FOR EACH STATEMENT EXECUTE FUNCTION {rig.EventsSchema}.audit_write()
            """);
        await audit.ExecuteNonQueryAsync();
        Assert.Equal(new EventBus.PumpResult(0, null), await rig.Bus.PumpAsync());
        Assert.Empty(await rig.Effects());

        await rig.Publish("match", key: "a");
        await rig.Publish("match", key: "b");
        Assert.Equal(4, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal(["second:a", "second:b", "first:a", "first:b"], seen);
    }

    [PgFact]
    public async Task Start_initializes_now_cursor_before_returning_and_delivers_first_live_event()
    {
        await using var rig = await Rig.Create();
        await rig.Publish("ready.test", key: "history");
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Bus.Subscribe("ready", ["ready.test"], (context, _) =>
        {
            seen.TrySetResult(context.Event.Key ?? "");
            return Task.CompletedTask;
        });
        await rig.Bus.StartAsync();
        try
        {
            await rig.Publish("ready.test", key: "live");
            Assert.Equal("live", await seen.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { await rig.Bus.StopAsync(); }
    }

    [Fact]
    public void Transaction_completion_registration_is_available_to_moon_subscribers()
    {
        Assert.NotNull(typeof(Eve.Events.EventContext).GetMethod("AfterCommit"));
        Assert.NotNull(typeof(Eve.Events.EventContext).GetMethod("AfterCompletion"));
    }

    [PgFact]
    public async Task Commit_callbacks_see_committed_rows_and_cleanup_runs_after_commit_or_rollback()
    {
        await using var rig = await Rig.Create();
        var fail = true;
        var published = 0;
        var released = 0;
        rig.Bus.Subscribe("completion", ["moon.test"], async (ctx, token) =>
        {
            ctx.AfterCompletion(() => released++);
            ctx.AfterCommit(async _ =>
            {
                Assert.Equal(["saved"], await rig.Effects());
                published++;
            });
            await Sql.ExecuteAsync(ctx.Connection, ctx.Transaction, $"INSERT INTO {rig.EventsSchema}.effects VALUES ('saved')", token);
            if (fail) throw new InvalidOperationException("before commit");
        });
        await rig.Bus.PumpAsync();
        await rig.Publish("moon.test");
        Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Empty(await rig.Effects());
        Assert.Equal((0, 1), (published, released));
        fail = false;
        rig.Now += 1000;
        Assert.Equal(1, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal((1, 2), (published, released));
        Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal((1, 2), (published, released));
    }

    [PgFact]
    public async Task A_completion_lease_is_acquired_once_per_event_and_released_after_completion()
    {
        await using var rig = await Rig.Create();
        using var gate = new SemaphoreSlim(1, 1);
        var heldInHandler = false;
        var heldAfterCommit = false;
        rig.Bus.Subscribe("completion-lease", ["lease.test"], async (ctx, token) =>
        {
            await ctx.AcquireSemaphoreUntilCompletionAsync(gate, token);
            await ctx.AcquireSemaphoreUntilCompletionAsync(gate, token);
            heldInHandler = !gate.Wait(0);
            ctx.AfterCommit(_ =>
            {
                heldAfterCommit = !gate.Wait(0);
                return Task.CompletedTask;
            });
        });
        await rig.Bus.PumpAsync();
        await rig.Publish("lease.test");

        Assert.Equal(1, (await rig.Bus.PumpAsync()).Delivered);
        Assert.True(heldInHandler);
        Assert.True(heldAfterCommit);
        Assert.True(gate.Wait(0));
        gate.Release();
    }

    [PgFact]
    public async Task A_failed_live_callback_preserves_committed_state_cursor_and_cleanup()
    {
        await using var rig = await Rig.Create();
        var completed = 0;
        rig.Bus.Subscribe("live", ["moon.test"], async (ctx, token) =>
        {
            ctx.AfterCommit(_ => throw new IOException("client disconnected"));
            ctx.AfterCompletion(() => completed++);
            await Sql.ExecuteAsync(ctx.Connection, ctx.Transaction, $"INSERT INTO {rig.EventsSchema}.effects VALUES ('saved')", token);
        });
        await rig.Bus.PumpAsync();
        await rig.Publish("moon.test");
        Assert.Equal(1, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal(["saved"], await rig.Effects());
        Assert.Equal(1, completed);
        Assert.Contains(rig.Log, message => message.Contains("client disconnected", StringComparison.Ordinal));
        Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal(1, completed);
    }

    [PgFact]
    public async Task An_event_is_delivered_in_order_to_a_subscriber_with_its_payload()
    {
        await using var rig = await Rig.Create();
        var seen = new List<Killed>();
        rig.Bus.Subscribe("kills", ["npc.killed"], (ctx, _) => { seen.Add(ctx.Event.Payload<Killed>()!); return Task.CompletedTask; });
        await rig.Bus.PumpAsync();   // creates the subscriber at "now"
        await rig.Publish("npc.killed", new Killed(1, 10));
        await rig.Publish("npc.killed", new Killed(2, 20));
        await rig.Publish("npc.killed", new Killed(3, 30));
        var result = await rig.Bus.PumpAsync();
        Assert.Equal(3, result.Delivered);
        Assert.Equal([new Killed(1, 10), new Killed(2, 20), new Killed(3, 30)], seen);
        Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered);
    }

    [PgFact]
    public async Task An_event_published_in_a_transaction_that_rolls_back_never_exists()
    {
        await using var rig = await Rig.Create();
        var seen = new List<string>();
        rig.Bus.Subscribe("s", ["*"], Collect(seen));
        await rig.Bus.PumpAsync();
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Bus.PublishAsync(connection, transaction, "a.b", null, "k");
            await transaction.RollbackAsync();
        }
        Assert.Equal(0, await rig.Bus.CountAsync());
        Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered);

        await rig.Publish("a.b", null, "k");
        Assert.Equal(1, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal(["a.b:k"], seen);
    }

    [PgFact]
    public async Task The_transactional_publish_helper_commits_with_the_change_and_rolls_back_with_it()
    {
        await using var rig = await Rig.Create();
        var seen = new List<string>();
        rig.Bus.Subscribe("s", ["*"], Collect(seen));
        await rig.Bus.PumpAsync();

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Bus.PublishInTransactionAsync(connection, transaction, "mining.ore_mined", null, "rolled-back");
            await transaction.RollbackAsync();
        }
        Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Empty(seen);

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Bus.PublishInTransactionAsync(connection, transaction, "mining.ore_mined", null, "committed");
            // not delivered while the publishing transaction is open
            Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered);
            await transaction.CommitAsync();
        }
        rig.Bus.Wake();
        Assert.Equal(1, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal(["mining.ore_mined:committed"], seen);
    }

    [PgFact]
    public async Task Topics_are_exact_names_prefixes_or_everything()
    {
        await using var rig = await Rig.Create();
        var exact = new List<string>();
        var prefix = new List<string>();
        var all = new List<string>();
        rig.Bus.Subscribe("exact", ["npc.killed"], Collect(exact));
        rig.Bus.Subscribe("prefix", ["npc.*", "mission.completed"], Collect(prefix));
        rig.Bus.Subscribe("all", ["*"], Collect(all));
        await rig.Bus.PumpAsync();
        foreach (var topic in new[] { "npc.killed", "npc.spawned", "mission.completed", "mission.started", "npcx" })
        {
            await rig.Publish(topic, null, "k");
        }
        await rig.Bus.PumpAsync();
        Assert.Equal(["npc.killed:k"], exact);
        Assert.Equal(["npc.killed:k", "npc.spawned:k", "mission.completed:k"], prefix);
        Assert.Equal(5, all.Count);
    }

    [PgFact]
    public async Task A_new_subscriber_starts_now_or_at_the_beginning_as_asked()
    {
        await using var rig = await Rig.Create();
        await rig.Publish("old", null, "1");
        await rig.Publish("old", null, "2");
        var now = new List<string>();
        var beginning = new List<string>();
        rig.Bus.Subscribe("now", ["*"], Collect(now));
        rig.Bus.Subscribe("beginning", ["*"], Collect(beginning), StartAt.Beginning);
        await rig.Bus.PumpAsync();
        await rig.Publish("new", null, "3");
        await rig.Bus.PumpAsync();
        Assert.Equal(["new:3"], now);
        Assert.Equal(["old:1", "old:2", "new:3"], beginning);
    }

    [PgFact]
    public async Task A_handlers_writes_are_committed_with_its_cursor_so_a_failure_leaves_neither_and_the_retry_runs_once()
    {
        await using var rig = await Rig.Create();
        var fail = true;
        rig.Bus.Subscribe("w", ["x"], async (ctx, token) =>
        {
            await Sql.ExecuteAsync(ctx.Connection, ctx.Transaction, $"INSERT INTO {rig.EventsSchema}.effects VALUES ('wrote')", token);
            if (fail)
            {
                throw new InvalidOperationException("after the write");
            }
        });
        await rig.Bus.PumpAsync();
        await rig.Publish("x");
        var first = await rig.Bus.PumpAsync();
        Assert.Equal(0, first.Delivered);
        Assert.Equal(rig.Now + 1000, first.RetryAtMs);          // back-off
        Assert.Empty(await rig.Effects());                      // the write was rolled back with the failed try
        Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered); // still waiting out the back-off

        fail = false;
        rig.Now += 1000;
        Assert.Equal(1, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal(["wrote"], await rig.Effects());           // once
        Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal(0, (await rig.Bus.StatusAsync()).Single().Failures);
    }

    [PgFact]
    public async Task A_stale_failure_cannot_dead_letter_or_rewind_after_another_pump_commits()
    {
        await using var rig = await Rig.Create(new EventBusOptions { MaxAttempts = 1 });
        var (_, retryBus) = rig.Make();
        var messageRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseFailure = new ManualResetEventSlim();
        var laterAttempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLater = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstAttempt = true;

        rig.Bus.Subscribe("s", ["*"], async (ctx, token) =>
        {
            if (ctx.Event.Key == "first" && firstAttempt)
            {
                firstAttempt = false;
                await Sql.ExecuteAsync(ctx.Connection, ctx.Transaction, $"INSERT INTO {rig.EventsSchema}.effects VALUES ($1)", token, ctx.Event.Key);
                throw new DelayedFailureException(messageRead, releaseFailure);
            }
            if (ctx.Event.Key == "later")
            {
                laterAttempt.TrySetResult(true);
                await releaseLater.Task.WaitAsync(token);
            }
            await Sql.ExecuteAsync(ctx.Connection, ctx.Transaction, $"INSERT INTO {rig.EventsSchema}.effects VALUES ($1)", token, ctx.Event.Key);
        });
        retryBus.Subscribe("s", ["*"], async (ctx, token) =>
            await Sql.ExecuteAsync(ctx.Connection, ctx.Transaction, $"INSERT INTO {rig.EventsSchema}.effects VALUES ($1)", token, ctx.Event.Key));

        await rig.Bus.PumpAsync();
        var firstId = await rig.Bus.PublishAsync("test", null, "first");
        var laterId = await rig.Bus.PublishAsync("test", null, "later");
        Assert.True(firstId < laterId);

        Task<EventBus.PumpResult>? stalePump = null;
        try
        {
            stalePump = Task.Run(() => rig.Bus.PumpAsync());
            await messageRead.Task.WaitAsync(TimeSpan.FromSeconds(10)); // handler transaction rolled back; failure recording is paused before its UPDATE

            Assert.Empty(await rig.Effects());
            Assert.Equal(2, (await retryBus.PumpAsync()).Delivered);
            Assert.Equal(["first", "later"], await rig.Effects());
            var committed = Assert.Single(await rig.Bus.StatusAsync());
            Assert.Equal(laterId, committed.CursorId);
            Assert.Empty(await rig.Bus.DeadLettersAsync("s"));

            releaseFailure.Set();
            if (await Task.WhenAny(laterAttempt.Task, stalePump) == laterAttempt.Task)
            {
                var duringStalePump = Assert.Single(await rig.Bus.StatusAsync());
                Assert.True(duringStalePump.CursorId >= committed.CursorId);
                releaseLater.TrySetResult(true);
            }

            await stalePump.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(await rig.Bus.DeadLettersAsync("s"));
            Assert.Equal(committed.CursorId, Assert.Single(await rig.Bus.StatusAsync()).CursorId);
            Assert.Equal(["first", "later"], await rig.Effects());
        }
        finally
        {
            releaseFailure.Set();
            releaseLater.TrySetResult(true);
            if (stalePump is not null)
            {
                await stalePump.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [PgFact]
    public async Task An_event_that_keeps_failing_becomes_a_dead_letter_and_the_subscriber_goes_on()
    {
        await using var rig = await Rig.Create();   // MaxAttempts = 3
        var seen = new List<string>();
        rig.Bus.Subscribe("p", ["*"], (ctx, _) =>
        {
            if (ctx.Event.Key == "poison")
            {
                throw new InvalidOperationException("cannot");
            }
            seen.Add(ctx.Event.Key!);
            return Task.CompletedTask;
        });
        await rig.Bus.PumpAsync();
        await rig.Publish("t", null, "a");
        await rig.Publish("t", null, "poison");
        await rig.Publish("t", null, "b");
        for (var i = 0; i < 4; i++)
        {
            await rig.Bus.PumpAsync();
            rig.Now += 10_000;
        }
        Assert.Equal(["a", "b"], seen);
        var dead = Assert.Single(await rig.Bus.DeadLettersAsync("p"));
        Assert.Equal(("t", "poison", "cannot"), (dead.Topic, dead.Key, dead.Error));
        Assert.Equal(0, (await rig.Bus.StatusAsync()).Single().Failures);
    }

    [PgFact]
    public async Task A_failing_subscriber_does_not_hold_the_others_back()
    {
        await using var rig = await Rig.Create();
        var good = new List<string>();
        rig.Bus.Subscribe("bad", ["*"], (_, _) => throw new InvalidOperationException("always"));
        rig.Bus.Subscribe("good", ["*"], Collect(good));
        await rig.Bus.PumpAsync();
        await rig.Publish("t", null, "1");
        await rig.Publish("t", null, "2");
        var result = await rig.Bus.PumpAsync();
        Assert.Equal(["t:1", "t:2"], good);
        Assert.Equal(2, result.Delivered);
        Assert.NotNull(result.RetryAtMs);
    }

    [PgFact]
    public async Task A_publisher_that_is_still_open_holds_delivery_back_and_a_late_commit_is_never_skipped()
    {
        await using var rig = await Rig.Create();
        var seen = new List<string>();
        rig.Bus.Subscribe("s", ["*"], Collect(seen));
        await rig.Bus.PumpAsync();

        // slow publishes first (so it has the lower id) but commits last; fast publishes and commits in between
        await using var slowConnection = await rig.Source.OpenConnectionAsync();
        await using var slow = await slowConnection.BeginTransactionAsync();
        await rig.Bus.PublishAsync(slowConnection, slow, "t", null, "slow");
        await rig.Publish("t", null, "fast");
        var held = await rig.Bus.PumpAsync();
        Assert.Equal(0, held.Delivered);            // a publisher is still open: nothing is delivered past it
        Assert.Equal(rig.Now + 50, held.RetryAtMs); // and the pump says when to look again
        Assert.Empty(seen);

        await slow.CommitAsync();
        Assert.Equal(2, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal(["t:slow", "t:fast"], seen);   // in the order they were published; the late one was not skipped
        Assert.Equal(0, (await rig.Bus.PumpAsync()).Delivered);
    }

    [PgFact]
    public async Task A_long_transaction_elsewhere_in_the_database_does_not_delay_delivery()
    {
        await using var rig = await Rig.Create();
        var seen = new List<string>();
        rig.Bus.Subscribe("s", ["*"], Collect(seen));
        await rig.Bus.PumpAsync();

        // some other work holds a transaction open (with a transaction id, which is what holds back a database-wide horizon)
        await using var other = await rig.Source.OpenConnectionAsync();
        await using var otherTransaction = await other.BeginTransactionAsync();
        await Sql.ScalarAsync(other, otherTransaction, "SELECT pg_current_xact_id()", CancellationToken.None);

        await rig.Publish("t", null, "1");
        Assert.Equal(1, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal(["t:1"], seen);
    }

    [PgFact]
    public async Task A_handler_can_publish_and_the_new_event_reaches_another_subscriber()
    {
        await using var rig = await Rig.Create();
        var done = new List<string>();
        rig.Bus.Subscribe("first", ["a"], (ctx, _) => ctx.PublishAsync("b", null, ctx.Event.Key));
        rig.Bus.Subscribe("second", ["b"], Collect(done));
        await rig.Bus.PumpAsync();
        await rig.Publish("a", null, "k");
        Assert.Equal(1, (await rig.Bus.PumpAsync()).Delivered);   // a is delivered; its handler publishes b
        Assert.Equal(1, (await rig.Bus.PumpAsync()).Delivered);   // and the next pass delivers b
        Assert.Equal(["b:k"], done);
    }

    [PgFact]
    public async Task Events_every_subscriber_has_read_are_purged_after_the_retention_and_unread_ones_are_kept()
    {
        await using var rig = await Rig.Create(new EventBusOptions { RetentionMs = 1000, HardRetentionMs = 100_000 });
        var delivered = new List<string>();
        rig.Bus.Subscribe("s", ["read", "loss.*"], Collect(delivered));
        await rig.Bus.PumpAsync();
        await rig.Publish("read", null, "1");
        await rig.Bus.PumpAsync();
        await rig.Publish("read", null, "2");   // published but not yet pumped
        Assert.Equal(0, await rig.Bus.PurgeAsync());   // too young
        rig.Now += 2000;
        Assert.Equal(1, await rig.Bus.PurgeAsync());   // only the one that was read
        Assert.Equal(1, await rig.Bus.CountAsync());
        rig.Now += 200_000;
        await rig.Publish("loss.ship", null, "3");
        await rig.Publish("unmatched", null, "4");
        rig.Now += 200_000;
        // Housekeeping can run on a different bus while the delivery process is down.
        var (_, housekeeping) = rig.Make();
        Assert.Equal(1, await housekeeping.PurgeAsync());
        Assert.Equal(2, (await rig.Bus.PumpAsync()).Delivered);
        Assert.Equal(["read:1", "read:2", "loss.ship:3"], delivered);
        Assert.Equal(2, await housekeeping.PurgeAsync());
    }

    [PgFact]
    public async Task Two_pumps_on_the_same_log_deliver_each_event_once_per_subscriber()
    {
        await using var rig = await Rig.Create();
        var (_, other) = rig.Make();
        var count = 0;
        DomainEventHandler handler = async (ctx, token) =>
        {
            await Sql.ExecuteAsync(ctx.Connection, ctx.Transaction, $"INSERT INTO {rig.EventsSchema}.effects VALUES ('e')", token);
            Interlocked.Increment(ref count);
        };
        rig.Bus.Subscribe("one", ["*"], handler);
        other.Subscribe("one", ["*"], handler);
        await rig.Bus.PumpAsync();
        for (var i = 0; i < 40; i++)
        {
            await rig.Publish("t", null, i.ToString());
        }
        await Task.WhenAll(rig.Bus.PumpAsync(), other.PumpAsync(), rig.Bus.PumpAsync());
        await rig.Bus.PumpAsync();
        Assert.Equal(40, count);
        Assert.Equal(40, (await rig.Effects()).Count);
    }

    [PgFact]
    public async Task The_pump_loop_delivers_without_being_called_and_stops()
    {
        await using var rig = await Rig.Create(new EventBusOptions { PollMs = 20 });
        var got = new TaskCompletionSource<string>();
        rig.Bus.Subscribe("s", ["x"], (ctx, _) => { got.TrySetResult(ctx.Event.Key!); return Task.CompletedTask; });
        await rig.Bus.PumpAsync();   // the subscriber starts here
        await rig.Bus.StartAsync();
        await rig.Bus.PublishAsync("x", null, "k");
        Assert.Equal("k", await got.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        await rig.Bus.StopAsync();
        Assert.Empty(rig.Log);
    }

    [PgFact]
    public async Task Stopping_finishes_an_in_flight_housekeeping_cursor_write_before_releasing_its_transaction()
    {
        await using var rig = await Rig.Create(new EventBusOptions { PollMs = 20 });
        rig.Bus.Subscribe("unmatched", ["watched.test"], (_, _) => Task.CompletedTask, StartAt.Beginning);

        await using (var function = rig.Source.CreateCommand($"""
            CREATE FUNCTION {rig.EventsSchema}.pause_cursor_housekeeping() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_sleep(0.75);
                RETURN NEW;
            END;
            $$
            """))
        {
            await function.ExecuteNonQueryAsync();
        }
        await using (var trigger = rig.Source.CreateCommand($"""
            CREATE TRIGGER pause_cursor_housekeeping
            BEFORE UPDATE OF cursor_id ON {rig.EventsSchema}.subscribers
            FOR EACH ROW WHEN (NEW.cursor_id > OLD.cursor_id)
            EXECUTE FUNCTION {rig.EventsSchema}.pause_cursor_housekeeping()
            """))
        {
            await trigger.ExecuteNonQueryAsync();
        }

        var skippedEvent = await rig.Bus.PublishAsync("unwatched.test", null, "skip");
        await rig.Bus.StartAsync();
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            var housekeepingIsRunning = false;
            while (DateTime.UtcNow < deadline)
            {
                await using var activity = rig.Source.CreateCommand("""
                    SELECT EXISTS (
                        SELECT 1 FROM pg_stat_activity
                        WHERE datname = current_database()
                          AND pid <> pg_backend_pid()
                          AND wait_event = 'PgSleep'
                          AND position($1 in coalesce(query, '')) > 0
                          AND query LIKE '%UPDATE%subscribers SET cursor_id%'
                    )
                    """);
                activity.Parameters.AddWithValue(rig.EventsSchema);
                housekeepingIsRunning = (bool)(await activity.ExecuteScalarAsync())!;
                if (housekeepingIsRunning)
                {
                    break;
                }
                await Task.Delay(10);
            }

            Assert.True(housekeepingIsRunning, "The cursor housekeeping UPDATE did not enter its database trigger.");
            await rig.Bus.StopAsync();
        }
        finally
        {
            await rig.Bus.StopAsync();
        }

        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            Assert.Equal(skippedEvent, await Sql.ScalarAsync(connection, null,
                $"SELECT cursor_id FROM {rig.EventsSchema}.subscribers WHERE name = $1", CancellationToken.None, "unmatched"));
            var outstandingTransactions = (long)(await Sql.ScalarAsync(connection, null, """
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database()
                  AND pid <> pg_backend_pid()
                  AND state IS DISTINCT FROM 'idle'
                  AND position($1 in coalesce(query, '')) > 0
                """, CancellationToken.None, rig.EventsSchema))!;
            Assert.Equal(0, outstandingTransactions);
        }
        Assert.Empty(rig.Log);
    }

    [PgFact]
    public async Task Stopping_finishes_an_in_flight_subscriber_ensure_before_releasing_its_connection()
    {
        await using var rig = await Rig.Create(new EventBusOptions { PollMs = 20 });

        await using (var function = rig.Source.CreateCommand($"""
            CREATE FUNCTION {rig.EventsSchema}.pause_subscriber_ensure() RETURNS trigger
            LANGUAGE plpgsql AS $$
            BEGIN
                PERFORM pg_sleep(0.75);
                RETURN NEW;
            END;
            $$
            """))
        {
            await function.ExecuteNonQueryAsync();
        }
        await using (var trigger = rig.Source.CreateCommand($"""
            CREATE TRIGGER pause_subscriber_ensure
            BEFORE INSERT ON {rig.EventsSchema}.subscribers
            FOR EACH ROW
            EXECUTE FUNCTION {rig.EventsSchema}.pause_subscriber_ensure()
            """))
        {
            await trigger.ExecuteNonQueryAsync();
        }

        try
        {
            await rig.Bus.StartAsync();
            rig.Bus.Subscribe("unmatched", ["watched.test"], (_, _) => Task.CompletedTask, StartAt.Beginning);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            var ensureIsRunning = false;
            while (DateTime.UtcNow < deadline)
            {
                await using var activity = rig.Source.CreateCommand("""
                    SELECT EXISTS (
                        SELECT 1 FROM pg_stat_activity
                        WHERE datname = current_database()
                          AND pid <> pg_backend_pid()
                          AND wait_event = 'PgSleep'
                          AND position($1 in coalesce(query, '')) > 0
                          AND query LIKE '%INSERT INTO%subscribers%'
                    )
                    """);
                activity.Parameters.AddWithValue(rig.EventsSchema);
                ensureIsRunning = (bool)(await activity.ExecuteScalarAsync())!;
                if (ensureIsRunning)
                {
                    break;
                }
                await Task.Delay(10);
            }

            Assert.True(ensureIsRunning, "The subscriber Ensure INSERT did not enter its database trigger.");
            await rig.Bus.StopAsync();
        }
        finally
        {
            await rig.Bus.StopAsync();
        }

        await using (var connection = await rig.Source.OpenConnectionAsync())
        {
            var activeEnsure = (long)(await Sql.ScalarAsync(connection, null, """
                SELECT count(*) FROM pg_stat_activity
                WHERE datname = current_database()
                  AND pid <> pg_backend_pid()
                  AND state IS DISTINCT FROM 'idle'
                  AND position($1 in coalesce(query, '')) > 0
                """, CancellationToken.None, rig.EventsSchema))!;
            Assert.Equal(0, activeEnsure);
        }
        Assert.Empty(rig.Log);
    }
}
