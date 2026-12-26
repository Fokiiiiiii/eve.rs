using System.Text.Json;
using Npgsql;

namespace Eve.Services.Space;

public sealed record ControlTowerFuelDeadline(long CorporationId, string TowerName, long? ExpiresMs);

public sealed partial class SpaceContainers
{
    /// <summary>Reads the saved calendar option and fuel deadline under the tower lock.</summary>
    public async Task<ControlTowerFuelDeadline?> ReadControlTowerFuelDeadlineAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long towerId, long? completedJobId, CancellationToken ct)
    {
        if (_deployed is null || _scheduler is null ||
            await _deployed.LockAndGetAsync(connection, transaction, towerId, ct) is not { Kind: ControlTowerKind, CorporationId: > 0 } tower)
            return null;
        var unset = new ControlTowerFuelDeadline(tower.CorporationId, tower.Name, null);
        if (await _deployed.TowerStateAsync(connection, transaction, towerId, ct) != TowerOnline)
            return unset;

        var raw = await _deployed.TowerConfigurationAsync(connection, transaction, towerId, ct);
        if (raw is null || JsonSerializer.Deserialize<PosMgrTowerConfiguration>(raw, PosMgrJson)?.Notifications.ShowInCalendar != true)
            return unset;
        var fuelJob = await _scheduler.FindAsync(connection, transaction, ControlTowerFuelJob, $"tower:{towerId}", ct, completedJobId,
            preferPending: true);
        if (fuelJob is null)
            return unset;

        await _statics.EnsureTypesAsync([tower.TypeId], ct);
        var type = _statics.Type(tower.TypeId) ?? throw new InvalidOperationException("The control tower type is missing.");
        var resources = await ReadTowerResourcesAsync(connection, transaction, tower.SolarSystemId, type, ct)
            ?? throw new InvalidOperationException("The control tower fuel requirements are missing.");
        var stacks = await _items.InContainerAsync(connection, transaction, towerId, ct);
        var fuel = stacks.Where(item => item.TypeId == resources.FuelTypeId).Sum(item => (decimal)item.Quantity);
        var charters = stacks.Where(item => item.TypeId == resources.CharterTypeId).Sum(item => (decimal)item.Quantity);
        var deadline = FuelExhaustionMs(fuelJob.RunAtMs, resources.PeriodMs, fuel, resources.FuelQuantity,
            charters, resources.CharterRequired ? resources.CharterQuantity : 0,
            resources.CharterAvailable, resources.FuelTypeId == resources.CharterTypeId);
        return unset with { ExpiresMs = deadline };
    }

    internal static long? FuelExhaustionMs(long nextFuelMs, long periodMs, decimal fuel, long fuelPerPeriod,
        decimal charters, long chartersPerPeriod, bool charterAvailable, bool sharedResource)
    {
        // The currently paid period ends at nextFuelMs. Each full future payment buys one period.
        var cycles = decimal.Floor(fuel / fuelPerPeriod);
        if (!charterAvailable)
            cycles = 0;
        else if (chartersPerPeriod > 0)
            cycles = sharedResource
                ? decimal.Floor(fuel / ((decimal)fuelPerPeriod + chartersPerPeriod))
                : Math.Min(cycles, decimal.Floor(charters / chartersPerPeriod));

        var maxMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
        return nextFuelMs <= maxMs && cycles <= (maxMs - nextFuelMs) / periodMs
            ? nextFuelMs + (long)cycles * periodMs : null;
    }
}
