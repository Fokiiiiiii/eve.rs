using Eve.Space;
using static Eve.Services.Space.Effects.ModuleAttributes;

namespace Eve.Services.Space.Effects;

/// <summary>
/// The titan lances (<c>doomsdayBeamDOT</c>: 40631 and the racial 41439, 41440, 41441): a cylinder of <c>doomsdayDamageRadius</c> 2500 m that runs the
/// fixed <c>maxRange</c> (200 km) along the aim from the hull, hit by a pulse each <c>doomsdayDamageCycleTime</c> through the 15 s window after a warning of
/// <c>doomsdayWarningDuration</c>. The reference (<c>superweaponRuntime.js</c>, <c>tickLanceEffect</c>) hits every ship inside the cylinder with the
/// module's damage, scaled by the target's signature factor, and sends the energy neutralisation wave at the start; the ship is held for its windows.
/// </summary>
/// <remarks>
/// The empire-space rule is the client's own (<c>disallowInEmpireSpace</c> 1074 is set, so low and high security refuse it, as <see cref="ModuleRestrictions"/>
/// states: lances are used in zero security only, which is what the reference's <c>MODULE_RESTRICTED_IN_LOWSEC</c> says too).
/// </remarks>
internal sealed class LanceEffect : ShipEffect
{
    public override IReadOnlyCollection<string> EffectNames { get; } = ["doomsdayBeamDOT"];

    // the static data gives this family its shape; another shape would be a different body, not this one
    protected override string? Refusal(ModuleEffectContext module) => DoomsdayStrike.Refusal(module, 1, "LANCE");

    protected override SimEffect Build(ModuleEffectContext module) => DoomsdayStrike.Effect(module);
}
