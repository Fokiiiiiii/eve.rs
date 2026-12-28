using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Tests;

public sealed class StructureControlTests
{
    private const long Structure = 1_040_000_000_001;
    private const int System = 30_000_142;

    private static ClientSession Docked(Sink sink)
    {
        var session = new ClientSession(sink) { SessionId = 7, ClientId = 7, CharacterId = 20, UserId = 1 };
        session.Set("shipid", new PyLong(501));
        session.Set("structureid", new PyLong(Structure));
        session.Set("solarsystemid", new PyInt(System));
        session.Set("solarsystemid2", new PyInt(System));
        session.Set("locationid", new PyInt(System));
        session.Set("corpid", new PyInt(98_000_001));
        return session;
    }

    [Fact]
    public async Task Docked_control_uses_the_real_observer_wire_and_changes_only_shipid()
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var sink = new Sink();
        var session = Docked(sink);
        var before = session.SnapshotAttributes();
        await space.SetStructureObserverAsync(session, System, Structure, 20, true, controlLeaseGeneration: 1);
        Assert.Empty(sink.Sent);
        Assert.Equal(501, session.GetInt("shipid"));
        Assert.Equal(new SimControlStructure(7, System, Structure, 20, true, 1), Assert.Single(sim.Heard.OfType<SimControlStructure>()));
        space.ApplyStructureControlSession(session, System, Structure, 501, System, false);
        Assert.Equal(Structure, session.GetInt("shipid"));
        foreach (var (name, value) in before.Where(pair => pair.Key != "shipid")) Assert.Equal(value, session.Get(name));
        Assert.Equal(["$sessionchange", "OnShipCosmeticsChanged"], Sequence.Of(session));

