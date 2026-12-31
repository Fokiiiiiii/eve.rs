using Eve.Dogma;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;
using Eve.Ships;
using Eve.Universe;

namespace Eve.Services.Space;

[Service("academy_ship")]
public sealed partial class AcademyShipService(
    CharacterShips ships, DogmaStatic statics, StationCatalog stations, IReadOnlyDictionary<int, AcademyOffer> offers)
{
    private readonly long[] _academyStations = stations.All
        .Where(station => station.RegionId == AcademySpace.Exordium).Select(station => station.Id).ToArray();

    public bool HasOffers => offers.Count > 0;

    [Method("get_academy_ship_state")]
    public async ValueTask<PyValue> State(ServiceCall call)
    {
        if (!HasOffers || call.Session.CharacterId is not (> 0 and var character))
            return PyNone.Instance;
        var loan = await ships.AcademyLoanAsync(character, call.Cancellation, _academyStations);
        if (loan is { FittingId: null })
            loan = loan with { FittingId = offers.Values.FirstOrDefault(offer => offer.ShipTypeId == loan.ShipTypeId)?.FittingId };
        return StateObject(loan);
    }

    // academyships/common/{types,whitelist}.py: a class with four positional constructor arguments.
    internal static PyObjectEx StateObject(AcademyLoan? loan) => new(ObjectExKind.Ex1,
        Py.Tuple(new PyToken("academyships.common.types.AcademyShipState"), loan is null
            ? Py.Tuple(PyNone.Instance, PyNone.Instance, PyNone.Instance, PyNone.Instance)
            : Py.Tuple(InventoryWire.Id(loan.ShipId), new PyInt(loan.ShipTypeId),
                loan.FittingId is { } fitting ? new PyInt(fitting) : PyNone.Instance,
                InventoryWire.Id(loan.LocationId))), [], []);

    [Method("borrow_academy_ship")]
    public ValueTask<PyValue> Borrow(ServiceCall call)
    {
        var session = call.Session;
        if (WireRead.Integer(call.Arg(0)) is not (> 0 and <= int.MaxValue and var fitting) ||
            !offers.TryGetValue((int)fitting, out var offer) || session.GetInt("structureid") is > 0 ||
            session.GetInt("stationid") is not { } station || stations.Get(station)?.RegionId != AcademySpace.Exordium)
            return ValueTask.FromResult<PyValue>(PyBool.False);
        return ChangeAsync(call, offer);
    }

    [Method("return_academy_ship")]
    public ValueTask<PyValue> Return(ServiceCall call) => ChangeAsync(call, null);

    private async ValueTask<PyValue> ChangeAsync(ServiceCall call, AcademyOffer? offer)
    {
        var session = call.Session;
        if (!HasOffers || session.CharacterId is not (> 0 and var character) || session.GetInt("shipid") is not (> 0 and var ship))
            return PyBool.False;

        using var locationChange = session.BeginLocationChange();
        var change = await ships.ChangeAcademyShipAsync(character, session.GetInt("stationid") ?? 0, ship, offer, call.Cancellation, _academyStations);
        Publish(session, statics, change, offer is not null);
        return PyBool.True;
    }

    // repository.py:89-115 reads the station from the session and re-fetches state on return or failure.
    internal static void Publish(ClientSession session, DogmaStatic statics, AcademyChange change, bool borrowing)
    {
        if (change.Error is { } error)
        {
            session.SendNotification("OnAcademyShipBorrowFailed", "charid", new PyStr(error));
            return;
        }
        foreach (var item in change.Granted)
            ShipNotifications.SendItemChange(session, item, row => ItemRows.Of(row, statics));
        if (change.Active is { } active)
            SpaceSessions.ChangeActiveShip(session, active, statics);
        foreach (var item in change.Recovered)
            ShipNotifications.SendItemChange(session, item, row => ItemRows.Of(row, statics));
        if (borrowing && change.Active is { } hull)
            session.SendNotification("OnAcademyShipBorrowed", "charid", InventoryWire.Id(hull.Id), new PyInt(hull.TypeId));
        else
            session.SendNotification("OnAcademyShipReturned", "charid");
    }
}
