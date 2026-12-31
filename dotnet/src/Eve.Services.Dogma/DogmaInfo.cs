using Eve.Dogma;
using Eve.Marshal;
using Eve.Services;
using Eve.Ships;
using Eve.Services.Ships;

namespace Eve.Services.Dogma;

/// <summary>
/// Builds what <c>dogmaIM.GetAllInfo</c> answers: for the ship, what is fitted to it and the character, their attributes and the
/// effects running, and the brain of the character. The attribute values are the engine's; which attributes are listed follows the
/// </summary>
public sealed class DogmaInfo(DogmaStatic statics)
{
    private const int CharacterGroup = 1;

    /// <summary>The reference files the character under category 3.</summary>
    private const int CharacterCategory = 3;

    private const int Mass = 4;
    private const int Capacity = 38;
    private const int Volume = 161;
    private const int Radius = 162;
    private const int Damage = 3;
    private const int IsOnline = 2;
    private const int Charge = 18;
    private const int ShieldCharge = 264;
    private const int ArmorDamage = 266;
    private const int HullPoints = 9;
    private const int ShieldCapacity = 263;
    private const int ArmorHitPoints = 265;
    private const int CapacitorCapacity = 482;
    public const int Quantity = 805;
    private const int CloneJumpCooldown = 1921;
    private const int PilotSecurityStatus = 2610;
    private const int DamageMultiplier = 64;
    private const int SmartbombGroup = 72;
    private static readonly int[] DamageAttributes = [114, 116, 117, 118];
    private static readonly int[] ShieldArmorResonances = [267, 268, 269, 270, 271, 272, 273, 274];

    /// <summary>Every item is told about these, with these values when its type has none of its own.</summary>
    private static readonly (int Attribute, double Default)[] Intrinsic = [(Mass, 0), (Capacity, 0), (Volume, 0), (Radius, 1)];

    /// <summary>What every ship is told about its fitting.</summary>
    private static readonly int[] FittingLoads = [15, 49, 1152];

    /// <summary>What the character is always told about itself: how it learns, its limits, what it can build, its clones and its standing.</summary>
    public static readonly int[] CharacterInfoAttributes =
        [164, 165, 166, 167, 168, 192, 196, 219, 385, 387, 398, 467, 979, 1174, 1267, 1277, CloneJumpCooldown, 1959, 2610, 2662, 2664];

    /// <summary>What the character's attributes as the ship changes them always include, whatever the type says.</summary>
    private static readonly int[] CharacterAlways = [979, CloneJumpCooldown, 2610, 2662];

    /// <summary>The character's security status: 0 until standings come with the module that keeps them.</summary>
    public const double SecurityStatus = 0;

    public static ItemRow RowOf(Eve.Inventory.Item item, TypeDef? type) =>
        new(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.QuantityForClient(), type?.GroupId ?? 0, type?.CategoryId ?? 0);

    private ItemRow CharacterRow(ShipSnapshot s) =>
        new(s.Character.Id, s.Character.TypeId, s.Character.Id, s.Ship.Id, ShipSnapshot.PilotFlag, -1, CharacterGroup, CharacterCategory);

    private static PyValue Row(ItemRow row, bool character) => InventoryWire.PackedRow(row, character ? new PyStr("") : PyNone.Instance);

    private Dictionary<int, double> WithIntrinsics(ShipSnapshot s, long itemId, bool withDefaults = true)
    {
        var attributes = s.World.Attributes(itemId).ToDictionary(a => a.Key, a => a.Value);
        if (withDefaults)
        {
            foreach (var (attribute, value) in Intrinsic)
            {
                attributes.TryAdd(attribute, value);
            }
        }
        return attributes;
    }

