using Eve.Space;
using static Eve.Services.Space.Effects.ModuleAttributes;

namespace Eve.Services.Space.Effects;

/// <summary>
/// The Bosonic Field Generator (40633, <c>doomsdayConeDOT</c>): a cone of damage over time, aimed at a point (the client's <c>ActivateSinglePointTargetedModule</c>).
/// The reference (<c>superweaponRuntime.js</c>, the lance family with <c>coneDotDoomsday</c>, <c>tickLanceEffect</c>) runs it as a warning, then one pulse per
/// <c>doomsdayDamageCycleTime</c> through the <c>doomsdayDamageDuration</c> window, each hitting every ship inside the cone with the module's four damage
/// values, scaled by the target's signature factor; the energy neutralisation wave is sent at the start; the ship is immobile and cannot jump or cloak for its
/// windows. The cone's graphic is empty in the static data and in the reference, so the strike names none (<c>SuperWeaponFx</c> has none for this family).
/// The fuel (consumption 713 and 714) is taken by the shared mechanism of <see cref="ShipEffect"/> (<c>BurnsFuel</c>): one cycle's fuel before each cycle.
/// </summary>
/// <remarks>
/// simulation neutralizer applies a resistance, the same as a neutralizer's), and the docking and tethering the reference also forbids in its window (the
/// simulation does not refuse them yet; the jump and cloak are refused). A target that the reference hits but the cone's signature factor scales to nothing is not hit.
/// </remarks>
internal sealed class ConeEffect : ShipEffect
{
    public override IReadOnlyCollection<string> EffectNames { get; } = ["doomsdayConeDOT"];

    // the static data gives this family its shape; another shape would be a different body, not this one
    protected override string? Refusal(ModuleEffectContext module) => DoomsdayStrike.Refusal(module, 3, "CONE");

    protected override SimEffect Build(ModuleEffectContext module) => DoomsdayStrike.Effect(module);
}
