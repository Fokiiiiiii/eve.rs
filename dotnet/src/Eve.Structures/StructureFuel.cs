using Eve.Scheduler;
using Npgsql;

namespace Eve.Structures;

public static class StructureServiceIds
{
    public const int Docking = 1;
    public const int Fitting = 2;
    public const int Offices = 3;
    public const int Reprocessing = 4;
    public const int Market = 5;
    public const int Medical = 6;
    public const int Repair = 8;
    public const int Insurance = 9;
    public const int JumpClone = 10;
    public const int LoyaltyStore = 11;
    public const int MoonMining = 14;
    public const int JumpBridge = 15;
    public const int CynoBeacon = 16;
    public const int CynoJammer = 17;
    public const int AutoMoonMining = 18;
    public const int Industry = 20;
    public const int Manufacturing = 21;
    public const int ManufacturingBasic = 22;
    public const int ManufacturingCapital = 23;
    public const int ManufacturingSupercapital = 24;
    public const int Laboratory = 30;
    public const int LaboratoryResearchTime = 31;
    public const int LaboratoryResearchMaterial = 32;
    public const int LaboratoryCopying = 33;
    public const int LaboratoryInvention = 34;
    public const int Reactions = 40;
    public const int ReactionsComposite = 41;
    public const int ReactionsBiochemical = 42;
    public const int ReactionsHybrid = 43;

    public const int ServiceSlotFirst = 164;
    public const int ServiceSlotLast = 171;

    /// <summary>Client service routing by service module names in the pinned SDE.</summary>
    public static readonly IReadOnlyDictionary<string, int[]> ServicesByModuleTypeName = new Dictionary<string, int[]>(StringComparer.Ordinal)
    {
        ["Standup Market Hub I"] = [Market],
        ["Standup Cloning Center I"] = [Medical],
        ["Standup Reprocessing Facility I"] = [Reprocessing],
        ["Standup Research Lab I"] = [LaboratoryCopying, LaboratoryResearchMaterial, LaboratoryResearchTime],
        ["Standup Invention Lab I"] = [LaboratoryInvention],
        ["Standup Manufacturing Plant I"] = [ManufacturingBasic],
        ["Standup Capital Shipyard I"] = [ManufacturingCapital],
        ["Standup Supercapital Shipyard I"] = [ManufacturingSupercapital, ManufacturingCapital],
        ["Standup Hyasyoda Research Lab"] = [LaboratoryCopying, LaboratoryResearchMaterial, LaboratoryResearchTime],
        ["Standup Hybrid Reactor I"] = [ReactionsHybrid],
        ["Standup Composite Reactor I"] = [ReactionsComposite],
        ["Standup Biochemical Reactor I"] = [ReactionsBiochemical],
        ["Standup Moon Drill I"] = [MoonMining],
        ["Standup Conduit Generator I"] = [JumpBridge],
        ["Standup Cynosural Field Generator I"] = [CynoBeacon],
        ["Standup Cynosural System Jammer I"] = [CynoJammer],
        ["LP Store"] = [LoyaltyStore],
        ["Standup Metenox Moon Drill"] = [AutoMoonMining],
    };
}

/// <summary>Legacy service fuel rule used by non-module callers.</summary>
public sealed record ServiceFuelRule(int ServiceId, int FuelPerHour, int FuelToOnline);

/// <summary>Fuel values read from service-module dogma after applying its structure's SDE modifiers.</summary>
public sealed record StructureServiceModuleFuelRule(double FuelPerHour, double FuelToOnline);

/// <summary>Works out the fuel rule of a service id and a fitted service-module type.</summary>
public interface IServiceFuelRules
{
    ServiceFuelRule? RuleOf(int serviceId);

    StructureServiceModuleFuelRule? RuleOfModule(int moduleTypeId, int structureTypeId) => null;

    IReadOnlyList<int> ServicesOfModule(int moduleTypeId) => [];

