using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Skills;
using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// Nanite paste repair in space, through the host: a start is held back while the hold has no paste, a module that runs is not repaired, and a stop ends
/// the record. A siege module (SDE 906, "prevent ejection") that runs holds the pilot in its ship: the eject is refused.
/// </summary>
public class ModuleRepairHostTests
{
    private const int NaniteRepairPaste = CharacterShips.NaniteRepairPasteTypeId;
    private const int SiegeModuleI = 20280;

    [PgFact]
    public async Task A_damaged_module_repairs_in_space_once_the_hold_has_the_paste_and_a_stop_ends_its_record()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await DroneHostTests.FlyingWithADroneAsync(rig, minerTypeId: SiegeModuleI);
        await rig.Modules.SetModuleConditionsAsync(new Dictionary<long, ModuleCondition> { [flying.Module] = new(0.5, 0, 1, false) });

        // no paste in the hold: the repair does not start, and the client is told the paste is short
        var lacking = await rig.Space.StartRepairAsync(flying.Session, new[] { flying.Module }, CancellationToken.None);
        Assert.Empty(lacking!.Started);
        Assert.Equal(new[] { flying.Module }, lacking.MissingPaste);
        Assert.Empty(lacking.Failed);

        // Supply enough paste for the module's full repair quote.
        await PutPasteAsync(rig, flying, 1_000_000);
        var started = await rig.Space.StartRepairAsync(flying.Session, new[] { flying.Module }, CancellationToken.None);
        Assert.Equal(new[] { flying.Module }, started!.Started);
        Assert.Empty(started.MissingPaste);

        // a second start of the same module is not a second repair
        var again = await rig.Space.StartRepairAsync(flying.Session, new[] { flying.Module }, CancellationToken.None);
        Assert.Equal(new[] { flying.Module }, again!.Started);