    /// <summary>The ship's attributes: the engine's, the ones every ship reports, and what it has taken (as fractions of what it can).</summary>
    public IReadOnlyDictionary<int, double> ShipAttributes(ShipSnapshot s)
    {
        var attributes = WithIntrinsics(s, s.Ship.Id);
        foreach (var load in FittingLoads)
        {
            attributes.TryAdd(load, s.World.Get(s.Ship.Id, load));
        }
        attributes[Damage] = Round6(s.World.Get(s.Ship.Id, HullPoints) * s.Condition.Damage);
        var capacitor = s.World.Get(s.Ship.Id, CapacitorCapacity);
        if (capacitor > 0)
        {
            attributes[Charge] = Round6(capacitor * s.Condition.Charge);
        }
        attributes[ShieldCharge] = Round6(s.World.Get(s.Ship.Id, ShieldCapacity) * s.Condition.ShieldCharge);
        attributes[ArmorDamage] = Round6(s.World.Get(s.Ship.Id, ArmorHitPoints) * s.Condition.ArmorDamage);
        attributes[PilotSecurityStatus] = SecurityStatus;
        ScaleAttributes(attributes, ShieldArmorResonances, 1 + s.World.ClientIncursionPenalty);
        return attributes;
    }

    /// <summary>A fitted module's attributes: the engine's, its own state, and the ones every item reports.</summary>
    public IReadOnlyDictionary<int, double> ModuleAttributes(ShipSnapshot s, long moduleId)
    {
        var attributes = WithIntrinsics(s, moduleId);
        attributes[IsOnline] = s.World.Item(moduleId)?.State >= ItemState.Online ? 1 : 0;
        // what the module has taken: its hull in points, its shield and armor as the fractions the module keeps them as
        var condition = s.ConditionOf(moduleId);
        attributes[Damage] = Round6(condition.DamageHp(s.World.Get(moduleId, HullPoints)));
        attributes[ShieldCharge] = condition.ShieldCharge;
        attributes[ArmorDamage] = condition.ArmorDamage;
        attributes[Quantity] = 1;
        if (s.World.ClientIncursionPenalty > 0 && s.World.Item(moduleId) is { } item)
        {
            var scale = 1 - s.World.ClientIncursionPenalty;
            if (statics.Type(item.TypeId)?.GroupId == SmartbombGroup)
                ScaleAttributes(attributes, DamageAttributes, scale);
            else if (HasEffect(item.TypeId, "turretFitted", "lightningWeapon"))
                attributes[DamageMultiplier] = attributes.GetValueOrDefault(DamageMultiplier, 1) * scale;
        }
        return attributes;
    }

    private bool HasEffect(int typeId, params string[] names) =>
        statics.Type(typeId)?.EffectIds.Select(statics.Effect)
            .Any(effect => effect is not null && names.Contains(effect.Name.Trim(), StringComparer.OrdinalIgnoreCase)) == true;

    private static void ScaleAttributes(Dictionary<int, double> attributes, IEnumerable<int> ids, double scale)
    {
        if (scale == 1) return;
        foreach (var id in ids)
            if (attributes.TryGetValue(id, out var value))
                attributes[id] = value * scale;
    }

    /// <summary>The character's attributes with the ship's changes to them (its fitting and the rookie ship's bonus among them).</summary>
    public IReadOnlyDictionary<int, double> ShipModifiedCharacterAttributes(ShipSnapshot s)
    {
        var attributes = WithIntrinsics(s, s.Character.Id, withDefaults: false);
        attributes.Remove(Volume);
        foreach (var attribute in CharacterAlways)
        {
            attributes.TryAdd(attribute, s.World.Get(s.Character.Id, attribute));
        }
        return attributes;
    }

    /// <summary>The character's attributes as it is told them: the fixed list.</summary>
    public IReadOnlyDictionary<int, double> CharacterAttributes(ShipSnapshot s) =>
        CharacterInfoAttributes.ToDictionary(a => a, a => s.World.Get(s.Character.Id, a));

    /// <summary>The character's attributes that make up the first change events: what it can build, then how it learns.</summary>
    private static readonly int[][] CharacterEventGroups = [[196, 219, 385, 387, 398, 467, 1267, 1277, CloneJumpCooldown, 1959, 2662, 2664], [164, 165, 166, 167, 168]];

