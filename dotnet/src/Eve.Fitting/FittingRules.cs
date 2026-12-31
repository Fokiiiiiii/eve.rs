using Eve.Dogma;

namespace Eve.Fitting;

/// <summary>Why a module cannot be fitted or switched online.</summary>
public enum FitError
{
    InvalidRequest,
    InvalidFlag,
    ChargesUseLoadAmmo,
    TypeNotFittable,
    InvalidSlot,
    SlotOccupied,
    SkillRequired,
    InvalidShipType,
    InvalidShipGroup,
    MaxTypeFitted,
    MaxGroupFitted,
    RigSizeMismatch,
    InsufficientCalibration,
    NoTurretHardpoints,
    NoLauncherHardpoints,
    NotEnoughCpu,
    NotEnoughPower,
    ModuleTooBig,
}

/// <summary>A refusal, with the numbers the message about it names (the skill and its levels, how many are fitted of how many allowed...).</summary>
public sealed record FitFailure(FitError Error, IReadOnlyDictionary<string, double> Data)
{
    /// <summary>Every unmet skill requirement, in the order stored on the SDE type.</summary>
    public IReadOnlyList<(int SkillTypeId, int RequiredLevel)> MissingSkills { get; init; } = [];

    public static FitFailure Of(FitError error, params (string Key, double Value)[] data) =>
        new(error, data.ToDictionary(d => d.Key, d => d.Value));
}

/// <summary>The rules of fitting a module to a ship, as the game keeps them (and the reference's validator lists them).</summary>
public static class FittingRules
{
    private const int ChargeCategory = 8;
    private const int StructureCategory = 65;
    private const int Volume = 161;
    private const double MaxNonCapitalModuleVolume = 3500;

    private const int TurretFittedEffect = BuiltInEffects.TurretFitted;
    private const int LauncherFittedEffect = BuiltInEffects.LauncherFitted;

    private const int RigSize = 1547;
    private const int UpgradeCapacity = 1132;
    private const int UpgradeCost = 1153;
    private const int MaxTypeFitted = 2431;
    private const int MaxGroupFitted = 1544;
    private const int CpuOutput = 48;
    private const int PowerOutput = 11;

    /// <summary>What a fitting may overshoot the processor or the power grid by and still be online (the values are kept to two places).</summary>
    private const double LoadSlack = 1e-6;

    /// <summary>The modules fitted to the ship now (not counting <paramref name="candidate"/>).</summary>
    public static IEnumerable<DogmaItem> Fitted(DogmaWorld world, long shipId) =>
        world.Items.Where(i => i.LocationId == shipId && Slots.IsSlotFlag(i.FlagId) && !world.IsCharge(i));

    /// <summary>The skills a type needs with the level of each.</summary>
    public static IEnumerable<(int Skill, int Level)> RequiredSkills(TypeDef type)
    {
        for (var i = 0; i < TypeDef.RequiredSkillAttributes.Length; i++)
        {
            if (type.Attributes.TryGetValue(TypeDef.RequiredSkillAttributes[i], out var skill) && skill > 0)
            {
                yield return ((int)skill, type.Attributes.TryGetValue(TypeDef.RequiredSkillLevelAttributes[i], out var level) ? (int)level : 1);
            }
        }
    }

    /// <summary>Whether a pilot's trained levels meet every skill requirement on a ship or module type.</summary>
    public static bool HasRequiredSkills(TypeDef type, Func<int, int> levelOfSkill) =>
        RequiredSkills(type).All(requirement => levelOfSkill(requirement.Skill) >= requirement.Level);

    /// <summary>The client allows rigs to be removed without destruction from Strategic Cruisers (the SDE group 963).</summary>
    public static bool CanUnfitRigWithoutDestruction(TypeDef shipType) => shipType.GroupId == 963;

    public static FitFailure? MissingSkill(DogmaWorld world, long ownerId, TypeDef type)
    {
        // dogma/required_skills.py:get_modifier_skills keeps these attributes for bonuses only.
        if (world.IsAcademyType(type.TypeId))
            return null;
        var missing = new List<(int SkillTypeId, int RequiredLevel, int CurrentLevel)>();
        foreach (var (skill, level) in RequiredSkills(type))
        {
            var trained = world.Items.FirstOrDefault(i => i.OwnerId == ownerId && i.TypeId == skill) is { } item ? (int)world.Get(item.Id, DogmaWorld.SkillLevel) : 0;
            if (trained < level)
            {
                missing.Add((skill, level, trained));
            }
        }
        return missing.Count == 0
            ? null
            : FitFailure.Of(FitError.SkillRequired,
                ("skillTypeID", missing[0].SkillTypeId), ("requiredLevel", missing[0].RequiredLevel), ("currentLevel", missing[0].CurrentLevel))
                with { MissingSkills = [.. missing.Select(entry => (entry.SkillTypeId, entry.RequiredLevel))] };
    }

