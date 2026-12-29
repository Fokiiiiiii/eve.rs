using Eve.Corporations;
using Eve.Events;
using Eve.Scheduler;
using Eve.Skills;
using Eve.Services.Corporations;

namespace Eve.Corporations.Tests;

public sealed class AllianceCapitalDueTests
{
    [PgFact]
    public async Task Capital_reservations_settle_from_durable_jobs_without_rpc_reads_and_only_publish_committed_changes()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = rig.CorporationSchema;
        var schedulerSchema = schema + "_capital_s";
        var eventsSchema = schema + "_capital_e";
        const long systemA = 30000142;
        const long systemB = 30000144;
        const long systemC = 30000145;
        const long delay = 7 * 86_400_000L;
        try
        {
            await DurableScheduler.MigrateAsync(rig.Source, schedulerSchema);
            await EventBus.MigrateAsync(rig.Source, eventsSchema);
            long actor;
            long allianceId;
            var changes = new List<CorporationStore.AllianceCapitalChanged>();
            CorporationStore Open(EventBus bus) => new(rig.Source, rig.Characters, rig.Wallets, rig.Transactions, rig.Skills,
                () => rig.Now, schema, events: bus);
            AllianceSovSnapshot Snapshot(long alliance, params long[] systems) => new(
                systems.ToDictionary(system => system, _ => (long?)alliance),
                systems.ToDictionary(system => system, _ => ((long?)alliance, (long?)90001)), null);
            var initialDue = rig.Now + delay;
            CorporationStore.AllianceCapitalDueJob first;
            long initialJobId;
            await using (var firstScheduler = new DurableScheduler(rig.Source, () => rig.Now, schema: schedulerSchema))
            {
                var firstBus = new EventBus(rig.Source, firstScheduler, schema: eventsSchema);
                var firstStore = Open(firstBus);
                actor = await rig.CharacterAsync("Capital Scheduler", 2_000_000_000m);
                await firstStore.CreateAsync(actor, new("Capital Scheduler Corporation", "CAPSC", "", "", 0), "capital-scheduler-corp");
                await using (var connection = await rig.Source.OpenConnectionAsync())
                await using (var transaction = await connection.BeginTransactionAsync())
                {
                    await rig.Skills.GrantAsync(connection, transaction, actor, [new CharacterSkill(Rig.EmpireControlSkillId, 5, 1_024_000)]);
                    await transaction.CommitAsync();
                }
                allianceId = (await firstStore.CreateAllianceAsync(actor, new("Capital Scheduler Alliance", "CAPA", "", ""), "capital-scheduler-alliance")).Id;
                // A reservation persisted by the older implementation has no job; startup reconciles it.
                await firstStore.SetAllianceCapitalSystemAsync(actor, allianceId, systemA, null);
                first = Assert.Single(await firstStore.PendingAllianceCapitalJobsAsync());
                Assert.Empty(await firstScheduler.ListAsync(AllianceCapitalDueWorker.JobKind, "pending"));
                var worker = new AllianceCapitalDueWorker(firstStore, firstScheduler, firstBus,
                    (id, _) => Task.FromResult<AllianceSovSnapshot?>(Snapshot(id, systemA, systemB, systemC)));
                await worker.RegisterAsync();
                var job = Assert.Single(await firstScheduler.ListAsync(AllianceCapitalDueWorker.JobKind, "pending"));
                initialJobId = job.Id;
                Assert.Equal(initialDue, job.RunAtMs);
                Assert.Equal(AllianceCapitalDueWorker.Key(first), job.Key);
            }

            // Open the same durable jobs after a process restart, with no calls to the lazy capital read.
            await using var scheduler = new DurableScheduler(rig.Source, () => rig.Now, schema: schedulerSchema);
            var bus = new EventBus(rig.Source, scheduler, schema: eventsSchema);
            var store = Open(bus);
            var sov = Snapshot(allianceId, systemA, systemB, systemC);
            async Task<(long? Current, long? Pending, long Due)> ReadPersistedAsync()
            {
                await using var command = rig.Source.CreateCommand($"SELECT current_capital_system_id,new_capital_system_id,new_capital_system_valid_after_filetime FROM {schema}.alliances WHERE id=$1");
                command.Parameters.AddWithValue(allianceId);
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                return (reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetInt64(2));
            }
            bus.Subscribe("test.capital.due", [CorporationStore.AllianceCapitalChangedTopic], (context, _) =>
            {
                var change = context.Event.Payload<CorporationStore.AllianceCapitalChanged>()!;
                context.AfterCommit(async _ =>
                {
                    // The event delivery observes the persisted capital (not an uncommitted in-memory field).
                    Assert.Equal(change.NewSystemId, (await ReadPersistedAsync()).Current);
                    changes.Add(change);
                });
                return Task.CompletedTask;
            });
            await bus.PumpAsync();
            await new AllianceCapitalDueWorker(store, scheduler, bus, (_, _) => Task.FromResult<AllianceSovSnapshot?>(sov)).RegisterAsync();
            Assert.Equal(initialJobId, Assert.Single(await scheduler.ListAsync(AllianceCapitalDueWorker.JobKind, "pending")).Id);

            Task<bool> Run(CorporationStore.AllianceCapitalDueJob job) => scheduler.RunNowAsync(AllianceCapitalDueWorker.JobKind, AllianceCapitalDueWorker.Key(job));
            Task EnqueueStale(CorporationStore.AllianceCapitalDueJob job) => scheduler.ScheduleAsync(new JobSpec(AllianceCapitalDueWorker.JobKind,
                DateTimeOffset.FromFileTime(job.ValidAfterFileTime).ToUnixTimeMilliseconds())
                { Key = AllianceCapitalDueWorker.Key(job), Payload = job });
            async Task<CorporationStore.AllianceCapitalDueJob> Reserve(long system)
            {
                await store.SetAllianceCapitalSystemAsync(actor, allianceId, system, null);
                return Assert.Single(await store.PendingAllianceCapitalJobsAsync());
            }

            rig.Now = initialDue - 1;
            Assert.False(await Run(first));
            Assert.Equal((null, (long?)systemA, first.ValidAfterFileTime), await ReadPersistedAsync());
            await bus.PumpAsync();
            Assert.Empty(changes);
            rig.Now++;
            Assert.True(await Run(first));
            Assert.Equal(((long?)systemA, null, 0L), await ReadPersistedAsync());
            await bus.PumpAsync();
            Assert.Equal(new CorporationStore.AllianceCapitalChanged(allianceId, null, systemA), Assert.Single(changes));
            await EnqueueStale(first);
            Assert.True(await Run(first));
            await bus.PumpAsync();
            Assert.Single(changes);

            // Cancellation removes the waiting job, and a previously claimed copy is harmless.
            var cancelled = await Reserve(systemB);
            await store.CancelAllianceCapitalSystemTransitionAsync(actor, allianceId, null);
            Assert.Empty(await scheduler.ListAsync(AllianceCapitalDueWorker.JobKind, "pending"));
            Assert.Equal(((long?)systemA, null, 0L), await ReadPersistedAsync());
            await EnqueueStale(cancelled);
            rig.Now += delay;
            Assert.True(await Run(cancelled));
            await bus.PumpAsync();
            Assert.Single(changes);

            // Replacing the reservation changes both the durable key and the valid-after boundary.
            var replaced = await Reserve(systemB);
            rig.Now++;
            var replacement = await Reserve(systemC);
            Assert.NotEqual(replaced.ValidAfterFileTime, replacement.ValidAfterFileTime);
            Assert.Equal(AllianceCapitalDueWorker.Key(replacement), Assert.Single(await scheduler.ListAsync(AllianceCapitalDueWorker.JobKind, "pending")).Key);
            await EnqueueStale(replaced);
            rig.Now += delay - 1;
            Assert.True(await Run(replaced));
            Assert.False(await Run(replacement));
            Assert.Equal(((long?)systemA, (long?)systemC, replacement.ValidAfterFileTime), await ReadPersistedAsync());
            await bus.PumpAsync();
            Assert.Single(changes);
            rig.Now++;
            Assert.True(await Run(replacement));
            await bus.PumpAsync();
            Assert.Equal(((long?)systemC, null, 0L), await ReadPersistedAsync());
            Assert.Equal(new CorporationStore.AllianceCapitalChanged(allianceId, systemA, systemC), changes[1]);
            Assert.Equal(2, changes.Count);

            // Choosing the current capital while another transition is pending can create a no-change reservation.
            _ = await Reserve(systemB);
            var unchanged = await Reserve(systemC);
            rig.Now += delay;
            Assert.True(await Run(unchanged));
            Assert.Equal(((long?)systemC, null, 0L), await ReadPersistedAsync());
            await bus.PumpAsync();
            Assert.Equal(2, changes.Count);

            // If only one sovereignty system remains by the deadline, preserve the existing single-system exception.
            var sameCurrent = await Reserve(systemB);
            sov = Snapshot(allianceId, systemC);
            rig.Now += delay;
            Assert.True(await Run(sameCurrent));
            Assert.Equal(((long?)systemC, null, 0L), await ReadPersistedAsync());
            await bus.PumpAsync();
            Assert.Equal(2, changes.Count);

            sov = Snapshot(allianceId, systemA, systemB, systemC);
            var lostReservation = await Reserve(systemB);
            sov = Snapshot(allianceId, systemA, systemC);
            rig.Now += delay;
            Assert.True(await Run(lostReservation));
            Assert.Equal(((long?)systemC, null, 0L), await ReadPersistedAsync());
            await bus.PumpAsync();
            Assert.Equal(2, changes.Count);

            // A claim without its sovereignty hub is not an eligible pending capital.
            sov = Snapshot(allianceId, systemA, systemB, systemC);
            var lostHub = await Reserve(systemB);
            sov = new AllianceSovSnapshot(sov.ClaimAllianceIdsBySolarSystemId,
                sov.HubsBySolarSystemId.Where(pair => pair.Key != systemB).ToDictionary(pair => pair.Key, pair => pair.Value), null);
            rig.Now += delay;
            Assert.True(await Run(lostHub));
            Assert.Equal(((long?)systemC, null, 0L), await ReadPersistedAsync());
            await bus.PumpAsync();
            Assert.Equal(2, changes.Count);

            sov = Snapshot(allianceId, systemA, systemB, systemC);
            var lostCurrent = await Reserve(systemA);
            sov = Snapshot(allianceId, systemA, systemB);
            rig.Now += delay;
            Assert.True(await Run(lostCurrent));
            Assert.Equal(((long?)systemA, null, 0L), await ReadPersistedAsync());
            await bus.PumpAsync();
            Assert.Equal(new CorporationStore.AllianceCapitalChanged(allianceId, systemC, systemA), changes[2]);
            Assert.Equal(3, changes.Count);

            var lostAll = await Reserve(systemB);
            sov = Snapshot(allianceId);
            rig.Now += delay;
            Assert.True(await Run(lostAll));
            Assert.Equal(((long?)null, (long?)null, 0L), await ReadPersistedAsync());
            await bus.PumpAsync();
            Assert.Equal(new CorporationStore.AllianceCapitalChanged(allianceId, systemA, null), changes[3]);
            Assert.Equal(4, changes.Count);

            // The legacy RPC-read settlement uses the same ownership validation and cancels the pending job.
            sov = Snapshot(allianceId, systemA, systemB, systemC);
            await store.SetAllianceCapitalSystemAsync(actor, allianceId, systemC, systemC);
            await bus.PumpAsync();
            Assert.Equal(5, changes.Count);
            _ = await Reserve(systemB);
            sov = Snapshot(allianceId, systemA, systemC);
            var registry = (Eve.Services.IService)new AllianceRegistryService(store, rig.Characters, () => rig.Now,
                readSovSnapshot: (_, _) => Task.FromResult<AllianceSovSnapshot?>(sov));
            var session = new Eve.Services.ClientSession { SessionId = actor };
            session.Set("charid", new Eve.Marshal.PyInt(actor));
            await registry.CallAsync(new Eve.Services.ServiceCall { Session = session, Method = "GetCapitalSystemInfo", Args = [] });
            Assert.Equal(((long?)systemC, null, 0L), await ReadPersistedAsync());
            Assert.Empty(await scheduler.ListAsync(AllianceCapitalDueWorker.JobKind, "pending"));
            await bus.PumpAsync();
            Assert.Equal(5, changes.Count);

            // A failure after the reservation's scheduler row is written rolls both changes back.
            sov = Snapshot(allianceId, systemA, systemB, systemC);
            var writer = store.CapitalReservationWriter!;
            store.CapitalReservationWriter = async (connection, transaction, oldJob, newJob, token) =>
            {
                await writer(connection, transaction, oldJob, newJob, token);
                throw new InvalidOperationException("injected reservation failure");
            };
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetAllianceCapitalSystemAsync(actor, allianceId, systemA, null));
            store.CapitalReservationWriter = writer;
            Assert.Equal(((long?)systemC, null, 0L), await ReadPersistedAsync());
            Assert.Empty(await scheduler.ListAsync(AllianceCapitalDueWorker.JobKind, "pending"));
            await bus.PumpAsync();
            Assert.Equal(5, changes.Count);
        }
        finally
        {
            foreach (var name in new[] { eventsSchema, schedulerSchema })
            {
                await using var cleanup = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {name} CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }
    [PgFact]
    public async Task Alliance_join_notification_cannot_settle_an_expired_capital_reservation_for_a_lost_system()
    {
        await using var rig = await Rig.CreateAsync();
        var schema = rig.CorporationSchema;
        var schedulerSchema = schema + "_join_s";
        var eventsSchema = schema + "_join_e";
        var relationsSchema = schema + "_join_r";
        const long current = 30000142;
        const long lost = 30000144;
        const long other = 30000145;
        try
        {
            await DurableScheduler.MigrateAsync(rig.Source, schedulerSchema);
            await EventBus.MigrateAsync(rig.Source, eventsSchema);
            await Eve.Relations.RelationStore.MigrateAsync(rig.Source, relationsSchema);
            await using var scheduler = new DurableScheduler(rig.Source, () => rig.Now, schema: schedulerSchema);
            var bus = new EventBus(rig.Source, scheduler, schema: eventsSchema);
            var relations = new Eve.Relations.RelationStore(rig.Source, scheduler, bus, relationsSchema);
            var store = new CorporationStore(rig.Source, rig.Characters, rig.Wallets, rig.Transactions, rig.Skills, () => rig.Now, schema, events: bus);
            var actor = await rig.CharacterAsync("Capital Join Executor", 2_000_000_000m);
            var corporation = await store.CreateAsync(actor, new("Capital Join Executor Corporation", "CJE", "", "", 0), "capital-join-executor");
            await using (var connection = await rig.Source.OpenConnectionAsync())
            await using (var transaction = await connection.BeginTransactionAsync())
            {
                await rig.Skills.GrantAsync(connection, transaction, actor, [new CharacterSkill(Rig.EmpireControlSkillId, 5, 1_024_000)]);
                await transaction.CommitAsync();
            }
            var alliance = await store.CreateAllianceAsync(actor, new("Capital Join Alliance", "CJA", "", ""), "capital-join-alliance");
            var applicant = await rig.CharacterAsync("Capital Join Applicant", 2_000_000_000m);
            var applicantCorp = await store.CreateAsync(applicant, new("Capital Join Applicant Corporation", "CJP", "", "", 0), "capital-join-applicant");
            AllianceSovSnapshot Snapshot(params long[] systems) => new(
                systems.ToDictionary(system => system, _ => (long?)alliance.Id),
                systems.ToDictionary(system => system, _ => ((long?)alliance.Id, (long?)90001)), null);
            var sov = Snapshot(current, lost, other);
            Task<AllianceSovSnapshot?> ReadSovereignty(long _, CancellationToken __) => Task.FromResult<AllianceSovSnapshot?>(sov);
            var sessions = new Eve.Services.CharacterSessions();
            var sink = new NoticeSink();
            var session = new Eve.Services.ClientSession(sink) { CharacterId = actor, SessionId = actor };
            session.Set("corpid", new Eve.Marshal.PyInt(corporation.Id));
            session.Set("allianceid", new Eve.Marshal.PyInt(alliance.Id));
            sessions.Enter(actor, session);
            var membershipChanges = new List<long>();
            var applicationWorker = new AllianceApplicationDueWorker(store, rig.Characters, scheduler, relations, bus,
                (character, _) => { membershipChanges.Add(character); return Task.CompletedTask; },
                characterSessions: sessions, readSovSnapshot: ReadSovereignty);
            await applicationWorker.RegisterAsync();
            await new AllianceCapitalDueWorker(store, scheduler, bus, ReadSovereignty).RegisterAsync();
            var changes = new List<CorporationStore.AllianceCapitalChanged>();
            bus.Subscribe("test.capital.join", [CorporationStore.AllianceCapitalChangedTopic], (context, _) =>
            {
                changes.Add(context.Event.Payload<CorporationStore.AllianceCapitalChanged>()!);
                return Task.CompletedTask;
            });
            await bus.PumpAsync();
            await store.SetAllianceCapitalSystemAsync(actor, alliance.Id, current, current);
            await bus.PumpAsync();
            Assert.Single(changes);
            await store.SetAllianceCapitalSystemAsync(actor, alliance.Id, lost, null);
            var pending = Assert.Single(await store.PendingAllianceCapitalJobsAsync());
            var application = await store.ApplyToAllianceAsync(applicant, alliance.Id, "join");
            await store.RespondToAllianceAsync(actor, application, null, 2, applicationWorker.ScheduleAcceptedAsync);
            await bus.PumpAsync();
            membershipChanges.Clear();
            sink.Packets.Clear();

            sov = Snapshot(current, other);
            rig.Now = DateTimeOffset.FromFileTime(pending.ValidAfterFileTime).ToUnixTimeMilliseconds();
            // Claim only the application job: the join notification reads the due capital before its own job can run.
            Assert.True(await scheduler.RunNowAsync(AllianceApplicationDueWorker.JobKind, $"alliance-application:{application}"));
            await bus.PumpAsync();
            Assert.Contains(applicant, membershipChanges);
            Assert.Contains(await store.AllianceMembersAsync(alliance.Id), member => member.CorporationId == applicantCorp.Id);
            Assert.Contains(sink.Packets, packet =>
            {
                if (packet is not Eve.Marshal.PyObject { Args: Eve.Marshal.PyTuple body } || body.Items.Count < 3 ||
                    body.Items[2] is not Eve.Marshal.PyObject { Args: Eve.Marshal.PyTuple destination } || destination.Items.Count < 2)
                    return false;
                return Eve.Macho.JsSemantics.StringValue(destination.Items[1]) == "OnAllianceMemberChanged";
            });
            await using (var state = rig.Source.CreateCommand($"SELECT current_capital_system_id,new_capital_system_id,new_capital_system_valid_after_filetime FROM {schema}.alliances WHERE id=$1"))
            {
                state.Parameters.AddWithValue(alliance.Id);
                await using var reader = await state.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(current, reader.GetInt64(0));
                Assert.True(reader.IsDBNull(1));
                Assert.Equal(0L, reader.GetInt64(2));
            }
            Assert.False(await scheduler.RunNowAsync(AllianceCapitalDueWorker.JobKind, AllianceCapitalDueWorker.Key(pending)));
            Assert.Single(changes);
        }
        finally
        {
            foreach (var name in new[] { relationsSchema, eventsSchema, schedulerSchema })
            {
                await using var cleanup = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {name} CASCADE");
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    private sealed class NoticeSink : Eve.Services.IPacketSink
    {
        public List<Eve.Marshal.PyValue> Packets { get; } = [];
        public void Send(Eve.Marshal.PyValue packet) => Packets.Add(packet);
    }

}
