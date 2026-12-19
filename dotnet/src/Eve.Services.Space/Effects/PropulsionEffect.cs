using Eve.Dogma;
using Eve.Ships;
using Eve.Space;
using static Eve.Services.Space.Effects.ModuleAttributes;

namespace Eve.Services.Space.Effects;

/// <summary>
/// The afterburner and the microwarpdrive. The ship is heavier by the module's mass addition, and faster by the module's speed factor (a percentage) times its speed boost factor divided by
/// that new mass; a microwarpdrive also makes the ship look bigger (its signature bonus, a percentage). The numbers with the effect on and off are told to the simulation and to the client.
/// </summary>
internal sealed class PropulsionEffect : ShipEffect
{
    private const string Afterburner = "moduleBonusAfterburner";
    private const string Microwarpdrive = "moduleBonusMicrowarpdrive";

    public override IReadOnlyCollection<string> EffectNames { get; } = [Afterburner, Microwarpdrive];

    internal static SimNumbers? ActiveNumbers(ShipSnapshot snapshot)
    {
        foreach (var fitted in snapshot.Fitted)
        {
            if (snapshot.World.Item(fitted.Id) is not { State: >= ItemState.Active } item) continue;
            foreach (var effect in snapshot.World.RunningEffects(item))
                if (effect.Name is Afterburner or Microwarpdrive)
                    return Active(snapshot.World, snapshot.Ship.Id, fitted.Id, item.State);
        }
        return null;
    }

    private static SimNumbers Active(DogmaWorld world, long ship, long moduleId, ItemState state)
    {
        using var active = world.Item(moduleId)?.State == state ? null : world.Assume(moduleId, state);
        var mass = world.Get(ship, Mass);
        var multiplier = mass > 0 ? 1 + world.Get(moduleId, SpeedFactor) / 100.0 * world.Get(moduleId, SpeedBoostFactor) / mass : 1.0;
        using var speed = world.Assume(moduleId, state,
            [new Modifier(ModifierFunc.Item, "shipID", Operation.PostMul, MaxVelocity, 0, Literal: multiplier)]);
        var numbers = SimShips.MovementOf(world, ship);
        return numbers with { Mass = Six(numbers.Mass), MaxVelocity = Six(numbers.MaxVelocity), SignatureRadius = Six(numbers.SignatureRadius) };
    }

    protected override SimEffect Build(ModuleEffectContext module)
    {
        var world = module.World;
        var ship = module.Snapshot.Ship.Id;
        var moduleId = module.ModuleId;
        var effect = module.Effect;
        double Get(long item, int attribute) => world.Get(item, attribute);
        var microwarpdrive = effect.Name.Trim().Equals(Microwarpdrive, StringComparison.OrdinalIgnoreCase);
        var state = world.Item(moduleId)?.State == ItemState.Overloaded ? ItemState.Overloaded : ItemState.Active;
        var on = Active(world, ship, moduleId, state);
        SimNumbers off;
        using (world.Assume(moduleId, ItemState.Online))
        {
            var numbers = SimShips.MovementOf(world, ship);
            off = numbers with { Mass = Six(numbers.Mass), MaxVelocity = Six(numbers.MaxVelocity), SignatureRadius = Six(numbers.SignatureRadius) };
        }
        var duration = effect.DurationAttributeId > 0 ? Get(moduleId, effect.DurationAttributeId) : 0;
        var capacitor = effect.DischargeAttributeId > 0 ? Get(moduleId, effect.DischargeAttributeId) : 0;
        var moduleAttributes = new List<int> { SpeedFactor, effect.DischargeAttributeId, effect.DurationAttributeId };
        if (microwarpdrive)
        {
            moduleAttributes.Add(SignatureBonus);
        }
        IReadOnlyList<SimChange> Changes(SimNumbers numbers) =>
        [
            .. moduleAttributes.Where(a => a > 0).Select(a => new SimChange(moduleId, a, Six(Get(moduleId, a)))),
            new SimChange(ship, Mass, numbers.Mass),
            new SimChange(ship, MaxVelocity, numbers.MaxVelocity),
            new SimChange(ship, SignatureRadius, numbers.SignatureRadius),
        ];
        return new SimEffect(moduleId, module.Module.TypeId, effect.Id, effect.Guid, duration, capacitor, Math.Max(1, module.Repeat), Math.Max(0, module.TargetId), on, off, Changes(on), Changes(off));
    }
}