    /// <summary>Whether the ship's processor and power grid can run a fitted module that is offline now, on top of what already runs.</summary>
    public static FitError? OnlineShortage(DogmaWorld world, long shipId, long moduleId)
        => OnlineShortageFailure(world, shipId, moduleId)?.Error;

    /// <summary>Why a module cannot be switched on, including the values the client's UserError displays.</summary>
    public static FitFailure? OnlineShortageFailure(DogmaWorld world, long shipId, long moduleId)
    {
        var cpu = world.Get(moduleId, BuiltInEffects.Cpu);
        var cpuOutput = world.Get(shipId, CpuOutput);
        var cpuLoad = world.Get(shipId, BuiltInEffects.CpuLoad);
        if (cpu != 0 && cpuLoad + cpu > cpuOutput + LoadSlack)
        {
            return FitFailure.Of(FitError.NotEnoughCpu,
                ("require", cpu), ("remaining", cpuOutput - cpuLoad), ("total", cpuOutput));
        }
        var power = world.Get(moduleId, BuiltInEffects.Power);
        var powerOutput = world.Get(shipId, PowerOutput);
        var powerLoad = world.Get(shipId, BuiltInEffects.PowerLoad);
        if (power != 0 && powerLoad + power > powerOutput + LoadSlack)
        {
            return FitFailure.Of(FitError.NotEnoughPower,
                ("require", power), ("remaining", powerOutput - powerLoad), ("total", powerOutput));
        }
        return null;
    }

    /// <summary>Selects the next module to offline after the ship loses fitting resources.</summary>
    public static DogmaItem? ModuleToOffline(DogmaWorld world, long shipId)
    {
        var cpuUse = world.Get(shipId, BuiltInEffects.CpuLoad) / Math.Max(world.Get(shipId, CpuOutput), 1e-7);
        var powerUse = world.Get(shipId, BuiltInEffects.PowerLoad) / Math.Max(world.Get(shipId, PowerOutput), 1e-7);
        if (cpuUse <= 1 && powerUse <= 1)
            return null;

        var resource = powerUse > cpuUse ? BuiltInEffects.Power : BuiltInEffects.Cpu;
        return Fitted(world, shipId)
            .Where(item => item.State >= ItemState.Online)
            .Select(item => (Item: item, Load: world.Get(item.Id, resource)))
            .Where(entry => entry.Load != 0)
            .OrderBy(entry => Slots.FamilyOfFlag(entry.Item.FlagId) == SlotFamily.Service)
            .ThenByDescending(entry => entry.Load)
            .ThenByDescending(entry => entry.Item.Id)
            .Select(entry => entry.Item)
            .FirstOrDefault();
    }

    /// <summary>Checks the modules already on a hull after a subsystem changes its slot layout or resources.</summary>
    public static FitFailure? CheckRetainedFitting(DogmaWorld world, DogmaStatic statics, long shipId, long replacementId,
        IReadOnlyDictionary<int, double> before)
    {
        foreach (var module in Fitted(world, shipId))
        {
            if (module.Id != replacementId && Check(world, statics, shipId, module, module.FlagId) is { } failure)
                return failure;
        }
        if (ResourceShortageWorsened(CpuOutput, BuiltInEffects.CpuLoad))
            return FitFailure.Of(FitError.NotEnoughCpu);
        if (ResourceShortageWorsened(PowerOutput, BuiltInEffects.PowerLoad))
            return FitFailure.Of(FitError.NotEnoughPower);
        return null;

        bool ResourceShortageWorsened(int output, int load) =>
            world.Get(shipId, load) - world.Get(shipId, output)
                > Math.Max(0, before.GetValueOrDefault(load) - before.GetValueOrDefault(output)) + LoadSlack;
    }

