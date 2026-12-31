using System.Globalization;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Marshal;
using Eve.Ships;

namespace Eve.Services.Ships;

/// <summary>What the client is told when a ship refuses: the user error it shows (the messages and error names are the reference's).</summary>
public static class ShipErrors
{
    /// <summary>The client's UserError kinds for a type and a group (eveexceptions/const.py).</summary>
    private const int UeTypeId = 4;
    private const int UeGroupId = 7;
    private const int UeTypeIdList = 29;

    /// <summary>The error that answers a refusal (the static data names the skills and groups a message speaks of).</summary>
    public static MachoWrappedException Of(ShipRefused refused, DogmaStatic statics)
    {
        string nameOfType(int type) => statics.Type(type)?.Name ?? "";
        string nameOfGroup(int moduleType) => statics.GroupName(statics.Type(moduleType)?.GroupId ?? 0);
        static MachoWrappedException Notify(string text) => MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(text)));
        MachoWrappedException OnlineError(string name)
        {
            double Data(string key) => refused.Fit?.Data.GetValueOrDefault(key) ?? 0;
            return MachoErrors.ThrowUserError(
                name,
                ("moduleName", Py.Tuple(new PyInt(UeTypeId), new PyInt(refused.ModuleTypeId))),
                ("moduleType", new PyInt(refused.ModuleTypeId)),
                ("require", Py.Number(Data("require"))),
                ("remaining", Py.Number(Data("remaining"))),
                ("total", Py.Number(Data("total"))));
        }

        switch (refused.Reason)
        {
            case ShipRefusal.CannotAddToContainer:
                return MachoErrors.ThrowUserError("CannotAddItemListToThatLocation",
                    ("itemList", Py.Tuple(new PyInt(UeTypeIdList), new PyList([.. refused.RestrictedTypes.Select(id => (PyValue)new PyInt(id))]))));
            case ShipRefusal.AcademyChargeNeedsAcademyModule:
                return MachoErrors.ThrowUserError("AcademyChargeNeedsAcademyModule");
            case ShipRefusal.NotEnoughBankCharges:
                return MachoErrors.ThrowUserError("CannotLoadNotEnoughCharges");
            case ShipRefusal.CannotUnfitItem:
                return MachoErrors.ThrowUserError("CannotUnfitItem", ("itemList", Py.Tuple(new PyInt(UeTypeIdList), new PyList([new PyInt(refused.ModuleTypeId)]))));
            case ShipRefusal.NotFitted:
                return MachoErrors.ThrowUserError("DeniedShipChanged");
            case ShipRefusal.ModuleTooDamagedToBeOnlined:
                return MachoErrors.ThrowUserError("ModuleTooDamagedToBeOnlined");
            case ShipRefusal.NotEnoughCpu:
                return OnlineError("NotEnoughCpu");
            case ShipRefusal.NotEnoughPower:
                return OnlineError("NotEnoughPower");
            // the client's UserError (locationDogmaItem.py CheckCanOnlineItem): the type and the group are tuples of the client's reference kinds (eveexceptions/const.py:

            case ShipRefusal.MaxGroupOnline:
                return MachoErrors.ThrowUserError(
                    "CannotOnlineReachedMaxGroupOnline",
                    ("type", new PyTuple([new PyInt(UeTypeId), new PyInt(refused.ModuleTypeId)])),
                    ("group", new PyTuple([new PyInt(UeGroupId), new PyInt(refused.GroupId)])),
                    ("maxGroupOnline", new PyInt(refused.MaxGroupOnline)));
            case ShipRefusal.NotEnoughCapacitor:
                return MachoErrors.ThrowUserError(
                    "NotEnoughCapacitorForOnline",
                    ("module", new PyInt(refused.ModuleTypeId)),
                    ("have", Py.Number(refused.CapacitorPercent)),
                    ("need", Py.Number(refused.RequiredCapacitorPercent)));
            case ShipRefusal.ConditionChanged:
                return MachoErrors.ThrowUserError("DeniedShipChanged");
            case ShipRefusal.NotEnoughCargoSpace:
            case ShipRefusal.NotEnoughFighterBaySpace:
            case ShipRefusal.NotEnoughDroneBaySpace:
                return MachoErrors.ThrowUserError(refused.Reason.ToString(), ("available", Py.Number(refused.Available)), ("volume", Py.Number(refused.Volume)));
            case ShipRefusal.CargoWouldOverflow:
                return Notify(
                    $"That cannot be removed while the cargo hold is this full. The hold carries {refused.Used.ToString("0.00", CultureInfo.InvariantCulture)} m3 and the ship would be left with room for {refused.CapacityAfter.ToString("0.00", CultureInfo.InvariantCulture)} m3. Move some cargo out first.");
            case ShipRefusal.NotAllowedInHold when refused.DestinationHoldFlag == CharacterShips.CargoFlag:
                return MachoErrors.ThrowUserError("OwnerPopup", ("title", new PyStr("Not enough space")),
                    ("body", new PyStr("Assembled ships don't fit in cargo.<br><br>Try repackaging them first.")));
            case ShipRefusal.NotAllowedInHold when refused.DestinationHoldFlag == CharacterShips.ShipMaintenanceBayFlag:
                return MachoErrors.ThrowUserError("NotEnoughCargoSpace",
                    ("volume", Py.Number(refused.Volume)), ("available", Py.Number(refused.Available)));
            case ShipRefusal.MaintenanceBayCargoRestricted:
                return Notify("You cannot store a ship that contains cargo other than charges, modules and rigs, subsystems, drones, "
                    + "deployables, implants and boosters, filaments, Liquid Ozone, or Strontium Clathrates in a Ship Maintenance Bay.");
            case ShipRefusal.NotAllowedInHold:
                var restriction = refused.DestinationHoldFlag switch
                {
                    CharacterShips.FighterBayFlag => ("fighters", "Fighter Bay"),
                    CharacterShips.FrigateEscapeBayFlag => ("eligible frigate-class ships", "Frigate Escape Bay"),
                    133 => ("ice products", "Fuel Bay"),
                    134 => ("ore, ice, and gas", "Mining Hold"),
                    135 => ("gas", "Gas Hold"),
                    136 => ("minerals", "Mineral Hold"),
                    137 => ("salvage materials", "Salvage Hold"),
                    138 => ("ships", "Ship Hold"),
                    139 => ("eligible frigate- and destroyer-class ships", "Small Ship Hold"),
                    140 => ("eligible cruiser- and battlecruiser-class ships", "Medium Ship Hold"),
                    141 => ("eligible battleship-class ships", "Large Ship Hold"),
                    142 => ("eligible industrial and mining ships", "Industrial Ship Hold"),
                    143 => ("charges and Nanite Repair Paste", "Ammunition Hold"),
                    148 => ("planetary command centers", "Command Center Hold"),
                    149 => ("planetary resources and commodities", "Planetary Commodities Hold"),
                    151 => ("commodities and materials", "Material Bay"),
                    154 => ("supported Quafe products", "Quafe Bay"),
                    174 => ("corpses", "Corpse Bay"),
                    176 => ("boosters, drugs, and biochemical materials", "Booster Bay"),
                    177 => ("ship subsystems", "Subsystem Bay"),
                    181 => ("ice", "Ice Hold"),
                    182 => ("ore", "Asteroid Hold"),
                    183 => ("Mobile Depots", "Mobile Depot Hold"),
                    185 => ("infrastructure resources", "Infrastructure Hold"),
                    188 => ("eligible expedition supplies", "Expedition Hold"),
                    _ => default,
                };
                return Notify(restriction.Item1 is { } allowed
                    ? $"Only {allowed} can be placed in the {restriction.Item2}."
                    : "That item cannot be placed in that ship hold.");
            case ShipRefusal.ContainerNesting:
                return Notify("A cargo container cannot be placed inside another cargo container.");
            case ShipRefusal.CannotMoveChargesBetweenModules:
                return MachoErrors.ThrowUserError("CantMoveChargesBetweenModules");
            case ShipRefusal.NotADrone:
                return Notify("Only drones can be placed in the Drone Bay.");
            case ShipRefusal.NoSpaceForThat:
                return MachoErrors.ThrowUserError("NoSpaceForThat", ("itemTypeName", new PyInt(refused.ModuleTypeId)),
                    ("itemVolume", Py.Number(refused.Volume)), ("volumeAvailable", Py.Number(refused.Available)));
            case ShipRefusal.NoSuitableSlot:
                return MachoErrors.ThrowUserError("ModuleFitFailed", ("moduleName", new PyInt(refused.ModuleTypeId)), ("reason", new PyStr("No suitable slot available")));
            case ShipRefusal.SkillRequired:
            case ShipRefusal.CannotFit when refused.Fit is { Error: FitError.SkillRequired }:
                {
                    IReadOnlyList<(int SkillTypeId, int RequiredLevel)> requirements = refused.Fit?.MissingSkills ?? [];
                    if (requirements.Count == 0 && refused.Fit is { } skillFailure
                        && skillFailure.Data.TryGetValue("skillTypeID", out var skill)
                        && skill > 0)
                    {
                        requirements = [((int)skill, (int)skillFailure.Data.GetValueOrDefault("requiredLevel"))];
                    }
                    var names = requirements.Select(requirement =>
                    {
                        var skillName = nameOfType(requirement.SkillTypeId);
                        if (string.IsNullOrEmpty(skillName))
                            skillName = requirement.SkillTypeId.ToString(CultureInfo.InvariantCulture);
                        return $"{skillName} : Level {requirement.RequiredLevel.ToString(CultureInfo.InvariantCulture)}";
                    }).ToArray();
                    return MachoErrors.ThrowUserError(
                        refused.Reason == ShipRefusal.SkillRequired ? "OnlineHasSkillPrerequisites" : "FittingHasSkillPrerequisites",
                        ("requiredSkills", new PyStr(string.Join(", ", names))),
                        ("item", new PyInt(refused.ModuleTypeId)),
                        ("skillCount", new PyInt(names.Length)));
                }
        }

        var fit = refused.Fit!;
        double Data(string key) => fit.Data.GetValueOrDefault(key);
        switch (fit.Error)
        {
            case FitError.NoTurretHardpoints:
                return Notify(Data("turretHardpoints") > 0 && Data("usedTurrets") >= Data("turretHardpoints")
                    ? "All turret hardpoints on this ship are already in use."
                    : "This ship has no turret hardpoints.");
            case FitError.NoLauncherHardpoints:
                return Notify(Data("launcherHardpoints") > 0 && Data("usedLaunchers") >= Data("launcherHardpoints")
                    ? "All launcher hardpoints on this ship are already in use."
                    : "This ship has no launcher hardpoints.");
            case FitError.SlotOccupied:
                return Notify("That fitting slot is already occupied.");
            case FitError.ModuleTooBig:
                return MachoErrors.ThrowUserError("ModuleFitFailed", ("moduleName", new PyInt(refused.ModuleTypeId)),
                    ("reason", new PyStr("This module is too large for this ship.")));
            case FitError.MaxGroupFitted:
                return MachoErrors.ThrowUserError(
                    "CantFitTooManyByGroup",
                    ("ship", new PyInt(refused.ShipTypeId)), ("module", new PyInt(refused.ModuleTypeId)),
                    ("groupName", new PyStr(nameOfGroup(refused.ModuleTypeId))), ("noOfModules", Py.Number(Data("maxGroupFitted"))), ("noOfModulesFitted", Py.Number(Data("existingGroupCount"))));
            case FitError.MaxTypeFitted:
                return MachoErrors.ThrowUserError(
                    "CantFitTooManyByType",
                    ("ship", new PyInt(refused.ShipTypeId)), ("module", new PyInt(refused.ModuleTypeId)),
                    ("noOfModules", Py.Number(Data("maxTypeFitted"))), ("noOfModulesFitted", Py.Number(Data("existingTypeCount"))));
            case FitError.InvalidShipType or FitError.InvalidShipGroup or FitError.RigSizeMismatch or FitError.InsufficientCalibration:
                return MachoErrors.ThrowUserError("ModuleFitFailed", ("moduleName", new PyInt(refused.ModuleTypeId)), ("reason", new PyStr("")));
            default:
                // the slot is not one the ship has, the kind is wrong, the thing is no module: the reference has no message and neither do we
                return MachoErrors.ThrowUserError("ModuleFitFailed", ("moduleName", new PyInt(refused.ModuleTypeId)), ("reason", new PyStr("No suitable slot available")));
        }
    }
}
