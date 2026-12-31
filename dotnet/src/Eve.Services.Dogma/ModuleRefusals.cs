using Eve.Macho;
using Eve.Marshal;

namespace Eve.Services.Dogma;

/// <summary>
/// Maps module order refusals to RPC errors used by <see cref="DogmaIMService"/>.
/// </summary>
public static class ModuleRefusals
{
    /// <summary>The client's UserError kind for a type (eveexceptions/const.py: UE_TYPEID = 4).</summary>
    private const int TypeReference = 4;

    internal static MachoWrappedException Overload(ModuleResult refusal)
    {
        var name = string.IsNullOrEmpty(refusal.ModuleName) ? "module" : refusal.ModuleName;
        return refusal.Reason switch
        {
            "NOT_IN_SPACE" or "NO_SHIP_IN_SPACE" or "SHIP_NOT_FOUND" or "MODULE_NOT_FOUND" => MachoErrors.ThrowUserError("DeniedShipChanged"),
            "MODULE_NOT_ONLINE" => MachoErrors.Notice($"{name} is offline."),
            "MODULE_INCAPACITATED" => MachoErrors.Notice($"{name} is too damaged to overload."),
            "MODULE_NOT_OVERLOADABLE" => MachoErrors.Notice($"{name} cannot be overloaded."),
            "THERMODYNAMICS_SKILL_REQUIRED" => MachoErrors.ThrowUserError("DontHaveThermoDynamicsSkill", ("skillLevel", new PyInt(1))),
            "REPAIR_IN_PROGRESS" => Of(refusal, starting: true),
            _ => MachoErrors.Notice($"Failed to change overload state for {name}."),
        };
    }

