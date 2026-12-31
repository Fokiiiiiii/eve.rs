using Eve.Macho;
using Eve.Marshal;
using Eve.Characters;
using Eve.Inventory;
using Eve.Ships;
using Eve.Services;
using Eve.Skills;
using Npgsql;

namespace Eve.Services.Skills;

public sealed partial class SkillHandlerService
{
    private const int MaximumSkillOperationEntries = 500;

    [Method("InjectSkillIntoBrain")]
    public async ValueTask<PyValue> InjectSkillIntoBrain(ServiceCall call)
    {
        var itemIds = ItemsOf(call.Arg(0)).Take(MaximumSkillOperationEntries + 1)
            .Select(IdOf).OfType<long>().ToArray();
        if (itemIds.Length > MaximumSkillOperationEntries)
            throw MachoErrors.ThrowUserError("SkillBulkLimitExceeded");
        return await InjectSkillBooksAsync(call.Session, itemIds, call.Cancellation);
    }

    public Func<ClientSession, Item, CancellationToken, Task<bool>>? CanUseSpaceContainerAsync { get; set; }

    private async Task<bool> IsLocalConsumableAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long character, Item item, long? station, long? ship, ClientSession? session, CancellationToken cancellationToken)
    {
        var seen = new HashSet<long>();
        var current = item;
        while (seen.Add(current.Id))
        {
            if (current.OwnerId != character) return false;
            if (station is > 0 && current.LocationId == station && current.Flag == ItemFlags.Hangar) return true;
            if (ship is > 0 && current.LocationId == ship && current.Flag == ItemFlags.Cargo) return true;
            if (current.Id != item.Id && current.Flag == ItemFlags.InSpace && session is not null && session.CharacterId == character &&
                CanUseSpaceContainerAsync is { } canUse && session.GetInt("solarsystemid") == current.LocationId)
                return await canUse(session, current, cancellationToken);
            var parent = await items.LockAndGetAsync(connection, transaction, current.LocationId, cancellationToken);
            if (parent is null || parent.OwnerId != character) return false;
            if (current.Flag == ItemFlags.Cargo)
            {
                if (station is not > 0 || parent.LocationId != station || parent.Flag != ItemFlags.Hangar) return false;
                await dogmaStatic.EnsureTypesAsync([parent.TypeId], cancellationToken);
                var type = dogmaStatic.Type(parent.TypeId);
                return type is not null && string.Equals(dogmaStatic.CategoryName(type.CategoryId), "Ship", StringComparison.OrdinalIgnoreCase);
            }
            if (current.Flag is not (ItemFlags.InSpace or ItemFlags.Hangar or PgItemStore.SecureUnlockedFlag) ||
                !await Eve.Inventory.Mutation.ItemMutationService.IsContainerTypeAsync(dogmaStatic, parent.TypeId, cancellationToken))
                return false;
            current = parent;
        }
        return false;
    }

    public async Task<PyValue> InjectSkillBooksAsync(ClientSession session, IReadOnlyList<long> itemIds, CancellationToken cancellationToken)
    {
        if (itemIds.Count > MaximumSkillOperationEntries)
            throw MachoErrors.ThrowUserError("SkillBulkLimitExceeded");
        if (session.CharacterId is not { } character)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Only a character can inject skills.")));
        var station = session.DockedLocationId;
        var shipId = session.GetInt("shipid");
        using var access = PgItemStore.AuthorizeSecureContainerItems(session.SecureContainerGrants(), character,
            station ?? session.GetInt("solarsystemid") ?? 0, nowUnixMs());
        var requested = itemIds.Distinct().ToArray();
        if (requested.Length == 0) return None;
        var injected = await store.InTransactionAsync(async (connection, transaction, token) =>
        {
            await using (var characterLock = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction))
            {
                characterLock.Parameters.Add(new NpgsqlParameter { Value = $"skills:{character}" });
                await characterLock.ExecuteScalarAsync(token);
            }
            var before = await store.ForCharacterAsync(connection, transaction, character, token);
            var current = before.Select(skill => skill.TypeId).ToHashSet();
            var changed = new List<CharacterSkill>();
            var itemChanges = new List<(Item Before, Item After, int GroupId)>();
            foreach (var itemId in requested)
            {
                if (await items.LockAndGetAsync(connection, transaction, itemId, token) is not { } item
                    || item.OwnerId != character
                    || !await IsLocalConsumableAsync(connection, transaction, character, item, station, shipId, session, token)
                    || catalog.Get(item.TypeId) is not { Published: true } skill)
                    throw MachoErrors.ThrowUserError("ItemNotASkill", ("skillName", new PyLong(itemId)));
                if (current.Contains(skill.TypeId))
                    throw MachoErrors.ThrowUserError("CharacterAlreadyKnowsSkill", ("skillName", new PyInt(skill.TypeId)));
                var granted = new CharacterSkill(skill.TypeId, 0, 0);
                await store.GrantAsync(connection, transaction, character, [granted], token);
                if (item.Singleton || item.Quantity <= 1)
                {
                    await items.DeleteAsync(connection, transaction, itemId, token);
                    itemChanges.Add((item, item with { LocationId = 6 }, skill.GroupId));
                }
                else
                {
                    await items.SetQuantityAsync(connection, transaction, itemId, item.Quantity - 1, token);
                    itemChanges.Add((item, item with { Quantity = item.Quantity - 1 }, skill.GroupId));
                }
                current.Add(skill.TypeId);
                changed.Add(granted);
            }
            return new InjectedSkillBookBatch(before, changed, itemChanges);
        }, cancellationToken);
        await announcer.AnnounceSkillsChangedAsync(session, character, injected.Before, injected.Changed);
        foreach (var (before, after, groupId) in injected.Items)
            TellInjectedSkillBookChange(session, before, after, groupId);
        return new PyList([.. injected.Changed.Select(skill => (PyValue)new PyInt(skill.TypeId))]);
    }

    private static void TellInjectedSkillBookChange(ClientSession session, Item before, Item after, int groupId)
    {
        var row = new ItemRow(after.Id, after.TypeId, after.OwnerId, after.LocationId, after.Flag, after.Quantity, groupId, SkillCatalog.SkillCategoryId);
        var changes = new List<KeyValuePair<PyValue, PyValue>>();
        if (after.LocationId != before.LocationId)
            changes.Add(new(new PyInt(3), InventoryWire.Id(before.LocationId)));
        if (after.Quantity != before.Quantity)
            changes.Add(new(new PyInt(9), InventoryWire.Id(before.Quantity)));
        session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(row), new PyDict(changes), PyNone.Instance);
    }

    private sealed record InjectedSkillBookBatch(
        IReadOnlyList<CharacterSkill> Before,
        IReadOnlyList<CharacterSkill> Changed,
        IReadOnlyList<(Item Before, Item After, int GroupId)> Items);

    private static long DiminishingTotal(long trained, long free)
    {
        if (trained < 0 || free < 0)
            throw new InvalidOperationException("The trained or unallocated skill point balance is negative.");
        const long threshold = 80_000_000;
        return trained >= threshold || free >= threshold - trained ? threshold : trained + free;
    }

    private const int SmallInjectorDivisor = 5;
    private const int MaximumInjectorStackSize = 10_000;
    private const int InjectorPointLimitAttributeId = 2459;
    private const int ContainedSkillPointsAttributeId = 2461;

    private int InjectorScale(int typeId) =>
        catalog.ItemTypeId("Large Skill Injector") == typeId ? 1 :
        catalog.ItemTypeId("Small Skill Injector") == typeId ? SmallInjectorDivisor : 0;

    private long InjectorAward(long totalSp, int typeId, long quantity, long nonDiminishing, bool preview = false)
    {
        if (quantity is <= 0 or > MaximumInjectorStackSize) return 0;
        if (catalog.ItemTypeId("Daily Alpha Injector") == typeId) return quantity == 1 ? 50_000L : 0L;
        if (catalog.ItemTypeId("Mini Skill Injector") == typeId)
        {
            var attributes = dogmaStatic.Type(typeId)?.Attributes;
            if (attributes is null || !attributes.TryGetValue(ContainedSkillPointsAttributeId, out var amount)
                || !attributes.TryGetValue(InjectorPointLimitAttributeId, out var limit)
                || amount is < 1 or > int.MaxValue || limit is < 1 or > int.MaxValue
                || !double.IsFinite(amount) || !double.IsFinite(limit))
                return 0;
            var points = (long)amount;
            var remaining = (long)limit - totalSp;
            var usable = remaining <= 0 ? 0 : Math.Min(quantity, 1 + (remaining - 1) / points);
            if (!preview && usable < quantity)
                throw MachoErrors.ThrowUserError("InjectorSkillPointLimitReached",
                    ("typeID", new PyInt(typeId)), ("limit", new PyInt((long)limit)));
            return points * usable;
        }

        var scale = InjectorScale(typeId);
        return scale == 0 ? 0 : DiminishingInjectorAward(totalSp, quantity, nonDiminishing, scale);
    }

    internal static long DiminishingInjectorAward(long totalSp, long quantity, long nonDiminishing, int scale)
    {
        var exempt = Math.Clamp(nonDiminishing, 0, quantity);
        var total = exempt * (500_000 / scale);
        totalSp += total;
        quantity -= exempt;
        while (quantity > 0)
        {
            var (limit, points) = totalSp switch
            {
                < 5_000_000 => (5_000_000L, 500_000 / scale),
                < 50_000_000 => (50_000_000L, 400_000 / scale),
                < 80_000_000 => (80_000_000L, 300_000 / scale),
                _ => (long.MaxValue, 150_000 / scale),
            };
            var count = Math.Min(quantity, 1 + (limit - totalSp - 1) / points);
            var gained = count * points;
            totalSp += gained;
            total += gained;
            quantity -= count;
        }
        return total;
    }

    private bool IsSkillInjectorType(int typeId) =>
        InjectorScale(typeId) != 0
        || catalog.ItemTypeId("Mini Skill Injector") == typeId
        || catalog.ItemTypeId("Daily Alpha Injector") == typeId;

    private static bool IsSkillInjectorInUsableLocation(Eve.Inventory.Item item, ClientSession session, long characterId) =>
        item.OwnerId == characterId
        && (session.DockedLocationId == item.LocationId && item.Flag == HangarFlag
            || session.GetInt("shipid") is { } ship && item.LocationId == ship && item.Flag == CargoFlag);

    /// <summary>Reads the available uses, consuming up to the requested number in the caller's transaction.</summary>
    public Func<NpgsqlConnection, NpgsqlTransaction, long, int, CancellationToken, Task<int>>? NonDiminishingInjections { get; init; }

    private async Task<long> InjectorTotalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long character, long account, CancellationToken cancellationToken, long? atFileTime = null)
    {
        var allocated = await training.ProjectedTotalAsync(connection, transaction, character, account, cancellationToken, atFileTime);
        var free = await store.FreeSkillPointsAsync(connection, transaction, character, cancellationToken);
        return DiminishingTotal(allocated, free);
    }

    [Method("GetDiminishedSpFromInjectors")]
    public async ValueTask<PyValue> GetDiminishedSpFromInjectors(ServiceCall call)
    {
        if (CharacterOf(call) is not { } character || IdOf(call.Arg(0)) is not { } typeId
            || typeId <= 0 || typeId > int.MaxValue || IdOf(call.Arg(1)) is not { } quantity
            || !IsSkillInjectorType((int)typeId))
            return new PyInt(0);
        if (catalog.ItemTypeId("Mini Skill Injector") == typeId)
            await dogmaStatic.EnsureTypesAsync([(int)typeId], call.Cancellation);
        var account = AccountOf(call);
        var (award, afterCommit) = await store.InTransactionAsync(async (connection, transaction, token) =>
        {
            var (at, announce) = await training.LockForTrainingAsync(connection, transaction, character, account, token);
            var total = await InjectorTotalAsync(connection, transaction, character, account, token, at);
            var remaining = NonDiminishingInjections is { } read && InjectorScale((int)typeId) != 0
                ? await read(connection, transaction, character, 0, token)
                : 0;
            return (InjectorAward(total, (int)typeId, quantity, remaining, preview: true), announce);
        }, call.Cancellation);
        if (afterCommit is not null) await afterCommit();
        return new PyInt(award);
    }

    [Method("CheckInjectionConstraints")]
    public async ValueTask<PyValue> CheckInjectionConstraints(ServiceCall call)
    {
        if (CharacterOf(call) is not { } character || IdOf(call.Arg(0)) is not { } itemId
            || IdOf(call.Arg(1)) is not { } quantity || quantity is <= 0 or > MaximumInjectorStackSize
            || await items.GetAsync(itemId, call.Cancellation) is not { } item
            || !IsSkillInjectorInUsableLocation(item, call.Session, character) || !IsSkillInjectorType(item.TypeId)
            || item.Singleton && quantity != 1 || !item.Singleton && quantity > item.Quantity)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That skill injector cannot be used.")));

        var dailyAlphaTypeId = catalog.ItemTypeId("Daily Alpha Injector");
        if (item.TypeId == dailyAlphaTypeId)
        {
            if (isAlphaClone?.Invoke(AccountOf(call)) != true)
                throw MachoErrors.ThrowUserError("InjectorSkillPointLimitReached",
                    ("typeID", new PyInt(item.TypeId)), ("limit", new PyInt(0)));
            if (quantity != 1
                || await store.DailyAlphaSkillInjectorUsedAtAsync(character, item.TypeId, call.Cancellation) is { } usedAt
                    && SkillInjectorDowntime.NextAfterMs(usedAt) > nowUnixMs())
                throw MachoErrors.ThrowUserError("AlreadyInjectedToday", ("type", new PyInt(item.TypeId)));
        }
        else if (catalog.ItemTypeId("Mini Skill Injector") == item.TypeId)
        {
            await dogmaStatic.EnsureTypesAsync([item.TypeId], call.Cancellation);
            var account = AccountOf(call);
            var (award, afterCommit) = await store.InTransactionAsync(async (connection, transaction, token) =>
            {
                var (at, announce) = await training.LockForTrainingAsync(connection, transaction, character, account, token);
                var total = await InjectorTotalAsync(connection, transaction, character, account, token, at);
                return (InjectorAward(total, item.TypeId, quantity, 0), announce);
            }, call.Cancellation);
            if (afterCommit is not null) await afterCommit();
            if (award == 0)
                throw new InvalidOperationException("The mini skill injector is missing valid SDE attributes.");
        }
        return None;
    }

    [Method("InjectSkillpoints")]
    public async ValueTask<PyValue> InjectSkillpoints(ServiceCall call)
    {
        if (CharacterOf(call) is not { } character || IdOf(call.Arg(0)) is not { } itemId
            || IdOf(call.Arg(1)) is not { } quantity || quantity <= 0)
            return None;
        var current = await items.GetAsync(itemId, call.Cancellation);
        var account = AccountOf(call);
        var alphaAccount = isAlphaClone?.Invoke(account) == true;
        var dailyAlphaTypeId = catalog.ItemTypeId("Daily Alpha Injector");
        if (current is null || !IsSkillInjectorInUsableLocation(current, call.Session, character) || !IsSkillInjectorType(current.TypeId)
            || current.Singleton && quantity != 1 || !current.Singleton && quantity > current.Quantity)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That skill injector cannot be used.")));
        if (current.TypeId == dailyAlphaTypeId)
        {
            if (!alphaAccount)
                throw MachoErrors.ThrowUserError("InjectorSkillPointLimitReached",
                    ("typeID", new PyInt(current.TypeId)), ("limit", new PyInt(0)));
            if (quantity != 1)
                throw MachoErrors.ThrowUserError("AlreadyInjectedToday", ("type", new PyInt(current.TypeId)));
        }

        await dogmaStatic.EnsureTypesAsync([current.TypeId], call.Cancellation);
        var type = dogmaStatic.Type(current.TypeId)
            ?? throw new InvalidOperationException("The injector's SDE type is unavailable.");
        var committed = await store.InTransactionAsync(async (connection, transaction, token) =>
        {
            var (atFileTime, afterCommit) = await training.LockForTrainingAsync(connection, transaction, character, account, token);
            if (await items.LockAndGetAsync(connection, transaction, itemId, token) is not { } item
                || !IsSkillInjectorInUsableLocation(item, call.Session, character) || item.TypeId != current.TypeId
                || item.Singleton && quantity != 1 || !item.Singleton && quantity > item.Quantity)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That skill injector cannot be used.")));
            if (item.TypeId == dailyAlphaTypeId
                && !await store.TryUseDailyAlphaSkillInjectorAsync(connection, transaction, character, item.TypeId, nowUnixMs(), token))
                throw MachoErrors.ThrowUserError("AlreadyInjectedToday", ("type", new PyInt(item.TypeId)));
            var total = await InjectorTotalAsync(connection, transaction, character, account, token, atFileTime);
            var remaining = NonDiminishingInjections is { } consume && InjectorScale(item.TypeId) != 0
                ? await consume(connection, transaction, character, (int)Math.Min(quantity, int.MaxValue), token)
                : 0;
            var award = InjectorAward(total, item.TypeId, quantity, remaining);
            if (award <= 0) throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That skill injector cannot be used.")));
            var paused = alphaAccount && total + award >= Training.AlphaMaxTrainingSkillPoints
                ? await training.PauseAtAlphaCapAsync(connection, transaction, character, account, atFileTime, token)
                : null;
            var newBalance = await store.GrantFreeSkillPointsAsync(connection, transaction, character, award, token);
            if (item.Singleton || quantity == item.Quantity)
                await items.DeleteAsync(connection, transaction, itemId, token);
            else
                await items.SetQuantityAsync(connection, transaction, itemId, item.Quantity - quantity, token);
            var before = new ItemRow(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag,
                item.Singleton ? -1 : item.Quantity, type.GroupId, type.CategoryId);

            var after = item.Singleton || quantity == item.Quantity
                ? before with { LocationId = 6 }
                : before with { Quantity = item.Quantity - quantity };
            return (Balance: newBalance, Award: award, Before: before, After: after, Uses: Math.Min(quantity, remaining), Paused: paused, AfterCommit: afterCommit);
        }, call.Cancellation);
        if (committed.AfterCommit is not null) await committed.AfterCommit();
        announcer.AnnounceInjectedPoints(call.Session, committed.Before, committed.After, committed.Balance, committed.Uses);
        if (committed.Paused is { } paused)
            await announcer.AnnounceRemappedAsync(call.Session, paused);
        return new PyInt(committed.Award);
    }

    [Method("ExtractSkills")]
    public async ValueTask<PyValue> ExtractSkills(ServiceCall call)
    {
        var extractorTypeId = catalog.ItemTypeId("Skill Extractor")
            ?? throw new InvalidOperationException("The skill extractor is missing from the catalog.");
        if (CharacterOf(call) is not { } character
            || call.Session.DockedLocationId is not { } station
            || call.Session.GetInt("shipid") is not { } shipId
            || await items.GetAsync(shipId, call.Cancellation) is not { TypeId: var shipTypeId })
            throw MachoErrors.ThrowUserError("SkillExtractorNotDockedInStation", ("extractor", new PyInt(extractorTypeId)));
        await dogmaStatic.EnsureTypesAsync([shipTypeId], call.Cancellation);
        if (dogmaStatic.Type(shipTypeId)?.GroupId != CharacterShips.CapsuleGroupId)
            throw MachoErrors.ThrowUserError("SkillExtractorNotDockedInStation", ("extractor", new PyInt(extractorTypeId)));

        var injectorTypeId = catalog.ItemTypeId("Large Skill Injector");
        if (injectorTypeId is null)
            throw new InvalidOperationException("The large skill injector is missing from the catalog.");
        await dogmaStatic.EnsureTypesAsync([extractorTypeId, injectorTypeId.Value], call.Cancellation);
        var extractorType = dogmaStatic.Type(extractorTypeId);
        var injectorType = dogmaStatic.Type(injectorTypeId.Value);
        if (extractorType is null || injectorType is null)
            throw new InvalidOperationException("The skill extractor or large skill injector is missing from the SDE.");

        Eve.Inventory.Item? extractor = null;
        var extractorArgument = -1;
        for (var index = 0; index < call.Args.Count; index++)
        {
            if (IdOf(call.Args[index]) is not { } candidateId
                || await items.GetAsync(candidateId, call.Cancellation) is not { } candidate
                || candidate.TypeId != extractorTypeId)
                continue;
            extractor = candidate;
            extractorArgument = index;
            break;
        }
        if (extractor is null || extractorArgument < 0 || extractor.OwnerId != character
            || extractor.LocationId != station || extractor.Flag != HangarFlag || extractor.Quantity < 1)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That skill extractor cannot be used.")));

        var rawTargets = call.Args
            .Where((_, index) => index != extractorArgument)
            .SelectMany(ExtractionTargetsOf)
            .Take(MaximumSkillOperationEntries + 1)
            .ToArray();
        if (rawTargets.Length > MaximumSkillOperationEntries)
            throw MachoErrors.ThrowUserError("SkillBulkLimitExceeded");

        var requested = rawTargets
            .Where(target => target.SkillTypeId is >= 0 and <= int.MaxValue && target.Points > 0)
            .GroupBy(target => (int)target.SkillTypeId)
            .Select(group => (SkillTypeId: group.Key, Points: group.Aggregate(0L, (sum, target) =>
                target.Points >= long.MaxValue - sum ? long.MaxValue : sum + target.Points)))
            .ToArray();
        if (requested.Length == 0)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Select skills to extract.")));

        var alphaAccount = isAlphaClone?.Invoke(AccountOf(call)) == true;
        var alphaRaceId = 0;
        if (alphaAccount)
        {
            if (await characters.GetAsync(character, call.Cancellation) is not { RaceId: > 0 } characterRecord)
                throw new InvalidOperationException("The Alpha character is missing a race for skill extraction.");
            alphaRaceId = characterRecord.RaceId;
        }
        // Settle any completed training before extraction. Queue membership is checked again below under the shared skill lock.
        await training.SettleAsync(character, AccountOf(call), call.Cancellation);
        var extractorPoints = 500_000L;
        var updated = await store.InTransactionAsync(async (connection, transaction, token) =>
        {
            await using (var characterLock = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction))
            {
                characterLock.Parameters.Add(new NpgsqlParameter { Value = $"skills:{character}" });
                await characterLock.ExecuteScalarAsync(token);
            }
            var queue = await training.LoadQueueAsync(connection, transaction, character, token);
            if (await items.LockAndGetAsync(connection, transaction, extractor.Id, token) is not { } locked
                || locked.OwnerId != character || locked.TypeId != extractorTypeId
                || call.Session.DockedLocationId != station || locked.LocationId != station
                || locked.Flag != HangarFlag || locked.Quantity < 1)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That skill extractor cannot be used.")));

            var skills = await store.ForCharacterAsync(connection, transaction, character, token);
            var byId = skills.ToDictionary(skill => skill.TypeId);
            var total = await training.ProjectedTotalAsync(connection, transaction, character, AccountOf(call), token);
            var free = await store.FreeSkillPointsAsync(connection, transaction, character, token);
            const long minimumSkillPoints = 5_500_000;
            if (total < minimumSkillPoints && free < minimumSkillPoints - total)
                throw MachoErrors.ThrowUserError("SkillExtractionNotEnoughSP",
                    ("limit", new PyInt(minimumSkillPoints)), ("extractor", new PyInt(extractorTypeId)));

            var deductions = new Dictionary<int, long>();
            var remaining = extractorPoints;
            foreach (var target in requested)
            {
                if (!byId.TryGetValue(target.SkillTypeId, out var skill) || skill.SkillPoints <= 0)
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("A selected skill is not trained.")));
                if (queue.Entries.Any(entry => entry.TypeId == target.SkillTypeId))
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("A skill in the training queue cannot be extracted.")));
                var take = Math.Min(remaining, Math.Min(skill.SkillPoints, target.Points));
                if (take > 0)
                {
                    deductions[target.SkillTypeId] = take;
                    remaining -= take;
                }
                if (remaining == 0) break;
            }
            if (remaining != 0)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Selected skills do not contain 500,000 extractable skill points.")));

            var afterPoints = skills.ToDictionary(
                skill => skill.TypeId,
                skill => skill.SkillPoints - deductions.GetValueOrDefault(skill.TypeId));
            bool BreaksRequirement(SkillRequirement requirement) =>
                deductions.ContainsKey(requirement.TypeId)
                && catalog.Get(requirement.TypeId) is { } required
                && afterPoints[requirement.TypeId] < SkillPoints.ForTraining(required.Rank, requirement.Level);

            foreach (var dependent in skills)
            {
                if (afterPoints[dependent.TypeId] > 0
                    && catalog.Get(dependent.TypeId)?.Needs.Any(BreaksRequirement) == true)
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("A skill required by another trained or queued skill cannot be extracted.")));
            }
            if (queue.Entries.Any(entry => catalog.Get(entry.TypeId)?.Needs.Any(BreaksRequirement) == true))
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("A skill required by another trained or queued skill cannot be extracted.")));

            var changed = new List<CharacterSkill>(deductions.Count);
            foreach (var (skillTypeId, points) in deductions)
            {
                var skillType = catalog.Get(skillTypeId);
                if (skillType is null)
                    throw MachoErrors.ThrowUserError("ItemNotASkill", ("skillName", new PyInt(skillTypeId)));
                var current = byId[skillTypeId];
                var newPoints = current.SkillPoints - points;
                var alphaLevel = alphaAccount ? catalog.AlphaMaxLevel(alphaRaceId, skillTypeId) : 0;
                if (alphaLevel == SkillPoints.MaxLevel
                    || alphaLevel > 0 && newPoints < SkillPoints.ForTraining(skillType.Rank, alphaLevel))
                    throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Alpha clones may only extract skills that require Omega clone state.")));
                changed.Add(current with { SkillPoints = newPoints, Level = SkillPoints.LevelAt(skillType.Rank, newPoints) });
            }
            await store.GrantAsync(connection, transaction, character, changed, token);
            await training.RecordExtractionAsync(connection, transaction, character,
                changed.Select(skill => (skill, deductions[skill.TypeId])), token);
            Eve.Inventory.Item? extractorAfter = null;
            if (locked.Singleton || locked.Quantity == 1)
                await items.DeleteAsync(connection, transaction, locked.Id, token);
            else
            {
                await items.SetQuantityAsync(connection, transaction, locked.Id, locked.Quantity - 1, token);
                extractorAfter = locked with { Quantity = locked.Quantity - 1 };
            }
            var injectorItemId = await items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(injectorTypeId.Value, character, station, HangarFlag, 1, Singleton: false), token);
            return (Before: skills, Changed: changed, ExtractorBefore: locked, ExtractorAfter: extractorAfter, InjectorItemId: injectorItemId);
        }, call.Cancellation);

        await announcer.AnnounceSkillsChangedAsync(call.Session, character, updated.Before, updated.Changed);
        var extractorBefore = updated.ExtractorBefore;
        var extractorAfter = updated.ExtractorAfter ?? extractorBefore with { LocationId = 6, Flag = 0, Quantity = 1 };
        var extractorAfterRow = new ItemRow(extractorAfter.Id, extractorAfter.TypeId, extractorAfter.OwnerId,
            extractorAfter.LocationId, extractorAfter.Flag, extractorAfter.Singleton ? -1 : extractorAfter.Quantity,
            extractorType.GroupId, extractorType.CategoryId);
        var extractorDifferences = updated.ExtractorAfter is not null
            ? new PyDict([new(new PyInt(9), InventoryWire.Id(extractorBefore.Quantity))])
            : new PyDict([
                new(new PyInt(3), InventoryWire.Id(extractorBefore.LocationId)),
                new(new PyInt(4), new PyInt(extractorBefore.Flag)),
                new(new PyInt(9), InventoryWire.Id(extractorBefore.Quantity)),
            ]);
        call.Session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(extractorAfterRow), extractorDifferences, PyNone.Instance);
        call.Session.SendNotification("OnItemChange", "clientID",
            InventoryWire.PackedRow(new ItemRow(updated.InjectorItemId, injectorTypeId.Value, character, station, HangarFlag, 1,
                injectorType.GroupId, injectorType.CategoryId)), new PyDict([]), PyNone.Instance);
        return PyNone.Instance;
    }

    [Method("SplitSkillInjector")]
    public ValueTask<PyValue> SplitSkillInjector(ServiceCall call) => TransformSkillInjectorsAsync(call, splitting: true);

    [Method("CombineSkillInjector")]
    public ValueTask<PyValue> CombineSkillInjector(ServiceCall call) => TransformSkillInjectorsAsync(call, splitting: false);

    private async ValueTask<PyValue> TransformSkillInjectorsAsync(ServiceCall call, bool splitting)
    {
        if (CharacterOf(call) is not { } character
            || IdOf(call.Arg(0)) is not { } itemId || IdOf(call.Arg(1)) is not { } quantity || quantity <= 0)
            return None;
        var smallType = catalog.ItemTypeId("Small Skill Injector");
        var largeType = catalog.ItemTypeId("Large Skill Injector");
        if (smallType is null || largeType is null)
            throw new InvalidOperationException("A skill injector transformation type is missing from the catalog.");
        var fromType = splitting ? largeType.Value : smallType.Value;
        var toType = splitting ? smallType.Value : largeType.Value;
        if (!splitting && quantity < SmallInjectorDivisor)
            throw MachoErrors.ThrowUserError("CombineSkillInjectorTooFewInjectors",
                ("minQuantity", new PyInt(SmallInjectorDivisor)), ("injectorType", new PyInt(smallType.Value)));
        if (splitting && quantity > long.MaxValue / SmallInjectorDivisor)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That skill injector stack cannot be transformed.")));

        await dogmaStatic.EnsureTypesAsync([fromType, toType], call.Cancellation);
        var fromTypeData = dogmaStatic.Type(fromType);
        var toTypeData = dogmaStatic.Type(toType);
        if (fromTypeData is null || toTypeData is null)
            throw new InvalidOperationException("A skill injector transformation type is missing from the SDE.");

        var transformed = await store.InTransactionAsync(async (connection, transaction, token) =>
        {
            if (await items.LockAndGetAsync(connection, transaction, itemId, token) is not { } item
                || !IsSkillInjectorInUsableLocation(item, call.Session, character)
                || item.TypeId != fromType
                || item.Singleton && quantity != 1 || !item.Singleton && quantity > item.Quantity)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("That skill injector stack cannot be transformed.")));
            var outputQuantity = splitting ? quantity * SmallInjectorDivisor : quantity / SmallInjectorDivisor;
            var consumedQuantity = splitting ? quantity : outputQuantity * SmallInjectorDivisor;
            var remainingQuantity = item.Quantity - consumedQuantity;
            var after = remainingQuantity == 0
                ? item with { LocationId = CharacterShips.JunkLocation }
                : item with { Quantity = remainingQuantity };
            if (remainingQuantity == 0)
                await items.DeleteAsync(connection, transaction, itemId, token);
            else
                await items.SetQuantityAsync(connection, transaction, itemId, remainingQuantity, token);
            var outputItemId = await items.CreateAsync(connection, transaction,
                new Eve.Inventory.NewItem(toType, character, item.LocationId, item.Flag, outputQuantity, Singleton: false), token);
            return (Before: item, After: after, OutputItemId: outputItemId, OutputQuantity: outputQuantity);
        }, call.Cancellation);

        var beforeRow = new ItemRow(transformed.After.Id, transformed.After.TypeId, transformed.After.OwnerId,
            transformed.After.LocationId, transformed.After.Flag,
            transformed.After.Singleton ? -1 : transformed.After.Quantity, fromTypeData.GroupId, fromTypeData.CategoryId);
        var differences = transformed.After.LocationId != transformed.Before.LocationId
            ? new PyDict([new(new PyInt(3), InventoryWire.Id(transformed.Before.LocationId))])
            : new PyDict([new(new PyInt(9), InventoryWire.Id(transformed.Before.Quantity))]);
        call.Session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(beforeRow), differences, PyNone.Instance);

        var outputRow = new ItemRow(transformed.OutputItemId, toType, character, transformed.Before.LocationId, transformed.Before.Flag,
            transformed.OutputQuantity, toTypeData.GroupId, toTypeData.CategoryId);
        call.Session.SendNotification("OnItemChange", "clientID", InventoryWire.PackedRow(outputRow), new PyDict([]), PyNone.Instance);
        return None;
    }

    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    /// <summary>
    /// Binds the caller to this handler: <c>(bindParams, (method, args, kwargs))</c> answers <c>(bound object, result of the
    /// nested call)</c>, so the client's first call and its bind are one round trip.
    /// </summary>
    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var oid = Py.Tuple(new PyStr($"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}"), new PyLong(Py.FileTimeFromUnixMs(nowUnixMs())));
        PyValue result = None;
        if (call.Arg(1) is PyTuple { Items.Count: > 0 } nested && JsSemantics.StringValue(nested.Items[0]) is { } method)
        {
            result = await ((IService)this).CallAsync(new ServiceCall
            {
                Method = method,
                Args = nested.Items.Count > 1 && nested.Items[1] is PyTuple or PyList ? ItemsOf(nested.Items[1]) : [],
                Kwargs = nested.Items.Count > 2 ? nested.Items[2] : None,
                Session = call.Session,
                CallId = call.CallId,
                Cancellation = call.Cancellation,
            });
        }
        return Py.Tuple(new PySubStruct(new PySubStream(oid)), result);
    }

    private static IReadOnlyList<PyValue> ItemsOf(PyValue value) => value switch
    {
        PyTuple tuple => tuple.Items,
        PyList list => list.Items,
        _ => [],
    };

    private static IEnumerable<(long SkillTypeId, long Points)> ExtractionTargetsOf(PyValue value)
    {
        if (value is PyDict dictionary)
        {
            foreach (var entry in dictionary.Entries)
                if (IdOf(entry.Key) is { } skillId)
                    yield return (skillId, IdOf(entry.Value) ?? long.MaxValue);
            yield break;
        }

        if (value is PyList or PyTuple)
        {
            var entries = ItemsOf(value);
            if (entries.Count >= 2 && IdOf(entries[0]) is { } skillTypeId && IdOf(entries[^1]) is { } points)
            {
                yield return (skillTypeId, points);
                yield break;
            }
            foreach (var entry in entries)
                foreach (var target in ExtractionTargetsOf(entry))
                    yield return target;
            yield break;
        }

        if (IdOf(value) is { } typeId)
            yield return (typeId, long.MaxValue);
    }
}
