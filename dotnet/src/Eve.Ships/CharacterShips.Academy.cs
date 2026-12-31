using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Npgsql;

namespace Eve.Ships;

public sealed record AcademyItem(int TypeId, int Amount);
public sealed record AcademyFitRow(int TypeId, int Flag, int Quantity);

public sealed record AcademyOffer(int FittingId, int ShipTypeId, bool ShouldOnlineModules,
    AcademyItem[] Modules, AcademyItem[] Cargo)
{
    // academyships/common/fit_layout.py:23-45. Each rack preserves the fitting's module order.
    internal IReadOnlyList<AcademyFitRow>? Layout(DogmaStatic statics)
    {
        if (FittingId <= 0 || !statics.IsAcademyType(ShipTypeId) ||
            statics.Type(ShipTypeId) is not { CategoryId: 6 } hull || Modules.Length == 0)
            return null;

        var rows = new List<AcademyFitRow>();
        var drones = new List<AcademyFitRow>();
        var counts = new Dictionary<SlotFamily, int>();
        foreach (var entry in Modules)
        {
            if (entry.Amount <= 0 || statics.Type(entry.TypeId) is not { } type)
                return null;
            if (type.CategoryId == 18)
            {
                drones.Add(new(entry.TypeId, ItemFlags.DroneBay, entry.Amount));
                continue;
            }
            if (type.CategoryId != 7 || Slots.FamilyOfType(type) is not { } family)
                return null;
            var attribute = family switch
            {
                SlotFamily.High => Slots.HighSlots,
                SlotFamily.Medium => Slots.MediumSlots,
                SlotFamily.Low => Slots.LowSlots,
                SlotFamily.Rig => Slots.RigSlots,
                _ => 0,
            };
            var offset = counts.GetValueOrDefault(family);
            if (attribute == 0 || entry.Amount > Slots.FlagsPerFamily - offset ||
                offset + entry.Amount > hull.Attributes.GetValueOrDefault(attribute))
                return null;
            for (var index = 0; index < entry.Amount; index++)
                rows.Add(new(entry.TypeId, Slots.FirstFlag(family) + offset + index, 1));
            counts[family] = offset + entry.Amount;
        }

        rows = [.. rows.OrderBy(row => Slots.FamilyOfFlag(row.Flag) switch
        {
            SlotFamily.High => 0,
            SlotFamily.Medium => 1,
            SlotFamily.Low => 2,
            _ => 3,
        }), .. drones];
        foreach (var entry in Cargo)
        {
            if (entry.Amount <= 0 || statics.Type(entry.TypeId) is null)
                return null;
            rows.Add(new(entry.TypeId, ItemFlags.Cargo, entry.Amount));
        }
        return rows;
    }
}

public sealed record AcademyChange(Item? Active, IReadOnlyList<ItemChanged> Granted,
    IReadOnlyList<ItemChanged> Recovered, string? Error = null)
{
    internal static AcademyChange Failed(string key = "grant_failed") => new(null, [], [], key);
}

