using System.Text.Json;
using Eve.Characters;
using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>What the host tells the other domains (missions, insurance, kill records, corporations): an NPC was destroyed, a ship was lost, a pilot's affiliation changed.</summary>
public class SpaceEventsTests
{
    private static readonly double[] Place = [1000.5, -20.25, 300];
    private static readonly double[] Facing = [0, 1, 0];
    private static readonly SimWreckKind FrigateWreck = new(26506, "Caldari Frigate Wreck", 3117);

    private const int Ibis = 601;

    private static async Task<(Rig Rig, Created Character, ClientSession Session)> InSpaceAsync(Rig? shared = null, string name = "Space Tester", int account = 1, long sessionId = 1, int shipTypeId = Rig.Cockroach)
    {
        var rig = shared ?? await Rig.CreateAsync();
        var character = await rig.NewCharacterAsync(name, account, shipTypeId);
        var session = await rig.SessionAsync(character, sessionId);
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        await rig.BindBeyonceAsync(session);
        Events.Of(session);
        return (rig, character, session);
    }

    private static async Task<SimSpawn> SpawnAsync(Rig rig, ClientSession session)
    {
        var report = await rig.Space.SpawnNpcsAsync(session, "Blood Visionary", 1, CancellationToken.None);
        Assert.Null(report.Error);
        return rig.Sim.Heard.OfType<SimSpawn>().Last();
    }

    private static SimDestroyed NpcDestroyed(SimSpawn spawn, long killerShip) =>
        new(1UL << 62, spawn.Ship.ShipId, 4_300_000_000_000_001, Place, Facing, 47, killerShip);

    private static SimDestroyed ShipDestroyed(ClientSession session, long shipId, long killerShip) =>
        new((ulong)session.SessionId, shipId, 0, Place, Facing, 47, killerShip, FrigateWreck);

    [PgFact]
    public async Task An_applied_illegal_attack_reports_only_the_matching_public_pilot_to_the_simulation()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var solarSystemId = session.GetInt("solarsystemid")!.Value;

        rig.Space.ReportEmpireSentryOffense(character.CharacterId, solarSystemId);
        rig.Space.ReportEmpireSentryOffense(character.CharacterId, solarSystemId + 1);
        rig.Space.ReportEmpireSentryOffense(character.CharacterId + 1, solarSystemId);

