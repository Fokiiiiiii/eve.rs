using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Eve.GameStore;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host;

public sealed record IndustryMonitorLocation(long ItemId, int FlagId, IReadOnlyList<long>? AdditionalItemIds = null);
public sealed record IndustryMonitorRequest(long BlueprintId, int BlueprintTypeId, int ActivityId, long FacilityId, IndustryMonitorLocation? InputLocation);

public sealed class IndustryMonitorRpcService : IService, ICharacterEntryHook
{
    private const long FirstMonitorId = 1;
    private const int BlueprintCategoryId = 9;
    private sealed class MonitorWatch(IndustryMonitorRequest request, long monitorId, IReadOnlyDictionary<int, long> materials)
    {
        public IndustryMonitorRequest Request { get; } = request;
        public long MonitorId { get; } = monitorId;
        public IReadOnlyDictionary<int, long> Materials { get; set; } = materials;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private sealed class SessionMonitors
    {
        public MonitorWatch? Current;
        public long CharacterGeneration;
    }

    private readonly GameStoreCache? _store;
    private readonly PgItemStore? _items;
    private readonly ItemTypeCatalog? _itemTypes;
    private readonly Func<IndustryMonitorRequest, CancellationToken, ValueTask<IReadOnlyDictionary<int, long>>>? _materials;
    private readonly Func<ClientSession, IndustryMonitorRequest, Item, CancellationToken, ValueTask<IndustryMonitorLocation?>>? _authorizedInputLocation;
    private readonly object _gate = new();
    private readonly ConditionalWeakTable<ClientSession, SessionMonitors> _sessions = new();
    private long _nextMonitorId = FirstMonitorId;

    public IndustryMonitorRpcService(GameStoreCache? store = null, PgItemStore? items = null,
        Func<IndustryMonitorRequest, CancellationToken, ValueTask<IReadOnlyDictionary<int, long>>>? availableMaterials = null,
        ItemTypeCatalog? itemTypes = null,
        Func<ClientSession, IndustryMonitorRequest, Item, CancellationToken, ValueTask<IndustryMonitorLocation?>>? authorizedInputLocation = null)
        => (_store, _items, _itemTypes, _materials, _authorizedInputLocation) =
            (store, items, itemTypes, availableMaterials, authorizedInputLocation);

    public string Name => "industryMonitor";
    public bool HasMethod(string method) => method is "ConnectJob" or "DisconnectJob";

    public async ValueTask<PyValue> CallAsync(ServiceCall call)
    {
        if (!HasMethod(call.Method)) return PyNone.Instance;
        call.Cancellation.ThrowIfCancellationRequested();
        if (call.Method == "DisconnectJob")
        {
            var id = Long(call.Arg(0));
            lock (_gate)
            {
                if (_sessions.TryGetValue(call.Session, out var watches) && watches.Current?.MonitorId == id)
                    watches.Current = null;
            }
            return PyNone.Instance;
        }

        var session = call.Session;
        SessionMonitors monitors;
        long generation;
        long? characterId;
        lock (_gate)
        {
            if (session.IsClosed)
                return PyNone.Instance;
            monitors = _sessions.GetValue(session, Track);
            generation = monitors.CharacterGeneration;
            characterId = session.CharacterId;
        }

        var request = Parse(call.Arg(0));
        var materials = await ReadAvailableMaterialsAsync(session, request, call.Cancellation);
        long monitorId;
        lock (_gate)
        {
            call.Cancellation.ThrowIfCancellationRequested();
            if (session.IsClosed || monitors.CharacterGeneration != generation || session.CharacterId != characterId)
                return PyNone.Instance;
            monitorId = AllocateId();
            monitors.Current = new MonitorWatch(request, monitorId, materials);
        }

        return Py.Tuple(new PyInt(monitorId), ToPyMaterials(materials));
    }

    public async ValueTask InventoryChangedAsync(ClientSession session, CancellationToken cancellationToken)
    {
        SessionMonitors? monitors;
        MonitorWatch? watch;
        lock (_gate)
        {
            _sessions.TryGetValue(session, out monitors);
            watch = monitors?.Current;
        }
        if (monitors is null || watch is null || session.IsClosed) return;

        await watch.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (_gate)
                if (!ReferenceEquals(monitors.Current, watch) || session.IsClosed) return;

            var materials = await ReadAvailableMaterialsAsync(session, watch.Request, cancellationToken);
            lock (_gate)
            {
                if (!ReferenceEquals(monitors.Current, watch) || session.IsClosed
                    || SameMaterials(watch.Materials, materials))
                    return;
                watch.Materials = materials;
                session.SendNotification("OnIndustryMaterials", "clientID", new PyInt(watch.MonitorId), ToPyMaterials(materials));
            }
        }
        finally
        {
            watch.Gate.Release();
        }
    }

    private SessionMonitors Track(ClientSession session)
    {
        var monitors = new SessionMonitors();
        session.Closed += () => Clear(session);
        return monitors;
    }

