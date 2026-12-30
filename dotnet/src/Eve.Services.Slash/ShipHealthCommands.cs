using System.Globalization;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;

namespace Eve.Services.Slash;

/// <summary>
/// <c>/dmg [light|medium|heavy]</c> hurts the ship in the hangar (and its fitted modules) so that repairs can be tried, and <c>/heal</c> mends the ship, in
/// the hangar or in space. The client is told what the reference tells it: the ship's item and its modules as they are, and the numbers of the modules
/// that changed. These health operations do not change the ship's name or its location-name cache.
/// </summary>
public sealed class ShipHealthCommands(CharacterShips ships, DogmaStatic statics, Func<long> nowUnixMs, ISpaceHealth? space = null,
    Func<ClientSession, long, CancellationToken, Task<ClientSession?>>? staffShip = null, ISpaceContainers? containers = null,
    Func<ClientSession, long, CancellationToken, Task<bool>>? removeGridEntity = null)
{
    private const int HullPoints = 9;
    private const int Damage = 3;
    private const int ShieldCapacity = 263;
    private const int ShieldCharge = 264;
    private const int ArmorHitPoints = 265;
    private const int ArmorDamage = 266;

    /// <summary>The heat of the slots: the values a heal in space sets to nothing.</summary>
    private static readonly int[] HeatAttributes = [1175, 1176, 1177];

    private static string Words(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

    public async Task<string> DamageAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } characterId)
        {
            return "Select a character before using /dmg.";
        }
        var preset = argument.Length == 0 ? HealthPresets.Medium : HealthPresets.Find(argument);
        if (preset is null)
        {
            return "Usage: /dmg [light|medium|heavy]";
        }
        if (session.GetInt("stationid") is null)
        {
            return "Dock first before using /dmg so the repair flow stays easy to test.";
        }
        if (await ships.DamageDockedAsync(characterId, preset, cancellationToken) is not { } changed)
        {
            return "Active docked ship not found.";
        }
        SendItems(session, changed, changed.Modules);
        var modules = changed.Modules.Count > 0 ? $" and {Words(changed.Modules.Count, "fitted module", "fitted modules")}" : "";
        return $"Applied {preset.Name} test damage to your active ship{modules}.";
    }

    public Task<string> HealAsync(ClientSession session, CancellationToken cancellationToken) =>
        HealAsync(session, "", cancellationToken);

    public async Task<string> HealAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        var text = argument.Trim();
        if (text.Length == 0 || text.Equals("me", StringComparison.OrdinalIgnoreCase))
            return await HealShipAsync(session, cancellationToken);
        if (text.Equals("me capac=1", StringComparison.OrdinalIgnoreCase))
            return await RechargeAsync(session, cancellationToken);

        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[1] == "0" && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var targetId) && targetId > 0)
        {
            if (session.DockedLocationId is not null)
                return "Targeted destruction requires a ship in space.";
            if (!GameMasterRoles.Has(session, GameMasterRoles.HealOthers | GameMasterRoles.Tournament | GameMasterRoles.WorldMod | GameMasterRoles.Admin))
                return SlashService.NotGameMaster;
            if (staffShip is not null && space is ISpaceDeath death &&
                await staffShip(session, targetId, cancellationToken) is { } pilot)
                return await death.SelfDestructAsync(pilot, cancellationToken) is { } destroyed
                    ? $"Destroyed ship {destroyed.ShipId}." : "Targeted destruction failed.";
            if (containers is not null && GameMasterRoles.Has(session, GameMasterRoles.HealOthers | GameMasterRoles.WorldMod | GameMasterRoles.Admin) &&
                await containers.ChangeContainerAsync(session, StaffContainerAction.Destroy, targetId, null, cancellationToken))
                return $"Removed {targetId}.";
            if (removeGridEntity is not null && GameMasterRoles.Has(session, GameMasterRoles.HealOthers | GameMasterRoles.Admin) &&
                await removeGridEntity(session, targetId, cancellationToken))
                return $"Removal requested for {targetId}.";
            return "No eligible target for destruction.";
        }
        if (parts.Length != 1 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var moduleId) || moduleId <= 0)
            return "Usage: /heal [me|ownedModuleID]";
        if (session.CharacterId is not { } characterId)
            return "Select a character before using /heal.";
        if (moduleId == session.GetInt("shipid") ||
            session.DockedLocationId is not null && (await ships.CharacterAsync(characterId, cancellationToken))?.ShipId == moduleId)
            return await HealShipAsync(session, cancellationToken, moduleId);
        if (staffShip is not null && GameMasterRoles.Has(session, GameMasterRoles.HealOthers | GameMasterRoles.Admin) &&
            await staffShip(session, moduleId, cancellationToken) is { } pilotSession)
            return await HealShipAsync(pilotSession, cancellationToken, moduleId);
        long? activeShipId = null;
        if (session.DockedLocationId is null)
        {
            if (session.GetInt("solarsystemid") is null || session.GetInt("shipid") is not { } flyingShipId || flyingShipId <= 0)
                return "Dock before using /heal <moduleID>.";
            activeShipId = flyingShipId;
        }
        if (await ships.HealModuleAsync(characterId, moduleId, activeShipId, cancellationToken) is not { } changed)
            return "Usage: /heal [me|ownedModuleID]";

        var attributes = ModuleDamageAttributes(changed, statics.Type(changed.Module.TypeId));
        if (attributes.Count > 0)
            session.SendNotification("OnModuleAttributeChanges", "clientID", new PyList(attributes));
        return $"Repaired module {moduleId}.";
    }

    private async Task<string> RechargeAsync(ClientSession session, CancellationToken token)
    {
        if (space is not ISpaceModules modules || session.CharacterId is not { } owner ||
            session.GetInt("solarsystemid") is not { } system || session.GetInt("shipid") is not { } id ||
            await ships.LoadAsync(owner, token) is not { } ship || ship.Ship.Id != id || ship.Ship.Flag != ItemFlags.InSpace)
            return "An active ship in space is required.";
        var revision = await ships.ShipConditionRevisionAsync(id, token);
        if (await space.ConditionAsync(session, token) is not { } before ||
            !await ships.TrySaveSpaceConditionAsync(owner, id, checked((int)system), revision,
                new ShipCondition(before.Damage, 1, before.ShieldCharge, before.ArmorDamage, false), token))
            return "The ship condition changed before the capacitor could be restored.";
        var capacity = ship.World.Get(id, 482);
        await modules.RefreshShipAsync(session, CancellationToken.None, capacity);
        session.SendNotification("OnModuleAttributeChanges", "clientID", new PyList([
            ShipNotifications.AttributeChange(owner, id, CharacterShips.CapacitorChargeAttribute,
                Py.FileTimeFromUnixMs(nowUnixMs()), capacity * before.Charge, capacity)]));
        return "Restored capacitor charge.";
    }

    public async Task<string> RefillAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(argument)) return "Usage: /refill";
        if (session.CharacterId is not { } characterId ||
            await ships.LoadAsync(characterId, cancellationToken) is not { } snapshot || snapshot.Ship.OwnerId != characterId)
            return "An active ship you own is required.";

        var inSpace = session.DockedLocationId is null;
        var location = inSpace ? session.GetInt("solarsystemid") : session.DockedLocationId;
        if (location is not { } locationId || locationId != snapshot.Ship.LocationId ||
            snapshot.Ship.Flag != (inSpace ? ItemFlags.InSpace : ItemFlags.Hangar))
            return "The active ship must be here.";
        ShipCondition? observed = null;
        long? revision = null;
        ISpaceModules? spaceModules = null;
        if (inSpace)
        {
            if (space is not ISpaceModules runtime || session.GetInt("shipid") != snapshot.Ship.Id)
                return "The active ship cannot be refreshed in space.";
            spaceModules = runtime;
            revision = await ships.ShipConditionRevisionAsync(snapshot.Ship.Id, cancellationToken);
            if (await space.ConditionAsync(session, cancellationToken) is not { } condition)
                return "The active ship condition is unavailable.";
            observed = new ShipCondition(condition.Damage, condition.Charge, condition.ShieldCharge, condition.ArmorDamage, false);
        }
        var result = await ships.RefillReservesAsync(characterId, snapshot.Ship.Id, locationId, inSpace, observed, revision, cancellationToken);
        if (result is null) return "The active ship or its inventory changed before refill.";

        if (spaceModules is not null && result.Before.Charge != result.After.Charge)
            await spaceModules.RefreshShipAsync(session, CancellationToken.None, result.CapacitorCapacity * result.After.Charge);
        if (result.Before.Charge != result.After.Charge)
            session.SendNotification("OnModuleAttributeChanges", "clientID", new PyList([
                ShipNotifications.AttributeChange(characterId, result.Ship.Id, CharacterShips.CapacitorChargeAttribute,
                    Py.FileTimeFromUnixMs(nowUnixMs()), result.CapacitorCapacity * result.Before.Charge, result.CapacitorCapacity * result.After.Charge)]));
        ItemRow RefillRow(Item item)
        {
            var type = statics.Type(item.TypeId);
            return new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag,
                item.Quantity, type?.GroupId ?? 0, type?.CategoryId ?? 0);
        }
        foreach (var change in result.Changes)
            ShipNotifications.SendItemChange(session, change, RefillRow);
        return $"Refilled active ship reserves: added {result.AmmoUnits} charges, {result.FuelUnits} jump fuel; capacitor {(result.CapacitorCapacity > 0 ? "full" : "unavailable")}. Loaded charges are unchanged.";
    }

    public async Task<string> RepairModulesAsync(ClientSession session, string argument, CancellationToken cancellationToken)
    {
        long? expected = null;
        if (argument.Length != 0 && !argument.Equals("me", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                return "Usage: /repairmodules [me|shipID]";
            expected = id;
            if (id != session.GetInt("shipid"))
            {
                if (!GameMasterRoles.Has(session, GameMasterRoles.HealOthers | GameMasterRoles.Admin))
                    return SlashService.NotGameMaster;
                if (staffShip is null || await staffShip(session, id, cancellationToken) is not { } target)
                    return "The target ship is not on this grid.";
                session = target;
            }
        }
        if (session.CharacterId is not { } character || await ships.LoadAsync(character, cancellationToken) is not { } snapshot ||
            expected is { } targetId && snapshot.Ship.Id != targetId)
            return "Select a character and board a ship before using /repairmodules.";
        var repaired = 0;
        foreach (var module in snapshot.Fitted)
        {
            var changed = await ships.HealModuleAsync(character, module.Id,
                session.DockedLocationId is null ? snapshot.Ship.Id : null, cancellationToken);
            if (changed is null)
                continue;
            var attributes = ModuleDamageAttributes(changed, statics.Type(changed.Module.TypeId));
            if (attributes.Count > 0)
                session.SendNotification("OnModuleAttributeChanges", "clientID", new PyList(attributes));
            repaired++;
        }
        return $"Repaired {Words(repaired, "fitted module", "fitted modules")}.";
    }

    private async Task<string> HealShipAsync(ClientSession session, CancellationToken cancellationToken, long? expectedShip = null)
    {
        if (session.CharacterId is not { } characterId)
        {
            return "Select a character before using /heal.";
        }
        var inSpace = session.DockedLocationId is null && session.GetInt("solarsystemid") is not null;
        var snapshot = await ships.LoadAsync(characterId, cancellationToken);
        if (snapshot is null || expectedShip is { } requested && snapshot.Ship.Id != requested)
            return "Active ship not found.";

        long? revision = null;
        if (inSpace)
        {
            var shipId = snapshot.Ship.Id;
            if (space is null || session.GetInt("shipid") is { } flyingShipId && flyingShipId != shipId)
                return "Your ship is not loaded in space yet.";
            revision = await ships.ShipConditionRevisionAsync(shipId, cancellationToken);
            if (!await space.HealAsync(session, cancellationToken))
                return "Your ship is not loaded in space yet.";
        }
        if (await ships.HealAsync(characterId, snapshot.Ship.Id, inSpace ? CancellationToken.None : cancellationToken, revision) is not { } changed)
            return "Active ship not found.";
        var fileTime = Py.FileTimeFromUnixMs(nowUnixMs());
        // a module that lost hull is told how much it has now; the reference tells each of them in a notification of its own
        foreach (var module in changed.Modules)
        {
            var hull = snapshot.World.Get(module.Module.Id, HullPoints);
            var (was, now) = (Math.Round(hull * module.Before.Damage, 6), Math.Round(hull * module.After.Damage, 6));
            if (was != now)
            {
                session.SendNotification("OnModuleAttributeChanges", "clientID", new PyList([ShipNotifications.AttributeChange(characterId, module.Module.Id, Damage, fileTime, was, now)]));
            }
        }
        if (inSpace)
        {
            session.SendNotification(
                "OnModuleAttributeChanges", "clientID",
                new PyList([.. HeatAttributes.Select(attribute => ShipNotifications.AttributeChange(characterId, changed.Ship.Id, attribute, fileTime, null, 0))]));
        }
        else
        {
            SendItems(session, changed, changed.Modules);
        }
        return "Restored full shields, armor, hull, capacitor, and fitted modules on your active ship.";
    }

    /// <summary>The V24 native module repair menu reports only health attributes backed by this type's SDE capacities.</summary>
    private IReadOnlyList<PyValue> ModuleDamageAttributes(ModuleConditionChanged changed, TypeDef? type)
    {
        if (type is null) return [];
        var attributes = new List<PyValue>();
        var fileTime = Py.FileTimeFromUnixMs(nowUnixMs());
        Add(ShieldCharge, ShieldCapacity, changed.Before.ShieldCharge, changed.After.ShieldCharge);
        Add(ArmorDamage, ArmorHitPoints, changed.Before.ArmorDamage, changed.After.ArmorDamage);
        Add(Damage, HullPoints, changed.Before.Damage, changed.After.Damage);
        return attributes;

        void Add(int attributeId, int capacityAttributeId, double beforeFraction, double afterFraction)
        {
            var capacity = Math.Max(0, type.Attributes.GetValueOrDefault(capacityAttributeId));
            var before = Math.Round(capacity * beforeFraction, 6);
            var after = Math.Round(capacity * afterFraction, 6);
            if (before != after)
                attributes.Add(ShipNotifications.AttributeChange(
                    changed.Module.OwnerId, changed.Module.Id, attributeId, fileTime, before, after));
        }
    }

    /// <summary>The ship's item, then the items of the modules that changed.</summary>
    private void SendItems(ClientSession session, ConditionChanged changed, IReadOnlyList<ModuleConditionChanged> modules)
    {
        var ship = changed.Ship;
        session.SendNotification("OnItemChange", "clientID", Row(ship, statics), new PyDict([]), PyNone.Instance);
        foreach (var module in modules)
        {
            session.SendNotification("OnItemChange", "clientID", Row(module.Module, statics), new PyDict([]), PyNone.Instance);
        }
    }

    private static PyValue Row(Item item, DogmaStatic statics)
    {
        var type = statics.Type(item.TypeId);
        return InventoryWire.PackedRow(new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.Singleton ? -1 : item.Quantity, type?.GroupId ?? 0, type?.CategoryId ?? 0));
    }
}