    /// <summary>
    /// The two batches sent after <c>GetAllInfo</c> and on skill updates. The reply already primes the clone jump
    /// cooldown, so only a change to its effective value needs a notification.
    /// </summary>
    public IEnumerable<PyValue> CharacterAttributeEvents(ShipSnapshot s, long fileTime, bool cloneJumpCooldownChanged = false)
    {
        var characterId = s.Character.Id;
        foreach (var group in CharacterEventGroups)
        {
            yield return new PyList([.. group
                .Where(a => a != CloneJumpCooldown || cloneJumpCooldownChanged)
                .Select(a => ShipNotifications.AttributeChange(characterId, characterId, a, fileTime, null, s.World.Get(characterId, a)))]);
        }
    }

    /// <summary>The brain as the client is told it changed: its version and the effects, marshalled (a list each for the character, the ship and the structure).</summary>
    public Brain BuildBrain(ShipSnapshot s) => BrainBuilder.Build(s.World, statics);

    private static long StructureEffectTarget(ShipSnapshot s) => s.World.StructureId != 0 ? s.World.StructureId : s.Character.Id;

    public PyValue BrainUpdate(ShipSnapshot s, int version, Brain? brain = null)
    {
        brain ??= BuildBrain(s);
        PyValue List(IEnumerable<BrainEffect> effects, long target) => new PyList([.. effects.Select(e => DogmaWire.BrainEffect(e, target))]);
        var grayMatter = MarshalCodec.Encode(Py.Tuple(List(brain.Character, s.Character.Id), List(brain.Ship, s.Ship.Id), List(brain.Structure, StructureEffectTarget(s))));
        return Py.Tuple(new PyInt(version), new PyBuffer(grayMatter));
    }

    private static double Round6(double value) => Math.Round(value, 6, MidpointRounding.AwayFromZero);

    private PyValue ModuleInfo(ShipSnapshot s, Eve.Inventory.Item module, long now, ILookup<long, ActiveModuleEffect>? activeEffects)
    {
        var online = s.World.Item(module.Id) is { State: >= ItemState.Online };
        KeyValuePair<PyValue, PyValue> Online() => new(new PyInt(BuiltInEffects.Online),
            DogmaWire.RunningEffect(module.Id, s.Character.Id, s.Ship.Id, BuiltInEffects.Online, now));
        IReadOnlyList<KeyValuePair<PyValue, PyValue>> running = activeEffects?.Contains(module.Id) == true
            ? [.. (online ? new[] { Online() } : []),
                .. activeEffects[module.Id].Where(effect => effect.EffectId != BuiltInEffects.Online)
                    .Select(effect => new KeyValuePair<PyValue, PyValue>(new PyInt(effect.EffectId), effect.State))]
            : online ? [Online()] : [];
        return DogmaWire.ItemInfo(module.Id, Row(RowOf(module, statics.Type(module.TypeId)), false), new PyDict(running), DogmaWire.Attributes(ModuleAttributes(s, module.Id)), now);
    }

    /// <summary>The key the client knows a charge in a slot by: the ship, the slot's flag and the type of the charge.</summary>
    public static PyValue ChargeKey(ShipSnapshot s, Eve.Inventory.Item charge) => Py.Tuple(InventoryWire.Id(s.Ship.Id), new PyInt(charge.Flag), new PyInt(charge.TypeId));

    /// <summary>
    /// What the client is told about a charge in a slot: its attributes, with the rounds it holds (805) and, besides, the capacitor need and the range, which are nothing
    /// of a charge's own (the reference lists them as 0).
    /// </summary>
    private PyValue ChargeInfo(ShipSnapshot s, Eve.Inventory.Item charge, PyValue key, PyValue invItem, long now)
    {
        return DogmaWire.ItemInfo(0, invItem, new PyDict([]), DogmaWire.Attributes(ChargeAttributes(s, charge)), now, key);
    }