        var record = await rig.Space.EndRepairAsync(flying.Session, flying.Module, CancellationToken.None);
        Assert.Equal(flying.Module, record!.ModuleId);
        Assert.True(record.PasteUnits > 0);
        Assert.Null(await rig.Space.EndRepairAsync(flying.Session, flying.Module, CancellationToken.None));
    }

    [PgFact]
    public async Task A_module_that_runs_is_not_repaired_and_a_repair_is_not_started_for_a_module_that_is_not_damaged()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await DroneHostTests.FlyingWithADroneAsync(rig, minerTypeId: SiegeModuleI);
        await PutPasteAsync(rig, flying, 1_000_000);

        // not damaged: nothing to mend, so the start is refused
        var undamaged = await rig.Space.StartRepairAsync(flying.Session, new[] { flying.Module }, CancellationToken.None);
        Assert.Equal(new[] { flying.Module }, undamaged!.Failed);

        await rig.Modules.SetModuleConditionsAsync(new Dictionary<long, ModuleCondition> { [flying.Module] = new(0.5, 0, 1, false) });
        ModuleFuelHostTests.StartModule(rig, flying);
        var running = await rig.Space.StartRepairAsync(flying.Session, new[] { flying.Module }, CancellationToken.None);
        Assert.Equal(new[] { flying.Module }, running!.Failed);
        Assert.Null(await rig.Space.EndRepairAsync(flying.Session, flying.Module, CancellationToken.None));
    }

    [PgFact]
    public async Task A_siege_module_that_runs_prevents_ejection_and_the_pilot_stays_in_its_ship()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await DroneHostTests.FlyingWithADroneAsync(rig, minerTypeId: SiegeModuleI);
        rig.Space.LifecycleBlockers = (_, _, _, _) => ValueTask.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
        var ship = flying.Session.GetInt("shipid");
        ModuleFuelHostTests.StartModule(rig, flying);

        await Assert.ThrowsAsync<MachoWrappedException>(() => rig.Space.EjectAsync(flying.Session, CancellationToken.None).AsTask());

        Assert.Equal(ship, flying.Session.GetInt("shipid"));
    }

    [Fact]
    public async Task Reload_completes_in_charge_order_while_heat_damage_is_waiting_for_storage()
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var session = new ClientSession { SessionId = 1, CharacterId = 10 };
        space.EnterPilotForTest(session, 10, 100, 587, 30_000_001);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        space.HeatWriter = (_, _, _) =>
        {
            started.TrySetResult();
            return release.Task;
        };
        var order = new List<long>();
        space.ChargeWriter = (_, _, count) =>
        {
            order.Add(count);
            return Task.CompletedTask;
        };
        sim.AdjustAnswer = request => new SimChargeAdjusted(request.RequestId, true, 3, 80);

        try
        {
            var damage = ShipNotifications.AttributeChange(10, 200, 3, 0, 0, 1);
            sim.Say(new SimNotify(1, "OnModuleAttributeChanges", "clientID", MarshalCodec.Encode(Py.Tuple(new PyList([damage])))));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            sim.Say(new SimChargeSpent(1, 200, 3));

            var loaded = await space.AdjustAsync(session, 200, 222, new RoundsChange.Add(80, 200), rounds =>
            {
                order.Add(rounds.After);
                return Task.FromResult(rounds.After - rounds.Before);
            }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(77, loaded);
            Assert.Equal([3L, 80L], order);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [PgFact]
    public async Task An_idle_overload_armed_module_repairs_the_heat_damage_reported_by_space()
    {
        const int thermodynamics = 28164;
        await using var rig = await Rig.CreateAsync();
        var (session, character, gun) = await AmmoHostTests.ArmedInSpaceAsync(rig, loaded: true);
        await using (var connection = await rig.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await rig.Skills.GrantAsync(connection, transaction, character.CharacterId,
                [new CharacterSkill(thermodynamics, 1, 0), new CharacterSkill(28880, 4, 0)]);
            await rig.Items.CreateAsync(connection, transaction,
                new NewItem(NaniteRepairPaste, character.CharacterId, character.ShipId, CharacterShips.CargoFlag, 101));
            await transaction.CommitAsync();
        }

        var snapshot = (await rig.Ships.LoadAsync(character.CharacterId))!;
        var type = rig.Statics.Type(snapshot.Fitted.Single(module => module.Id == gun).TypeId)!;
        var overload = type.EffectIds.Select(rig.Statics.Effect).Single(effect => effect is { Category: EffectDef.Overload })!.Id;
        Assert.Equal(ModuleResult.Done, await rig.Space.OverloadAsync(session, gun, overload, true, CancellationToken.None));

        const double damageHp = 36;
        var attribute = ShipNotifications.AttributeChange(character.CharacterId, gun, 3, Py.FileTimeFromUnixMs(rig.Now), 0, damageHp);
        rig.Sim.Say(new SimNotify((ulong)session.SessionId, "OnModuleAttributeChanges", "clientID",
            MarshalCodec.Encode(Py.Tuple(new PyList([attribute])))));

        var start = await rig.Space.StartRepairAsync(session, [gun], CancellationToken.None);
        Assert.Equal([gun], start!.Started);
        Assert.Contains(rig.Sim.Heard.OfType<SimSetModuleOverheat>(), order => order.ModuleId == gun && !order.Active);
        var quote = (await rig.Ships.QuoteRepairAsync(character.CharacterId, gun))!;
        Assert.Equal(damageHp, quote.DamageHp, 9);
        Assert.Equal(18, quote.RateHpPerMinute, 9);
        rig.Now += (long)(damageHp / 18 * 60_000) + 1000;
        var previousProfiles = rig.Sim.Heard.OfType<SimSetHeatProfile>().Count();

        Assert.NotNull(await rig.Space.EndRepairAsync(session, gun, CancellationToken.None));

        Assert.Null(await rig.Ships.QuoteRepairAsync(character.CharacterId, gun));
        Assert.Equal(101 - quote.PasteUnits, await rig.Ships.PasteInCargoAsync(character.CharacterId, character.ShipId));
        Assert.Equal([damageHp, 0], rig.Sim.Heard.OfType<SimSetHeatProfile>().Skip(previousProfiles)
            .Select(message => message.Profile.Modules.Single(module => module.ModuleId == gun).DamageHp));
    }

    [Fact]
    public void Overload_effect_notifications_forward_the_client_tuple_and_reprime_active_state()
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var session = new ClientSession(new Sink()) { SessionId = 1, ClientId = 1, CharacterId = 10 };
        space.EnterPilotForTest(session, 10, 100, 587, 30_000_001);
        var started = Py.FileTimeFromUnixMs(1000);

        var activation = OverloadNotification(session, 200, 100, 3175, started, started, true);
        sim.Say(activation);
        var args = Assert.Single(Events.Of(session), notice => notice.Name == "OnGodmaShipEffect").Args;
        Assert.Equal(activation.Args.ToArray(), MarshalCodec.Encode(Py.Tuple([.. args])));
        var state = Assert.IsType<PyTuple>(Assert.Single(space.ActiveEffects(session, 100)![200]).State);
        Assert.Equal(new PyInt(3175), state.Items[6]);
        Assert.Equal(new PyLong(started), state.Items[7]);
        Assert.Equal(new PyInt(-1), state.Items[8]);
        Assert.Equal(new PyInt(-1), state.Items[9]);
        Assert.Null(space.ActiveEffects(session, 101));
    }

    [Fact]
    public async Task Burnout_clears_the_overload_effect_while_heat_damage_is_persisted()
    {
        var sim = new FakeSim();
        using var space = new SpaceSessions(sim, null!, null!, null!, null!, () => 0);
        var session = new ClientSession(new Sink()) { SessionId = 1, ClientId = 1, CharacterId = 10 };
        space.EnterPilotForTest(session, 10, 100, 587, 30_000_001);
        var write = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        space.HeatWriter = (_, _, damage) =>
        {
            write.TrySetResult(damage[200]);
            return Task.CompletedTask;
        };

        var started = Py.FileTimeFromUnixMs(1000);
        var stopped = Py.FileTimeFromUnixMs(2000);
        sim.Say(OverloadNotification(session, 200, 100, 3175, started, started, true));
        var damage = ShipNotifications.AttributeChange(10, 200, 3, stopped, 36, 40);
        sim.Say(new SimNotify(1, "OnModuleAttributeChanges", "clientID", MarshalCodec.Encode(Py.Tuple(new PyList([damage])))));
        sim.Say(OverloadNotification(session, 200, 100, 3175, stopped, started, false));

        Assert.Equal(4d, await write.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(space.ActiveEffects(session, 100));
        var stop = Events.Of(session).Last(notice => notice.Name == "OnGodmaShipEffect");
        Assert.Equal(0L, Events.Number(stop.Args[3]));
        Assert.Equal(0L, Events.Number(stop.Args[4]));
        Assert.Equal(started, Events.Number(stop.Args[6]));
    }

    [PgFact]
    public async Task Docking_consumes_the_overload_stop_before_the_docked_session_is_primed()
    {
        await using var rig = await Rig.CreateAsync();
        var (session, character, gun) = await AmmoHostTests.ArmedInSpaceAsync(rig, loaded: true);
        var fitting = (await rig.Ships.LoadAsync(character.CharacterId))!;
        var effectId = rig.Statics.Type(fitting.Fitted.Single(item => item.Id == gun).TypeId)!
            .EffectIds.Single(id => rig.Statics.Effect(id)?.Category == EffectDef.Overload);
        var started = Py.FileTimeFromUnixMs(rig.Now);
        var stopped = Py.FileTimeFromUnixMs(rig.Now + 1000);

        rig.Sim.Say(OverloadNotification(session, gun, character.ShipId, effectId, started, started, true));
        Assert.Single(rig.Space.ActiveEffects(session, character.ShipId)![gun]);
        rig.Sim.Say(OverloadNotification(session, gun, character.ShipId, effectId, stopped, started, false));
        rig.Sim.Say(new SimDocked((ulong)session.SessionId, Rig.Station, SimCondition.Full));
        await Rig.UntilAsync(() => session.GetInt("stationid") == Rig.Station);

        Assert.Null(rig.Space.ActiveEffects(session, character.ShipId));
        var stop = Events.Of(session).Last(notice => notice.Name == "OnGodmaShipEffect"
            && Events.Number(notice.Args[1]) == effectId);
        Assert.Equal(0L, Events.Number(stop.Args[4]));
    }

    private static SimNotify OverloadNotification(ClientSession session, long module, long ship, int effect,
        long when, long started, bool active)
    {
        var moduleId = InventoryWire.Id(module);
        var effectId = new PyInt(effect);
        var state = new PyInt(active ? 1 : 0);
        var none = PyNone.Instance;
        return new SimNotify((ulong)session.SessionId, "OnGodmaShipEffect", "clientID", MarshalCodec.Encode(
            Py.Tuple(moduleId, effectId, new PyLong(when), state, state,
                Py.Tuple(moduleId, InventoryWire.Id(session.CharacterId!.Value), InventoryWire.Id(ship),
                    none, none, Py.Tuple([]), effectId, none),
                new PyLong(started), new PyInt(-1), new PyInt(-1), none)));
    }

    private static async Task PutPasteAsync(Rig rig, DroneHostTests.Flying flying, long quantity)
    {
        var ship = flying.Session.GetInt("shipid")!.Value;
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Items.CreateAsync(connection, transaction, new NewItem(NaniteRepairPaste, flying.Character, ship, CharacterShips.CargoFlag, quantity));
        await transaction.CommitAsync();
    }
}