    int? ModuleTypeOf(int serviceId) => null;
}

/// <summary>The fitting module-state table is the persisted source for the module's dogma state.</summary>
public interface IStructureServiceModuleStates
{
    Task SetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long moduleId, bool online, CancellationToken cancellationToken);
}

/// <summary>The final and prior inventory quantities changed by a fuel-bay take.</summary>
public sealed record StructureFuelItemChange(long ItemId, int TypeId, long OwnerId, long LocationId, int Flag, long Quantity, bool Singleton, long PreviousLocationId, int PreviousFlag, long PreviousQuantity);

/// <summary>The amount and item changes from a fuel-bay take in the caller's transaction.</summary>
public sealed record StructureFuelTake(long Taken, IReadOnlyList<StructureFuelItemChange> Changes);

/// <summary>The fuel bay of a structure: the fuel blocks in it (inventory items at the structure, flag 172). The Host implements it over the item store.</summary>
public interface IStructureFuelBay
{
    Task<long> QuantityAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long structureId, CancellationToken cancellationToken);

    /// <summary>Takes the requested fuel in the caller's transaction; when partial takes are allowed, returns the available amount and exact item deltas.</summary>
    Task<StructureFuelTake> TakeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, long quantity, bool allowPartial, CancellationToken cancellationToken);

    /// <summary>Selects the amount to take once, from the stock locked in the caller's transaction.</summary>
    Task<StructureFuelTake> TakeSelectedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId,
        Func<long, long> selectQuantity, CancellationToken cancellationToken, double dailyFuel = 0);
}

public enum ServiceOnlineOutcome
{
    Online,
    NoStructure,
    UnknownService,
    NotEnoughFuel,
    Disabled,
}

public enum StructureServiceModuleOutcome
{
    Changed,
    Unchanged,
    NoStructure,
    UnknownService,
    NotEnoughFuel,
    Disabled,
}

/// <summary>The durable fuel cycle of one fitted service module, which may provide several client services but is charged once per cycle.</summary>
public sealed record StructureServiceModuleFuelCycle(
    long ModuleId,
    int ModuleTypeId,
    int[] ServiceIds,
    long OnlineSinceMs,
    long NextFuelCycleMs,
    double FuelRemainder);

internal sealed record StructureFuelScheduleEntry(
    long StructureId, bool IsModule, int TypeOrServiceId, long OnlineSinceMs, long NextCycleMs, double Remainder);

/// <summary>
/// The durable job <c>structure.fuel_hour</c> pays module and legacy service cycles in the caller's transaction. If the bay cannot pay a due cycle, every service goes
/// offline and the structure enters Low Power.
/// </summary>
public sealed class StructureFuel
{
    public const string JobKind = "structure.fuel_hour";
    public const long HourMs = 3_600_000;

    private sealed record HourJob(long StructureId);

    private readonly StructureStore _store;
    private readonly DurableScheduler _scheduler;
    private readonly StructureTimers _timers;
    private readonly IServiceFuelRules _rules;
    private readonly IStructureFuelBay _bay;
    private readonly IStructureServiceModuleStates? _moduleStates;
    private readonly Func<NpgsqlConnection, NpgsqlTransaction, StructureRecord, long, double, double, CancellationToken, Task<long>>? _settleAutoMoonCycles;

    public StructureFuel(
        StructureStore store,
        DurableScheduler scheduler,
        StructureTimers timers,
        IServiceFuelRules rules,
        IStructureFuelBay bay,
        IStructureServiceModuleStates? moduleStates = null,
        Func<NpgsqlConnection, NpgsqlTransaction, StructureRecord, long, double, double, CancellationToken, Task<long>>? settleAutoMoonCycles = null)
    {
        _store = store;
        _scheduler = scheduler;
        _timers = timers;
        _rules = rules;
        _bay = bay;
        _moduleStates = moduleStates;
        _settleAutoMoonCycles = settleAutoMoonCycles;
    }

