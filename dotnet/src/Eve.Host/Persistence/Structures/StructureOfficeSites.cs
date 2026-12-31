using Eve.Scheduler;
using Eve.Services.Corporations;
using Eve.Structures;
using Npgsql;

namespace Eve.Host;

/// <summary>

/// structure records and the profile directory that the structure services use.
/// </summary>
internal sealed class StructureOfficeSites(
    NpgsqlDataSource source,
    StructureStore structures,
    PersistenceStructureDirectoryReadModel directory,
    PersistenceStructureAssetSafetyReadModel assetSafety,
    DurableScheduler scheduler) : IStructureOffices
{
    public async Task<StructureOfficeSite?> ReadAsync(long structureId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        if (await structures.GetAsync(connection, null, structureId, false, cancellationToken) is not { } record || record.OwnerCorporationId <= 0)
            return null;
        return new StructureOfficeSite(structureId, record.TypeId, record.SolarSystemId, record.OwnerCorporationId, record.Snapshot.DestroyedMs > 0, record.Name);
    }

    public async Task<bool> MayRentAsync(long characterId, long structureId, CancellationToken cancellationToken) =>
        await directory.CharacterHasServiceAsync(characterId, structureId, StructureServiceIds.Offices, cancellationToken);

    public async Task<(decimal Amount, long? GroupId)> RentForAsync(long characterId, long structureId, CancellationToken cancellationToken) =>
        await directory.CharacterOfficeRentAsync(characterId, structureId, cancellationToken);

    public async Task<decimal?> RenewalRentAsync(long structureId, long corporationId, long? rentGroupId, CancellationToken cancellationToken) =>
        await directory.RenewalRentAsync(structureId, corporationId, rentGroupId, cancellationToken);

    public Task<bool> MoveOfficeToSafetyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, StructureOfficeSite site, long corporationId,
        CancellationToken cancellationToken) =>
        assetSafety.CreateCorporationOfficeWrapAsync(connection, transaction, site.StructureId, site.SolarSystemId, corporationId, cancellationToken);

    public async Task ScheduleRentDueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long officeId, long dueAtMs,
        CancellationToken cancellationToken)
    {
        await scheduler.ScheduleAsync(connection, transaction,
            new JobSpec(StructureOfficeRentDue.JobKind, dueAtMs) { Key = "office:" + officeId, Payload = new { OfficeId = officeId } }, cancellationToken);
    }
}
