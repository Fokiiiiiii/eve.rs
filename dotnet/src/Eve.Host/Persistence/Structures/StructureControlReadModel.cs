using System.Data;
using Eve.Dogma;
using Eve.Fitting;
using Eve.Inventory;
using Eve.Services;
using Eve.Services.Inventory;
using Eve.Ships;
using Eve.Structures;
using Eve.Universe;
using Npgsql;

namespace Eve.Host;

/// <summary>Read-only control views over the existing structure, pilot, inventory and fitting authorities.</summary>
public sealed class StructureControlReadModel(
    NpgsqlDataSource source, StructureStore structures, StructurePilotStore pilots,
    PgItemStore items, PgModuleStateStore modules, DogmaStatic statics,
    Func<long, long, long, CancellationToken, ValueTask<bool>> hasSetting,
    SolarSystemCatalog? systems = null)
{
    private const int HiSecModifier = 2355, LowSecModifier = 2356, NullSecModifier = 2357, SecurityModifier = 2358;

    public async ValueTask<ControlledStructureInventory?> InventoryAsync(
        ClientSession session, long structureId, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character
            || await ReadAsync(session, character, structureId, cancellationToken) is not { } read)
            return null;
        await statics.EnsureTypesAsync([read.Record.TypeId, .. read.Contents.Select(item => item.TypeId)], cancellationToken);
        return IsStructure(read.Record.TypeId)
            ? new ControlledStructureInventory(ItemOf(read.Record), read.Contents)
            : null;
    }

    public ValueTask<ShipSnapshot?> DogmaAsync(
        ClientSession session, ShipSnapshot personal, CancellationToken cancellationToken) =>
        ReadDogmaAsync(session, personal, false, cancellationToken);

    internal ValueTask<ShipSnapshot?> ServiceFittingDogmaAsync(
        ClientSession session, ShipSnapshot personal, CancellationToken cancellationToken) =>
        ReadDogmaAsync(session, personal, true, cancellationToken);

    internal async ValueTask<bool> CanManageDockedServicesAsync(ClientSession session, long structureId, CancellationToken cancellationToken) =>
        session.CharacterId is { } character
        && await ReadAsync(session, character, structureId, cancellationToken, allowDockedServices: true) is not null;

    private async ValueTask<ShipSnapshot?> ReadDogmaAsync(
        ClientSession session, ShipSnapshot personal, bool allowDockedServices, CancellationToken cancellationToken)
    {
        if (session.CharacterId is not { } character || personal.Character.Id != character
            || session.GetInt("structureid") is not { } structureId
            || await ReadAsync(session, character, structureId, cancellationToken, allowDockedServices) is not { } read)
            return null;
        var slots = read.Contents.Where(item => Slots.IsSlotFlag(item.Flag)).OrderBy(item => item.Flag).ThenBy(item => item.Id).ToArray();
        var mutations = await items.Mutations.GetManyAsync(slots.Select(item => item.Id).ToArray(), cancellationToken);
        await statics.EnsureTypesAsync(
            [read.Record.TypeId, personal.Character.TypeId, .. slots.Select(item => item.TypeId),
             .. mutations.Values.Select(mutation => mutation.SourceTypeId), .. personal.Skills.Select(skill => skill.TypeId)], cancellationToken);
        if (!IsStructure(read.Record.TypeId) || statics.CategoryId("Charge") is not { } chargeCategory
            || slots.Any(item => statics.Type(item.TypeId) is null))
            return null;
        var fitted = slots.Where(item => statics.Type(item.TypeId)!.CategoryId != chargeCategory).ToArray();
        var charges = slots.Where(item => statics.Type(item.TypeId)!.CategoryId == chargeCategory).ToArray();
        var states = await modules.StatesAsync(fitted.Select(item => item.Id), cancellationToken);
        var conditions = await modules.ModuleConditionsAsync(fitted.Select(item => item.Id), cancellationToken);
        var ship = ItemOf(read.Record);
        var world = new DogmaWorld(statics, character, structureId, structureId);
        world.Add(new DogmaItem(character, personal.Character.TypeId, character, structureId, ShipSnapshot.PilotFlag, ItemState.Online));
        foreach (var attribute in ShipSnapshot.LearningAttributes)
            world.SetValue(character, attribute, personal.World.Get(character, attribute));
        world.Add(ItemDogma.Of(ship, character, ship.LocationId, ship.Flag));
        var securityAttribute = systems?.Get(read.Record.SolarSystemId) is { } system
            ? Security.ClassFromLevel(system.Security) switch
            {
                SecurityClass.ZeroSec => NullSecModifier,
                SecurityClass.LowSec => LowSecModifier,
                _ => HiSecModifier,
            }
            : (int?)null;
        foreach (var module in fitted)
        {
            world.Add(ItemDogma.Of(module, character, structureId, module.Flag, states[module.Id], mutations.GetValueOrDefault(module.Id)));
            if (securityAttribute is { } attribute && Slots.FamilyOfFlag(module.Flag) == SlotFamily.Rig
                && statics.Type(module.TypeId)!.Attributes is { } attributes && attributes.ContainsKey(SecurityModifier)
                && attributes.TryGetValue(attribute, out var multiplier))
                world.SetValue(module.Id, SecurityModifier, multiplier);
        }
        foreach (var charge in charges)
        {
            world.Add(ItemDogma.Of(charge, character, structureId, charge.Flag, mutation: mutations.GetValueOrDefault(charge.Id)));
            world.SetValue(charge.Id, ShipSnapshot.QuantityCharge, charge.Quantity);
        }
        foreach (var skill in personal.Skills)
            if ((statics.Type(skill.TypeId)?.Name is "Structure Doomsday Operation"
                    or "Structure Electronic Systems"
                    or "Structure Engineering Systems"
                    or "Structure Missile Systems")
                && personal.World.Item(ShipSnapshot.SkillItemId(character, skill.TypeId)) is { } item)
                world.Add(new DogmaItem(item.Id, item.TypeId, item.OwnerId, item.LocationId, item.FlagId, item.State,
                    item.ActiveEffectIds?.ToHashSet(), item.BaseTypeId, item.OwnValues));
        return new ShipSnapshot
        {
            Character = personal.Character, Ship = ship, Fitted = fitted, Charges = charges,
            Skills = personal.Skills, World = world, ModuleConditions = conditions,
            Condition = await modules.ShipConditionAsync(structureId, cancellationToken),
        };
    }

