using Eve.Space;

namespace Eve.Services.Space.Tests;

/// <summary>
/// Siege (SDE 6582) changes both the activation package and the refreshed ship until the cycle ends.
/// </summary>
public class SiegeSpeedLockTests
{
    private const int SiegeModuleI = 20280;
    private const string SiegeEffect = "moduleBonusSiegeModule";

    [PgFact]
    public async Task A_started_siege_module_sends_the_ship_to_the_simulation_with_a_zero_maximum_velocity()
    {
        await using var rig = await Rig.CreateAsync();
        var flying = await DroneHostTests.FlyingWithADroneAsync(rig, minerTypeId: SiegeModuleI);
        var heard = rig.Sim.Heard.Count;

        var started = await rig.Space.ActivateAsync(flying.Session, flying.Module, SiegeEffect, 0, 1, CancellationToken.None);

        Assert.True(started!.Ok, started.Reason);
        var sent = Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimShipChanged>());
        Assert.Equal(0, sent.Ship.MaxVelocity, 6);
        var effect = Assert.Single(rig.Sim.Heard.Skip(heard).OfType<SimActivate>()).Effect;
        Assert.Equal(0, effect.On!.MaxVelocity, 6);
        Assert.True(effect.Off!.MaxVelocity > 0);
        Assert.Contains(effect.OnChanges, c => c.ItemId == sent.Ship.ShipId && c.AttributeId == 37 && c.Value == 0);
        Assert.True(await rig.Space.IsWarpScrambledAsync(flying.Session, CancellationToken.None));

        var stop = await rig.Space.DeactivateAsync(flying.Session, flying.Module, SiegeEffect, CancellationToken.None);
        Assert.True(stop!.Ok, stop.Reason);
        Assert.True(await rig.Space.IsWarpScrambledAsync(flying.Session, CancellationToken.None));
        rig.Sim.Say(new SimModuleEnded((ulong)flying.Session.SessionId, flying.Module, SimModuleEndReasons.Done));
        await Rig.UntilAsync(() => rig.Sim.Heard.Skip(heard).OfType<SimShipChanged>().Any(c => c.Ship.MaxVelocity > 0));
        Assert.False(await rig.Space.IsWarpScrambledAsync(flying.Session, CancellationToken.None));
    }
}
