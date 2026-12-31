using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using Eve.Sde;

namespace Eve.Dogma;

/// <summary>
/// The static data dogma works from: the attribute and effect definitions (loaded whole, they are small) and the types
/// (loaded when first needed). Read from the SDE.
/// </summary>
public sealed class DogmaStatic
{
    private const int AcademyTypeListId = 992;
    internal const int SkillCategory = 16;

    internal readonly record struct HullSkillScale(int SkillTypeId, EffectDef Effect, Modifier Modifier);

    /// <summary>The attributes every type has from its own record, not from its dogma: mass, capacity, volume, radius.</summary>
    public static readonly (int Attribute, string Field)[] IntrinsicAttributes = [(4, "mass"), (38, "capacity"), (161, "volume"), (162, "radius")];
    private const int CapitalShipsTypeList = 77;

    private readonly SdeReader? _sde;
    /// <summary>The compressed gas types by name, read once: a cloud's yield is looked up by name when its material is not in the SDE.</summary>
    private Dictionary<string, int>? _compressedGasTypeIds;
    /// <summary>The dogma tables a reload swaps as one, so a reader sees the old set or the new one, never a mix.</summary>
    private sealed record DogmaTables(
        ConcurrentDictionary<int, TypeDef> Types,
        Dictionary<int, AttributeDef> Attributes,
        Dictionary<int, EffectDef> Effects,
        Dictionary<int, int> CategoryOfGroup,
        Dictionary<int, string> GroupNames,
        Dictionary<int, string> CategoryNames,
        Dictionary<int, string> FactionNames,
        Dictionary<string, int> AttributeIdsByName,
        FrozenSet<int> AcademyTypeIds,
        IReadOnlySet<int> CapitalShipGroups,
        IReadOnlySet<int> MissileLauncherGroups,
        IReadOnlyDictionary<int, BuffCollection> BuffCollections,
        IReadOnlyList<HullSkillScale> HullSkillScales);

    private volatile DogmaTables _tables;

    private DogmaStatic(SdeReader reader, DogmaTables definitions)
    {
        _sde = reader;
        _tables = definitions with { Types = new() };
    }

    /// <summary>Capture immutable definitions without retaining the loading reader or its lazy type cache.</summary>
    public Func<SdeReader, DogmaStatic> CreateSessionFactory()
    {
        var definitions = _tables with { Types = new() };
        return reader => new DogmaStatic(reader, definitions);
    }

