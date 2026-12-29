using Eve.Dogma;
using Eve.Inventory;
using Eve.Ships;
using Eve.Structures;
using Npgsql;

namespace Eve.Host.Persistence.Structures;

/// <summary>


/// the wrap did not take (a FLEX hull, a wormhole or Pochven system, a refused wrap), and the Quantum Core move into one Abandoned Container at the structure's position.

/// </summary>
public sealed class StructureDestructionLootAuthority(
    PgItemStore items,
    PgSpaceItemStore spaceItems,
    DogmaStatic statics,
    Func<NpgsqlConnection, NpgsqlTransaction, long, long, long, bool, CancellationToken, Task<Eve.Services.Core.AssetSafetyActionState>> wrapOwner)
{
    /// <summary>
    /// The asset safety wrap of a destruction over a read model that the composition creates later than the timers: the model is read when the destruction runs

    /// </summary>
    public static Func<NpgsqlConnection, NpgsqlTransaction, long, long, long, bool, CancellationToken, Task<Eve.Services.Core.AssetSafetyActionState>> WrapWith(
        Func<PersistenceStructureAssetSafetyReadModel> readModel) =>
        (connection, transaction, structureId, solarSystemId, ownerId, corporation, token) =>
            readModel().WrapDestroyedOwnerAsync(connection, transaction, structureId, solarSystemId, ownerId, corporation, token);

    private const int QuantumCoreTypeAttributeId = 3101;
    private const long NeverExpires = long.MaxValue;


    private const long CharacterOwnerMin = 140_000_000;
    private const long CharacterOwnerMaxExclusive = 200_000_000;

    public async Task<StructureUnanchorDrop?> CompleteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        StructureRecord structure,
        CancellationToken cancellationToken = default)
    {
        var structureId = structure.Snapshot.StructureId;
        if (structureId <= 0 || structure.TypeId <= 0 || structure.SolarSystemId <= 0 ||
            structure.OwnerCorporationId <= 0 ||
            !double.IsFinite(structure.X) || !double.IsFinite(structure.Y) || !double.IsFinite(structure.Z))
        {
            throw new InvalidOperationException($"Structure {structureId} has invalid destruction loot data.");
        }

        long coreTypeId = 0;
        if (structure.Snapshot.CoreInstalled)
        {
            var hullType = statics.Type(structure.TypeId)
                ?? throw new InvalidOperationException($"SDE type {structure.TypeId} for structure {structureId} is missing.");
            if (!hullType.Attributes.TryGetValue(QuantumCoreTypeAttributeId, out var value) ||
                !double.IsFinite(value) || value <= 0 || value > int.MaxValue || value != Math.Truncate(value))
            {
                throw new InvalidOperationException(
                    $"SDE type {structure.TypeId} has no valid Quantum Core type attribute ({QuantumCoreTypeAttributeId}).");
            }
            coreTypeId = (long)value;
        }


        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        foreach (var rig in await LockedAtStructureAsync(connection, transaction, structureId, IsRigFlag, cancellationToken))
        {
            await items.DeleteAsync(connection, transaction, rig.Id, cancellationToken);
        }

        var contents = await items.InContainerAsync(connection, transaction, structureId, cancellationToken);
        var hadCore = coreTypeId > 0 && contents.Any(item =>
            item.Flag == ItemFlags.StructureDeed && item.TypeId == coreTypeId && item.Singleton && item.Quantity == 1);

        if (structure.Snapshot.Upkeep != UpkeepState.Abandoned)
            await WrapOwnersAsync(connection, transaction, structure, contents, cancellationToken);

        return await DropAsync(connection, transaction, structure, hadCore ? 0 : coreTypeId, cancellationToken) is var containerId and > 0
            ? new StructureUnanchorDrop(0, containerId)
            : null;
    }

    /// <summary>Settles hub inventory and the surviving ledger contents in the same space container.</summary>
    public async Task<StructureUnanchorDrop?> CompleteSovereigntyHubAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StructureRecord structure,
        IReadOnlyList<(int TypeId, long Quantity)> recovered, CancellationToken cancellationToken)
    {
        await using var secureWrite = PgItemStore.AuthorizeServerSecureContainerItems(connection, transaction);
        return await DropAsync(connection, transaction, structure, 0, cancellationToken, recovered) is var containerId and > 0
            ? new StructureUnanchorDrop(0, containerId)
            : null;
    }

    /// <summary>
    /// The goods that other pilots and corporations keep at a structure that is unanchored: into asset safety as at a destruction, and into
    /// one container in space where there is no asset safety. Returns the container's id, 0 when nothing was left.
    /// </summary>
    public async Task<long> CompleteUnanchorAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StructureRecord structure,
        CancellationToken cancellationToken = default)
    {
        var contents = await items.InContainerAsync(connection, transaction, structure.Snapshot.StructureId, cancellationToken);
        await WrapOwnersAsync(connection, transaction, structure, contents, cancellationToken);
        return await DropAsync(connection, transaction, structure, 0, cancellationToken);
    }

    private async Task WrapOwnersAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StructureRecord structure,
        IReadOnlyList<Item> contents, CancellationToken cancellationToken)
    {
        foreach (var owner in contents.Select(item => item.OwnerId).Where(owner => owner > 0).Distinct().OrderBy(owner => owner))
        {
            var corporation = owner < CharacterOwnerMin || owner >= CharacterOwnerMaxExclusive;
            // the wrap's state does not decide the loot: whatever it left at the structure is looted below
            await wrapOwner(connection, transaction, structure.Snapshot.StructureId, structure.SolarSystemId, owner, corporation, cancellationToken);
        }

    }

    /// <summary>Puts what is still at the structure, and its core when <paramref name="createCoreTypeId"/> is set, into one container in space.</summary>
    private async Task<long> DropAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StructureRecord structure,
        long createCoreTypeId, CancellationToken cancellationToken, IReadOnlyList<(int TypeId, long Quantity)>? recovered = null)
    {
        var structureId = structure.Snapshot.StructureId;
        var loot = await LockedAtStructureAsync(connection, transaction, structureId, _ => true, cancellationToken);
        if (loot.Count == 0 && createCoreTypeId <= 0 && recovered is not { Count: > 0 })
        {
            return 0;
        }

        await statics.EnsureTypesAsync([StructureDestructionLoot.ContainerTypeId], cancellationToken);
        var containerType = statics.Type(StructureDestructionLoot.ContainerTypeId)
            ?? throw new InvalidOperationException($"SDE type {StructureDestructionLoot.ContainerTypeId} for destruction loot is missing.");
        var name = string.IsNullOrWhiteSpace(structure.Name) ? $"Structure {structureId}" : structure.Name;
        var position = new[] { structure.X, structure.Y, structure.Z };
        var direction = new[] { 0d, 0d, 0d };
        var containerId = await items.CreateAsync(connection, transaction,
            new NewItem(StructureDestructionLoot.ContainerTypeId, structure.OwnerCorporationId, structure.SolarSystemId, 0,
                Quantity: 1, Singleton: true, CustomName: $"{name} Destruction Loot",
                CustomInfo: StructureDestructionLoot.ContainerMarker(structureId)),
            cancellationToken);
        await spaceItems.SaveAsync(connection, transaction,
            StructureUnanchorDropAuthority.InSpace(containerId, structure, containerType, position, direction), cancellationToken);

        foreach (var item in loot)
        {
            await items.RelocateAsync(connection, transaction, item.Id, containerId, ItemFlags.Hangar, cancellationToken, keepLock: false);
        }
        foreach (var (typeId, quantity) in recovered ?? [])
        {
            await items.CreateAsync(connection, transaction,
                new NewItem(typeId, structure.OwnerCorporationId, containerId, ItemFlags.Hangar, Quantity: quantity), cancellationToken);
        }
        if (createCoreTypeId > 0)
        {
            await items.CreateAsync(connection, transaction,
                new NewItem((int)createCoreTypeId, structure.OwnerCorporationId, containerId, ItemFlags.Hangar,
                    Quantity: 1, Singleton: true, CustomName: statics.Type((int)createCoreTypeId)?.Name ?? $"Type {createCoreTypeId}"),
                cancellationToken);
        }
        return containerId;
    }

    /// <summary>The items still at the structure that match, each locked and checked to be there.</summary>
    private async Task<List<Item>> LockedAtStructureAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId,
        Func<int, bool> match, CancellationToken cancellationToken)
    {
        var found = new List<Item>();
        foreach (var candidate in (await items.InContainerAsync(connection, transaction, structureId, cancellationToken)).OrderBy(item => item.Id))
        {
            var item = await items.LockAndGetAsync(connection, transaction, candidate.Id, cancellationToken);
            if (item is not null && item.LocationId == structureId && match(item.Flag))
            {
                found.Add(item);
            }
        }
        return found;
    }

    private static bool IsRigFlag(int flag) => flag is >= 92 and <= 99;
}
