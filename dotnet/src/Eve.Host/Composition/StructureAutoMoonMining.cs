using System.Text.Json;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private const int AutoMoonMiningSettingId = 36;
    private const int AutoMoonMiningServiceId = Eve.Structures.StructureServiceIds.AutoMoonMining;
    private const int AutoMoonMinerTypeId = 81_826;
    private const int ColonyReagentLavaTypeId = 81_143;
    private const int FuelBlockGroupId = 1_136;
    private const int MoonMaterialGroupId = 427;
    private const int OutputMaterialTypeListId = 611;
    private const int OutputBayCapacityAttributeId = 5_693;
    private const int StructureFuelBayFlag = 172;
    private const int MoonMaterialBayFlag = 186;
    private const double OreCubicMetersPerCycle = 30_000;
    private const double ReprocessingEfficiency = 0.4;
    private const double DefaultOutputBayCapacity = 500_000;
    private const long FileTimeEpochOffset = 116_444_736_000_000_000;
    private const long FileTimeTicksPerMillisecond = 10_000;

    // CCP patch notes 23.01 increased the rate from 150 to 200 gas/hour. The V24.01
    // target and EveJS v0.12.9 structureAutoMoonFuelRuntime use that same rate;
    // fuel-block rates remain derived from the fitted module's SDE dogma.
    private const long AutoMoonMagmaticGasPerCycle = 200;

    private async Task<long> SettleAutoMoonCyclesAsync(Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction, Eve.Structures.StructureRecord structure, long due,
        double fuelRate, double remainder, CancellationToken token)
    {
        var structureId = structure.Snapshot.StructureId;
        if (structure.TypeId != AutoMoonMinerTypeId || structure.OwnerCorporationId <= 0 || due <= 0 ||
            !double.IsFinite(fuelRate) || fuelRate < 0 || !double.IsFinite(remainder) || remainder < 0)
            throw new InvalidOperationException("Invalid auto moon mining cycle.");
        if (structure.Snapshot.State is Eve.Structures.StructureState.ArmorReinforce or Eve.Structures.StructureState.HullReinforce or Eve.Structures.StructureState.HullVulnerable)
            return 0;
        var profile = await moonExtractionStore.ProfileAsync(connection, transaction, structureId, token);
        if (profile is null || profile.MoonId <= 0 || profile.Resources.Count == 0)
            throw new InvalidOperationException("The auto moon miner's resource profile is missing.");
        var output = await CalculateAutoMoonCycleOutputAsync(profile, token);
        if (output.Count == 0)
            throw new InvalidOperationException("The auto moon miner's cycle output is missing.");

        // The caller holds the structure row. Lock its inventory before deciding how many complete
        // cycles can be paid, then settle both inputs and outputs in that same durable transaction.
        var contents = await items.LockContainerAsync(connection, transaction, structureId, token);
        await dogma.EnsureTypesAsync(contents.Select(item => item.TypeId).Append(structure.TypeId), token);
        var fuelBay = contents.Where(item => item.Flag == StructureFuelBayFlag && ItemQuantity(item) > 0).ToArray();
        var blockStacks = fuelBay.Where(item => dogma.Type(item.TypeId)?.GroupId == FuelBlockGroupId).ToArray();
        var gasStacks = fuelBay.Where(item => item.TypeId == ColonyReagentLavaTypeId).ToArray();
        var blocks = blockStacks.Sum(ItemQuantity);
        var gas = gasStacks.Sum(ItemQuantity);
        long FuelFor(long count) => checked((long)Math.Floor(fuelRate * count + remainder + 1e-9));
        var payable = Math.Min(due, gas / AutoMoonMagmaticGasPerCycle);
        // Binary search avoids replaying every elapsed hour after downtime.
        long low = 0, high = payable;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (FuelFor(middle) <= blocks) low = middle;
            else high = middle - 1;
        }
        var paid = low;
        if (paid == 0)
            return 0;

        var bay = contents.Where(item => item.Flag == MoonMaterialBayFlag).ToArray();
        var volumes = await ReadTypeVolumesAsync(bay.Select(item => item.TypeId).Concat(output.Keys).Distinct().ToArray(), token);
        foreach (var typeId in bay.Select(item => item.TypeId).Concat(output.Keys).Distinct())
            if (!volumes.TryGetValue(typeId, out var volume) || !double.IsFinite(volume) || volume <= 0)
                throw new InvalidOperationException($"Missing moon material bay volume for type {typeId}.");
        var capacity = dogma.Type(structure.TypeId)?.Attributes.GetValueOrDefault(OutputBayCapacityAttributeId) ?? 0;
        if (!double.IsFinite(capacity) || capacity <= 0)
            throw new InvalidOperationException("Missing auto moon mining output bay capacity.");
        // Decimal volume arithmetic avoids dropping a unit at a precisely full bay boundary.
        var unitVolumes = volumes.ToDictionary(pair => pair.Key, pair => (decimal)pair.Value);
        var free = Math.Max(0m, (decimal)capacity - bay.Sum(item => unitVolumes[item.TypeId] * ItemQuantity(item)));
        var wanted = output.ToDictionary(pair => pair.Key, pair => checked(pair.Value * paid));
        var wantedVolume = wanted.Sum(pair => pair.Value * unitVolumes[pair.Key]);
        var share = wantedVolume > free ? free / wantedVolume : 1m;

        var fuelChanges = new List<Eve.Ships.ItemChanged>();
        var remaining = fuelBay.ToDictionary(item => item.Id, ItemQuantity);
        await using var write = Eve.Inventory.PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        await ConsumeAsync(blockStacks, FuelFor(paid));
        await ConsumeAsync(gasStacks, checked(paid * AutoMoonMagmaticGasPerCycle));
        foreach (var (typeId, amount) in wanted.OrderBy(pair => pair.Key))
        {
            var units = Math.Min(checked((long)Math.Floor(amount * share)), checked((long)Math.Min(long.MaxValue, Math.Floor(free / unitVolumes[typeId]))));
            if (units <= 0)
                continue;
            free = Math.Max(0m, free - units * unitVolumes[typeId]);
            var stack = bay.FirstOrDefault(item => !item.Singleton && item.OwnerId == structure.OwnerCorporationId && item.TypeId == typeId);
            if (stack is null)
                await items.CreateAsync(connection, transaction, new Eve.Inventory.NewItem(typeId, structure.OwnerCorporationId, structureId, MoonMaterialBayFlag, units), token);
            else
                await items.SetQuantityAsync(connection, transaction, stack.Id, checked(stack.Quantity + units), token);
        }
        if (fuelChanges.Count > 0)
            await foundations.Events.PublishInTransactionAsync(connection, transaction, StructureFuelBayNotifications.Topic,
                new StructureFuelBayItemsChanged(structureId, fuelChanges,
                    blockStacks.Concat(gasStacks).GroupBy(item => item.TypeId)
                        .Select(group => new StructureFuelRemaining(group.Key, group.Sum(item => remaining[item.Id])))
                        .Where(item => item.Quantity > 0).ToArray(),
                    blocks >= 24 * fuelRate && gas >= 24 * AutoMoonMagmaticGasPerCycle &&
                    (blocks - FuelFor(paid) < 24 * fuelRate || gas - paid * AutoMoonMagmaticGasPerCycle < 24 * AutoMoonMagmaticGasPerCycle)),
                $"structure:{structureId}", token);
        return paid;

        async Task ConsumeAsync(IEnumerable<Eve.Inventory.Item> stacks, long quantity)
        {
            foreach (var stack in stacks)
            {
                if (quantity == 0) break;
                var before = ItemQuantity(stack);
                var consumed = Math.Min(quantity, before);
                remaining[stack.Id] = before - consumed;
                Eve.Inventory.Item after;
                if (consumed == before)
                {
                    await items.DeleteAsync(connection, transaction, stack.Id, token);
                    after = stack with { LocationId = Eve.Ships.CharacterShips.JunkLocation };
                }
                else
                {
                    after = stack with { Quantity = before - consumed };
                    await items.SetQuantityAsync(connection, transaction, stack.Id, after.Quantity, token);
                }
                fuelChanges.Add(new Eve.Ships.ItemChanged(after, structureId, stack.Flag, stack.Quantity));
                quantity -= consumed;
            }
            if (quantity != 0)
                throw new InvalidOperationException("Locked auto moon mining fuel changed during settlement.");
        }
    }

    private async ValueTask<PyValue> ReadAutoMoonMiningDetailsAsync(
        ClientSession session,
        long structureId,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        var (structure, profile, contents) = await ReadAutoMoonMiningContextAsync(
            connection, session, structureId, requireProfile: true, cancellationToken);
        var structureItems = await items.InContainerAsync(connection, null, structureId, cancellationToken);
        var typeIds = structureItems.Select(item => item.TypeId).Append(structure.TypeId).Distinct().ToArray();
        await dogma.EnsureTypesAsync(typeIds, cancellationToken);
        var types = await itemTypes.GetAsync(typeIds, cancellationToken);
        var outputTypeList = await ReadOutputMaterialTypeListAsync(cancellationToken);

        var availableFuel = SumItemsByType(structureItems, types, StructureFuelBayFlag,
            (typeId, type) => type.GroupId == FuelBlockGroupId || typeId == ColonyReagentLavaTypeId);
        var outputMaterials = SumItemsByType(structureItems, types, MoonMaterialBayFlag,
            (typeId, type) => IsAutoMoonOutput(typeId, type, outputTypeList));
        var relevantOutputTypes = structureItems
            .Where(item => item.Flag == MoonMaterialBayFlag)
            .Select(item => item.TypeId)
            .Distinct()
            .ToArray();
        var volumes = await ReadTypeVolumesAsync(relevantOutputTypes, cancellationToken);
        var usedVolume = structureItems
            .Where(item => item.Flag == MoonMaterialBayFlag)
            .Sum(item => volumes.GetValueOrDefault(item.TypeId) * ItemQuantity(item));
        var capacity = dogma.Type(structure.TypeId)?.Attributes.GetValueOrDefault(OutputBayCapacityAttributeId)
            ?? DefaultOutputBayCapacity;
        if (!double.IsFinite(capacity) || capacity < 0)
            capacity = DefaultOutputBayCapacity;

        var nextHarvestMs = await ReadNextAutoMoonHarvestMsAsync(connection, structureId, cancellationToken);
        var details = new PyDict(
        [
            Entry("moonID", WireId(profile!.MoonId)),
            Entry("nextHarvestTime", nextHarvestMs is > 0
                ? Py.FileTimeLong(checked(FileTimeEpochOffset + nextHarvestMs.Value * FileTimeTicksPerMillisecond))
                : PyNone.Instance),
            Entry("availableFuel", NumericDictionary(availableFuel)),
            Entry("outputMaterials", NumericDictionary(outputMaterials)),
            Entry("remainingOutputBayCapacity", new PyReal(Math.Max(0, capacity - usedVolume))),
        ]);
        return details;
    }

    private async ValueTask<PyValue> ReadAutoMoonMiningCycleOutputAsync(
        ClientSession session,
        long structureId,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        var (_, profile, _) = await ReadAutoMoonMiningContextAsync(
            connection, session, structureId, requireProfile: false, cancellationToken);
        return profile is null ? new PyDict([]) : NumericDictionary(await CalculateAutoMoonCycleOutputAsync(profile, cancellationToken));
    }

    private async Task<(Eve.Structures.StructureRecord Structure, Eve.Structures.MoonResourceProfile? Profile,
        IReadOnlyList<Eve.Inventory.Item> Contents)> ReadAutoMoonMiningContextAsync(
        Npgsql.NpgsqlConnection connection,
        ClientSession session,
        long structureId,
        bool requireProfile,
        CancellationToken cancellationToken)
    {
        var structure = await structureStore.GetAsync(connection, null, structureId, false, cancellationToken);
        if (structure is null || structure.Snapshot.DestroyedMs > 0)
            throw AutoMoonAccessDenied($"Structure {structureId}");

        var system = solarSystems.Get(structure.SolarSystemId);
        if (system?.RegionId == Eve.Services.Space.Pochven.PochvenRules.RegionId)
            throw MachoErrors.ThrowUserError("CustomInfo",
                ("info", new PyStr("Auto moon mining is not available in Pochven.")));

        if (!await HasAutoMoonMiningAccessAsync(session, structure, cancellationToken) ||
            structure.Snapshot.State is Eve.Structures.StructureState.ArmorReinforce or Eve.Structures.StructureState.HullReinforce)
            throw AutoMoonAccessDenied(string.IsNullOrWhiteSpace(structure.Name) ? $"Structure {structureId}" : structure.Name);

        var profile = await moonExtractionStore.ProfileAsync(connection, null, structureId, cancellationToken);
        if (requireProfile && (profile is null || profile.MoonId <= 0))
            throw new InvalidOperationException("The auto moon miner's resource profile is missing.");

        var contents = await items.InContainerAsync(connection, null, structureId, cancellationToken);
        return (structure, profile, contents);
    }

    private async ValueTask<bool> HasAutoMoonMiningAccessAsync(
        ClientSession session,
        Eve.Structures.StructureRecord structure,
        CancellationToken cancellationToken)
    {
        var characterId = session.CharacterId ?? 0;
        if (characterId <= 0)
            return false;

        if (structure.OwnerCorporationId > 0 &&
            await corporations.MemberAsync(characterId, cancellationToken) is { } member &&
            member.CorporationId == structure.OwnerCorporationId &&
            await corporations.GetAsync(structure.OwnerCorporationId, cancellationToken) is { IsNpc: false } corporation)
        {
            var roles = Eve.Corporations.CorporationRoles.Session(
                corporation, member, null, await corporations.TitlesAsync(structure.OwnerCorporationId, cancellationToken));
            if ((roles.CorpRole & Eve.Corporations.CorporationRoles.StationManager) != 0)
                return true;
        }

        return await structureDirectoryReadModel.CharacterHasSettingAsync(
            characterId, structure.Snapshot.StructureId, AutoMoonMiningSettingId, cancellationToken);
    }

    private async Task<long?> ReadNextAutoMoonHarvestMsAsync(
        Npgsql.NpgsqlConnection connection,
        long structureId,
        CancellationToken cancellationToken)
    {
        var modules = await structureStore.ServiceModuleFuelCyclesAsync(connection, null, structureId, cancellationToken);
        var moduleNext = modules
            .Where(cycle => cycle.ServiceIds.Contains(AutoMoonMiningServiceId) && cycle.NextFuelCycleMs > 0)
            .Select(cycle => (long?)cycle.NextFuelCycleMs)
            .Min();
        if (moduleNext is > 0)
            return moduleNext;

        var service = (await structureStore.ServiceFuelCyclesAsync(connection, null, structureId, cancellationToken))
            .FirstOrDefault(cycle => cycle.ServiceId == AutoMoonMiningServiceId &&
                cycle.State == Eve.Structures.ServiceState.Online && cycle.NextFuelCycleMs > 0);
        return service?.NextFuelCycleMs > 0 ? service.NextFuelCycleMs : null;
    }

    private async Task<IReadOnlyDictionary<int, long>> CalculateAutoMoonCycleOutputAsync(
        Eve.Structures.MoonResourceProfile profile,
        CancellationToken cancellationToken)
    {
        var oreIds = profile.Resources.Keys.Where(id => id is > 0 and <= int.MaxValue).Select(id => (int)id).ToArray();
        if (oreIds.Length == 0)
            return new Dictionary<int, long>();

        var ores = await sde.ReadAsync("types", oreIds.Select(id => (long)id), cancellationToken);
        var materialRows = await sde.ReadAsync("typeMaterials", oreIds.Select(id => (long)id), cancellationToken);
        var materialsByOre = materialRows.ToDictionary(row => (int)row.Key, row =>
            row.Doc.TryGetProperty("materials", out var materials) && materials.ValueKind == JsonValueKind.Array
                ? materials.EnumerateArray().Select(material => (
                    TypeId: material.GetProperty("materialTypeID").GetInt32(),
                    Quantity: material.GetProperty("quantity").GetInt64())).ToArray()
                : Array.Empty<(int TypeId, long Quantity)>());
        var oreTypes = ores.ToDictionary(row => (int)row.Key, row => (
            Volume: Number(row.Doc, "volume", 10),
            PortionSize: Integer(row.Doc, "portionSize", 100)));
        var outputTypeIds = materialsByOre.Values.SelectMany(materials => materials)
            .Select(material => material.TypeId).Where(id => id > 0).Distinct().ToArray();
        var outputTypes = await itemTypes.GetAsync(outputTypeIds, cancellationToken);
        var outputTypeList = await ReadOutputMaterialTypeListAsync(cancellationToken);
        var totals = new Dictionary<int, double>();

        foreach (var (oreId, fraction) in profile.Resources)
        {
            if (oreId is <= 0 or > int.MaxValue || !(fraction > 0) || !double.IsFinite(fraction) ||
                !oreTypes.TryGetValue((int)oreId, out var ore))
                continue;
            var volume = Math.Max(0.000001, ore.Volume);
            var portionSize = Math.Max(1, ore.PortionSize);
            var batches = fraction * OreCubicMetersPerCycle / volume / portionSize;
            foreach (var material in materialsByOre.GetValueOrDefault((int)oreId, []))
            {
                if (material.TypeId <= 0 || material.Quantity <= 0 ||
                    !outputTypes.TryGetValue(material.TypeId, out var outputType) ||
                    !IsAutoMoonOutput(material.TypeId, outputType, outputTypeList))
                    continue;
                totals[material.TypeId] = totals.GetValueOrDefault(material.TypeId) +
                    batches * material.Quantity * ReprocessingEfficiency;
            }
        }

        return totals.OrderBy(pair => pair.Key)
            .Select(pair => (pair.Key, Quantity: (long)Math.Floor(pair.Value + 1e-9)))
            .Where(pair => pair.Quantity > 0)
            .ToDictionary(pair => pair.Key, pair => pair.Quantity);
    }

    private async Task<IReadOnlyDictionary<int, double>> ReadTypeVolumesAsync(
        IReadOnlyCollection<int> typeIds,
        CancellationToken cancellationToken)
    {
        if (typeIds.Count == 0)
            return new Dictionary<int, double>();
        var rows = await sde.ReadAsync("types", typeIds.Select(id => (long)id), cancellationToken);
        return rows.ToDictionary(row => (int)row.Key, row => Number(row.Doc, "volume", 0));
    }

    private async Task<JsonElement?> ReadOutputMaterialTypeListAsync(CancellationToken cancellationToken) =>
        (await sde.ReadAsync("typeLists", [OutputMaterialTypeListId], cancellationToken))
            .SingleOrDefault()?.Doc;

    private static Dictionary<int, long> SumItemsByType(
        IReadOnlyList<Eve.Inventory.Item> items,
        IReadOnlyDictionary<int, Eve.Inventory.ItemType> types,
        int flag,
        Func<int, Eve.Inventory.ItemType, bool> predicate)
    {
        var totals = new Dictionary<int, long>();
        foreach (var item in items.Where(item => item.Flag == flag))
        {
            if (!types.TryGetValue(item.TypeId, out var type) || !predicate(item.TypeId, type))
                continue;
            var quantity = ItemQuantity(item);
            if (quantity > 0)
                totals[item.TypeId] = checked(totals.GetValueOrDefault(item.TypeId) + quantity);
        }
        return totals;
    }

    private static bool IsAutoMoonOutput(int typeId, Eve.Inventory.ItemType type, JsonElement? typeList = null)
    {
        if (type.GroupId == MoonMaterialGroupId)
            return true;
        if (typeList is not JsonElement list || list.ValueKind != JsonValueKind.Object)
            return false;
        var included = Contains(list, "includedTypeIDs", typeId) || Contains(list, "includedGroupIDs", type.GroupId) ||
            Contains(list, "includedCategoryIDs", type.CategoryId);
        var excluded = Contains(list, "excludedTypeIDs", typeId) || Contains(list, "excludedGroupIDs", type.GroupId) ||
            Contains(list, "excludedCategoryIDs", type.CategoryId);
        return included && !excluded;
    }

    private static bool Contains(JsonElement row, string field, int id) =>
        row.TryGetProperty(field, out var values) && values.ValueKind == JsonValueKind.Array &&
        values.EnumerateArray().Any(value => value.TryGetInt32(out var candidate) && candidate == id);

    private static long ItemQuantity(Eve.Inventory.Item item) => item.Singleton ? 1 : Math.Max(0, item.Quantity);

    private static double Number(JsonElement row, string field, double fallback) =>
        row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? number
            : fallback;

    private static int Integer(JsonElement row, string field, int fallback) =>
        row.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : fallback;

    private static MachoWrappedException AutoMoonAccessDenied(string structureName) => MachoErrors.ThrowUserError(
        "AccessToAutoMoonMinerDenied", ("structureName", new PyStr(structureName)));

    private static KeyValuePair<PyValue, PyValue> Entry(string key, PyValue value) => new(new PyStr(key), value);

    private static PyValue NumericDictionary(IReadOnlyDictionary<int, long> values) => new PyDict(
        [.. values.OrderBy(pair => pair.Key).Select(pair => new KeyValuePair<PyValue, PyValue>(
            WireId(pair.Key), WireId(pair.Value)))]);

    private static PyValue WireId(long value) => value is >= int.MinValue and <= int.MaxValue
        ? new PyInt((int)value)
        : new PyLong(value);
}