    public DogmaStatic(IEnumerable<AttributeDef> attributes, IEnumerable<EffectDef> effects, IEnumerable<TypeDef> types, SdeReader? sde = null, IReadOnlyDictionary<int, int>? categoryOfGroup = null, IReadOnlyDictionary<int, string>? groupNames = null, IReadOnlyDictionary<int, string>? categoryNames = null, IReadOnlyDictionary<int, string>? factionNames = null, IReadOnlySet<int>? missileLauncherGroups = null, IReadOnlySet<int>? academyTypeIds = null,
        IReadOnlySet<int>? capitalShipGroups = null, IReadOnlyDictionary<int, BuffCollection>? buffCollections = null)
    {
        var typeTable = new ConcurrentDictionary<int, TypeDef>();
        foreach (var type in types)
        {
            typeTable[type.TypeId] = type;
        }
        var attributeTable = attributes.ToDictionary(a => a.Id);
        var effectTable = effects.ToDictionary(e => e.Id);
        _tables = new DogmaTables(
            typeTable,
            attributeTable,
            effectTable,
            categoryOfGroup is null ? new Dictionary<int, int>() : new Dictionary<int, int>(categoryOfGroup),
            groupNames is null ? new Dictionary<int, string>() : new Dictionary<int, string>(groupNames),
            categoryNames is null ? new Dictionary<int, string>() : new Dictionary<int, string>(categoryNames),
            factionNames is null ? new Dictionary<int, string>() : new Dictionary<int, string>(factionNames),
            attributeTable.Values
                .Where(a => a.Name.Length > 0)
                .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase),
            academyTypeIds?.ToFrozenSet() ?? FrozenSet<int>.Empty,
            capitalShipGroups ?? new HashSet<int>(),
            missileLauncherGroups ?? new HashSet<int>(),
            buffCollections ?? new Dictionary<int, BuffCollection>(),
            ReadHullSkillScales(typeTable.Values.Where(type => type.CategoryId == SkillCategory)
                .Select(type => (type.TypeId, (IEnumerable<int>)type.EffectIds)), effectTable));
        _sde = sde;
    }

    /// <summary>
    /// Reads the dogma tables again from the SDE the host loaded them from, and swaps them in. The types the host had read are read again too; the others are
    /// read as they are asked for. shortcut: the attribute values a ship already computed are kept until the ship's next dogma change, they are not pushed again.
    /// </summary>
    public async Task<(int Attributes, int Effects)> ReloadAsync(CancellationToken cancellationToken = default)
    {
        if (_sde is null) throw new InvalidOperationException("the dogma tables were not loaded from an SDE");
        var loaded = _tables.Types.Keys.ToList();
        var fresh = await LoadAsync(_sde, cancellationToken);
        await fresh.EnsureTypesAsync(loaded, cancellationToken);
        _tables = fresh._tables;
        _compressedGasTypeIds = null;
        return (fresh.AttributeCount, fresh.EffectCount);
    }
    /// <summary>Returns this catalog with extra in-memory definitions for deterministic fixtures.</summary>
    public DogmaStatic WithFixtures(
        IEnumerable<TypeDef> types,
        IReadOnlyDictionary<int, int>? categoryOfGroup = null,
        IReadOnlyDictionary<int, string>? groupNames = null)
    {
        var tables = _tables;
        var categories = new Dictionary<int, int>(tables.CategoryOfGroup);
        if (categoryOfGroup is not null)
            foreach (var (groupId, categoryId) in categoryOfGroup)
                categories[groupId] = categoryId;
        var names = new Dictionary<int, string>(tables.GroupNames);
        if (groupNames is not null)
            foreach (var (groupId, name) in groupNames)
                names[groupId] = name;
        var catalog = new DogmaStatic(
            tables.Attributes.Values,
            tables.Effects.Values,
            tables.Types.Values.Concat(types),
            _sde,
            categories,
            names,
            tables.CategoryNames,
            tables.FactionNames,
            tables.MissileLauncherGroups,
            tables.AcademyTypeIds,
            tables.CapitalShipGroups,
            tables.BuffCollections);
        catalog._tables = catalog._tables with
        {
            HullSkillScales = [.. tables.HullSkillScales.Concat(catalog.HullSkillScales).Distinct()],
        };
        return catalog;
    }

    internal IReadOnlyList<HullSkillScale> HullSkillScales => _tables.HullSkillScales;

    /// <summary>
    /// The launcher groups of the missile family (<see cref="LauncherFamilies"/>), derived from the static data when it is loaded from the SDE. Empty for a catalog
    /// built in memory without them.
    /// </summary>
    public IReadOnlySet<int> MissileLauncherGroups => _tables.MissileLauncherGroups;

    /// <summary>The timed buff collections of the static data (<c>dbuffCollections</c>), by id. Empty when the static data has none.</summary>
    public IReadOnlyDictionary<int, BuffCollection> BuffCollections => _tables.BuffCollections;

    public AttributeDef? Attribute(int id) => _tables.Attributes.GetValueOrDefault(id);

    public EffectDef? Effect(int id) => _tables.Effects.GetValueOrDefault(id);

    public TypeDef? Type(int typeId) => _tables.Types.GetValueOrDefault(typeId);

    public IReadOnlySet<int> AcademyTypeIds => _tables.AcademyTypeIds;

    public bool IsAcademyType(int typeId) => _tables.AcademyTypeIds.Contains(typeId);

    /// <summary>Whether the SDE's Capital Ships type list includes this hull group.</summary>
    public bool IsCapitalShipGroup(int groupId) => _tables.CapitalShipGroups.Contains(groupId);

    /// <summary>The English name of a group (an empty string when the data has none).</summary>
    public string GroupName(int groupId) => _tables.GroupNames.GetValueOrDefault(groupId, "");

    /// <summary>The SDE category name for a group category identifier.</summary>
    public string CategoryName(int categoryId) => _tables.CategoryNames.GetValueOrDefault(categoryId, "");

    public string FactionName(int factionId) => _tables.FactionNames.GetValueOrDefault(factionId, "");

    /// <summary>Every faction's name by its ID (the SDE's <c>factions</c>).</summary>
    public IReadOnlyDictionary<int, string> FactionNames => _tables.FactionNames;

    /// <summary>The SDE identifier for a category name.</summary>
    public int? CategoryId(string name) => _tables.CategoryNames
        .Where(pair => pair.Value.Equals(name, StringComparison.OrdinalIgnoreCase))
        .Select(pair => (int?)pair.Key)
        .FirstOrDefault();

    /// <summary>The SDE identifier for a dogma attribute name.</summary>
    public int? AttributeId(string name) => _tables.AttributeIdsByName.TryGetValue(name, out var id) ? id : null;

    public int AttributeCount => _tables.Attributes.Count;

    public int EffectCount => _tables.Effects.Count;

    /// <summary>Every effect the static data and the built-in effects define.</summary>
    public IEnumerable<EffectDef> Effects => _tables.Effects.Values;

    /// <summary>Makes sure these types are known (reads them from the SDE when they are not).</summary>
    public async Task EnsureTypesAsync(IEnumerable<int> typeIds, CancellationToken cancellationToken = default)
{
    var missing = typeIds.Distinct().Where(id => !_tables.Types.ContainsKey(id)).ToArray();
    if (missing.Length == 0 || _sde is null)
    {
        return;
    }
    var keys = missing.Select(id => (long)id).ToArray();
    var types = await _sde.ReadAsync("types", keys, cancellationToken);
    var dogma = (await _sde.ReadAsync("typeDogma", keys, cancellationToken)).ToDictionary(r => r.Key, r => r.Doc);
    foreach (var row in types)
    {
        var group = row.Doc.GetProperty("groupID").GetInt32();
        var attributes = new Dictionary<int, double>();
        foreach (var (attribute, field) in IntrinsicAttributes)
        {
            if (row.Doc.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number)
            {
                attributes[attribute] = v.GetDouble();
            }
        }
        var effects = new List<int>();
        if (dogma.TryGetValue(row.Key, out var doc))
        {
            // a type may have attributes and no effects, or effects and no attributes
            if (doc.TryGetProperty("dogmaAttributes", out var dogmaAttributes))
            {
                foreach (var a in dogmaAttributes.EnumerateArray())
                {
                    attributes[a.GetProperty("attributeID").GetInt32()] = a.GetProperty("value").GetDouble();
                }
            }
            if (doc.TryGetProperty("dogmaEffects", out var dogmaEffects))
            {
                foreach (var e in dogmaEffects.EnumerateArray())
                {
                    effects.Add(e.GetProperty("effectID").GetInt32());
                }
            }
        }
        var name = row.Doc.TryGetProperty("name", out var names) ? SdeReader.English(names) : "";
        var graphic = row.Doc.TryGetProperty("graphicID", out var graphicId) && graphicId.ValueKind == JsonValueKind.Number ? graphicId.GetInt32() : 0;
        var race = row.Doc.TryGetProperty("raceID", out var raceId) && raceId.ValueKind == JsonValueKind.Number ? raceId.GetInt32() : 0;
        _tables.Types[(int)row.Key] = new TypeDef((int)row.Key, group, _tables.CategoryOfGroup.GetValueOrDefault(group), attributes, effects, name, graphic, race)
        {
            Published = IsPublished(row.Doc),
            PackagedVolume = row.Doc.TryGetProperty("packagedVolume", out var packagedVolume) &&
                packagedVolume.ValueKind == JsonValueKind.Number && packagedVolume.TryGetDouble(out var packaged) &&
                double.IsFinite(packaged) && packaged >= 0 ? packaged : null,
        };
    }
}

    /// <summary>The skill levels allowed by the Alpha clone grade for a race, from the SDE's <c>cloneGrades</c>.</summary>
    public async Task<IReadOnlyDictionary<int, int>> AlphaCloneSkillLevelsAsync(int raceId, CancellationToken cancellationToken = default)
    {
        if (_sde is null)
        {
            throw new InvalidOperationException("clone-grade data requires an SDE");
        }
        var rows = await _sde.ReadAsync("cloneGrades", [(long)raceId], cancellationToken);
        if (rows.Count != 1)
        {
            throw new InvalidOperationException($"the SDE has no clone-grade record for race ID {raceId}");
        }
        return rows[0].Doc.GetProperty("skills").EnumerateArray().ToDictionary(
            skill => skill.GetProperty("typeID").GetInt32(),
            skill => skill.GetProperty("level").GetInt32());
    }

    /// <summary>
    /// Whether the SDE type list <paramref name="listId"/> names the type: included by its id, group or category, and not excluded by any of them (the
    /// <c>typeLists</c> of the SDE; the Gas Compressor's list names the gas groups and excludes some types). An unknown list names nothing, and so does a
    /// type that is not loaded (<see cref="EnsureTypesAsync"/> first).
    /// </summary>
    public async Task<bool> TypeListNamesAsync(int listId, int typeId, CancellationToken cancellationToken = default)
    {
        if (_sde is null || listId <= 0 || Type(typeId) is not { } type)
        {
            return false;
        }
        return (await _sde.ReadAsync("typeLists", [(long)listId], cancellationToken)).Any(list => SdeTypeList.Of(list.Doc).Names(typeId, type.GroupId, type.CategoryId));
    }

    // inventoryrestrictions/common/checks.py:34-35 and evetypes/const.py:17,22.
    public async Task<IReadOnlySet<int>> RestrictedAcademyLootAsync(IEnumerable<int> typeIds, CancellationToken token)
    {
        var academy = typeIds.Where(IsAcademyType).Distinct().ToArray();
        if (academy.Length == 0 || _sde is null)
            return FrozenSet<int>.Empty;
        await EnsureTypesAsync(academy, token);
        var lists = (await _sde.ReadAsync("typeLists", [38L, 142L], token))
            .Select(row => SdeTypeList.Of(row.Doc)).ToArray();
        return academy.Where(id => Type(id) is { } type &&
            lists.Any(list => list.Names(id, type.GroupId, type.CategoryId))).ToHashSet();
    }

    /// <summary>The type a source type compresses into (the SDE's <c>compressibleTypes</c>: ore, ice, gas and moon ore), or null when the type cannot be compressed.</summary>
    public async Task<int?> CompressedTypeOfAsync(int typeId, CancellationToken cancellationToken = default)
    {
        if (_sde is null || typeId <= 0)
        {
            return null;
        }
        foreach (var row in await _sde.ReadAsync("compressibleTypes", [(long)typeId], cancellationToken))
        {
            if (row.Doc.TryGetProperty("compressedTypeID", out var compressed) && compressed.TryGetInt32(out var compressedTypeId) && compressedTypeId > 0)
            {
                return compressedTypeId;
            }
        }
        return null;
    }

    /// <summary>
    /// The harvested type of a gas cloud. Compressible clouds already represent the raw gas.
    /// For other loaded cloud types, resolve their material or named product if present.
    /// </summary>
    public async Task<int?> GasYieldTypeAsync(int cloudTypeId, CancellationToken cancellationToken = default)
    {
        if (_sde is null || Type(cloudTypeId) is not { } cloud)
        {
            return null;
        }
        if (await CompressedTypeOfAsync(cloudTypeId, cancellationToken) is not null)
        {
            return cloudTypeId;
        }
        foreach (var row in await _sde.ReadAsync("typeMaterials", [(long)cloudTypeId], cancellationToken))
        {
            if (row.Doc.TryGetProperty("materials", out var materials) && materials.ValueKind == System.Text.Json.JsonValueKind.Array
                && materials.EnumerateArray().FirstOrDefault().TryGetProperty("materialTypeID", out var material)
                && material.TryGetInt32(out var materialTypeId) && materialTypeId > 0)
            {
                return materialTypeId;
            }
        }
        _compressedGasTypeIds ??= (await TypesInGroupsAsync(["Compressed Gas"], cancellationToken))
            .Where(candidate => candidate.Name is not null)
            .GroupBy(candidate => candidate.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().TypeId, StringComparer.OrdinalIgnoreCase);
        return _compressedGasTypeIds.TryGetValue($"Compressed {cloud.Name}", out var compressed) ? compressed : null;
    }

    /// <summary>The client's computed value of one item, in units of the paste type's base price.</summary>
    public async Task<double> RepairValueInPasteAsync(int typeId, int pasteTypeId, CancellationToken cancellationToken = default)
    {
        if (_sde is null)
            throw new InvalidOperationException("Module repair requires static material prices.");

        var materialRow = (await _sde.ReadAsync("typeMaterials", [(long)typeId], cancellationToken)).SingleOrDefault();
        var materials = materialRow?.Doc.TryGetProperty("materials", out var entries) == true
            ? entries.EnumerateArray().Select(entry => (
                TypeId: entry.GetProperty("materialTypeID").GetInt64(), Quantity: entry.GetProperty("quantity").GetInt64())).ToArray()
            : [];
        var keys = materials.Select(material => material.TypeId).Append(typeId).Append(pasteTypeId).Distinct();
        var types = (await _sde.ReadAsync("types", keys, cancellationToken)).ToDictionary(row => row.Key, row => row.Doc);

        static double Price(JsonElement type) =>
            type.TryGetProperty("basePrice", out var price) && price.ValueKind == JsonValueKind.Number ? price.GetDouble() : 0;
        static int Portion(JsonElement type) => type.TryGetProperty("portionSize", out var size) ? size.GetInt32() : 1;

        var pastePrice = Price(types[pasteTypeId]);
        if (pastePrice <= 0)
            throw new InvalidOperationException("The repair paste type has no positive base price.");

        var item = types[typeId];
        var value = materials.Length == 0 ? Price(item) / Math.Max(1, Portion(item)) : 0;
        foreach (var material in materials)
        {
            var ingredient = types[material.TypeId];
            var portion = Portion(ingredient);
            if (portion > 0)
                value += material.Quantity * Math.Truncate(Price(ingredient) / portion) / portion;
        }
        return Math.Truncate(value) / pastePrice;
    }

    /// <summary>Published SDE types in the named groups, with their dogma loaded.</summary>
    public async Task<IReadOnlyList<TypeDef>> TypesInGroupsAsync(IEnumerable<string> groupNames, CancellationToken cancellationToken = default)
    {
        if (_sde is null)
        {
            return [];
        }
        var names = groupNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0)
        {
            return [];
        }
        var groups = (await _sde.ReadAsync("groups", cancellationToken: cancellationToken))
            .Where(row => row.Doc.TryGetProperty("name", out var n)
                && names.Contains(SdeReader.English(n))
                && row.Doc.TryGetProperty("published", out var published)
                && published.ValueKind == JsonValueKind.True)
            .Select(row => row.Key)
            .ToArray();
        if (groups.Length == 0)
        {
            return [];
        }
        var types = (await _sde.ReadByFieldAsync("types", "groupID", groups, cancellationToken))
            .Where(row => !row.Doc.TryGetProperty("published", out var published)
                || published.ValueKind != JsonValueKind.False)
            .Select(row => (int)row.Key)
            .ToArray();
        await EnsureTypesAsync(types, cancellationToken);
        return types.Select(Type).OfType<TypeDef>().ToArray();
    }

    /// <summary>Published SDE types in a named category, with dogma loaded.</summary>
    public async Task<IReadOnlyList<TypeDef>> TypesInCategoryAsync(string categoryName, CancellationToken cancellationToken = default)
    {
        if (_sde is null || CategoryId(categoryName) is not { } categoryId)
        {
            return [];
        }
        var groups = _tables.CategoryOfGroup.Where(pair => pair.Value == categoryId).Select(pair => (long)pair.Key).ToArray();
        if (groups.Length == 0)
        {
            return [];
        }
        var types = (await _sde.ReadByFieldAsync("types", "groupID", groups, cancellationToken))
            .Where(row => !row.Doc.TryGetProperty("published", out var published)
                || published.ValueKind != JsonValueKind.False)
            .Select(row => (int)row.Key)
            .ToArray();
        await EnsureTypesAsync(types, cancellationToken);
        return types.Select(Type).OfType<TypeDef>().ToArray();
    }

    public static async Task<DogmaStatic> LoadAsync(SdeReader sde, CancellationToken cancellationToken = default)
    {
        var attributes = (await sde.ReadAsync("dogmaAttributes", cancellationToken: cancellationToken)).Select(row =>
        {
            var d = row.Doc;
            return new AttributeDef(
                (int)row.Key,
                d.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                d.TryGetProperty("defaultValue", out var def) && def.ValueKind == JsonValueKind.Number ? def.GetDouble() : 0d,
                !d.TryGetProperty("stackable", out var st) || st.ValueKind != JsonValueKind.False,
                d.TryGetProperty("highIsGood", out var hg) && hg.ValueKind == JsonValueKind.True,
                d.TryGetProperty("dataType", out var dt) && dt.ValueKind == JsonValueKind.Number ? dt.GetInt32() : 0,
                d.TryGetProperty("maxAttributeID", out var max) && max.ValueKind == JsonValueKind.Number ? max.GetInt32() : 0,
                d.TryGetProperty("minAttributeID", out var min) && min.ValueKind == JsonValueKind.Number ? min.GetInt32() : 0);
        }).ToList();

        var effects = (await sde.ReadAsync("dogmaEffects", cancellationToken: cancellationToken)).Select(row =>
        {
            var modifiers = new List<Modifier>();
            if (row.Doc.TryGetProperty("modifierInfo", out var info) && info.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in info.EnumerateArray())
                {
                    var func = m.GetProperty("func").GetString() switch
                    {
                        "ItemModifier" => ModifierFunc.Item,
                        "LocationModifier" => ModifierFunc.Location,
                        "LocationGroupModifier" => ModifierFunc.LocationGroup,
                        "LocationRequiredSkillModifier" => ModifierFunc.LocationRequiredSkill,
                        "OwnerRequiredSkillModifier" => ModifierFunc.OwnerRequiredSkill,
                        _ => (ModifierFunc?)null, // a kind the engine does not know does nothing
                    };
                    if (func is null)
                    {
                        continue;
                    }
                    modifiers.Add(new Modifier(
                        func.Value,
                        m.TryGetProperty("domain", out var domain) && domain.ValueKind == JsonValueKind.String ? domain.GetString() : null,
                        (Operation)m.GetProperty("operation").GetInt32(),
                        m.GetProperty("modifiedAttributeID").GetInt32(),
                        m.GetProperty("modifyingAttributeID").GetInt32(),
                        m.TryGetProperty("groupID", out var g) ? g.GetInt32() : 0,
                        m.TryGetProperty("skillTypeID", out var s) ? s.GetInt32() : 0));
                }
            }
            modifiers.AddRange(BuiltInEffects.ClientModifiers((int)row.Key));
            return new EffectDef(
                (int)row.Key,
                row.Doc.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                row.Doc.TryGetProperty("effectCategoryID", out var c) ? c.GetInt32() : 0,
                modifiers)
            {
                Published = IsPublished(row.Doc),
                Guid = row.Doc.TryGetProperty("guid", out var guid) && guid.ValueKind == JsonValueKind.String ? guid.GetString() ?? "" : "",
                RangeAttributeId = row.Doc.TryGetProperty("rangeAttributeID", out var range) && range.ValueKind == JsonValueKind.Number ? range.GetInt32() : 0,
                DurationAttributeId = row.Doc.TryGetProperty("durationAttributeID", out var duration) && duration.ValueKind == JsonValueKind.Number ? duration.GetInt32() : 0,
                FalloffAttributeId = row.Doc.TryGetProperty("falloffAttributeID", out var falloff) && falloff.ValueKind == JsonValueKind.Number ? falloff.GetInt32() : 0,
                DischargeAttributeId = row.Doc.TryGetProperty("dischargeAttributeID", out var discharge) && discharge.ValueKind == JsonValueKind.Number ? discharge.GetInt32() : 0,
                ChanceAttributeId = row.Doc.TryGetProperty("fittingUsageChanceAttributeID", out var chance) && chance.ValueKind == JsonValueKind.Number ? chance.GetInt32() : 0,
            };
        }).ToList();

        var groupRows = await sde.ReadAsync("groups", cancellationToken: cancellationToken);
        var groups = groupRows.ToDictionary(g => (int)g.Key, g => g.Doc.GetProperty("categoryID").GetInt32());
        var groupNames = groupRows.ToDictionary(g => (int)g.Key, g => g.Doc.TryGetProperty("name", out var n) ? SdeReader.English(n) : "");
        var categoryNames = (await sde.ReadAsync("categories", cancellationToken: cancellationToken))
            .ToDictionary(c => (int)c.Key, c => c.Doc.TryGetProperty("name", out var n) ? SdeReader.English(n) : "");
        var factionNames = (await sde.ReadAsync("factions", cancellationToken: cancellationToken))
            .ToDictionary(f => (int)f.Key, f => f.Doc.TryGetProperty("name", out var n) ? SdeReader.English(n) : "");
        var effectNames = effects.ToDictionary(e => e.Id, e => e.Name);
        var missileLaunchers = await MissileLauncherGroupsAsync(sde, effectNames, groups, cancellationToken);
        var buffs = (await sde.ReadAsync("dbuffCollections", cancellationToken: cancellationToken))
            .Select(row => BuffCollection.From((int)row.Key, row.Doc))
            .OfType<BuffCollection>()
            .ToDictionary(collection => collection.Id);
        var academyTypes = (await sde.ReadAsync("typeLists", [AcademyTypeListId], cancellationToken))
            .Where(row => row.Doc.TryGetProperty("includedTypeIDs", out var ids) && ids.ValueKind == JsonValueKind.Array)
            .SelectMany(row => row.Doc.GetProperty("includedTypeIDs").EnumerateArray().Select(id => id.GetInt32()))
            .ToFrozenSet();
        var capitalShipGroups = (await sde.ReadAsync("typeLists", [CapitalShipsTypeList], cancellationToken))
            .SelectMany(row => row.Doc.TryGetProperty("includedGroupIDs", out var ids) ? ids.EnumerateArray().Select(id => id.GetInt32()) : [])
            .ToHashSet();
        var catalog = new DogmaStatic(attributes, BuiltInEffects.Merge(effects), [], sde, groups, groupNames, categoryNames, factionNames,
            missileLaunchers, academyTypes, capitalShipGroups, buffs);
        var skillGroups = groups.Where(group => group.Value == SkillCategory).Select(group => (long)group.Key).ToArray();
        if (skillGroups.Length > 0)
        {
            var skills = await sde.ReadByFieldAsync("types", "groupID", skillGroups, cancellationToken);
            if (skills.Count > 0)
            {
                var skillDogma = await sde.ReadAsync("typeDogma", skills.Select(skill => skill.Key), cancellationToken);
                catalog._tables = catalog._tables with
                {
                    HullSkillScales = ReadHullSkillScales(
                        skillDogma.Where(row => row.Doc.TryGetProperty("dogmaEffects", out _))
                            .Select(row => ((int)row.Key, row.Doc.GetProperty("dogmaEffects").EnumerateArray()
                                .Select(effect => effect.GetProperty("effectID").GetInt32()))),
                        catalog._tables.Effects),
                };
            }
        }
        return catalog;
    }

    private static HullSkillScale[] ReadHullSkillScales(IEnumerable<(int SkillTypeId, IEnumerable<int> EffectIds)> skills,
        IReadOnlyDictionary<int, EffectDef> effects) =>
        [.. from skill in skills
            from effectId in skill.EffectIds
            let effect = effects.GetValueOrDefault(effectId)
            where effect is { Category: EffectDef.Passive }
            from modifier in effect.Modifiers
            where modifier is { Func: ModifierFunc.Item, Domain: "shipID", ModifyingAttributeId: DogmaWorld.SkillLevel,
                Operation: Operation.PreMul or Operation.PostMul }
            select new HullSkillScale(skill.SkillTypeId, effect, modifier)];

    /// <summary>
    /// The launcher groups of the missile family (<see cref="LauncherFamilies.MissileGroups"/>): the types carrying <c>useMissiles</c>, their charge groups, and the
    /// default firing effect of each published charge of those groups. Four reads in all; the static data does not change while the server runs.
    /// </summary>
    private static async Task<IReadOnlySet<int>> MissileLauncherGroupsAsync(SdeReader sde, IReadOnlyDictionary<int, string> effectNames, IReadOnlyDictionary<int, int> categoryOfGroup, CancellationToken cancellationToken)
    {
        var launcherEffect = effectNames.Where(pair => pair.Value.Equals(LauncherFamilies.LauncherEffectName, StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Key).ToArray();
        if (launcherEffect.Length == 0)
        {
            return new HashSet<int>();
        }
        var containment = JsonSerializer.Serialize(new { dogmaEffects = new[] { new { effectID = launcherEffect[0] } } });
        var carrying = await sde.ReadContainingAsync("typeDogma", containment, cancellationToken);
        var typeDocs = (await sde.ReadAsync("types", carrying.Select(row => row.Key), cancellationToken)).ToDictionary(row => row.Key, row => row.Doc);
        var launchers = new List<LauncherCandidate>();
        foreach (var row in carrying)
        {
            if (!typeDocs.TryGetValue(row.Key, out var type))
            {
                continue;
            }
            var groupId = type.GetProperty("groupID").GetInt32();
            var chargeGroups = new List<int>();
            if (row.Doc.TryGetProperty("dogmaAttributes", out var attributes) && attributes.ValueKind == JsonValueKind.Array)
            {
                foreach (var attribute in attributes.EnumerateArray())
                {
                    if (LauncherFamilies.ChargeGroupAttributes.Contains(attribute.GetProperty("attributeID").GetInt32()))
                    {
                        chargeGroups.Add((int)attribute.GetProperty("value").GetDouble());
                    }
                }
            }
            launchers.Add(new LauncherCandidate((int)row.Key, groupId, IsPublished(type), categoryOfGroup.GetValueOrDefault(groupId), chargeGroups));
        }
        var chargeGroupIds = launchers.SelectMany(launcher => launcher.ChargeGroups).Where(group => group > 0).Distinct().Select(group => (long)group).ToArray();
        IReadOnlyList<SdeRow> chargeTypes = chargeGroupIds.Length == 0
            ? new List<SdeRow>()
            : await sde.ReadByFieldAsync("types", "groupID", chargeGroupIds, cancellationToken);
        var chargeDogma = (await sde.ReadAsync("typeDogma", chargeTypes.Select(row => row.Key), cancellationToken)).ToDictionary(row => row.Key, row => row.Doc);
        var charges = chargeTypes.Select(row => new ChargeCandidate(
            (int)row.Key,
            row.Doc.GetProperty("groupID").GetInt32(),
            IsPublished(row.Doc),
            chargeDogma.TryGetValue(row.Key, out var dogma) ? DefaultEffectName(dogma, effectNames) : null)).ToList();
        return LauncherFamilies.MissileGroups(launchers, charges).ToHashSet();
    }

    /// <summary>A type is published unless its record says it is not (the SDE leaves the flag out of a few records).</summary>
    private static bool IsPublished(JsonElement type) =>
        !type.TryGetProperty("published", out var published) || published.ValueKind != JsonValueKind.False;

    /// <summary>
    /// The name of the offensive effect a type carries (<c>isOffensive</c> in its SDE dogma), which a POS battery fires; null when it has none. EveJS reads a
    /// battery's effect the same way (starbaseDefenseRuntime.getBatteryProfile).
    /// </summary>
    public async Task<string?> OffensiveEffectNameAsync(int typeId, CancellationToken cancellationToken = default)
    {
        if (_sde is null)
        {
            return null;
        }
        var typeRows = await _sde.ReadAsync("typeDogma", [(long)typeId], cancellationToken).ConfigureAwait(false);
        if (typeRows.Count == 0 || !typeRows[0].Doc.TryGetProperty("dogmaEffects", out var effects) || effects.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        foreach (var effect in effects.EnumerateArray())
        {
            var effectId = effect.GetProperty("effectID").GetInt32();
            var effectRows = await _sde.ReadAsync("dogmaEffects", [(long)effectId], cancellationToken).ConfigureAwait(false);
            if (effectRows.Count > 0 && effectRows[0].Doc.TryGetProperty("isOffensive", out var offensive) && offensive.ValueKind == JsonValueKind.True)
            {
                return Effect(effectId)?.Name;
            }
        }
        return null;
    }

    /// <summary>The name of the effect a type fires by default (<c>isDefault</c> in its dogma), or null when it has none.</summary>
    private static string? DefaultEffectName(JsonElement doc, IReadOnlyDictionary<int, string> effectNames)
    {
        if (doc.ValueKind != JsonValueKind.Object || !doc.TryGetProperty("dogmaEffects", out var effects) || effects.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        foreach (var effect in effects.EnumerateArray())
        {
            if (effect.TryGetProperty("isDefault", out var isDefault) && isDefault.ValueKind == JsonValueKind.True
                && effectNames.TryGetValue(effect.GetProperty("effectID").GetInt32(), out var name))
            {
                return name;
            }
        }
        return null;
    }
}