    private void Clear(ClientSession session)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session, out var monitors))
                return;
            monitors.Current = null;
            monitors.CharacterGeneration++;
        }
    }

    public ValueTask OnCharacterEnteredAsync(ClientSession session, long characterId, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    public ValueTask OnCharacterLeavingAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        Clear(session);
        return ValueTask.CompletedTask;
    }

    internal static async Task RemoveLegacyMonitorsAsync(GameStoreCache store)
    {
        var removed = store.Remove("industryRuntime", "/monitors");
        if (removed.Success)
            await store.FlushTableAndWaitAsync("industryRuntime");
        else if (removed.ErrorMsg != "ENTRY_NOT_FOUND")
            throw new InvalidOperationException($"Could not remove legacy industry monitors: {removed.ErrorMsg}");
    }

    private long AllocateId()
    {
        lock (_gate)
        {
            var stored = _store?.Read("industryRuntime", "/_meta/nextMonitorID").Data;
            var id = Math.Max(FirstMonitorId, Math.Max(_nextMonitorId, Long(stored)));
            _nextMonitorId = id + 1;
            var write = _store?.Write("industryRuntime", "/_meta/nextMonitorID", JsonValue.Create(_nextMonitorId));
            if (write is { Success: false }) throw new InvalidOperationException($"Could not save next industry monitor ID: {write.ErrorMsg}");
            return id;
        }
    }

    private async ValueTask<IReadOnlyDictionary<int, long>> ReadAvailableMaterialsAsync(
        ClientSession session, IndustryMonitorRequest request, CancellationToken cancellationToken)
    {
        if (_items is null)
            return _materials is null
                ? new Dictionary<int, long>()
                : await _materials(request, cancellationToken);
        if (_itemTypes is null || _authorizedInputLocation is null || request.BlueprintId <= 0)
            return new Dictionary<int, long>();
        var blueprint = await _items.GetAsync(request.BlueprintId, cancellationToken);
        if (blueprint is null || (request.BlueprintTypeId > 0 && blueprint.TypeId != request.BlueprintTypeId))
            return new Dictionary<int, long>();
        var inputLocation = await _authorizedInputLocation(session, request, blueprint, cancellationToken);
        if (inputLocation is null)
            return new Dictionary<int, long>();
        var inventoryLocations = new[] { inputLocation.ItemId }
            .Concat(inputLocation.AdditionalItemIds ?? Array.Empty<long>())
            .Where(itemId => itemId > 0)
            .Distinct()
            .ToArray();
        var contents = new List<Item>();
        foreach (var itemId in inventoryLocations)
            contents.AddRange(await _items.InLocationAsync(itemId, blueprint.OwnerId, cancellationToken));
        contents = contents.Where(item => item.Flag == inputLocation.FlagId && !item.Singleton).DistinctBy(item => item.Id).ToList();
        var itemTypes = await _itemTypes.GetAsync(contents.Select(item => item.TypeId), cancellationToken);
        return contents.Where(item => !itemTypes.TryGetValue(item.TypeId, out var type) || type.CategoryId != BlueprintCategoryId)
            .GroupBy(item => item.TypeId).ToDictionary(group => group.Key, group => group.Sum(item => item.Quantity));
    }

    private static bool SameMaterials(IReadOnlyDictionary<int, long> left, IReadOnlyDictionary<int, long> right) =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var quantity) && quantity == pair.Value);

    private static PyDict ToPyMaterials(IReadOnlyDictionary<int, long> materials) =>
        new(materials.Select(pair => new KeyValuePair<PyValue, PyValue>(new PyInt(pair.Key), new PyInt(pair.Value))).ToArray());

    private static IndustryMonitorRequest Parse(PyValue value) => new(
        Long(Field(value, "blueprintID")), Int(Field(value, "blueprintTypeID")),
        Int(Field(value, "activityID")), Long(Field(value, "facilityID")),
        ParseLocation(Field(value, "inputLocation")));

    private static IndustryMonitorLocation? ParseLocation(PyValue? value)
    {
        if (value is null or PyNone) return null;
        var itemId = Long(Field(value, "itemID"));
        if (itemId <= 0) return null;
        return new IndustryMonitorLocation(itemId, Int(Field(value, "flagID")));
    }

    private static PyValue? Field(PyValue? value, string name)
    {
        IEnumerable<KeyValuePair<PyValue, PyValue>> entries = value switch
        {
            PyDict direct => direct.Entries,
            PyObject { Args: PyDict args } => args.Entries,
            PyObjectEx ex => IndustryLocationWire.State(ex),
            _ => Array.Empty<KeyValuePair<PyValue, PyValue>>()
        };
        foreach (var (key, entry) in entries)
            if (JsSemantics.StringValue(key) == name) return entry;
        return null;
    }

    private static int Int(PyValue? value) => (int)Math.Clamp(Long(value), int.MinValue, int.MaxValue);
    private static long Long(JsonNode? value) => long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : 0;
    private static long Long(PyValue? value) => value switch { PyInt i => i.Value, PyLong l => l.Value, PyReal r when double.IsFinite(r.Value) => (long)r.Value, _ => 0 };
}