public async Task<long?> ControlLeaseGenerationAsync(
        ClientSession session, long structureId, CancellationToken cancellationToken)
    {
        if (session.SessionId <= 0 || structureId <= 0
            || session.CharacterId is not { } character)
            return null;

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        var pilot = await pilots.GetBySessionAsync(connection, null, session.SessionId, cancellationToken);
        return pilot is not null
            && pilot.CharacterId == character
            && pilot.StructureId == structureId
            && pilot.SessionId == session.SessionId
                ? pilot.Version
                : null;
    }

    public async Task<IReadOnlyDictionary<long, (long OwnerCorporationId, int TypeId, long AllianceId)>> DamageTargetCorporationsOfAsync(
        IEnumerable<long> structureIds, int solarSystemId, CancellationToken cancellationToken)
    {
        if (solarSystemId <= 0)
            return new Dictionary<long, (long OwnerCorporationId, int TypeId, long AllianceId)>();
        var requested = structureIds.Where(id => id > 0).ToHashSet();
        if (requested.Count == 0)
            return new Dictionary<long, (long OwnerCorporationId, int TypeId, long AllianceId)>();

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var records = await structures.ListInSystemAsync(connection, transaction, solarSystemId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return records
            .Where(record => requested.Contains(record.Snapshot.StructureId)
                && record.Snapshot.DestroyedMs == 0
                && record.OwnerCorporationId > 0)
            .ToDictionary(
                record => record.Snapshot.StructureId,
                record => (OwnerCorporationId: record.OwnerCorporationId, TypeId: record.TypeId, AllianceId: record.AllianceId));
    }

    private bool IsStructure(int typeId) =>
        statics.CategoryId("Structure") is { } category && statics.Type(typeId)?.CategoryId == category;

    internal static Item ItemOf(StructureRecord record) =>
        new(record.Snapshot.StructureId, record.TypeId, record.OwnerCorporationId, record.SolarSystemId, 0, 1, true, record.Name);

    private async Task<(StructureRecord Record, IReadOnlyList<Item> Contents)?> ReadAsync(
        ClientSession session, long character, long structureId, CancellationToken cancellationToken, bool allowDockedServices = false)
    {
        var controlling = session.GetInt("shipid") == structureId;
        if (session.SessionId <= 0 || structureId <= 0 || session.GetInt("structureid") != structureId
            || !controlling && (!allowDockedServices || session.DockedLocationId != structureId
                || ((session.GetInt("corprole") ?? 0) & Eve.Corporations.CorporationRoles.StationManager) == 0))
            return null;
        if (!await hasSetting(character, structureId, StructureControlBackend.DefenseCanControlStructure, cancellationToken))
            return null;
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        if (controlling)
        {
            var pilot = await pilots.GetBySessionAsync(connection, transaction, session.SessionId, cancellationToken);
            if (pilot is null || pilot.CharacterId != character || pilot.StructureId != structureId || pilot.SessionId != session.SessionId)
                return null;
        }
        var record = await structures.GetAsync(connection, transaction, structureId, false, cancellationToken);
        if (record is null || record.Snapshot.DestroyedMs != 0 || record.OwnerCorporationId <= 0 || record.SolarSystemId <= 0
            || !controlling && session.GetInt("corpid") != record.OwnerCorporationId)
            return null;
        var contents = await items.InContainerAsync(connection, transaction, structureId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (record, contents.Where(item => item.OwnerId == record.OwnerCorporationId).ToArray());
    }
}