public sealed partial class CharacterShips
{
    public async Task<AcademyLoan?> AcademyLoanAsync(long characterId, CancellationToken token, long[]? stations = null)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        return (await AcademyLoansAsync(connection, null, characterId, stations, token)).FirstOrDefault();
    }

    private async Task<IReadOnlyList<AcademyLoan>> AcademyLoansAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, long characterId, long[]? stations, CancellationToken token)
    {
        // academyships/common/identity.py: only ships from type list 992 can be hangar loans.
        await statics.EnsureTypesAsync(statics.AcademyTypeIds, token);
        var hulls = statics.AcademyTypeIds.Where(id => statics.Type(id)?.CategoryId == 6).ToArray();
        return await items.AcademyLoansAsync(connection, transaction, characterId, hulls, stations ?? [], token);
    }

    public async Task<AcademyChange> ChangeAcademyShipAsync(long characterId, long stationId, long currentShipId,
        AcademyOffer? offer, CancellationToken token, long[]? stations = null)
    {
        IReadOnlyList<AcademyFitRow>? layout = null;
        if (offer is not null)
        {
            await statics.EnsureTypesAsync(offer.Modules.Concat(offer.Cargo).Select(i => i.TypeId).Append(offer.ShipTypeId), token);
            layout = offer.Layout(statics);
            if (layout is null)
                return AcademyChange.Failed();
        }

        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockAsync(connection, transaction, characterId, token);
        if (await characters.LockAndGetAsync(connection, transaction, characterId, token) is not { IsDeleted: false } pilot ||
            pilot.ShipId != currentShipId)
            return AcademyChange.Failed();

        var previous = await AcademyLoansAsync(connection, transaction, characterId, stations, token);
        if (previous.Count == 0 && offer is null)
            return AcademyChange.Failed("no_ship_to_return");

        var granted = new List<ItemChanged>();
        var recovered = new List<ItemChanged>();
        Item? active = null;
        if (offer is not null || previous.Any(loan => loan.ShipId == currentShipId))
        {
            if (stationId <= 0 || pilot.StationId != stationId || pilot.StructureId is > 0 ||
                await items.LockAndGetAsync(connection, transaction, currentShipId, token) is not
                    { Singleton: true, Flag: ItemFlags.Hangar } current ||
                current.OwnerId != characterId || current.LocationId != stationId)
                return AcademyChange.Failed();

            await statics.EnsureTypesAsync([current.TypeId, CapsuleTypeId], token);
            if (offer is not null)
            {
                var hullId = await items.CreateAsync(connection, transaction,
                    new NewItem(offer.ShipTypeId, characterId, stationId, ItemFlags.Hangar, Singleton: true), token);
                active = new Item(hullId, offer.ShipTypeId, characterId, stationId, ItemFlags.Hangar, 1, true, null);
                granted.Add(new(active, 0, 0, 0));
                foreach (var row in layout!)
                {
                    var fitted = Slots.IsSlotFlag(row.Flag);
                    var id = await items.CreateAsync(connection, transaction,
                        new NewItem(row.TypeId, characterId, hullId, row.Flag, row.Quantity, fitted), token);
                    if (fitted && offer.ShouldOnlineModules)
                        await modules.SetAsync(connection, transaction, id, ItemState.Online, token);
                    granted.Add(new(new Item(id, row.TypeId, characterId, hullId, row.Flag, row.Quantity, fitted, null), 0, 0, 0));
                }
                var capsule = statics.Type(current.TypeId)?.GroupId == 29 ? current : null;
                await SelectDockedShipAsync(connection, transaction, characterId, stationId, hullId, currentShipId, capsule, token);
                if (capsule is not null)
                    recovered.Add(Removed(capsule));
            }
            else
            {
                var result = await SelectCapsuleAsync(connection, transaction, characterId, stationId, currentShipId, token);
                if (result.Capsule is null)
                    return AcademyChange.Failed();
                active = result.Capsule;
                if (result.Created)
                    granted.Add(new(active, 0, 0, 0));
            }
        }

        foreach (var loan in previous)
        {
            var old = await items.LockAndGetAsync(connection, transaction, loan.ShipId, token);
            if (old is not { Flag: ItemFlags.Hangar, Singleton: true } || old.OwnerId != characterId ||
                !statics.IsAcademyType(old.TypeId) || statics.Type(old.TypeId)?.CategoryId != 6 ||
                old.BlueprintLocked || await items.IsInCustodyAsync(connection, transaction, old, token))
                return AcademyChange.Failed();
            var contents = await items.LockContainerAsync(connection, transaction, old.Id, token);
            await statics.EnsureTypesAsync(contents.Select(i => i.TypeId).Append(old.TypeId), token);
            // academyShipRuntime.js:328-355 returns personal items before removing the loan and its contents.
            foreach (var item in contents.OrderBy(item => statics.IsAcademyType(item.TypeId)))
            {
                if (item.BlueprintLocked || item.Flag == ItemFlags.RaffleEscrow || item.OwnerId != characterId)
                    return AcademyChange.Failed();
                if (Slots.IsSlotFlag(item.Flag))
                {
                    await modules.SetAsync(connection, transaction, item.Id, ItemState.Offline, token);
                    await modules.RemoveFromWeaponBanksAsync(connection, transaction, old.Id, item.Id, token);
                }
                if (statics.IsAcademyType(item.TypeId))
                {
                    if (await items.CountInLocationAsync(connection, transaction, item.Id, token) != 0)
                        return AcademyChange.Failed();
                    await items.DeleteAsync(connection, transaction, item.Id, token);
                    recovered.Add(Removed(item));
                }
                else
                {
                    await items.MoveAsync(connection, transaction, item.Id, old.LocationId, ItemFlags.Hangar, token);
                    recovered.Add(new(item with { LocationId = old.LocationId, Flag = ItemFlags.Hangar },
                        item.LocationId, item.Flag, item.Quantity));
                }
            }
            await modules.SetShipConditionAsync(connection, transaction, old.Id, ShipCondition.Full, token);
            await items.DeleteAsync(connection, transaction, old.Id, token);
            recovered.Add(Removed(old));
        }
        if (offer is not null)
            await items.RegisterAcademyLoanAsync(connection, transaction, characterId, active!.Id, offer.FittingId, token);
        await transaction.CommitAsync(token);
        return new(active, granted, recovered);

        static ItemChanged Removed(Item item) =>
            new(item with { LocationId = JunkLocation }, item.LocationId, item.Flag, item.Quantity);
    }
}
