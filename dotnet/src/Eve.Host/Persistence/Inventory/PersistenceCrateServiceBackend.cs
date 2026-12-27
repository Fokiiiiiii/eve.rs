using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Fitting;
using Eve.GameStore;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Skills;
using Eve.Characters;
using Eve.Ships;
using Eve.Structures;
using Eve.Universe;
using Npgsql;

namespace Eve.Host;

public sealed class PersistenceCrateServiceBackend(
    NpgsqlDataSource source,
    PgItemStore items,
    ItemTypeCatalog itemTypes,
    PgSkillStore? skills = null,
    SkillCatalog? skillCatalog = null,
    GameStoreCache? gameStoreCache = null,
    Eve.Fitting.PgSavedFittingStore? savedFittings = null,
    CharacterShips? ships = null,
    StationCatalog? stations = null,
    StructureStore? structures = null,
    PgCharacterStore? characters = null) : ICrateServiceBackend, IPersistentCrateClaims, ICharacterEntryHook
{
    private const string FittingsTable = "savedFittings";
    private const int CharacterFittingLimit = 500;
    private const int CargoHoldFlag = 5;
    private const int DroneBayFlag = 87;
    private const int FighterBayFlag = 158;

    public async Task<CrateItem?> GetItemAsync(long itemId, CancellationToken cancellationToken)
    {
        var item = await items.GetAsync(itemId, cancellationToken);
        if (item is null) return null;
        var type = await itemTypes.GetAsync(item.TypeId, cancellationToken);
        if (type is null) return null;
        return ToCrateItem(item, type);
    }

    public async Task<bool> TypeExistsAsync(int typeId, CancellationToken cancellationToken) =>
        await itemTypes.GetAsync(typeId, cancellationToken) is not null;

    public async Task<CrateOpenResult?> OpenAsync(
        long itemId, long characterId, int crateCount, long destinationId, int destinationFlagId,
        long grantLocationId, int grantFlagId, IReadOnlyList<CrateLootEntry> loot,
        CrateSpecialLoot? grantPerCrate, CancellationToken cancellationToken)
    {
        if (crateCount <= 0) return null;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await CharacterShips.LockAsync(connection, transaction, characterId, cancellationToken);
        var crate = await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        if (crate is null || crate.OwnerId != characterId ||
            crate.LocationId != destinationId || crate.Flag != destinationFlagId)
            return null;
        var crateType = await itemTypes.GetAsync(crate.TypeId, cancellationToken);
        if (crateType?.GroupId is not (1194 or 1818) ||
            (crate.Singleton ? 1 : crate.Quantity) < crateCount)
            return null;

        if (grantLocationId > 0)
        {
            var rewardItems = loot.Select(entry =>
                new Item(0, entry.TypeId, characterId, destinationId, destinationFlagId, entry.Quantity, entry.Singleton, null));
            if (!await CanDeliverAsync(connection, transaction, characterId, destinationId, destinationFlagId, rewardItems,
                crate with { Quantity = crateCount }, cancellationToken))
                return null;
        }

        List<CrateSkillClaim>? claims = null;
        if (grantPerCrate is { FittingIds.Count: > 0 })
        {
            if (savedFittings is null) return null;
            var drafts = new List<FittingDraft>();
            foreach (var fittingId in grantPerCrate.FittingIds)
            {
                var draft = await FittingDraftAsync(fittingId, cancellationToken);
                if (draft is null) return null;
                drafts.Add(draft);
            }
            var saved = await savedFittings.SaveManyAsync(connection, transaction, FittingOwnerScope.Character, characterId,
                Enumerable.Range(0, crateCount).SelectMany(_ => drafts).ToArray(), CharacterFittingLimit,
                Py.FileTimeFromUnixMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), cancellationToken);
            if (saved is null) return null;
        }
        if (grantPerCrate is { Bundles.Count: > 0 })
        {
            claims = [];
            foreach (var bundle in grantPerCrate.Bundles)
            {
                var claim = await GrantBundleAsync(connection, transaction, characterId, bundle, crateCount, cancellationToken);
                if (claim is null) return null;
                claims.Add(claim);
            }
        }

        var granted = new List<CrateRewardItem>(loot.Count);
        foreach (var entry in loot)
        {
            var type = await itemTypes.GetAsync(entry.TypeId, cancellationToken);
            if (type is null || entry.Quantity <= 0) continue;
            if (entry.Singleton)
            {
                for (long count = 0; count < entry.Quantity; count++)
                {
                    var newItemId = await items.CreateAsync(connection, transaction,
                        new NewItem(entry.TypeId, characterId, grantLocationId, grantFlagId, 1, Singleton: true),
                        cancellationToken);
                    granted.Add(new CrateRewardItem(
                        newItemId, entry.TypeId, 1, type.GroupId, type.CategoryId, Singleton: true));
                }
                continue;
            }

            var stackItemId = await items.CreateAsync(connection, transaction,
                new NewItem(entry.TypeId, characterId, grantLocationId, grantFlagId, entry.Quantity), cancellationToken);
            granted.Add(new CrateRewardItem(stackItemId, entry.TypeId, entry.Quantity, type.GroupId, type.CategoryId));
        }

        if (grantPerCrate is null)
        {
            // A single open consumes the crate now. The client claims each reward in a later RPC.
            if (grantLocationId < 0)
                foreach (var item in granted)
                    await items.AddCrateRewardAsync(connection, transaction, crate, "item", item.ItemId, null, cancellationToken);
            var special = CrateService.SpecialLoot(ToCrateItem(crate, crateType));
            foreach (var bundle in special.Bundles)
                await items.AddCrateRewardAsync(connection, transaction, crate, "skill", bundle.SkillBundleId,
                    JsonSerializer.Serialize(bundle), cancellationToken);
            foreach (var fitting in special.FittingIds)
                await items.AddCrateRewardAsync(connection, transaction, crate, "fitting", fitting, null, cancellationToken);
        }

        CrateInventoryChange crateChange;
        if (crate.Singleton || crate.Quantity == crateCount)
        {
            await items.DeleteAsync(connection, transaction, crate.Id, cancellationToken);
            crateChange = new CrateInventoryChange(
                ToCrateItem(crate with { LocationId = 6, Quantity = crate.Singleton ? -1 : crate.Quantity }, crateType),
                crate.LocationId, crate.Flag, crate.Quantity, crate.Singleton ? 1 : crate.Quantity);
        }
        else
        {
            var remaining = crate with { Quantity = crate.Quantity - crateCount };
            await items.SetQuantityAsync(connection, transaction, crate.Id, crate.Quantity - crateCount, cancellationToken);
            crateChange = new CrateInventoryChange(
                ToCrateItem(remaining, crateType), crate.LocationId, crate.Flag, crate.Quantity, crate.Quantity);
        }
        await transaction.CommitAsync(cancellationToken);
        return new CrateOpenResult(granted, crateChange, claims);
    }

    public async Task<CrateClaimResult?> ClaimLootAsync(
        long itemId, long characterId, long pendingLocationId, long destinationId, int destinationFlagId,
        CancellationToken cancellationToken) =>
        await ClaimItemAsync(itemId, characterId, pendingLocationId, destinationId, destinationFlagId, false, cancellationToken);

    private async Task<CrateClaimResult?> ClaimItemAsync(long itemId, long characterId, long pendingLocationId,
        long destinationId, int destinationFlagId, bool recovering, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await CharacterShips.LockAsync(connection, transaction, characterId, cancellationToken);
        var item = await items.LockAndGetAsync(connection, transaction, itemId, cancellationToken);
        if (item is null || item.OwnerId != characterId || item.LocationId != pendingLocationId || item.Flag != 0)
            return null;
        var type = await itemTypes.GetAsync(item.TypeId, cancellationToken);
        if (type is null) return null;

        // Older pending items have no receipt. Their original owner/location check still applies.
        var reward = await items.TakeCrateRewardAsync(connection, transaction, characterId, 0, "item", itemId, 0, cancellationToken);
        if (reward is not null && (reward.DestinationId != destinationId || reward.DestinationFlag != destinationFlagId))
            return null;
        if (!await CanDeliverAsync(connection, transaction, characterId, destinationId, destinationFlagId, [item], null, cancellationToken))
        {
            if (!recovering || characters is null ||
                await characters.GetAsync(characterId, cancellationToken) is not { } character ||
                stations?.Get(character.HomeStationId) is null)
                return null;
            destinationId = character.HomeStationId;
            destinationFlagId = ItemFlags.Hangar;
        }
        await items.MoveAsync(connection, transaction, itemId, destinationId, destinationFlagId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var after = item with { LocationId = destinationId, Flag = destinationFlagId };
        return new CrateClaimResult(ToCrateItem(after, type), item.LocationId, item.Flag, item.Quantity);
    }

    private async Task<bool> CanDeliverAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long characterId,
        long locationId, int flag, IEnumerable<Item> rewards, Item? consumedCrate, CancellationToken token)
    {
        if (flag == ItemFlags.Hangar)
        {
            if (stations is null || stations.Get(locationId) is not null)
                return true;
            return structures is not null &&
                await structures.GetAsync(connection, transaction, locationId, true, token) is { Snapshot.DestroyedMs: 0 };
        }

        if (ships is null ||
            await items.LockAndGetAsync(connection, transaction, locationId, token) is not { LocationId: > 0 and not CharacterShips.JunkLocation } ship ||
            ship.OwnerId != characterId ||
            await ships.RoomAsync(characterId, locationId, flag, token, settleTraining: false) is not { Capacity: > 0 } room)
            return false;
        var released = consumedCrate is null ? 0 : await ships.VolumeOfAsync([consumedCrate], token);
        var required = await ships.VolumeOfAsync(rewards, token);
        return room.Used - released + required <= room.Capacity + 1e-7;
    }

    public async Task<CrateSkillClaim?> ClaimPendingSkillAsync(
        long characterId, long crateId, int bundleId, CancellationToken token, long claimId = 0)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var reward = await items.TakeCrateRewardAsync(connection, transaction, characterId, crateId, "skill", bundleId, claimId, token);
        if (reward?.Bundle is not { } payload || JsonSerializer.Deserialize<CrateSkillBundle>(payload) is not { } bundle)
            return null;
        var result = await GrantBundleAsync(connection, transaction, characterId, bundle, 1, token);
        if (result is not null) await transaction.CommitAsync(token);
        return result;
    }

    public async Task<long?> ClaimPendingFittingAsync(
        long characterId, long crateId, int fittingId, CancellationToken token, long claimId = 0)
    {
        if (savedFittings is null) return null;
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await items.TakeCrateRewardAsync(connection, transaction, characterId, crateId, "fitting", fittingId, claimId, token) is null ||
            await FittingDraftAsync(fittingId, token) is not { } draft)
            return null;
        var ids = await savedFittings.SaveManyAsync(connection, transaction, FittingOwnerScope.Character, characterId,
            [draft], CharacterFittingLimit, Py.FileTimeFromUnixMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), token);
        if (ids is null) return null;
        await transaction.CommitAsync(token);
        return ids.Single();
    }

    public async ValueTask OnCharacterEnteredAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        // The opening window and its reward ids disappear on disconnect.
        foreach (var reward in await items.PendingCrateRewardsAsync(characterId, cancellationToken))
        {
            switch (reward.Kind)
            {
                case "item":
                    if (await items.GetAsync(reward.RewardId, cancellationToken) is { LocationId: < 0 } item)
                        await ClaimItemAsync(item.Id, characterId, item.LocationId, reward.DestinationId, reward.DestinationFlag,
                            true, cancellationToken);
                    break;
                case "skill":
                    if (await ClaimPendingSkillAsync(characterId, reward.CrateId, checked((int)reward.RewardId),
                        cancellationToken, reward.Id) is { } claim)
                        session.SendNotification("OnSkillBundleInjected", "clientID",
                            new PyInt(claim.ChangedSkillCount), InventoryWire.Id(claim.FreeSkillPoints));
                    break;
                case "fitting":
                    await ClaimPendingFittingAsync(characterId, reward.CrateId, checked((int)reward.RewardId), cancellationToken, reward.Id);
                    break;
            }
        }
    }

    public async Task<CrateSkillClaim?> ClaimSkillBundleAsync(
        long characterId, CrateSkillBundle bundle, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var result = await GrantBundleAsync(connection, transaction, characterId, bundle, 1, cancellationToken);
        if (result is not null) await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<CrateSkillClaim?> GrantBundleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long characterId, CrateSkillBundle bundle, int count, CancellationToken cancellationToken)
    {
        if (skills is null || skillCatalog is null) return null;
        var known = (await skills.ForCharacterAsync(connection, transaction, characterId, cancellationToken))
            .ToDictionary(skill => skill.TypeId);
        var granted = new List<CharacterSkill>();
        foreach (var grant in bundle.Skills)
        {
            var skillType = skillCatalog.Get(grant.TypeId);
            if (skillType is null || known.GetValueOrDefault(grant.TypeId)?.Level >= grant.Level) continue;
            granted.Add(new CharacterSkill(
                grant.TypeId, (short)grant.Level, SkillPoints.At(skillType.Rank, grant.Level)));
        }
        if (granted.Count > 0)
            await skills.GrantAsync(connection, transaction, characterId, granted, cancellationToken, trackRecentChanges: true);
        var points = checked(bundle.FreeSkillPoints * count);
        if (points > 0)
            await skills.GrantFreeSkillPointsAsync(connection, transaction, characterId, points, cancellationToken);
        return new CrateSkillClaim(granted.Count, points);
    }

    public async Task<long?> ClaimFittingAsync(long characterId, int fittingId, CancellationToken cancellationToken)
    {
        if (savedFittings is null || characterId <= 0) return null;
        var draft = await FittingDraftAsync(fittingId, cancellationToken);
        if (draft is null) return null;
        var ids = await savedFittings.SaveManyAsync(FittingOwnerScope.Character, characterId,
            [draft], CharacterFittingLimit, Py.FileTimeFromUnixMs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), cancellationToken);
        return ids?.Single();
    }

    private async Task<FittingDraft?> FittingDraftAsync(int fittingId, CancellationToken cancellationToken)
    {
        if (gameStoreCache is null || fittingId <= 0) return null;
        await gameStoreCache.LoadAsync(FittingsTable, cancellationToken);
        if (gameStoreCache.Read(FittingsTable, "/").Data is not JsonObject root ||
            FindFitting(root, fittingId) is not { } sourceFit)
            return null;

        var shipType = await itemTypes.GetAsync(sourceFit.ShipTypeId, cancellationToken);
        if (shipType?.CategoryId is not (6 or 65) || string.IsNullOrWhiteSpace(sourceFit.Name) ||
            sourceFit.Name.Contains("@@", StringComparison.Ordinal) ||
            sourceFit.Description.Contains("@@", StringComparison.Ordinal) || sourceFit.FitData.Count == 0)
            return null;
        foreach (var entry in sourceFit.FitData)
        {
            if (entry.TypeId <= 0 || entry.FlagId <= 0 || entry.Quantity <= 0 ||
                !Slots.IsSlotFlag(entry.FlagId) && entry.FlagId is not (CargoHoldFlag or DroneBayFlag or FighterBayFlag) ||
                !await TypeExistsAsync(entry.TypeId, cancellationToken))
                return null;
        }

        return new FittingDraft(sourceFit.ShipTypeId, sourceFit.Name, sourceFit.Description,
            [.. sourceFit.FitData.Select(entry => new Eve.Fitting.FittingItem(entry.TypeId, entry.FlagId, entry.Quantity))]);
    }

    internal static async ValueTask<ShipFittingInfo?> ShipFittingInfoFromStoreAsync(
        GameStoreCache cache, long fittingId, CancellationToken cancellationToken)
    {
        if (fittingId <= 0 || fittingId > int.MaxValue) return null;
        await cache.LoadAsync(FittingsTable, cancellationToken);
        return cache.Read(FittingsTable, "/").Data is JsonObject root
            ? ShipFittingInfoFromRoot(root, fittingId)
            : null;
    }

    internal static ShipFittingInfo? ShipFittingInfoFromRoot(JsonObject root, long fittingId)
    {
        if (fittingId <= 0 || fittingId > int.MaxValue ||
            FindFitting(root, (int)fittingId) is not { } fitting)
            return null;
        return new ShipFittingInfo(
            fitting.NameLabel ?? fitting.Name,
            fitting.Icon ?? "res:/UI/Texture/classes/Fitting/tabFittings.png",
            fitting.ShipTypeId,
            fitting.Insurance ?? PyNone.Instance);
    }

    private static SavedFitting? FindFitting(JsonObject root, int fittingId)
    {
        if (root["owners"] is not JsonObject owners) return null;
        foreach (var (ownerId, owner) in owners
                     .Select(pair => (OwnerId: ParseLong(pair.Key), Record: pair.Value as JsonObject))
                     .Where(pair => pair.OwnerId > 0 && pair.Record is not null)
                     .OrderBy(pair => pair.OwnerId))
        {
            if (owner!["fittings"] is not JsonObject fittings ||
                fittings[fittingId.ToString(CultureInfo.InvariantCulture)] is not JsonObject fitting)
                continue;
            var fitData = ParseFitData(fitting["fitData"]);
            var name = Text(fitting["name"]).Trim();
            if (ReadInt(fitting["fittingID"], fittingId) != fittingId || ReadInt(fitting["shipTypeID"]) <= 0 ||
                name.Length == 0 || fitData is null || fitData.Count == 0)
                continue;
            var nameLabel = FirstText(fitting, "nameLabel", "labelPath", "localizationLabel");
            var icon = FirstText(fitting, "icon", "iconPath", "texturePath");
            var insurance = FirstText(fitting, "insurance", "insuranceType", "insuranceTypeName");
            return new SavedFitting(
                ReadInt(fitting["shipTypeID"]), name[..Math.Min(50, name.Length)],
                Text(fitting["description"])[..Math.Min(500, Text(fitting["description"]).Length)], fitData,
                nameLabel.Length == 0 ? null : nameLabel,
                icon.Length == 0 ? null : icon,
                insurance.Length == 0 ? PyNone.Instance : new PyStr(insurance));
        }
        return null;
    }

    private static IReadOnlyList<SavedFitItem>? ParseFitData(JsonNode? node)
    {
        if (node is not JsonArray rows) return null;
        var result = new List<SavedFitItem>(rows.Count);
        foreach (var row in rows)
        {
            if (row is not JsonArray values || values.Count < 3) return null;
            result.Add(new SavedFitItem(ReadInt(values[0]), ReadInt(values[1]), ReadInt(values[2])));
        }
        return result;
    }

    private static int ReadInt(JsonNode? node, int fallback = 0)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out var integer)) return integer;
            if (value.TryGetValue<long>(out var large) && large is >= int.MinValue and <= int.MaxValue) return (int)large;
            if (value.TryGetValue<string>(out var text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer)) return integer;
        }
        return fallback;
    }

    private static long ParseLong(string text) =>
        long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text)
        ? text
        : node?.ToString() ?? string.Empty;

    private static string FirstText(JsonObject value, string first, string second, string third)
    {
        var text = Text(value[first]).Trim();
        if (text.Length > 0) return text;
        text = Text(value[second]).Trim();
        return text.Length > 0 ? text : Text(value[third]).Trim();
    }

    private sealed record SavedFitItem(int TypeId, int FlagId, int Quantity);

    private sealed record SavedFitting(
        int ShipTypeId, string Name, string Description, IReadOnlyList<SavedFitItem> FitData,
        string? NameLabel = null, string? Icon = null, PyValue? Insurance = null)
    {
        public JsonArray ToJsonArray() => new([.. FitData.Select(item => (JsonNode?)new JsonArray(item.TypeId, item.FlagId, item.Quantity))]);
    }

    private static CrateItem ToCrateItem(Item item, ItemType type) =>
        new(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.Flag, item.Quantity,
            item.Singleton, type.GroupId, type.CategoryId, item.CustomName, item.CustomInfo);
}
