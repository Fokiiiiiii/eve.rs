using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

/// <summary>One blueprint item as the client's blueprint instance is built from it.</summary>
public sealed record BlueprintRecord(long ItemId, int TypeId, long OwnerId, long LocationId, int LocationTypeId, int Flag, bool IsCopy,
    int? Runs, int MaterialEfficiency, int TimeEfficiency, long SolarSystemId, bool IsImpounded, long? FacilityId = null,
    long? RelicQuantity = null, long? ClientLocationId = null);

/// <summary>
/// The client's <c>blueprintManager</c>: the blueprints a character or corporation holds, for the industry windows. The answers are the

/// </summary>
[Service("blueprintManager")]
public sealed partial class BlueprintManagerService(
    Func<long, CancellationToken, ValueTask<BlueprintRecord?>> readBlueprint,
    Func<long, CancellationToken, ValueTask<IReadOnlyList<BlueprintRecord>>> readOwned,
    Func<long, CancellationToken, ValueTask<IReadOnlyDictionary<long, long>>> readActiveJobs,
    Func<long, long, long?, CancellationToken, ValueTask<Eve.Corporations.SessionRoles?>> readCorporationRoles)
{
    /// <summary>The most blueprints one listing returns (<c>GetLimits</c> of the reference).</summary>
    public const int MaxBlueprintResults = 500;

    private const int QuantitySingletonOriginal = -1;
    private const int QuantityCopy = -2;

    [Method("GetLimits")]
    public PyValue GetLimits(ServiceCall call) => Py.Dict(("maxBlueprintResults", new PyInt(MaxBlueprintResults)));

    /// <summary>The blueprint with that item id. Not held by the caller (or not a blueprint) is the client's own <c>IndustryBlueprintNotFound</c>.</summary>
    [Method("GetBlueprintData")]
    public async ValueTask<PyValue> GetBlueprintData(ServiceCall call)
    {
        var itemId = Integral(call.Arg(0)) ?? 0;
        var blueprint = itemId > 0 ? await readBlueprint(itemId, call.Cancellation) : null;
        var roles = blueprint is null || blueprint.OwnerId == call.Session.CharacterId
            ? null
            : await CorporationRolesAsync(blueprint.OwnerId, call);
        if (blueprint is null || !CanRead(blueprint, call.Session, roles))
            throw MachoErrors.ThrowUserError("IndustryBlueprintNotFound");
        var jobs = await readActiveJobs(blueprint.OwnerId, call.Cancellation);
        return Payload(blueprint, jobs.TryGetValue(blueprint.ItemId, out var job) ? job : null);
    }

    /// <summary>

    /// Lists all accessible blueprints for the requested facility.
    /// </summary>
    [Method("GetBlueprintDataByOwner")]
    public async ValueTask<PyValue> GetBlueprintDataByOwner(ServiceCall call)
    {
        var owner = Integral(call.Arg(0)) ?? 0;
        var facility = Integral(call.Arg(1));
        var roles = owner == call.Session.CharacterId ? null : await CorporationRolesAsync(owner, call);
        if (!CanListOwner(owner, call.Session, roles))
            return Py.Tuple(new PyList([]), new PyDict([]));
        var owned = await readOwned(owner, call.Cancellation);
        var held = owned.Where(blueprint => CanRead(blueprint, call.Session, roles)).ToArray();
        var jobs = await readActiveJobs(owner, call.Cancellation);
        var listed = held.Where(blueprint => facility is null || blueprint.FacilityId == facility)
            .Select(blueprint => Payload(blueprint, jobs.TryGetValue(blueprint.ItemId, out var job) ? job : null));
        var counts = new PyDict([.. held.GroupBy(blueprint => blueprint.FacilityId).Select(group =>
            new KeyValuePair<PyValue, PyValue>(group.Key is { } id ? InventoryWire.Id(id) : PyNone.Instance, new PyInt(group.Count())))]);
        return Py.Tuple(new PyList([.. listed]), counts);
    }


    private async ValueTask<Eve.Corporations.SessionRoles?> CorporationRolesAsync(long owner, ServiceCall call)
    {
        var characterId = call.Session.CharacterId ?? 0;
        if (owner <= 0 || owner != (call.Session.GetInt("corpid") ?? 0) || characterId <= 0)
            return null;
        return await readCorporationRoles(characterId, owner, call.Session.DockedLocationId, call.Cancellation);
    }

    private static bool CanRead(BlueprintRecord blueprint, ClientSession session, Eve.Corporations.SessionRoles? roles) =>
        blueprint.OwnerId == session.CharacterId ||
        HoldsCorporation(blueprint.OwnerId, session) &&
        roles is { } currentRoles &&
        (currentRoles.CorpRole & Eve.Corporations.CorporationRoles.IndustryReadRoles) != 0 &&
        ((currentRoles.CorpRole & Eve.Corporations.CorporationRoles.FactoryManager) != 0 ||
            Eve.Corporations.CorporationRoles.HasHangarAccess(currentRoles, blueprint.FacilityId ?? blueprint.LocationId, blueprint.Flag, take: false));

    private static bool CanListOwner(long owner, ClientSession session, Eve.Corporations.SessionRoles? roles) =>
        owner > 0 && (owner == session.CharacterId ||
            HoldsCorporation(owner, session) &&
            roles is { } currentRoles &&
            (currentRoles.CorpRole & Eve.Corporations.CorporationRoles.IndustryReadRoles) != 0);

    private static bool HoldsCorporation(long owner, ClientSession session) =>
        owner > 0 && owner == (session.GetInt("corpid") ?? 0);

    /// <summary>
    /// The blueprint instance payload. The client reads a blueprint as an original when its quantity is not -2 and as singleton when it
    /// is negative (<c>industryCommon.py:331-333</c>); an original's runs are the EVE convention of -1 (unlimited).
    /// </summary>
    private static PyValue Payload(BlueprintRecord blueprint, long? jobId) => Py.KeyVal(
        ("typeID", new PyInt(blueprint.TypeId)),
        ("itemID", InventoryWire.Id(blueprint.ItemId)),
        ("timeEfficiency", new PyInt(blueprint.TimeEfficiency)),
        ("materialEfficiency", new PyInt(blueprint.MaterialEfficiency)),
        ("runs", new PyInt(blueprint.RelicQuantity ?? blueprint.Runs ?? (blueprint.IsCopy ? 0 : -1))),
        ("quantity", new PyInt(blueprint.RelicQuantity ?? (blueprint.IsCopy ? QuantityCopy : QuantitySingletonOriginal))),
        ("locationID", InventoryWire.Id(blueprint.ClientLocationId ?? blueprint.LocationId)),
        ("locationTypeID", new PyInt(blueprint.LocationTypeId)),
        ("locationFlagID", new PyInt(blueprint.Flag)),
        ("flagID", new PyInt(blueprint.Flag)),
        ("facilityID", blueprint.FacilityId is { } facilityId ? InventoryWire.Id(facilityId) : PyNone.Instance),
        ("ownerID", InventoryWire.Id(blueprint.OwnerId)),
        ("jobID", jobId is { } job ? InventoryWire.Id(job) : PyNone.Instance),
        ("isImpounded", PyValue.Of(blueprint.IsImpounded)),
        ("original", PyValue.Of(!blueprint.IsCopy && blueprint.RelicQuantity is null)),
        ("solarSystemID", InventoryWire.Id(blueprint.SolarSystemId)));

    private static long? Integral(PyValue? value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => null,
    };
}