    public IReadOnlyDictionary<int, double> ChargeAttributes(ShipSnapshot s, Eve.Inventory.Item charge)
    {
        var attributes = WithIntrinsics(s, charge.Id);
        attributes.TryAdd(6, 0);
        attributes.TryAdd(54, 0);
        if (s.World.ClientIncursionPenalty > 0
            && HasEffect(charge.TypeId, "missileLaunching", "torpedoLaunching", "fofMissileLaunching")
            && s.Fitted.Any(module => module.Flag == charge.Flag && HasEffect(module.TypeId, "useMissiles")))
            ScaleAttributes(attributes, DamageAttributes, 1 - s.World.ClientIncursionPenalty);
        return attributes;
    }

    internal IReadOnlyDictionary<int, double> InspectionAttributes(ShipSnapshot snapshot, long itemId)
    {
        if (itemId == snapshot.Ship.Id)
            return ShipAttributes(snapshot);
        if (snapshot.Fitted.Any(module => module.Id == itemId))
            return ModuleAttributes(snapshot, itemId);
        if (snapshot.Charges.FirstOrDefault(charge => charge.Id == itemId) is { } charge)
            return ChargeAttributes(snapshot, charge);
        return snapshot.World.Attributes(itemId);
    }

    private PyValue ShipInfo(ShipSnapshot s, long now, bool docked, IReadOnlyDictionary<int, double> shipAttributes, ILookup<long, ActiveModuleEffect>? activeEffects)
    {
        var entries = new List<KeyValuePair<PyValue, PyValue>>
        {
            new(InventoryWire.Id(s.Ship.Id), DogmaWire.ItemInfo(
                s.Ship.Id, Row(RowOf(s.Ship, statics.Type(s.Ship.TypeId)), false), new PyDict([]), DogmaWire.Attributes(shipAttributes), now)),
        };
        entries.AddRange(s.Fitted.Select(m => new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(m.Id), ModuleInfo(s, m, now, activeEffects))));
        // a charge in a slot is known to the client by a key of its own, and, in a station, by its item too (in space the item is not told)
        if (docked)
        {
            entries.AddRange(s.Charges.Select(c => new KeyValuePair<PyValue, PyValue>(
                InventoryWire.Id(c.Id), ChargeInfo(s, c, InventoryWire.Id(c.Id), Row(RowOf(c, statics.Type(c.TypeId)), true), now))));
        }
        entries.AddRange(s.Charges.Select(c => new KeyValuePair<PyValue, PyValue>(ChargeKey(s, c), ChargeInfo(s, c, ChargeKey(s, c), PyNone.Instance, now))));
        return new PyDict(entries);
    }

    private PyValue CharacterInfo(ShipSnapshot s, IReadOnlyDictionary<int, double> attributes, long now) =>
        DogmaWire.ItemInfo(s.Character.Id, Row(CharacterRow(s), true), new PyDict([]), DogmaWire.Attributes(attributes), now);

    /// <summary>The item data the client asks for after an inventory change: a ship, character, fitted module or loaded charge.</summary>
    public PyValue ItemInfo(ShipSnapshot s, PyValue itemKey, long fileTime, bool docked, ILookup<long, ActiveModuleEffect>? activeEffects = null)
    {
        static long? Id(PyValue value) => value switch { PyInt i => i.Value, PyLong l => l.Value, _ => null };
        var itemId = Id(itemKey);
        if (itemId == s.Ship.Id)
        {
            return DogmaWire.ItemInfo(s.Ship.Id, Row(RowOf(s.Ship, statics.Type(s.Ship.TypeId)), false), new PyDict([]), DogmaWire.Attributes(ShipAttributes(s)), fileTime, itemKey);
        }
        if (itemId == s.Character.Id)
        {
            return CharacterInfo(s, CharacterAttributes(s), fileTime);
        }
        if (s.Fitted.FirstOrDefault(m => m.Id == itemId) is { } module)
        {
            return ModuleInfo(s, module, fileTime, activeEffects);
        }
        if (itemId is { } chargeId && docked && s.Charges.FirstOrDefault(c => c.Id == chargeId) is { } chargeItem)
        {
            return ChargeInfo(s, chargeItem, itemKey, Row(RowOf(chargeItem, statics.Type(chargeItem.TypeId)), true), fileTime);
        }
        if (itemKey is PyTuple { Items.Count: 3 } chargeKey
            && Id(chargeKey.Items[0]) == s.Ship.Id
            && Id(chargeKey.Items[1]) is { } flag
            && Id(chargeKey.Items[2]) is { } typeId
            && s.Charges.FirstOrDefault(c => c.Flag == flag && c.TypeId == typeId) is { } keyedCharge)
        {
            return ChargeInfo(s, keyedCharge, itemKey, PyNone.Instance, fileTime);
        }
        return PyNone.Instance;
    }

    /// <summary>The state of everything the client keeps a state for: the ship, the character and each module, and the heat of the slots.</summary>
    private static PyValue ChargeStateRow(long shipId, Eve.Inventory.Item charge) =>
        Py.Row(["instanceID", "flagID", "typeID", "quantity"],
            [InventoryWire.Id(shipId), new PyInt(charge.Flag), new PyInt(charge.TypeId), InventoryWire.Id(charge.Quantity)]);

    private PyValue ShipState(ShipSnapshot s, IReadOnlyDictionary<int, double> shipAttributes, long now)
    {
        var rows = new List<KeyValuePair<PyValue, PyValue>>
        {
            new(InventoryWire.Id(s.Ship.Id), DogmaWire.InstanceRow(
                s.Ship.Id,
                damage: shipAttributes.GetValueOrDefault(Damage),
                charge: shipAttributes.GetValueOrDefault(Charge),
                armorDamage: shipAttributes.GetValueOrDefault(ArmorDamage),
                shieldCharge: shipAttributes.GetValueOrDefault(ShieldCharge),
                incapacitated: s.Condition.Incapacitated)),
            new(InventoryWire.Id(s.Character.Id), DogmaWire.InstanceRow(s.Character.Id, skillPoints: (int)s.TotalSkillPoints)),
        };
        rows.AddRange(s.Fitted.Select(m =>
        {
            var condition = s.ConditionOf(m.Id);
            return new KeyValuePair<PyValue, PyValue>(
                InventoryWire.Id(m.Id),
                DogmaWire.InstanceRow(
                    m.Id, online: s.World.Item(m.Id)?.State >= ItemState.Online, damage: Round6(condition.DamageHp(s.World.Get(m.Id, HullPoints))),
                    armorDamage: condition.ArmorDamage, shieldCharge: condition.ShieldCharge,
                    incapacitated: condition.Incapacitated));
        }));
        // the charges in the slots: the ship, and for each slot a row of the ship, the slot's flag, the type of the charge and its rounds
        var loaded = s.Charges.Count == 0
            ? new PyDict([])
            : new PyDict([new(InventoryWire.Id(s.Ship.Id), new PyDict([.. s.Charges.Select(c => new KeyValuePair<PyValue, PyValue>(new PyInt(c.Flag), ChargeStateRow(s.Ship.Id, c)))]))]);
        var weaponBanks = new PyDict(s.WeaponBanks.OrderBy(bank => bank.Key).Select(bank => new KeyValuePair<PyValue, PyValue>(
            InventoryWire.Id(bank.Key), new PyList([.. bank.Value.Select(InventoryWire.Id)]))).ToArray());
        return Py.Tuple(new PyDict(rows), loaded, weaponBanks, DogmaWire.HeatState(now));
    }

    /// <summary>The four-part state returned when the client activates a ship: instance rows, loaded charges, weapon banks, and heat.</summary>
    public PyValue ActivationState(ShipSnapshot snapshot, long fileTime) =>
        ShipState(snapshot, ShipAttributes(snapshot), fileTime);

    private PyDict SystemWideEffects(ShipSnapshot snapshot)
    {
        var systemId = snapshot.Character.SolarSystemId;
        if (systemId <= 0)
            return new PyDict([]);

        var entries = new List<KeyValuePair<PyValue, PyValue>>();
        foreach (var typeId in snapshot.World.SystemBeaconTypeIds(snapshot.Ship.Id).Distinct().Order())
        {
            if (statics.Type(typeId) is not { EffectIds.Count: > 0 } beacon)
                continue;

            // The HUD keys its buttons by item ID. Virtual beacons are distinct by system and type.
            var itemId = ((long)systemId << 32) | (uint)typeId;
            var key = Py.Tuple(InventoryWire.Id(itemId), new PyInt(typeId));
            var effects = PyValue.PythonSet(beacon.EffectIds.Distinct().Order().Select(id => new PyInt(id)));
            entries.Add(new(key, effects));
        }
        return new PyDict(entries);
    }

    /// <summary>
    /// <c>GetAllInfo</c> for a character in its ship in a station. What is left out follows the reference: the character and
    /// ship info asked for; a docked ship asked for on its own brings the character with it.
    /// </summary>
    public PyValue GetAllInfo(ShipSnapshot s, bool getCharInfo, bool getShipInfo, bool getStructureInfo, long fileTime,
        bool docked = true, Brain? brain = null, Eve.Inventory.Item? dockedStructureHull = null, ILookup<long, ActiveModuleEffect>? activeEffects = null,
        ShipSnapshot? dockedStructureSnapshot = null)
    {
        var shipAttributes = getShipInfo ? ShipAttributes(s) : null;
        var controlled = s.World.StructureId == s.Ship.Id;
        var structureSnapshot = controlled ? s : dockedStructureSnapshot;
        var structureInfo = !getStructureInfo ? new PyDict([])
            : structureSnapshot is { } fittedStructure
                ? ShipInfo(fittedStructure, fileTime, docked, WithIntrinsics(fittedStructure, fittedStructure.Ship.Id), activeEffects)
            : dockedStructureHull is { } hull && statics.Type(hull.TypeId) is { } hullType
                ? new PyDict([new(InventoryWire.Id(hull.Id), DogmaWire.ItemInfo(
                    hull.Id, Row(RowOf(hull, hullType), false), new PyDict([]), DogmaWire.Attributes(hullType.Attributes), fileTime))])
            : new PyDict([]);
        var dockedShipOnly = getShipInfo && !getCharInfo && docked;
        var spaceShipOnlyPrime = getShipInfo && !getCharInfo && !docked && !getStructureInfo && s.World.StructureId == 0;
        var includeCharacter = getCharInfo || dockedShipOnly;
        if (includeCharacter)
        {
            brain ??= BuildBrain(s);
        }
        return Py.KeyVal(
            ("systemWideEffectsOnShip", SystemWideEffects(s)),
            ("shipModifiedCharAttribs", getShipInfo ? CharacterInfo(s, ShipModifiedCharacterAttributes(s), fileTime) : PyNone.Instance),
            ("structureInfo", structureInfo),
            ("locationInfo", new PyDict([])),
            ("shipInfo", getShipInfo ? ShipInfo(s, fileTime, docked, shipAttributes!, activeEffects) : new PyDict([])),
            ("activeShipID", InventoryWire.Id(s.Ship.Id)),
            ("shipState", getShipInfo ? ShipState(s, shipAttributes!, fileTime) : PyNone.Instance),
            ("charInfo", includeCharacter
                ? Py.Tuple(
                    new PyDict([new(InventoryWire.Id(s.Character.Id), CharacterInfo(s, CharacterAttributes(s), fileTime))]),
                    DogmaWire.Brain(brain!, s.Character.Id, s.Ship.Id, StructureEffectTarget(s)))
                : spaceShipOnlyPrime ? new PyDict([])
                : PyNone.Instance));
    }
}