        Assert.Equal(new SimEmpireSentryOffense((ulong)session.SessionId),
            Assert.Single(rig.Sim.Heard.OfType<SimEmpireSentryOffense>()));
    }

    [PgFact]
    public async Task Only_registered_empire_sentries_in_the_pilots_system_start_the_npc_timer()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var _ = rig;
        var system = rig.Space.SolarSystemOf(session)!.Value;
        const long sentry = 980_100_000_001, other = sentry + 1;
        const int sentryType = 3739;
        var calls = new System.Collections.Concurrent.ConcurrentQueue<long>();
        rig.Space.RecordNpcTimerAsync = (characterId, _) =>
        {
            calls.Enqueue(characterId);
            return Task.CompletedTask;
        };

        void Hit(long source)
        {
            var damage = Py.Dict(("attackType", new PyStr("otherPlayerWeapons")),
                ("source", new PyLong(source)), ("target", new PyLong(character.ShipId)));
            rig.Sim.Say(new SimNotify((ulong)session.SessionId, "OnDamageMessage", "clientID",
                MarshalCodec.Encode(Py.Tuple(damage))));
        }

        rig.Sim.Say(new SimDamageableEntityUpserted(system + 1, sentry, sentryType, 1, 0, 0, 0));
        Hit(sentry);
        rig.Sim.Say(new SimDamageableEntityUpserted(system, other, Ibis, 1, 0, 0, 0));
        Hit(other);
        rig.Sim.Say(new SimDamageableEntityUpserted(system, sentry, sentryType, 1, 0, 0, 0));
        Hit(sentry);
        await rig.Space.QuiesceAsync();
        rig.Sim.Say(new SimDamageableEntityRemoved(system, sentry));
        Hit(sentry);
        await rig.Space.QuiesceAsync();

        Assert.Equal(character.CharacterId, Assert.Single(calls));
    }

    [PgFact]
    public async Task An_npc_destroyed_by_a_pilot_is_raised_with_the_pilots_character_what_it_was_and_where()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        var kills = new List<NpcKill>();
        rig.Space.NpcDestroyed += kills.Add;
        var spawn = await SpawnAsync(rig, session);

        rig.Sim.Say(NpcDestroyed(spawn, c.ShipId));
        await Rig.UntilAsync(() => kills.Count == 1);

        var kill = Assert.Single(kills);
        Assert.Equal((c.CharacterId, spawn.Ship.TypeId, (long)session.GetInt("solarsystemid")!.Value, spawn.Ship.ShipId), (kill.FinalBlowCharacterId, kill.NpcTypeId, (long)kill.SolarSystemId, kill.ShipId));
        Assert.Equal("Blood Visionary", kill.Profile.Name);
    }

    [PgFact]
    public async Task An_npc_nobody_dealt_the_last_blow_to_is_raised_with_no_character_and_a_handler_that_fails_does_not_stop_the_others_or_the_bounty()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        var kills = new List<NpcKill>();
        rig.Space.NpcDestroyed += _ => throw new InvalidOperationException("a handler that fails");
        rig.Space.NpcDestroyed += kills.Add;
        var first = await SpawnAsync(rig, session);
        var second = await SpawnAsync(rig, session);

        rig.Sim.Say(NpcDestroyed(first, 0));
        // the last blow was another NPC's
        rig.Sim.Say(NpcDestroyed(second, first.Ship.ShipId));
        await Rig.UntilAsync(() => kills.Count == 2);

        Assert.All(kills, kill => Assert.Equal(0, kill.FinalBlowCharacterId));
        Assert.Contains(rig.Log, line => line.Contains("a handler of NpcDestroyed failed: a handler that fails"));
        // a ship the host did not spawn is not an NPC of ours
        rig.Sim.Say(new SimDestroyed(1UL << 62, 4_200_000_000_000_001, 0, Place, Facing, 47, c.ShipId));
        await rig.Space.QuiesceAsync();
        Assert.Equal(2, kills.Count);
    }

    [PgFact]
    public async Task The_kill_is_raised_after_the_bounty_was_recorded()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        var seen = new List<int>();
        rig.Space.NpcDestroyed += _ => seen.Add(rig.Bounties.PendingAsync().Result.Count);
        var spawn = await SpawnAsync(rig, session);

        rig.Sim.Say(NpcDestroyed(spawn, c.ShipId));
        await Rig.UntilAsync(() => seen.Count == 1);

        Assert.Equal([1], seen);
    }

    [Theory]
    [InlineData("me", false, false)]
    [InlineData("otherPlayerWeapons", true, false)]
    [InlineData("otherPlayerWeapons", true, true)]
    public void Damage_notifications_select_the_firing_turrets_and_the_correct_combat_log_setting(string attackType, bool incoming, bool npcHullWeapon)
    {
        const long ownShip = 101, otherShip = 102, character = 103, otherCharacter = 104;
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var session = new ClientSession(new Sink()) { SessionId = 7, ClientId = 7, CharacterId = character, UserId = 1 };
        const int system = 30_000_001, hullType = 90001, fittedWeaponType = 90002;
        space.EnterPilotForTest(session, character, ownShip, Ibis, system);
        var source = incoming ? otherShip : ownShip;
        var target = incoming ? ownShip : otherShip;
        var owner = incoming ? otherCharacter : character;
        var weapon = npcHullWeapon ? hullType : fittedWeaponType;
        if (npcHullWeapon)
            sim.Say(new SimDamageableEntityUpserted(system, source, hullType, owner, owner, 0, 0));
        var damage = new PyDict([
            new(new PyStr("attackType"), new PyStr(attackType)),
            new(new PyStr("source"), new PyInt(source)),
            new(new PyStr("target"), new PyInt(target)),
            new(new PyStr("owner"), Py.Tuple(new PyInt(2), new PyInt(owner))),
            new(new PyStr("weapon"), new PyInt(weapon)),
            new(new PyStr("attackerID"), new PyInt(source)),
            new(new PyStr("hitQuality"), new PyInt(3)),
            new(new PyStr("damage"), new PyReal(42.5)),
        ]);
        sim.Say(new SimNotify((ulong)session.SessionId, "OnDamageMessage", "clientID",
            MarshalCodec.Encode(Py.Tuple(damage))));

        var note = Assert.Single(Events.Of(session), note => note.Name == "OnDamageMessage");
        var fields = Assert.IsType<PyDict>(Assert.Single(note.Args)).Entries
            .ToDictionary(entry => JsSemantics.StringValue(entry.Key)!, entry => entry.Value);
        Assert.Equal(attackType, JsSemantics.StringValue(fields["attackType"]));
        Assert.Equal(new PyReal(42.5), fields["damage"]);
        Assert.Equal(3L, Events.Number(fields["hitQuality"]));
        if (incoming)
        {
            Assert.DoesNotContain("target", fields.Keys);
            Assert.Equal(source, Events.Number(fields["source"]));
            Assert.Equal(source, Events.Number(fields["attackerID"]));
            if (npcHullWeapon)
            {
                Assert.DoesNotContain("owner", fields.Keys);
                Assert.DoesNotContain("weapon", fields.Keys);
            }
            else
            {
                Assert.Equal(owner, Events.Number(Assert.IsType<PyTuple>(fields["owner"]).Items[1]));
                Assert.Equal(weapon, Events.Number(fields["weapon"]));
            }
        }
        else
        {
            Assert.Equal(target, Events.Number(fields["target"]));
            Assert.Equal(weapon, Events.Number(fields["weapon"]));
            Assert.DoesNotContain("source", fields.Keys);
            Assert.DoesNotContain("owner", fields.Keys);
        }
    }

    [PgFact]
    public async Task An_npc_killmail_event_keeps_the_pilots_damage_and_the_npc_identity()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        await rig.UseBusAsync();
        var spawn = await SpawnAsync(rig, session);
        var damage = new PyDict([
            new(new PyStr("attackType"), new PyStr("me")),
            new(new PyStr("source"), new PyLong(c.ShipId)),
            new(new PyStr("target"), new PyLong(spawn.Ship.ShipId)),
            new(new PyStr("weapon"), new PyInt(216)),
            new(new PyStr("damage"), new PyReal(123.5)),
            new(new PyStr("owner"), Py.Tuple(new PyInt(2), new PyLong(c.CharacterId))),
        ]);
        rig.Sim.Say(new SimNotify((ulong)session.SessionId, "OnDamageMessage", "clientID",
            MarshalCodec.Encode(Py.Tuple(damage))));
        var outgoing = Assert.Single(Events.Of(session), note => note.Name == "OnDamageMessage");
        var clientDamage = Assert.IsType<PyDict>(Assert.Single(outgoing.Args));
        Assert.DoesNotContain(clientDamage.Entries,
            entry => JsSemantics.StringValue(entry.Key) is "owner" or "source");
        Assert.Contains(clientDamage.Entries,
            entry => JsSemantics.StringValue(entry.Key) == "target" && Events.Number(entry.Value) == spawn.Ship.ShipId);
        rig.Sim.Say(NpcDestroyed(spawn, c.ShipId));

        var announced = await AnnouncedAsync(rig, 3);
        var (_, json) = Assert.Single(announced, entry => entry.Topic == ShipKillmailEvent.Topic);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(System.Text.Json.JsonValueKind.Null, root.GetProperty("characterId").ValueKind);
        Assert.Equal(spawn.Ship.ShipId, root.GetProperty("shipId").GetInt64());
        Assert.Equal(spawn.Ship.TypeId, root.GetProperty("shipTypeId").GetInt32());
        Assert.Equal(123.5, root.GetProperty("damageTaken").GetDouble());
        Assert.Equal(15_000m, root.GetProperty("bountyClaimed").GetDecimal());
        var attacker = Assert.Single(root.GetProperty("attackers").EnumerateArray());
        Assert.Equal(c.CharacterId, attacker.GetProperty("characterId").GetInt64());
        Assert.Equal(123.5, attacker.GetProperty("damageDone").GetDouble());
        Assert.Equal(216, attacker.GetProperty("weaponTypeId").GetInt32());
    }

    [PgFact]
    public async Task Failed_npc_report_publication_rolls_back_settlement_and_replays_the_captured_kill()
    {
        await using var rig = await Rig.CreateAsync(npcLoot: true);
        var (_, character, session) = await InSpaceAsync(rig);
        rig.Space.Events = rig.Events;
        var spawn = await SpawnAsync(rig, session);
        var killed = 0;
        rig.Space.NpcDestroyed += _ => killed++;
        await using var block = rig.Source.CreateCommand($"""
            ALTER TABLE {rig.EventsSchema}.outbox ADD CONSTRAINT fail_report CHECK (topic <> 'ship.killmail.created') NOT VALID;
            CREATE SEQUENCE {rig.EventsSchema}.capture_attempt;
            CREATE FUNCTION {rig.EventsSchema}.fail_first_capture() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF nextval('{rig.EventsSchema}.capture_attempt') = 1 THEN
                    RAISE EXCEPTION 'retry capture' USING ERRCODE = '40001';
                END IF;
                RETURN NEW;
            END; $$;
            CREATE TRIGGER fail_first_capture BEFORE INSERT ON {rig.EventsSchema}.outbox
            FOR EACH ROW WHEN (NEW.topic = 'space.npc.destroyed') EXECUTE FUNCTION {rig.EventsSchema}.fail_first_capture();
            """);
        await block.ExecuteNonQueryAsync();
        var death = NpcDestroyed(spawn, character.ShipId) with
        {
            WreckId = 0, WreckKind = FrigateWreck, ShipTypeId = spawn.Ship.TypeId, SimulationOwned = false,
            SolarSystemId = (int)session.GetInt("solarsystemid")!.Value, OccurredAtFiletime = Py.FileTimeFromUnixMs(rig.Now),
        };
        rig.Sim.Say(death);
        await rig.Space.QuiesceAsync();
        await rig.Events.PumpAsync();
        Assert.Equal(1, (await rig.Events.StatusAsync()).Single(row => row.Name == SpaceSessions.NpcDeathSubscriber).Failures);
        Assert.Empty(await rig.Bounties.PendingAsync());
        Assert.Equal(0, killed);
        Assert.DoesNotContain(rig.Sim.Heard.OfType<SimPlaceWreck>(), wreck => wreck.LauncherId == spawn.Ship.ShipId);

        await using var unblock = rig.Source.CreateCommand($"ALTER TABLE {rig.EventsSchema}.outbox DROP CONSTRAINT fail_report");
        await unblock.ExecuteNonQueryAsync();
        var restarted = new Eve.Events.EventBus(rig.Source,
            new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema), null, rig.EventsSchema);
        rig.Space.Events = restarted;
        rig.Now += 2000;
        rig.Sim.Say(death);
        await rig.Space.QuiesceAsync();
        await restarted.PumpAsync();
        await restarted.PumpAsync();
        Assert.Equal(1, killed);
        Assert.Equal(1, Assert.Single(await rig.Bounties.PendingAsync()).Kills);
        Assert.Single(rig.Sim.Heard.OfType<SimPlaceWreck>(), wreck => wreck.LauncherId == spawn.Ship.ShipId);
        await using var events = rig.Source.CreateCommand($"""
            SELECT topic FROM {rig.EventsSchema}.outbox WHERE topic IN ('npc.killed', 'ship.killmail.created')
            AND (payload->>'shipId')::bigint = $1 ORDER BY id
            """);
        events.Parameters.Add(new Npgsql.NpgsqlParameter { Value = spawn.Ship.ShipId });
        await using var reader = await events.ExecuteReaderAsync();
        var topics = new List<string>();
        while (await reader.ReadAsync()) topics.Add(reader.GetString(0));
        Assert.Equal([ShipKillmailEvent.Topic, "npc.killed"], topics);
    }

    [PgFact]
    public async Task Resident_bounty_and_report_retry_together_and_distinguish_a_reused_scene_id()
    {
        var (rig, character, session) = await InSpaceAsync();
        await using var cleanup = rig;
        rig.Space.Events = rig.Events;
        var system = (int)session.GetInt("solarsystemid")!.Value;
        var death = new SimDestroyed(SpaceSessions.SimNpcSessionBase + 8, 980_100_000_002, 0, Place, Facing, 47,
            character.ShipId, ShipTypeId: 23245, SolarSystemId: system, OccurredAtFiletime: Py.FileTimeFromUnixMs(rig.Now),
            SimulationOwned: true);
        await using var block = rig.Source.CreateCommand(
            $"ALTER TABLE {rig.EventsSchema}.outbox ADD CONSTRAINT fail_report CHECK (topic <> 'ship.killmail.created') NOT VALID");
        await block.ExecuteNonQueryAsync();
        rig.Sim.Say(death);
        await rig.Space.QuiesceAsync();
        await rig.Events.PumpAsync();
        Assert.Equal(1, (await rig.Events.StatusAsync()).Single(row => row.Name == "space.npc.settle-resident").Failures);
        Assert.Empty(await rig.Bounties.PendingAsync());
        Assert.DoesNotContain(Events.Of(session), note => note.Name == "OnBountyAddedToPayout");

        await using var unblock = rig.Source.CreateCommand($"ALTER TABLE {rig.EventsSchema}.outbox DROP CONSTRAINT fail_report");
        await unblock.ExecuteNonQueryAsync();
        var restarted = new Eve.Events.EventBus(rig.Source,
            new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, null, rig.SchedulerSchema), null, rig.EventsSchema);
        rig.Space.Events = restarted;
        rig.Now += 2000;
        rig.Sim.Say(death);
        await rig.Space.QuiesceAsync();
        await restarted.PumpAsync();
        await restarted.PumpAsync();
        var first = Assert.Single(await rig.Bounties.PendingAsync());
        Assert.Equal(1, first.Kills);
        Assert.True(first.Amount > 0);
        Assert.Single(Events.Of(session), note => note.Name == "OnBountyAddedToPayout");

        var next = death with { OccurredAtFiletime = Py.FileTimeFromUnixMs(rig.Now) };
        rig.Sim.Say(next);
        rig.Sim.Say(next);
        await rig.Space.QuiesceAsync();
        await restarted.PumpAsync();
        await restarted.PumpAsync();
        var bucket = Assert.Single(await rig.Bounties.PendingAsync());
        Assert.Equal(2, bucket.Kills);
        Assert.Equal(2 * first.Amount, bucket.Amount);
        Assert.Equal([death.ShipId, death.ShipId], bucket.SourceReferences);
        await using var reports = rig.Source.CreateCommand($"""
            SELECT count(*) FROM {rig.EventsSchema}.outbox
            WHERE topic = 'ship.killmail.created' AND (payload->>'shipId')::bigint = $1 AND (payload->>'bountyClaimed')::numeric = $2
            """);
        reports.Parameters.Add(new Npgsql.NpgsqlParameter { Value = death.ShipId });
        reports.Parameters.Add(new Npgsql.NpgsqlParameter { Value = first.Amount });
        Assert.Equal(2L, await reports.ExecuteScalarAsync());
    }

    [PgFact]
    public async Task A_sim_resident_npc_destruction_uses_the_pilots_damage_and_the_simulated_identity()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        await rig.UseBusAsync();
        const long npcShipId = 980_100_000_002;
        const int npcTypeId = 52_182;
        const int npcCorporationId = 1_000_298;
        var damage = new PyDict([
            new(new PyStr("attackType"), new PyStr("me")),
            new(new PyStr("source"), new PyLong(c.ShipId)),
            new(new PyStr("target"), new PyLong(npcShipId)),
            new(new PyStr("weapon"), new PyInt(216)),
            new(new PyStr("damage"), new PyReal(123.5)),
            new(new PyStr("owner"), Py.Tuple(new PyInt(2), new PyLong(c.CharacterId))),
        ]);
        rig.Sim.Say(new SimNotify((ulong)session.SessionId, "OnDamageMessage", "clientID",
            MarshalCodec.Encode(Py.Tuple(damage))));
        rig.Sim.Say(new SimDestroyed(SpaceSessions.SimNpcSessionBase + 8, npcShipId, 0,
            Place, Facing, 34, c.ShipId, null, npcTypeId, npcCorporationId));

        var announced = await AnnouncedAsync(rig, 2);
        var (_, json) = Assert.Single(announced, entry => entry.Topic == ShipKillmailEvent.Topic);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(System.Text.Json.JsonValueKind.Null, root.GetProperty("characterId").ValueKind);
        Assert.Equal(npcShipId, root.GetProperty("shipId").GetInt64());
        Assert.Equal(npcCorporationId, root.GetProperty("corporationId").GetInt64());
        Assert.Equal(npcTypeId, root.GetProperty("shipTypeId").GetInt32());
        Assert.Equal((int)session.GetInt("solarsystemid")!.Value, root.GetProperty("solarSystemId").GetInt32());
        Assert.Equal(123.5, root.GetProperty("damageTaken").GetDouble());
        var attacker = Assert.Single(root.GetProperty("attackers").EnumerateArray());
        Assert.Equal(c.CharacterId, attacker.GetProperty("characterId").GetInt64());
        Assert.Equal(216, attacker.GetProperty("weaponTypeId").GetInt32());
    }

    [PgFact]
    public async Task An_untracked_npc_damage_owner_is_not_misattributed_as_a_character_in_the_killmail()
    {
        var (rig, _, session) = await InSpaceAsync();
        await using var _ = rig;
        await rig.UseBusAsync();
        const long npcShipId = 2_700_000_009;
        const int npcCorporationId = 1_000_125;
        var damage = new PyDict([
            new(new PyStr("attackType"), new PyStr("otherPlayerWeapons")),
            new(new PyStr("source"), new PyLong(npcShipId)),
            new(new PyStr("target"), new PyLong(session.GetInt("shipid")!.Value)),
            new(new PyStr("weapon"), new PyInt(216)),
            new(new PyStr("damage"), new PyReal(123.5)),
            new(new PyStr("owner"), Py.Tuple(new PyInt(2), new PyLong(npcCorporationId))),
        ]);
        rig.Sim.Say(new SimNotify((ulong)session.SessionId, "OnDamageMessage", "clientID",
            MarshalCodec.Encode(Py.Tuple(damage))));
        rig.Sim.Say(ShipDestroyed(session, session.GetInt("shipid")!.Value, npcShipId));

        var announced = await AnnouncedAsync(rig, 1);
        var (_, json) = Assert.Single(announced, entry => entry.Topic == ShipKillmailEvent.Topic);
        using var document = JsonDocument.Parse(json);
        var attacker = Assert.Single(document.RootElement.GetProperty("attackers").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, attacker.GetProperty("characterId").ValueKind);
        Assert.Equal(npcCorporationId, attacker.GetProperty("corporationId").GetInt64());
        Assert.Equal(0, attacker.GetProperty("shipTypeId").GetInt32());
        Assert.Equal(123.5, attacker.GetProperty("damageDone").GetDouble());
    }

    [PgFact]
    public async Task A_ship_destroyed_by_an_npc_is_raised_as_lost_with_its_type_and_the_cause()
    {
        var (rig, c, session) = await InSpaceAsync(shipTypeId: Ibis);
        await using var _ = rig;
        var lost = new List<ShipLoss>();
        rig.Space.ShipLost += lost.Add;
        var spawn = await SpawnAsync(rig, session);
        var type = (await rig.Items.GetAsync(c.ShipId))!.TypeId;

        var destroyed = ShipDestroyed(session, c.ShipId, spawn.Ship.ShipId) with
        {
            OccurredAtFiletime = Py.FileTimeFromUnixMs(1_700_000_000_000) + 1,
        };
        rig.Sim.Say(destroyed);
        await Rig.UntilAsync(() => lost.Count == 1);

        Assert.Equal(new ShipLoss(c.CharacterId, c.ShipId, type, ShipLossCause.Npc, (int)session.GetInt("solarsystemid")!.Value, 0)
        {
            OccurredAtFiletime = destroyed.OccurredAtFiletime,
        }, Assert.Single(lost) with { Contents = null });
    }

    [PgFact]
    public async Task A_ship_nobody_is_known_to_have_destroyed_is_lost_for_an_unknown_cause_and_self_destruction_says_so()
    {
        var (rig, c, session) = await InSpaceAsync(shipTypeId: Ibis);
        await using var _ = rig;
        var lost = new List<ShipLoss>();
        rig.Space.ShipLost += lost.Add;

        var asked = rig.Space.SelfDestructAsync(session, CancellationToken.None);
        await Rig.UntilAsync(() => rig.Sim.Heard.OfType<SimDestroy>().Any());
        rig.Sim.Say(ShipDestroyed(session, c.ShipId, 0));
        await asked;

        Assert.Equal(ShipLossCause.SelfDestruct, Assert.Single(lost).Cause);

        // the capsule the pilot flies now is destroyed too: a capsule is not a ship that is lost
        rig.Sim.Say(ShipDestroyed(session, session.GetInt("shipid")!.Value, 0));
        await Task.Delay(500);
        Assert.Single(lost);
    }

    [PgFact]
    public async Task A_ship_destroyed_by_another_pilot_names_the_killers_character_and_a_handler_that_fails_does_not_stop_the_loss_being_told()
    {
        var (rig, victim, victimSession) = await InSpaceAsync(shipTypeId: Ibis);
        await using var _ = rig;
        var (_, killer, killerSession) = await InSpaceAsync(rig, "Killer Pilot", 2, 2);
        await rig.UseBusAsync();
        const int killerCorporation = 98_200_221;
        const int killerFaction = 500_002;
        const int victimFaction = 500_004;
        killerSession.Set("corpid", new PyInt(killerCorporation));
        killerSession.Set("warfactionid", new PyInt(killerFaction));
        victimSession.Set("warfactionid", new PyInt(victimFaction));
        rig.Space.ReadBountySharersAsync = (hunter, _) => Task.FromResult<IReadOnlyList<long>>([hunter, hunter + 1]);
        var lost = new List<ShipLoss>();
        rig.Space.ShipLost += _ => throw new InvalidOperationException("an insurance that failed");
        rig.Space.ShipLost += lost.Add;

        var damage = new PyDict([
            new(new PyStr("attackType"), new PyStr("otherPlayerWeapons")),
            new(new PyStr("source"), new PyLong(killer.ShipId)),
            new(new PyStr("target"), new PyLong(victim.ShipId)),
            new(new PyStr("weapon"), new PyInt(216)),
            new(new PyStr("damage"), new PyReal(44.5)),
            new(new PyStr("owner"), Py.Tuple(new PyInt(2), new PyLong(killer.CharacterId))),
        ]);
        rig.Sim.Say(new SimNotify((ulong)victimSession.SessionId, "OnDamageMessage", "clientID",
            MarshalCodec.Encode(Py.Tuple(damage))));
        var incoming = Assert.Single(Events.Of(victimSession, clear: false), note => note.Name == "OnDamageMessage");
        var clientDamage = Assert.IsType<PyDict>(Assert.Single(incoming.Args));
        Assert.Contains(clientDamage.Entries,
            entry => JsSemantics.StringValue(entry.Key) == "source" && Events.Number(entry.Value) == killer.ShipId);
        var owner = Assert.Single(clientDamage.Entries, entry => JsSemantics.StringValue(entry.Key) == "owner");
        Assert.Equal(killer.CharacterId, Events.Number(Assert.IsType<PyTuple>(owner.Value).Items[1]));
        rig.Sim.Say(ShipDestroyed(victimSession, victim.ShipId, killer.ShipId));
        await Rig.UntilAsync(() => lost.Count == 1);

        var announced = await AnnouncedAsync(rig, 1);
        var (_, json) = Assert.Single(announced, entry => entry.Topic == ShipKillmailEvent.Topic);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(victimFaction, document.RootElement.GetProperty("victimWarFactionId").GetInt64());
        Assert.Equal([killer.CharacterId, killer.CharacterId + 1],
            document.RootElement.GetProperty("bountySharers").EnumerateArray().Select(member => member.GetInt64()).ToArray());
        var attacker = Assert.Single(document.RootElement.GetProperty("attackers").EnumerateArray());
        Assert.Equal(killerCorporation, attacker.GetProperty("corporationId").GetInt64());
        Assert.Equal(killerFaction, attacker.GetProperty("warFactionId").GetInt64());

        var loss = Assert.Single(lost);
        Assert.Equal((victim.CharacterId, ShipLossCause.Player, killer.CharacterId), (loss.CharacterId, loss.Cause, loss.KillerCharacterId));
        Assert.Contains(rig.Log, line => line.Contains("a handler of ShipLost failed: an insurance that failed"));
        // and the client was told that the pilot is in a capsule
        Assert.Contains(Events.Of(victimSession, clear: false), e => e.Name == "OnPodOrCorvetteAssembly");
    }

    // ── a pilot's affiliation changed ────────────────────────────────────────

    [PgFact]
    public async Task A_pilot_whose_corporation_changed_has_its_ship_given_to_the_simulation_again_with_the_new_affiliation()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        var heard = rig.Sim.Heard.Count;

        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Characters.SetAffiliationAsync(connection, transaction, c.CharacterId, 98_000_001, 99_000_001, null);
            await transaction.CommitAsync();
        }
        await rig.Space.AffiliationChangedAsync(c.CharacterId);

        var changed = Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimShipChanged>());
        Assert.Equal(((ulong)session.SessionId, c.ShipId, 98_000_001, 99_000_001), (changed.SessionId, changed.Ship.ShipId, changed.Ship.CorporationId, changed.Ship.AllianceId));
    }

    [PgFact]
    public async Task A_character_that_does_not_fly_a_ship_in_space_is_nothing_to_the_simulation()
    {
        var rig = await Rig.CreateAsync();
        await using var _ = rig;
        var docked = await rig.NewCharacterAsync("Docked One", 2);
        await rig.SessionAsync(docked, 2);
        var heard = rig.Sim.Heard.Count;

        await rig.Space.AffiliationChangedAsync(docked.CharacterId);
        await rig.Space.AffiliationChangedAsync(123456);

        Assert.Empty(rig.Sim.Heard.Skip(heard));
    }

    private static async Task<List<(string Topic, string Json)>> AnnouncedAsync(Rig rig, int count)
    {
        for (var i = 0; i < 400; i++)
        {
            await rig.Bus!.PumpAsync();
            lock (rig.Announced)
            {
                if (rig.Announced.Count >= count)
                {
                    return [.. rig.Announced];
                }
            }
            await Task.Delay(10);
        }
        throw new Xunit.Sdk.XunitException("the event never came");
    }

    [PgFact]
    public async Task A_kill_is_announced_on_the_events_bus_with_the_pilot_the_type_and_the_place()
    {
        var (rig, c, session) = await InSpaceAsync();
        await using var _ = rig;
        await rig.UseBusAsync();
        var spawn = await SpawnAsync(rig, session);
        var system = (long)session.GetInt("solarsystemid")!.Value;

        rig.Sim.Say(NpcDestroyed(spawn, c.ShipId));
        var (topic, json) = Assert.Single(await AnnouncedAsync(rig, 3), entry => entry.Topic == "npc.killed");

        Assert.Equal("npc.killed", topic);
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(
            (c.CharacterId, (long)spawn.Ship.TypeId, system, spawn.Ship.ShipId),
            (root.GetProperty("characterId").GetInt64(), root.GetProperty("typeId").GetInt64(), root.GetProperty("solarSystemId").GetInt64(), root.GetProperty("shipId").GetInt64()));
        Assert.False(string.IsNullOrEmpty(root.GetProperty("profile").GetString()));
    }

    [PgFact]
    public async Task A_lost_ship_is_announced_on_the_events_bus_with_its_cause()
    {
        var (rig, c, session) = await InSpaceAsync(shipTypeId: Ibis);
        await using var _ = rig;
        await rig.UseBusAsync();
        var spawn = await SpawnAsync(rig, session);
        var type = (await rig.Items.GetAsync(c.ShipId))!.TypeId;

        rig.Sim.Say(ShipDestroyed(session, c.ShipId, spawn.Ship.ShipId));
        var (topic, json) = Assert.Single(await AnnouncedAsync(rig, 2), entry => entry.Topic == "ship.lost");

        Assert.Equal("ship.lost", topic);
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal((c.CharacterId, c.ShipId, (long)type, "Npc"), (root.GetProperty("characterId").GetInt64(), root.GetProperty("shipId").GetInt64(), root.GetProperty("shipTypeId").GetInt64(), root.GetProperty("cause").GetString()));
    }

    [Fact]
    public async Task Transition_runtime_persists_before_simulation_session_and_notification()
    {
        using var timers = new Eve.Scheduler.LocalTimers();
        var runtime = new Eve.Services.Space.TransitionRuntime(timers);
        var order = new List<string>();

        var result = await runtime.ExecuteAsync(
            _ =>
            {
                order.Add("persist");
                return Task.FromResult(true);
            },
            committed => committed,
            (_, _) =>
            {
                order.Add("simulation");
                return Task.CompletedTask;
            },
            (_, _) =>
            {
                order.Add("session");
                return Task.FromResult(true);
            },
            (_, _) =>
            {
                order.Add("notification");
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.True(result);
        Assert.Equal(new[] { "persist", "simulation", "session", "notification" }, order);
    }

    [Fact]
    public async Task Transition_runtime_does_not_apply_side_effects_when_persistence_did_not_commit()
    {
        using var timers = new Eve.Scheduler.LocalTimers();
        var runtime = new Eve.Services.Space.TransitionRuntime(timers);
        var order = new List<string>();

        var result = await runtime.ExecuteAsync(
            _ =>
            {
                order.Add("persist");
                return Task.FromResult(false);
            },
            committed => committed,
            (_, _) =>
            {
                order.Add("simulation");
                return Task.CompletedTask;
            },
            (_, _) =>
            {
                order.Add("session");
                return Task.FromResult(true);
            },
            (_, _) =>
            {
                order.Add("notification");
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.False(result);
        Assert.Equal(new[] { "persist" }, order);
    }

    [PgFact]
    public async Task Transition_runtime_session_refusal_suppresses_notification_and_wakes_the_event_bus()
    {
        var (rig, _, _) = await InSpaceAsync();
        await using var rigCleanup = rig;

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var schedulerSchema = $"sc_transition_{suffix}";
        var eventsSchema = $"ev_transition_{suffix}";
        Eve.Events.EventBus? events = null;

        try
        {
            await Eve.Scheduler.DurableScheduler.MigrateAsync(rig.Source, schedulerSchema);
            await Eve.Events.EventBus.MigrateAsync(rig.Source, eventsSchema);
            var scheduler = new Eve.Scheduler.DurableScheduler(rig.Source, () => rig.Now, schema: schedulerSchema);
            var bus = new Eve.Events.EventBus(
                rig.Source,
                scheduler,
                new Eve.Events.EventBusOptions { PollMs = 60_000 },
                eventsSchema);
            events = bus;

            var delivered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            bus.Subscribe("transition-runtime-test", ["transition.runtime"], (context, _) =>
            {
                delivered.TrySetResult(context.Event.Topic);
                return Task.CompletedTask;
            });
            await bus.PumpAsync();
            await bus.StartAsync();

            using var timers = new Eve.Scheduler.LocalTimers();
            var runtime = new Eve.Services.Space.TransitionRuntime(timers, bus);
            var order = new List<string>();
            var result = await runtime.ExecuteAsync(
                async token =>
                {
                    order.Add("persist");
                    await using var connection = await rig.Source.OpenConnectionAsync(token);
                    await using var transaction = await connection.BeginTransactionAsync(token);
                    await bus.PublishAsync(
                        connection,
                        transaction,
                        "transition.runtime",
                        new { transitionId = 1 },
                        "transition-runtime-test",
                        token);
                    await transaction.CommitAsync(token);
                    return true;
                },
                committed => committed,
                (_, _) =>
                {
                    order.Add("simulation");
                    return Task.CompletedTask;
                },
                (_, _) =>
                {
                    order.Add("session");
                    return Task.FromResult(false);
                },
                (_, _) =>
                {
                    order.Add("notification");
                    return Task.CompletedTask;
                },
                CancellationToken.None);

            Assert.True(result);
            Assert.Equal(new[] { "persist", "simulation", "session" }, order);
            Assert.Equal("transition.runtime", await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            if (events is not null)
                await events.StopAsync();

            await using (var dropEvents = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {eventsSchema} CASCADE"))
                await dropEvents.ExecuteNonQueryAsync();
            await using (var dropScheduler = rig.Source.CreateCommand($"DROP SCHEMA IF EXISTS {schedulerSchema} CASCADE"))
                await dropScheduler.ExecuteNonQueryAsync();
        }
    }
}