    /// <summary>Service ids provided by the SDE type of a fitted module.</summary>
    public IReadOnlyList<int> ServicesOfModule(int moduleTypeId) => _rules.ServicesOfModule(moduleTypeId);

    /// <summary>Predicts the first cycle each structure's current stock cannot pay, using the same charges as the burner.</summary>
    public async Task<IReadOnlyDictionary<long, long>> EstimateExpiriesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyDictionary<long, int> structures,
        IReadOnlyDictionary<long, long> fuelBlocks, CancellationToken cancellationToken)
    {
        var expiries = new Dictionary<long, long>();
        var schedule = await _store.ReadFuelScheduleAsync(connection, transaction, structures.Keys.ToArray(), cancellationToken);
        var now = _scheduler.Now;
        var moduleRates = new Dictionary<(int ModuleTypeId, int StructureTypeId), double>();
        foreach (var entries in schedule.GroupBy(entry => entry.StructureId))
        {
            var structureTypeId = structures[entries.Key];
            var cycles = new List<(long Next, double Rate, double Remainder)>();
            foreach (var entry in entries)
            {
                var key = (entry.TypeOrServiceId, structureTypeId);
                double rate;
                if (!entry.IsModule)
                    rate = _rules.RuleOf(entry.TypeOrServiceId)?.FuelPerHour ?? 0;
                else if (!moduleRates.TryGetValue(key, out rate))
                    moduleRates[key] = rate = _rules.RuleOfModule(entry.TypeOrServiceId, structureTypeId)?.FuelPerHour ?? 0;
                if (rate <= 0)
                    continue;
                var first = entry.NextCycleMs > 0 ? entry.NextCycleMs
                    : (entry.OnlineSinceMs > 0 ? entry.OnlineSinceMs : now) + HourMs;
                cycles.Add((first, rate, entry.Remainder));
            }
            if (EstimateExpiry(cycles, fuelBlocks.GetValueOrDefault(entries.Key)) is { } expiry)
                expiries.Add(entries.Key, expiry);
        }
        return expiries;
    }

    internal static long? EstimateExpiry(IReadOnlyList<(long Next, double Rate, double Remainder)> cycles, long available)
    {
        if (cycles.Count == 0)
            return null;

        bool CanPayThrough(long through)
        {
            var remaining = available;
            foreach (var (first, rate, remainder) in cycles)
            {
                var count = CyclesThrough(first, through);
                if (count == 0)
                    continue;
                var needed = Math.Floor(rate * count + remainder + 1e-9);
                if (needed >= long.MaxValue || needed > remaining)
                    return false;
                remaining -= (long)needed;
            }
            return true;
        }

        var max = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
        var firstCycle = cycles.Min(cycle => cycle.Next);
        var upper = Math.Min(firstCycle, max);
        var lower = upper - 1;
        for (var step = HourMs; CanPayThrough(upper); step *= 2)
        {
            if (upper == max)
                return null;
            lower = upper;
            upper = Math.Min(max, upper + step);
        }
        while (upper - lower > 1)
        {
            var middle = lower + (upper - lower) / 2;
            if (CanPayThrough(middle))
                lower = middle;
            else
                upper = middle;
        }
        return upper;
    }

    private static long CyclesThrough(long first, long through) => through >= first ? 1 + (through - first) / HourMs : 0;

    /// <summary>Registers the hourly job's handler. Call it once, before the foundations start.</summary>
    public void Register() => _scheduler.Register(JobKind, (job, token) => HandleAsync(job, token));

    /// <summary>Legacy service-id path retained for existing structure callers.</summary>
    public async Task<ServiceOnlineOutcome> OnlineAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, int serviceId, CancellationToken cancellationToken = default)
    {
        var record = await _store.GetAsync(connection, transaction, structureId, true, cancellationToken);
        if (record is null || record.Snapshot.DestroyedMs > 0)
            return ServiceOnlineOutcome.NoStructure;
        if (record.Snapshot.State is StructureState.HullReinforce or StructureState.HullVulnerable)
            return ServiceOnlineOutcome.Disabled;
        if (_rules.RuleOf(serviceId) is not { } rule)
            return ServiceOnlineOutcome.UnknownService;
        if ((await _store.ServicesAsync(connection, transaction, structureId, cancellationToken)).GetValueOrDefault(serviceId) == ServiceState.Online)
            return ServiceOnlineOutcome.Online;
        if (await _bay.QuantityAsync(connection, transaction, structureId, cancellationToken) < rule.FuelToOnline)
            return ServiceOnlineOutcome.NotEnoughFuel;
        var fuel = await _bay.TakeAsync(connection, transaction, structureId, rule.FuelToOnline, allowPartial: false, cancellationToken);
        if (fuel.Taken < rule.FuelToOnline)
            return ServiceOnlineOutcome.NotEnoughFuel;
        await _timers.SetServiceAsync(connection, transaction, structureId, serviceId, true, cancellationToken);
        await ScheduleNextHourAsync(connection, transaction, structureId, cancellationToken);
        return ServiceOnlineOutcome.Online;
    }

    /// <summary>Onlines a fitted service module, charging its SDE fuel once and exposing every service it provides.</summary>
    public async Task<StructureServiceModuleOutcome> OnlineModuleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long structureId,
        long moduleId,
        int moduleTypeId,
        IReadOnlyList<int> serviceIds,
        CancellationToken cancellationToken = default)
    {
        var record = await _store.GetAsync(connection, transaction, structureId, true, cancellationToken);
        if (record is null || record.Snapshot.DestroyedMs > 0)
            return StructureServiceModuleOutcome.NoStructure;
        if (record.Snapshot.State is StructureState.HullReinforce or StructureState.HullVulnerable)
            return StructureServiceModuleOutcome.Disabled;
        var services = serviceIds.Distinct().Order().ToArray();
        var mappedServices = _rules.ServicesOfModule(moduleTypeId).Order().ToArray();
        if (services.Length == 0 || !services.SequenceEqual(mappedServices)
            || _rules.RuleOfModule(moduleTypeId, record.TypeId) is not { } rule
            || !double.IsFinite(rule.FuelPerHour) || rule.FuelPerHour < 0
            || !double.IsFinite(rule.FuelToOnline) || rule.FuelToOnline < 0)
            return StructureServiceModuleOutcome.UnknownService;
        if (await _store.ServiceModuleFuelCycleAsync(connection, transaction, structureId, moduleId, cancellationToken) is not null)
            return StructureServiceModuleOutcome.Unchanged;

        var fuelToOnline = checked((long)Math.Ceiling(Math.Max(0, rule.FuelToOnline - 1e-9)));
        if (await _bay.QuantityAsync(connection, transaction, structureId, cancellationToken) < fuelToOnline)
            return StructureServiceModuleOutcome.NotEnoughFuel;
        var fuel = await _bay.TakeAsync(connection, transaction, structureId, fuelToOnline, allowPartial: false, cancellationToken);
        if (fuel.Taken < fuelToOnline)
            return StructureServiceModuleOutcome.NotEnoughFuel;

        var now = _scheduler.Now;
        await _store.SetServiceModuleFuelCycleAsync(connection, transaction, structureId, moduleId, moduleTypeId, services, now, checked(now + HourMs), 0, cancellationToken);
        var current = await _store.ServicesAsync(connection, transaction, structureId, cancellationToken);
        foreach (var serviceId in services)
            if (current.GetValueOrDefault(serviceId) != ServiceState.Online)
                await _timers.SetServiceAsync(connection, transaction, structureId, serviceId, true, cancellationToken, manageFuelCycle: false);
        await ScheduleNextHourAsync(connection, transaction, structureId, cancellationToken);
        return StructureServiceModuleOutcome.Changed;
    }

    /// <summary>Offlines one service module without charge, leaving shared services online while another module still provides them.</summary>
    public async Task<StructureServiceModuleOutcome> OfflineModuleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long structureId,
        long moduleId,
        CancellationToken cancellationToken = default)
    {
        var record = await _store.GetAsync(connection, transaction, structureId, true, cancellationToken);
        if (record is null || record.Snapshot.DestroyedMs > 0)
            return StructureServiceModuleOutcome.NoStructure;
        var cycle = await _store.ServiceModuleFuelCycleAsync(connection, transaction, structureId, moduleId, cancellationToken);
        if (cycle is null)
            return StructureServiceModuleOutcome.Unchanged;

        await _store.DeleteServiceModuleFuelCycleAsync(connection, transaction, structureId, moduleId, cancellationToken);
        var current = await _store.ServicesAsync(connection, transaction, structureId, cancellationToken);
        var lostService = false;
        foreach (var serviceId in cycle.ServiceIds)
            if (current.GetValueOrDefault(serviceId) == ServiceState.Online
                && !await _store.HasOnlineServiceModuleAsync(connection, transaction, structureId, serviceId, cancellationToken))
            {
                await _timers.SetServiceAsync(connection, transaction, structureId, serviceId, false, cancellationToken, manageFuelCycle: false);
                lostService = true;
            }
        if (lostService)
            await _timers.PublishServiceModulesOfflinedAsync(connection, transaction, structureId, [cycle], cancellationToken, notifyDogma: false);
        await ScheduleNextHourAsync(connection, transaction, structureId, cancellationToken);
        return StructureServiceModuleOutcome.Changed;
    }

    private async Task HandleAsync(JobContext job, CancellationToken cancellationToken)
    {
        var payload = job.Payload<HourJob>() ?? throw new InvalidOperationException("structure.fuel_hour job without a payload");
        await HourAsync(job.Connection, job.Transaction, payload.StructureId, cancellationToken);
    }

    /// <summary>Pays due cycles in time order. The first unaffordable cycle takes every service offline into Low Power.</summary>
    public async Task HourAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, CancellationToken cancellationToken = default)
    {
        var record = await _store.GetAsync(connection, transaction, structureId, true, cancellationToken);
        if (record is null || record.Snapshot.DestroyedMs > 0)
            return;

        var now = _scheduler.Now;
        var serviceCycles = await _store.ServiceFuelCyclesAsync(connection, transaction, structureId, cancellationToken);
        var dueServices = serviceCycles
            .Where(service => service.State == ServiceState.Online && service.NextFuelCycleMs > 0 && service.NextFuelCycleMs <= now)
            .Select(service => (service.ServiceId, service.NextFuelCycleMs, Rule: _rules.RuleOf(service.ServiceId)))
            .Where(service => service.Rule is not null)
            .ToArray();
        var moduleCycles = await _store.ServiceModuleFuelCyclesAsync(connection, transaction, structureId, cancellationToken);
        var dueModules = moduleCycles.Where(cycle => cycle.NextFuelCycleMs > 0 && cycle.NextFuelCycleMs <= now)
            .Select(cycle => (Cycle: cycle, Rule: _rules.RuleOfModule(cycle.ModuleTypeId, record.TypeId)
                ?? throw new InvalidOperationException($"structure service module {cycle.ModuleTypeId} has no SDE fuel rule")))
            .ToArray();
        if (dueServices.Length == 0 && dueModules.Length == 0)
        {
            await ScheduleNextHourAsync(connection, transaction, structureId, cancellationToken);
            return;
        }
        var autoModule = dueModules.Where(module => module.Cycle.ServiceIds.Contains(StructureServiceIds.AutoMoonMining)).ToArray();
        var autoService = dueServices.Where(service => service.ServiceId == StructureServiceIds.AutoMoonMining).ToArray();
        if (autoModule.Length + autoService.Length > 0)
        {
            // Metenox has one built-in service. Reject conflicting cycle rows rather than charging twice.
            if (autoModule.Length + autoService.Length != 1 || serviceCycles.Count(service => service.State == ServiceState.Online && service.NextFuelCycleMs > 0 &&
                    _rules.RuleOf(service.ServiceId) is not null) + moduleCycles.Count != 1 ||
                _settleAutoMoonCycles is null)
                throw new InvalidOperationException("Auto moon mining has no unique fuel cycle settlement.");
            var first = autoModule.Length == 1 ? autoModule[0].Cycle.NextFuelCycleMs : autoService[0].NextFuelCycleMs;
            var rate = autoModule.Length == 1 ? autoModule[0].Rule.FuelPerHour : autoService[0].Rule!.FuelPerHour;
            var remainder = autoModule.Length == 1 ? autoModule[0].Cycle.FuelRemainder : 0;
            var due = CyclesThrough(first, now);
            var paid = await _settleAutoMoonCycles(connection, transaction, record, due, rate, remainder, cancellationToken);
            if (paid < 0 || paid > due)
                throw new InvalidOperationException("Invalid auto moon mining settlement cycle count.");
            if (paid < due)
            {
                await FuelOutAsync(connection, transaction, structureId, moduleCycles, checked(first + paid * HourMs), cancellationToken);
                return;
            }
            if (autoModule.Length == 1)
            {
                var exact = rate * paid + remainder;
                await _store.AdvanceServiceModuleFuelCycleAsync(connection, transaction, structureId, autoModule[0].Cycle.ModuleId,
                    paid, Math.Max(0, exact - WholeFuel(exact)), cancellationToken);
            }
            else
                await _store.AdvanceFuelCycleAsync(connection, transaction, structureId, StructureServiceIds.AutoMoonMining, paid, cancellationToken);
            await ScheduleNextHourAsync(connection, transaction, structureId, cancellationToken);
            return;
        }
        static long WholeFuel(double exact) => checked((long)Math.Floor(exact + 1e-9));
        long FuelThrough(long through)
        {
            long total = 0;
            foreach (var (_, first, rule) in dueServices)
                total = checked(total + rule!.FuelPerHour * CyclesThrough(first, through));
            foreach (var (cycle, rule) in dueModules)
            {
                var count = CyclesThrough(cycle.NextFuelCycleMs, through);
                if (count > 0)
                    total = checked(total + WholeFuel(rule.FuelPerHour * count + cycle.FuelRemainder));
            }
            return total;
        }

        var hourlyFuel = serviceCycles.Where(service => service.State == ServiceState.Online && service.NextFuelCycleMs > 0)
            .Sum(service => _rules.RuleOf(service.ServiceId)?.FuelPerHour ?? 0)
            + moduleCycles.Sum(cycle => _rules.RuleOfModule(cycle.ModuleTypeId, record.TypeId)?.FuelPerHour ?? 0);
        var fullCharge = FuelThrough(now);
        long? shortfallAt = null;
        await _bay.TakeSelectedAsync(connection, transaction, structureId, available =>
        {
            if (available >= fullCharge)
                return fullCharge;

            // Find the first unaffordable due time without replaying a database write for every missed hour.
            var paidThrough = 0L;
            var unpaidThrough = now;
            while (unpaidThrough - paidThrough > 1)
            {
                var middle = paidThrough + (unpaidThrough - paidThrough) / 2;
                if (FuelThrough(middle) <= available)
                    paidThrough = middle;
                else
                    unpaidThrough = middle;
            }
            shortfallAt = unpaidThrough;
            return FuelThrough(paidThrough);
        }, cancellationToken, hourlyFuel * 24);

        if (shortfallAt is { } at)
        {
            await FuelOutAsync(connection, transaction, structureId, moduleCycles, at, cancellationToken);
            return;
        }
        foreach (var (serviceId, first, _) in dueServices)
            await _store.AdvanceFuelCycleAsync(connection, transaction, structureId, serviceId, CyclesThrough(first, now), cancellationToken);
        foreach (var (cycle, rule) in dueModules)
        {
            var count = CyclesThrough(cycle.NextFuelCycleMs, now);
            var exact = rule.FuelPerHour * count + cycle.FuelRemainder;
            await _store.AdvanceServiceModuleFuelCycleAsync(connection, transaction, structureId, cycle.ModuleId,
                count, Math.Max(0, exact - WholeFuel(exact)), cancellationToken);
        }
        await ScheduleNextHourAsync(connection, transaction, structureId, cancellationToken);
    }

    private async Task FuelOutAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long structureId,
        IReadOnlyList<StructureServiceModuleFuelCycle> moduleCycles,
        long shortfallAtMs,
        CancellationToken cancellationToken)
    {
        if (_moduleStates is not null)
            foreach (var cycle in moduleCycles)
                await _moduleStates.SetAsync(connection, transaction, cycle.ModuleId, false, cancellationToken);
        await _store.DeleteAllServiceModuleFuelCyclesAsync(connection, transaction, structureId, cancellationToken);
        await _timers.FuelOutAsync(connection, transaction, structureId, cancellationToken, shortfallAtMs);
        if (_moduleStates is not null)
            await _timers.PublishServiceModulesOfflinedAsync(connection, transaction, structureId,
                moduleCycles, cancellationToken);
    }

    public async Task<int> EnsureScheduledAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken = default)
    {
        var jobs = new List<JobSpec>();
        foreach (var record in await _store.ListAsync(connection, transaction, false, cancellationToken))
        {
            if (record.Snapshot.DestroyedMs > 0)
                continue;
            var id = record.Snapshot.StructureId;
            var due = await NextHourAsync(connection, transaction, id, cancellationToken);
            if (due > 0)
                jobs.Add(new JobSpec(JobKind, due) { Key = $"structure:{id}", Payload = new HourJob(id) });
        }
        return await _scheduler.EnsureOneShotsAsync(connection, transaction, jobs, cancellationToken);
    }

    private async Task<long> NextHourAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, CancellationToken cancellationToken)
    {
        await _store.InitializeFuelCyclesAsync(connection, transaction, structureId, _scheduler.Now, cancellationToken);
        var record = await _store.GetAsync(connection, transaction, structureId, false, cancellationToken);
        var due = (await _store.ServiceFuelCyclesAsync(connection, transaction, structureId, cancellationToken))
            .Where(service => service.State == ServiceState.Online && _rules.RuleOf(service.ServiceId) is not null)
            .Select(service => service.NextFuelCycleMs)
            .Concat(record is null
                ? Enumerable.Empty<long>()
                : (await _store.ServiceModuleFuelCyclesAsync(connection, transaction, structureId, cancellationToken))
                    .Where(cycle => _rules.RuleOfModule(cycle.ModuleTypeId, record.TypeId) is not null)
                    .Select(cycle => cycle.NextFuelCycleMs))
            .Where(time => time > 0)
            .DefaultIfEmpty(0)
            .Min();
        return due;
    }

    private async Task ScheduleNextHourAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, CancellationToken cancellationToken)
    {
        var due = await NextHourAsync(connection, transaction, structureId, cancellationToken);
        if (due == 0)
        {
            await _scheduler.CancelAsync(connection, transaction, JobKind, $"structure:{structureId}", cancellationToken);
            return;
        }
        await _scheduler.ScheduleAsync(connection, transaction, new JobSpec(JobKind, due) { Key = $"structure:{structureId}", Payload = new HourJob(structureId) }, cancellationToken);
    }
}
