using Eve.Dogma;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space.Effects;

internal sealed class MicroJumpDriveEffect : ShipEffect
{
    public override IReadOnlyCollection<string> EffectNames { get; } = ["microJumpDrive", "microJumpPortalDrive", "microJumpPortalDriveCapital"];

    protected override SimEffect Build(ModuleEffectContext module)
    {
        var (duration, capacitor, _) = module.Cycle();
        var distance = module.Value(ModuleAttributes.MicroJumpDriveRange, 100_000);
        var cooldown = (long)module.Value(ModuleAttributes.ModuleReactivationDelay, 180_000);
        var field = module.Effect.Name == "microJumpDrive" ? null : new SimJumpField(
            module.Value(2067, 0), (int)module.Value(2832, 0), (int)module.Value(5686, 0), (long)module.Value(5687, 0));
        var ship = module.Snapshot.Ship.Id;
        SimNumbers? on = null, off = null;
        List<SimChange> start = [], stop = [];
        if (field is not null)
        {
            off = SimShips.MovementOf(module.World, ship);
            using (module.World.Assume(module.ModuleId, ItemState.Active,
                [new Modifier(ModifierFunc.Item, "shipID", Operation.PostPercent, ModuleAttributes.SignatureRadius, 973),
                 new Modifier(ModifierFunc.Item, "shipID", Operation.ModAdd, ModuleAttributes.DisallowTethering, ModuleAttributes.DisallowTethering)]))
            {
                on = SimShips.MovementOf(module.World, ship);
                start.Add(new SimChange(ship, ModuleAttributes.SignatureRadius, on.SignatureRadius));
                start.Add(new SimChange(ship, ModuleAttributes.DisallowTethering, module.World.Get(ship, ModuleAttributes.DisallowTethering)));
            }
            stop.Add(new SimChange(ship, ModuleAttributes.SignatureRadius, off.SignatureRadius));
            stop.Add(new SimChange(ship, ModuleAttributes.DisallowTethering, module.World.Get(ship, ModuleAttributes.DisallowTethering)));
        }
        return new SimEffect(
            module.ModuleId, module.Module.TypeId, module.Effect.Id, module.Effect.Guid,
            duration, capacitor, 1, Math.Max(0, module.TargetId), on, off, start, stop,
            Action: new SimAction.MicroJumpDrive(distance, cooldown, field));
    }
}
