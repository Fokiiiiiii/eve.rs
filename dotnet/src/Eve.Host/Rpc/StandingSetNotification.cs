using Eve.Marshal;
using Eve.Relations;
using Eve.Services;

namespace Eve.Host;

internal static class StandingSetNotification
{
    public static void Send(ClientSession? session, long characterId, long ownerId, double standing) =>
        session?.SendNotification("OnStandingSet", "clientID",
            new PyInt(ownerId), new PyLong(characterId), new PyReal(standing));

    internal static double RawChange(double previous, double current) =>
        current > previous
            ? (current - previous) / (10d - previous)
            : current < previous
                ? (current / 10d - previous / 10d) / (1d + previous / 10d)
                : 0d;

    internal static PyList Modification(long fromId, long toId, double rawChange) =>
        new([new PyInt(fromId), new PyInt(toId), Py.Number(rawChange), new PyInt(-10), new PyInt(10)]);

    internal static void SendModified(ClientSession? session, RelationChange change)
    {
        var rawChange = RawChange(change.OldValue ?? 0d, change.NewValue ?? 0d);
        if (rawChange != 0d)
            session?.SendNotification("OnStandingsModified", "charid",
                new PyList([Modification(change.Subject, change.Object, rawChange)]));
    }
}