    /// <summary>Uses the ordinary RPC failure path when an activation cannot run on this server.</summary>
    public static MachoWrappedException Of(ModuleResult refusal, bool starting)
    {
        var name = string.IsNullOrEmpty(refusal.ModuleName) ? "module" : refusal.ModuleName;
        if (!starting)
        {
            return refusal.Reason switch
            {
                "NOT_IN_SPACE" or "NO_SHIP_IN_SPACE" or "MODULE_NOT_FOUND" => MachoErrors.ThrowUserError("DeniedShipChanged"),
                _ => MachoErrors.Notice($"Failed to deactivate {name}."),
            };
        }
        return refusal.Reason switch
        {
            "NOT_IN_SPACE" or "NO_SHIP_IN_SPACE" or "MODULE_NOT_FOUND" => MachoErrors.ThrowUserError("DeniedShipChanged"),
            "MODULE_ALREADY_ACTIVE" => MachoErrors.ThrowUserError("EffectAlreadyActive2", ("modulename", new PyTuple([new PyInt(TypeReference), new PyInt(refusal.ModuleType)]))),
            "TARGET_REQUIRED" => MachoErrors.Notice("You need an active target to activate that module."),
            "TARGET_NOT_LOCKED" => MachoErrors.Notice("That target is not locked."),
            "TARGET_NOT_FOUND" => MachoErrors.ThrowUserError("DeniedActivateTargetNotPresent"),
            "TARGET_SELF" => MachoErrors.ThrowUserError("DeniedTargetSelf"),
            // a mining laser's target out of reach is TargetTooFar with the distance, the target and the module (moduleOperation.js: _buildModuleTargetTooFarUserErrorValues)
            "TARGET_OUT_OF_RANGE" when string.Equals(refusal.EffectName, "miningLaser", StringComparison.OrdinalIgnoreCase) => MachoErrors.ThrowUserError(
                "TargetTooFar",
                ("distance", Py.Number(Math.Max(0, refusal.DesiredRange))),
                ("targetname", refusal.TargetType > 0 ? new PyTuple([new PyInt(TypeReference), new PyInt(refusal.TargetType)]) : new PyStr("That target")),
                ("module", new PyInt(refusal.ModuleType))),
            "TARGET_OUT_OF_RANGE" => MachoErrors.ThrowUserError(
                "TargetNotWithinRangeGeneric",
                ("desiredRange", Py.Number(Math.Max(0, refusal.DesiredRange))),
                ("targetName", refusal.TargetType > 0 ? new PyTuple([new PyInt(TypeReference), new PyInt(refusal.TargetType)]) : new PyStr("That target")),
                ("shipType", refusal.ShipType > 0 ? new PyTuple([new PyInt(TypeReference), new PyInt(refusal.ShipType)]) : new PyInt(0)),
                ("actualDistance", Py.Number(Math.Max(0, refusal.ActualDistance)))),
            "NO_AMMO" => MachoErrors.ThrowUserError("NoCharges", ("launcher", new PyTuple([new PyInt(TypeReference), new PyInt(refusal.ModuleType)]))),
            "MODULE_NOT_ONLINE" => MachoErrors.Notice($"{name} is offline."),
            // the reference's wording for a module that cannot start (moduleOperation.js MODULE_INCAPACITATED: "is too damaged to activate.")
            "MODULE_INCAPACITATED" => MachoErrors.Notice($"{name} is too damaged to activate."),
            "NOT_ENOUGH_CAPACITOR" => MachoErrors.Notice("You do not have enough capacitor to activate that module."),
            // moduleOperation.js distinguishes immobilization from an incoming scrambler.
            "JUMP_DISRUPTED" => MachoErrors.Notice("That module cannot be activated while your ship is immobilized."),
            "MICROWARPDRIVE_BLOCKED" or "MICRO_JUMP_DRIVE_BLOCKED" => MachoErrors.Notice("That module cannot be activated while you are warp scrambled."),
            // a running module blocks this one (activationBlocked 1349; the client's own UserError, fittingDogmaLocation: ModuleIsBlocked, moduleName the type)
            "MODULE_BLOCKED" => MachoErrors.ThrowUserError("ModuleIsBlocked", ("moduleName", new PyTuple([new PyInt(TypeReference), new PyInt(refusal.ModuleType)]))),

            "ACTIVE_INDUSTRIAL_CORE_REQUIRED" => MachoErrors.Notice("An active industrial core is required to activate that module."),

            // FakeCloaking.PreStartChecks identifies the running module by type.
            "CLOAK_MODULE_ACTIVE" => MachoErrors.ThrowUserError("CantCloakModuleActive",
                ("module", Py.Tuple(new PyInt(TypeReference), new PyInt(refusal.CloakBlockingModuleType
                    ?? throw new InvalidOperationException("The cloak refusal is missing the blocking module type."))))),
            // The module button reads the elapsed milliseconds. The message displays the remaining seconds.
            "MODULE_REACTIVATING" when refusal.Reactivation is { } cooldown => MachoErrors.ThrowUserError("ModuleReactivationDelayed2",
                ("item", Py.Tuple(new PyInt(TypeReference), new PyInt(refusal.ModuleType))),
                ("delay", new PyReal(cooldown.RemainingMs / 1000.0)),
                ("itemID", new PyLong(cooldown.ModuleId)),
                ("timeSinceLastStop", new PyLong(cooldown.ElapsedMs))),
            "MODULE_REACTIVATING" => throw new InvalidOperationException("The module refusal is missing reactivation timing."),
            "CLOAK_WARP_BLOCKED" => MachoErrors.Notice("You cannot activate that cloaking device while warping."),
            "MODULE_CLOAKED" => MachoErrors.ThrowUserError("DeniedActivateCloaked"),
            // a module under nanite repair does not run, and no module is overheated while one is repaired (the wording is ours: the client has no text for it)
            "MODULE_REPAIRING" => MachoErrors.Notice($"{name} cannot be activated while it is being repaired."),
            "REPAIR_IN_PROGRESS" => MachoErrors.Notice("You cannot overheat a module while a module is being repaired."),
            // moduleOperation.js, _throwModuleActivationUserError.
            "MODULE_WARP_BLOCKED" => MachoErrors.ThrowUserError("DeniedActivateInWarp"),
            "DISALLOWED_IN_HIGH_SEC" => MachoErrors.ThrowUserError("CantInHighSecSpace"),
            "TARGET_RESISTS_SCAN" => MachoErrors.Notice("That ship is resistant to your scan."),
            "VELOCITY_TOO_HIGH" => MachoErrors.Notice("You are moving too fast to activate that module."),
            "ABYSSAL_CLOAK_RESTRICTED" => MachoErrors.Notice("You cannot cloak inside Abyssal Deadspace."),
            "ANALYZER_TARGET_INVALID" => MachoErrors.Notice("That target cannot be hacked with this analyzer."),
            "ANALYZER_TYPE_MISMATCH" => MachoErrors.Notice("That analyzer is not compatible with this container."),
            "ANALYZER_TARGET_BUSY" => MachoErrors.Notice("That container is already being hacked."),
            "ANALYZER_RANGE_UNAVAILABLE" => MachoErrors.Notice("Unable to determine this analyzer's activation range."),
            // the client's own UserErrors (FakeCloaking.PreStartChecks): the ship cannot cloak, or disallows a cloak
            "CLOAK_SHIP_UNSUITABLE" => MachoErrors.ThrowUserError("CantCloakTooShipUnsuitable"),
            "CLOAK_DISALLOWED" => MachoErrors.ThrowUserError("CantCloak"),
            "CLOAK_TARGET_LOCKED" => MachoErrors.Notice("Your ship is already target locked and cannot activate a cloaking device."),
            "CLOAK_PROXIMITY_BLOCKED" => MachoErrors.Notice("You are too close to another object to activate your cloaking device."),

        "CYNO_NOT_IN_FLEET" => MachoErrors.Notice($"{name} can only be lit by a member of a fleet."),
        "CYNO_JAMMED" => MachoErrors.Notice($"{name} cannot be lit: a cynosural jammer is active in this system."),

        "CYNOSURAL_FIELD_JAMMED" => MachoErrors.Notice("A cynosural system jammer is preventing cynosural fields from forming in this solar system."),
        "SMARTBOMB_NEAR_STATION" => MachoErrors.Notice($"{name} cannot be activated this close to a station or stargate."),

            "ACTIVE_SIEGE_MODULE_REQUIRED" => MachoErrors.Notice($"{name} requires an active siege module."),
            // an effect with no body yet (PendingModuleEffect) or a module that burns a resource not taken yet (DogmaModifierEffect) is shown as one this module cannot run,
            // the same as an effect with no handler
            // the module burns fuel and the ship has not got the fuel of its cycle (the host's answer to the fuel of the first cycle; moduleOperation.js, shipModuleFuel.js NO_FUEL)
            "NO_FUEL" => MachoErrors.Notice("You do not have enough fuel to activate that module."),
            // the host refused the fuel for a reason that is not the lack of it: the module cannot be run
            "FUEL_REFUSED" => MachoErrors.Notice($"{name} cannot be activated."),
            "UNSUPPORTED_EFFECT" or "EFFECT_NOT_IMPLEMENTED" or "MODULE_NOT_PUBLISHED" or "UNSUPPORTED_MODULE" =>
                throw new InvalidOperationException($"Unsupported module activation: {refusal.Reason}."),
            "REFUSED" => MachoErrors.Notice($"{name} cannot be activated."),
            // The entosis link works on a sovereignty hub only.
            "ENTOSIS_TARGET_NOT_SOV_HUB" => MachoErrors.Notice($"{name} can only act on a sovereignty hub."),
            "ALLIANCE_MEMBERSHIP_REQUIRED" => MachoErrors.Notice($"{name} can only be used by a member of an alliance."),
            // fittingDogmaLocation._CheckIfTooManyModulesInGroupAreActive uses the raw type ID.
            "MAX_GROUP_ACTIVE" => MachoErrors.ThrowUserError("EffectCrowdedOut",
                ("module", new PyInt(refusal.ModuleType)), ("count", new PyInt(refusal.ActiveGroupCount))),
            _ when refusal.Reason?.EndsWith("_NOT_IMPLEMENTED", StringComparison.Ordinal) == true =>
                throw new InvalidOperationException($"Unsupported module activation: {refusal.Reason}."),
            _ => MachoErrors.Notice($"Failed to activate {name}: {refusal.Reason ?? "unknown error"}."),
        };
    }
}