    /// <summary>Removes the pilot and skill sources, then keeps legal online modules while taking illegal ones offline.</summary>
    public static IReadOnlyList<(long ModuleId, ItemState Before, ItemState After)> RemovePilotModifiersAndRevalidate(
        DogmaWorld world, DogmaStatic statics, long characterId, long shipId,
        IEnumerable<long> skillSourceItemIds, IEnumerable<long> fittedModuleIds)
    {
        world.Remove(characterId);
        foreach (var skillId in skillSourceItemIds)
        {
            world.Remove(skillId);
        }

        var modules = fittedModuleIds.Distinct()
            .Select(id => (Id: id, State: world.Item(id)?.State ?? ItemState.Offline))
            .ToArray();
        foreach (var module in modules)
        {
            world.SetState(module.Id, ItemState.Offline);
        }

        var changes = new List<(long ModuleId, ItemState Before, ItemState After)>();
        foreach (var module in modules)
        {
            if (module.State < ItemState.Online || world.Item(module.Id) is not { } item)
            {
                continue;
            }

            var type = statics.Type(item.TypeId);
            var invalid = type is null
                || MissingSkill(world, characterId, type) is not null
                || OnlineShortage(world, shipId, module.Id) is not null;
            var next = invalid ? ItemState.Offline : ItemState.Online;
            world.SetState(module.Id, next);
            if (module.State != next)
            {
                changes.Add((module.Id, module.State, next));
            }
        }
        return changes;
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> (not yet in the ship's fitting: the world holds what is already fitted) can be fitted to the
    /// ship in the slot <paramref name="flag"/>. The first rule broken is the one reported.
    /// </summary>
    public static FitFailure? Check(DogmaWorld world, DogmaStatic statics, long shipId, DogmaItem candidate, int flag)
    {
        if (world.Item(shipId) is not { } ship || statics.Type(candidate.TypeId) is not { } type || statics.Type(ship.TypeId) is not { } shipType || flag <= 0)
        {
            return FitFailure.Of(FitError.InvalidRequest);
        }
        if (!Slots.IsSlotFlag(flag))
        {
            return FitFailure.Of(FitError.InvalidFlag);
        }
        if (type.CategoryId == ChargeCategory)
        {
            return FitFailure.Of(FitError.ChargesUseLoadAmmo);
        }
        // baseDogmaStaticSvc.CanFitModuleToShipTypeOrGroup checks the academy list first.
        if (statics.IsAcademyType(type.TypeId) && (shipType.CategoryId != 6 || !statics.IsAcademyType(ship.TypeId)))
            return FitFailure.Of(FitError.InvalidShipType);
        if (Slots.FamilyOfType(type) is not { } family)
        {
            return FitFailure.Of(FitError.TypeNotFittable);
        }
        if (!Slots.Flags(world, shipId, family).Contains(flag))
        {
            return FitFailure.Of(FitError.InvalidSlot);
        }
        if (family == SlotFamily.Subsystem &&
            type.Attributes.TryGetValue(1366, out var subsystemSlot) && (int)subsystemSlot != flag)
        {
            return FitFailure.Of(FitError.InvalidSlot);
        }
        var fitted = Fitted(world, shipId).ToList();
        var others = fitted.Where(i => i.Id != candidate.Id).ToList();
        if (others.Any(i => i.FlagId == flag))
        {
            return FitFailure.Of(FitError.SlotOccupied);
        }

        // The client and EveJS discover these SDE attributes by their names. Keep that behavior as CCP adds attributes instead of freezing the current IDs.
        var groups = type.Attributes
            .Where(attribute => statics.Attribute(attribute.Key)?.Name.StartsWith("canFitShipGroup", StringComparison.Ordinal) == true)
            .Select(attribute => (int)attribute.Value)
            .Where(group => group > 0)
            .ToList();
        var types = type.Attributes
            .Where(attribute => statics.Attribute(attribute.Key)?.Name.StartsWith("canFitShipType", StringComparison.Ordinal) == true)
            .Select(attribute => (int)attribute.Value)
            .Where(typeId => typeId > 0)
            .ToList();
        // The groups a module names and the single types it names are alternatives (a Command Burst names its groups and some types): a hull of either fits.
        if ((groups.Count > 0 || types.Count > 0) && !groups.Contains(shipType.GroupId) && !types.Contains(ship.TypeId))
        {
            return FitFailure.Of(types.Count > 0 ? FitError.InvalidShipType : FitError.InvalidShipGroup);
        }
        // a subsystem fits one hull (SDE fitsToShipType): a Legion's defensive subsystem is no Tengu's
        if (type.Attributes.TryGetValue(StrategicCruisers.FitsToShipTypeAttribute, out var fitsToShip) && (int)fitsToShip > 0 && (int)fitsToShip != ship.TypeId)
        {
            return FitFailure.Of(FitError.InvalidShipType);
        }
        // Capital combat and industrial groups are exempt; freighters and jump freighters are not.
        if (type.Attributes.GetValueOrDefault(Volume) > MaxNonCapitalModuleVolume && shipType.CategoryId != StructureCategory
            && !statics.IsCapitalShipGroup(shipType.GroupId))
        {
            return FitFailure.Of(FitError.ModuleTooBig);
        }

        var maxType = (int)world.Get(candidate.Id, MaxTypeFitted);
        if (maxType > 0)
        {
            var fittedOfType = others.Count(i => i.TypeId == candidate.TypeId);
            if (fittedOfType >= maxType)
            {
                return FitFailure.Of(FitError.MaxTypeFitted, ("maxTypeFitted", maxType), ("existingTypeCount", fittedOfType), ("shipTypeID", ship.TypeId), ("moduleTypeID", candidate.TypeId));
            }
        }
        var maxGroup = (int)world.Get(candidate.Id, MaxGroupFitted);
        if (maxGroup > 0)
        {
            var fittedOfGroup = others.Count(i => statics.Type(i.TypeId)?.GroupId == type.GroupId);
            if (fittedOfGroup >= maxGroup)
            {
                return FitFailure.Of(FitError.MaxGroupFitted, ("maxGroupFitted", maxGroup), ("existingGroupCount", fittedOfGroup), ("shipTypeID", ship.TypeId), ("moduleTypeID", candidate.TypeId));
            }
        }

        if (family == SlotFamily.Rig)
        {
            var shipRigSize = (int)world.Get(shipId, RigSize);
            var moduleRigSize = (int)world.Get(candidate.Id, RigSize);
            if (shipRigSize > 0 && moduleRigSize > 0 && shipRigSize != moduleRigSize)
            {
                return FitFailure.Of(FitError.RigSizeMismatch, ("shipRigSize", shipRigSize), ("moduleRigSize", moduleRigSize));
            }
            var capacity = world.Get(shipId, UpgradeCapacity);
            var load = others.Where(i => Slots.FamilyOfFlag(i.FlagId) == SlotFamily.Rig).Sum(i => world.Get(i.Id, UpgradeCost)) + world.Get(candidate.Id, UpgradeCost);
            if (capacity > 0 && load > capacity)
            {
                return FitFailure.Of(FitError.InsufficientCalibration, ("upgradeCapacity", capacity), ("upgradeLoad", load));
            }
        }

        var fittedTurrets = fitted.Count(item => statics.Type(item.TypeId)?.EffectIds.Contains(TurretFittedEffect) == true);
        var usedTurrets = others.Count(item => statics.Type(item.TypeId)?.EffectIds.Contains(TurretFittedEffect) == true);
        var turretHardpoints = Math.Max(0, world.Get(shipId, BuiltInEffects.TurretSlotsLeft) + fittedTurrets);
        if (type.EffectIds.Contains(TurretFittedEffect) && usedTurrets >= turretHardpoints)
        {
            return FitFailure.Of(FitError.NoTurretHardpoints, ("turretHardpoints", turretHardpoints), ("usedTurrets", usedTurrets));
        }
        var fittedLaunchers = fitted.Count(item => statics.Type(item.TypeId)?.EffectIds.Contains(LauncherFittedEffect) == true);
        var usedLaunchers = others.Count(item => statics.Type(item.TypeId)?.EffectIds.Contains(LauncherFittedEffect) == true);
        var launcherHardpoints = Math.Max(0, world.Get(shipId, BuiltInEffects.LauncherSlotsLeft) + fittedLaunchers);
        if (type.EffectIds.Contains(LauncherFittedEffect) && usedLaunchers >= launcherHardpoints)
        {
            return FitFailure.Of(FitError.NoLauncherHardpoints, ("launcherHardpoints", launcherHardpoints), ("usedLaunchers", usedLaunchers));
        }
        return null;
    }

    /// <summary>The first free slot a module can go in, or null when there is none.</summary>
    public static int? FirstFreeSlot(DogmaWorld world, DogmaStatic statics, long shipId, DogmaItem candidate)
    {
        if (statics.Type(candidate.TypeId) is not { } type || Slots.FamilyOfType(type) is not { } family)
        {
            return null;
        }
        var taken = Fitted(world, shipId).Where(i => i.Id != candidate.Id).Select(i => i.FlagId).ToHashSet();
        foreach (var flag in Slots.Flags(world, shipId, family))
        {
            if (!taken.Contains(flag) && Check(world, statics, shipId, candidate, flag) is null)
            {
                return flag;
            }
        }
        return null;
    }
}
