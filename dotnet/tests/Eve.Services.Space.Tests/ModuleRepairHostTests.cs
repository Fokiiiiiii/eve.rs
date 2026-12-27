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

    private static async Task PutPasteAsync(Rig rig, DroneHostTests.Flying flying, long quantity)
    {
        var ship = flying.Session.GetInt("shipid")!.Value;
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Items.CreateAsync(connection, transaction, new NewItem(NaniteRepairPaste, flying.Character, ship, CharacterShips.CargoFlag, quantity));
        await transaction.CommitAsync();
    }
}