        var beyonce = new BeyonceService(space, () => 0);
        var bindCall = new ServiceCall
        {
            Session = session, Method = "MachoBindObject", Args = [Py.Tuple(new PyInt(System), new PyInt(5))],
        };
        var count = sim.Heard.Count;
        var binding = Assert.IsType<PyTuple>(MarshalCodec.Decode(MarshalCodec.Encode(await beyonce.MachoBindObject(bindCall))));
        var reference = Assert.IsType<PySubStruct>(binding.Items[0]);
        var bound = Assert.IsType<PyTuple>(Assert.IsType<PySubStream>(reference.Value).Decoded);
        var oid = global::System.Text.Encoding.UTF8.GetString(Assert.IsType<PyBytes>(bound.Items[0]).Value.Span);
        var updateCall = new ServiceCall
        {
            Session = session, Method = "UpdateStateRequest", BoundObjectId = oid, Args = [],
        };
        await beyonce.UpdateStateRequest(updateCall);
        Assert.Equal(count + 2, sim.Heard.Count);
        sim.Deliver(new SimNotify(7, "OnSlimItemChange", "clientID", MarshalCodec.Encode(Py.Tuple(new PyLong(Structure)))));
        Assert.Equal(["OnSlimItemChange"], Sequence.Of(session));
        await space.SetStructureObserverAsync(session, System, 0, 0, false, controlLeaseGeneration: 1);
        space.RestoreStructureControlSession(session, 501, System, false, System);
        Assert.Equal(501, session.GetInt("shipid"));
        Assert.Equal(Structure, session.GetInt("structureid"));
        Assert.False(space.IsStructureObserver(session));
        Assert.Equal(["$sessionchange", "OnShipCosmeticsChanged"], Sequence.Of(session));
        count = sim.Heard.Count;
        await beyonce.MachoBindObject(bindCall);
        await beyonce.UpdateStateRequest(updateCall);
        Assert.Equal(count, sim.Heard.Count);
    }

    [Theory]
    [InlineData("NO_SCENE", 2)]
    [InlineData("NO_STRUCTURE", 1)]
    public async Task Control_in_a_system_the_simulation_does_not_have_yet_puts_its_structures_there_first(string answer, int asked)
    {
        var sim = new FakeSim { ControlAnswer = answer };
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var entered = new List<int>();
        space.SystemEntered += entered.Add;
        space.RestoreStructuresAsync = (system, _) =>
        {
            Assert.Equal(System, system);
            sim.ControlAnswer = null;
            return Task.CompletedTask;
        };
        var session = Docked(new Sink());

        var refusal = await Record.ExceptionAsync(async () =>
            await space.SetStructureObserverAsync(session, System, Structure, 20, true, controlLeaseGeneration: 1));

        Assert.Equal(asked, sim.Heard.OfType<SimControlStructure>().Count());
        Assert.Equal(asked == 2, refusal is null);
        Assert.Equal(asked == 2 ? [System] : [], entered);
        Assert.Equal(asked == 2, space.IsStructureObserver(session));
    }

    private sealed class CountedInput(byte[] bytes) : global::System.Buffers.MemoryManager<byte>
    {
        public ReadOnlyMemory<byte> Payload => CreateMemory(bytes.Length);
        public int Reads { get; private set; }
        public override Span<byte> GetSpan() { Reads++; return bytes; }
        public override global::System.Buffers.MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Target_events_read_the_input_once_and_keep_the_dogma_and_plain_envelopes(bool observer)
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var session = Docked(new Sink());
        if (observer)
            await space.SetStructureObserverAsync(session, System, Structure, 20, true, controlLeaseGeneration: 1);
        else
            space.EnterPilotForTest(session, 20, 501, 1, System);

        void Deliver(PyValue args)
        {
            using var input = new CountedInput(MarshalCodec.Encode(args));
            sim.Deliver(new SimNotify(7, "OnTarget", "shipid", input.Payload));
            Assert.Equal(1, input.Reads);
        }
        var added = Py.Tuple(new PyStr("add"), new PyLong(Structure));
        var lost = Py.Tuple(new PyStr("otherlost"), new PyLong(Structure), new PyStr("Exploding"));
        Deliver(added);
        if (!observer)
        {
            var target = new HackableTarget(Structure, System, 1, false);
            Assert.Equal("ANALYZER_RANGE_UNAVAILABLE", await space.AnalyzerStartRefusalAsync(session, target, 0, CancellationToken.None));
        }
        Deliver(lost);
        Deliver(Py.Tuple());
        Deliver(PyNone.Instance);

        var events = Events.Of(session);
        Assert.Equal(["OnMultiEvent", "OnTarget", "OnTarget", "OnTarget"], events.Select(e => e.Name));
        Assert.Equal("clientID", events[0].IdType);
        var timed = Assert.IsType<PyTuple>(Assert.Single(Assert.IsType<PyList>(Assert.Single(events[0].Args)).Items));
        var targetEvent = Assert.IsType<PyTuple>(timed.Items[0]);
        Assert.Equal("OnTarget", JsSemantics.StringValue(targetEvent.Items[0]));
        Assert.Equal("add", JsSemantics.StringValue(targetEvent.Items[1]));
        Assert.Equal(Structure, Events.Number(targetEvent.Items[2]));
        Assert.Equal(new PyLong(Py.FileTimeFromUnixMs(0)), timed.Items[1]);
        Assert.All(events.Skip(1), notice => Assert.Equal("shipid", notice.IdType));
        Assert.Equal(3, events[1].Args.Length);
        Assert.Equal("otherlost", JsSemantics.StringValue(events[1].Args[0]));
        Assert.Equal(Structure, Events.Number(events[1].Args[1]));
        Assert.Equal("Exploding", JsSemantics.StringValue(events[1].Args[2]));
        Assert.Empty(events[2].Args);
        Assert.Empty(events[3].Args);
    }

    [Fact]
    public async Task Docked_controller_queries_structure_health_without_a_personal_ship_in_space()
    {
        var sim = new FakeSim { ConditionAnswer = new SimCondition(0.2, 0.4, 0.6, 0.3) };
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var session = Docked(new Sink());
        await space.SetStructureObserverAsync(session, System, Structure, 20, true, controlLeaseGeneration: 1);
        var condition = await space.ConditionAsync(session, CancellationToken.None);
        Assert.NotNull(condition);
        Assert.Equal(0.2, condition.Damage);
        Assert.Equal(0.6, condition.ShieldCharge);
        Assert.Contains(sim.Heard, message => message is SimCommand { Code: SimCommands.GetCondition });
    }

    [Fact]
    public async Task Refused_or_disconnected_observer_bind_changes_no_session_attributes()
    {
        var sim = new FakeSim { ControlAnswer = "STRUCTURE_TOO_FAR" };
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var sink = new Sink();
        var session = Docked(sink);
        await Assert.ThrowsAsync<MachoWrappedException>(() => space.SetStructureObserverAsync(session, System, Structure, 20, true, controlLeaseGeneration: 1).AsTask());
        Assert.Equal(501, session.GetInt("shipid"));
        Assert.Empty(sink.Sent);
        Assert.False(space.IsStructureObserver(session));
        space.StructureControlLeaseGenerationOf = (_, _, _) => Task.FromResult<long?>(2);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            space.SetStructureObserverAsync(session, System, Structure, 20, true, controlLeaseGeneration: 1).AsTask());
        Assert.Equal(501, session.GetInt("shipid"));
        Assert.Empty(sink.Sent);
        Assert.False(space.IsStructureObserver(session));

        space.StructureControlLeaseGenerationOf = null;
        sim.IsConnected = false;
        await Assert.ThrowsAsync<SimUnavailableException>(() => space.SetStructureObserverAsync(session, System, Structure, 20, true, controlLeaseGeneration: 1).AsTask());
        Assert.False(space.IsStructureObserver(session));
    }

    private static async Task<(Rig Rig, Eve.Characters.Created Character, ClientSession Session)> FlyingAsync()
    {
        var rig = await Rig.CreateAsync();
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>([]);
        var character = await rig.NewCharacterAsync();
        var session = await rig.SessionAsync(character);
        session.Set("corpid", new PyLong((await rig.Characters.GetAsync(character.CharacterId))!.CorporationId));
        var oid = await rig.BindShipAsync(session);
        await rig.ShipCallAsync(session, "Undock", oid, new PyLong(session.GetInt("shipid")!.Value), PyBool.False);
        Events.Of(session);
        return (rig, character, session);
    }

    [PgFact]
    public async Task Boarding_and_returning_keep_the_personal_physical_ship_and_its_persisted_active_id()
    {
        var (rig, character, session) = await FlyingAsync();
        await using var _ = rig;
        var ship = session.GetInt("shipid")!.Value;
        var system = rig.Space.SolarSystemOf(session)!.Value;
        var before = await rig.Ships.LoadAsync(character.CharacterId);
        await rig.Space.SetStructureObserverAsync(session, system, Structure, character.CharacterId, true, controlLeaseGeneration: 1);
        rig.Space.ApplyStructureControlSession(session, system, Structure, ship, system, true);
        Assert.Equal(ship, rig.Space.ShipIdOf(session));
        Assert.Equal(ship, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        Assert.Equal(ship, (await rig.Ships.LoadAsync(character.CharacterId))!.Ship.Id);
        var refused = await Assert.ThrowsAsync<MachoWrappedException>(() =>
            rig.Space.EjectAsync(session, CancellationToken.None).AsTask());
        Assert.Equal("DeniedShipChanged", refused.Error.UserErrorMessage);
        Assert.Equal(ship, rig.Space.ShipIdOf(session));
        Assert.Equal(["$sessionchange", "OnShipCosmeticsChanged"], Sequence.Of(session));
        rig.Sim.Deliver(new SimNotify((ulong)session.SessionId, "OnDamageStateChange", "clientID",
            MarshalCodec.Encode(Py.Tuple(new PyLong(Structure), Py.Tuple(new PyReal(0.1), new PyReal(0.2), new PyReal(0.3))))));
        await rig.Space.QuiesceAsync();
        Assert.Equal(before!.Condition, (await rig.Ships.LoadAsync(character.CharacterId))!.Condition);
        await rig.Space.SetStructureObserverAsync(session, system, 0, 0, false, controlLeaseGeneration: 1);
        rig.Space.RestoreStructureControlSession(session, ship, system, true, system);
        Assert.Null(session.GetInt("structureid"));
        Assert.Equal(ship, session.GetInt("shipid"));
        Assert.Equal(ship, rig.Space.ShipIdOf(session));
        Assert.Equal(system, session.GetInt("locationid"));
    }

    [PgFact]
    public async Task None_return_creates_a_real_capsule_and_preserves_the_abandoned_personal_hull()
    {
        var (rig, character, session) = await FlyingAsync();
        await using var _ = rig;
        var ship = session.GetInt("shipid")!.Value;
        var system = rig.Space.SolarSystemOf(session)!.Value;
        await rig.Space.SetStructureObserverAsync(session, system, Structure, character.CharacterId, true, controlLeaseGeneration: 1);
        rig.Space.ApplyStructureControlSession(session, system, Structure, ship, system, true);
        await rig.Space.SetStructureObserverAsync(session, system, 0, 0, false, controlLeaseGeneration: 1);
        Assert.True(await rig.Space.EjectStructureControlToCapsuleAsync(session, CancellationToken.None));
        var capsule = (await rig.Ships.LoadAsync(character.CharacterId))!.Ship;
        Assert.Equal(CharacterShips.CapsuleTypeId, capsule.TypeId);
        Assert.Equal(capsule.Id, session.GetInt("shipid"));
        Assert.Equal(capsule.Id, rig.Space.ShipIdOf(session));
        Assert.Null(session.GetInt("structureid"));
        var abandoned = (await rig.Items.GetAsync(ship))!;
        Assert.Equal(system, abandoned.LocationId);
        Assert.Equal(CharacterShips.InSpaceFlag, abandoned.Flag);
        Assert.NotEqual(ship, capsule.Id);
        Assert.Contains(rig.Sim.Heard, message => message is SimRespawn);
    }

    [PgFact]
    public async Task A_boarded_hull_death_persists_capsule_and_none_eject_retries_without_duplicating_loss()
    {
        var (rig, character, session) = await FlyingAsync();
        await using var _ = rig;
        var ship = session.GetInt("shipid")!.Value;
        var system = rig.Space.SolarSystemOf(session)!.Value;
        long cargo;
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            cargo = await rig.Items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(34, character.CharacterId, ship, CharacterShips.CargoFlag, 100, false));
            await transaction.CommitAsync();
        }
        await rig.Space.SetStructureObserverAsync(session, system, Structure, character.CharacterId, true, controlLeaseGeneration: 1);
        rig.Space.ApplyStructureControlSession(session, system, Structure, ship, system, true);

        var position = new double[] { 12_300, 45_600, 78_900 };
        var direction = new double[] { 0, 1, 0 };
        var destroyed = new SimDestroyed((1UL << 61) + 1, ship, 0, position, direction, 0, 0);
        rig.Sim.Deliver(destroyed);
        await rig.Space.QuiesceAsync();

        var capsule = (await rig.Ships.LoadAsync(character.CharacterId))!.Ship;
        Assert.Equal(CharacterShips.CapsuleTypeId, capsule.TypeId);
        Assert.Equal(capsule.Id, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        Assert.Null(await rig.Items.GetAsync(ship));
        Assert.Null(await rig.Items.GetAsync(cargo));
        Assert.True(rig.Space.IsStructureObserver(session));
        Assert.Equal(Structure, session.GetInt("shipid"));
        Assert.Equal(capsule.Id, rig.Space.ShipIdOf(session));

        rig.Sim.Deliver(destroyed);
        await rig.Space.QuiesceAsync();
        Assert.Equal(capsule.Id, (await rig.Ships.LoadAsync(character.CharacterId))!.Ship.Id);
        Assert.Null(await rig.Items.GetAsync(ship));

        rig.Sim.RespawnAnswer = "CAPSULE_RESPAWN_REFUSED";
        var respawnError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Space.SetStructureObserverAsync(session, system, 0, 0, false, controlLeaseGeneration: 1).AsTask());
        Assert.Equal("The simulation refused the replacement capsule: CAPSULE_RESPAWN_REFUSED.", respawnError.Message);
        Assert.True(rig.Space.IsStructureObserver(session));
        Assert.Equal(Structure, session.GetInt("shipid"));
        Assert.True(rig.Sim.Heard.OfType<SimControlStructure>().Last().Active);

        rig.Sim.RespawnAnswer = null;
        await rig.Space.SetStructureObserverAsync(session, system, 0, 0, false, controlLeaseGeneration: 1);
        Assert.True(await rig.Space.EjectStructureControlToCapsuleAsync(session, CancellationToken.None));
        Assert.False(rig.Space.IsStructureObserver(session));
        Assert.Equal(capsule.Id, session.GetInt("shipid"));
        Assert.Null(session.GetInt("structureid"));
        Assert.Equal(capsule.Id, rig.Space.ShipIdOf(session));
        var respawns = rig.Sim.Heard.OfType<SimRespawn>().Where(message => message.Ship.ShipId == capsule.Id).ToList();
        Assert.Equal(2, respawns.Count);
        Assert.Equal(position, respawns[^1].Position);
        Assert.Equal(direction, respawns[^1].Direction);

        await rig.Space.SetStructureObserverAsync(session, system, Structure, character.CharacterId, true, controlLeaseGeneration: 1);
        rig.Space.ApplyStructureControlSession(session, system, Structure, capsule.Id, system, true);
        await rig.Space.SetStructureObserverAsync(session, system, 0, 0, false, controlLeaseGeneration: 1);
        rig.Space.RestoreStructureControlSession(session, ship, system, true, system);
        Assert.Equal(capsule.Id, session.GetInt("shipid"));
        Assert.Null(session.GetInt("structureid"));
        Assert.Equal(capsule.Id, rig.Space.ShipIdOf(session));
    }

    [PgFact]
    public async Task A_failed_retained_hull_transaction_can_retry_on_release_without_another_death_notice()
    {
        var (rig, character, session) = await FlyingAsync();
        await using var _ = rig;
        var ship = session.GetInt("shipid")!.Value;
        var system = rig.Space.SolarSystemOf(session)!.Value;
        await rig.Space.SetStructureObserverAsync(session, system, Structure, character.CharacterId, true, controlLeaseGeneration: 1);
        rig.Space.ApplyStructureControlSession(session, system, Structure, ship, system, true);
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using (var reject = new Npgsql.NpgsqlCommand($"ALTER TABLE \"{rig.InventorySchema}\".items ADD CONSTRAINT reject_control_capsule CHECK (type_id <> {CharacterShips.CapsuleTypeId}) NOT VALID", connection))
            await reject.ExecuteNonQueryAsync();
        rig.Sim.Deliver(new SimDestroyed((1UL << 61) + 1, ship, 0, [12300, 45600, 78900], [0, 1, 0], 0, 0));
        await rig.Space.QuiesceAsync();
        Assert.NotNull(await rig.Items.GetAsync(ship));
        Assert.Equal(ship, (await rig.Characters.GetAsync(character.CharacterId))!.ShipId);
        var persistenceError = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Space.SetStructureObserverAsync(session, system, 0, 0, false, controlLeaseGeneration: 1).AsTask());
        Assert.Equal("The replacement capsule was not persisted.", persistenceError.Message);
        Assert.True(rig.Space.IsStructureObserver(session));
        await using (var allow = new Npgsql.NpgsqlCommand($"ALTER TABLE \"{rig.InventorySchema}\".items DROP CONSTRAINT reject_control_capsule", connection))
            await allow.ExecuteNonQueryAsync();
        await rig.Space.SetStructureObserverAsync(session, system, 0, 0, false, controlLeaseGeneration: 1);
        Assert.True(await rig.Space.EjectStructureControlToCapsuleAsync(session, default));
        Assert.Null(await rig.Items.GetAsync(ship));
        var capsule = (await rig.Ships.LoadAsync(character.CharacterId))!.Ship;
        Assert.Equal(CharacterShips.CapsuleTypeId, capsule.TypeId);
        Assert.Equal(capsule.Id, session.GetInt("shipid"));
        Assert.Null(session.GetInt("structureid"));
    }
}
