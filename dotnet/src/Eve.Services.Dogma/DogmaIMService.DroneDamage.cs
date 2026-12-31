using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;

namespace Eve.Services.Dogma;

public sealed partial class DogmaIMService
{
    [Method("GetLayerDamageValuesByItems")]
    public async ValueTask<PyValue> GetLayerDamageValuesByItems(ServiceCall call)
    {
        if (BoundContextOf(call) is null || call.Session.CharacterId is not { } character
            || await ReadSnapshotAsync(call.Session, call.Cancellation) is not { } snapshot)
            return new PyDict([]);

        var argument = call.Arg(0);
        if (PyValue.PythonSetItems(argument) is { } set)
            argument = set;
        var ids = argument switch
        {
            PyList list => list.Items.Select(WireRead.Integer).OfType<long>().ToArray(),
            PyTuple tuple => tuple.Items.Select(WireRead.Integer).OfType<long>().ToArray(),
            _ => [],
        };
        var drones = await ships.DroneBayConditionsAsync(character, snapshot.Ship.Id, ids, call.Cancellation);
        if (controlledDroneDamageConditions is { } readControlled)
            drones = [.. drones, .. readControlled(character, snapshot.Ship.Id, (ulong)call.Session.SessionId, ids)];
        var now = Py.FileTimeFromUnixMs(nowUnixMs());
        return new PyDict(drones.DistinctBy(drone => drone.Drone.Id).Select(drone =>
        {
            var attributes = drone.Attributes;
            var condition = drone.Condition;
            var shield = Py.Tuple(new PyReal(condition.ShieldCharge), new PyReal(attributes.GetValueOrDefault(479) / 5.0), new PyLong(now));
            return new KeyValuePair<PyValue, PyValue>(InventoryWire.Id(drone.Drone.Id), Py.KeyVal(
                ("shieldInfo", shield),
                ("armorDamage", new PyReal(condition.ArmorDamage * attributes.GetValueOrDefault(265))),
                ("hullDamage", new PyReal(condition.Damage * attributes.GetValueOrDefault(9)))));
        }).ToArray());
    }
}
