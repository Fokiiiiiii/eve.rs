using Eve.Npc;
using Eve.Space;
using static Eve.Services.Space.Effects.ModuleAttributes;

namespace Eve.Services.Space.Effects;

/// <summary>
/// Their effect is the structure burst engine's (<see cref="StructureBurstProjectorEffect"/>): each cycle's pulses reach the ships in range that the Host grants for
/// that pulse, the pilot's own ship excluded. Their activation follows the ship area effects' policy (SpaceSessions.Modules): an ECM burst's family is refused in
/// high security unless the pilot's safety is none, and the offensive area effect is recorded with the crimewatch as a smartbomb's is.
/// </summary>
internal sealed class ShipBurstProjectorEffect : ShipEffect
{
    /// <summary>The SDE group of the burst projectors (842 "Burst Projectors", category 7 Module).</summary>
    internal const int BurstProjectorGroupId = 842;

    /// <summary>The SDE category of fitted modules (7 Module).</summary>
    internal const int ModuleCategoryId = 7;

    public override IReadOnlyCollection<string> EffectNames => StructureBurstProjectorEffect.Names;

    protected override bool Handles(ModuleEffectContext module) =>
        module.Type.CategoryId == ModuleCategoryId && module.Type.GroupId == BurstProjectorGroupId;

    protected override string? Refusal(ModuleEffectContext module)
    {
        if (!module.Type.Published)
        {
            return "MODULE_NOT_PUBLISHED";
        }
        if (!(module.Value(ProjectedEffect.DoomsdayAoeRange, 0) > 0))
        {
            return "UNSUPPORTED_MODULE";
        }
        return StructureBurstProjectorEffect.What(module) is null ? "UNSUPPORTED_EFFECT" : null;
    }

    protected override bool Implemented => true;

    protected override SimEffect Build(ModuleEffectContext module) => StructureBurstProjectorEffect.Burst(module);
}
