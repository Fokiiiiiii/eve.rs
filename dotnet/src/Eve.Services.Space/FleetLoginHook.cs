using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space;

public sealed class FleetLoginHook(Func<Eve.Services.ClientSession, long, CancellationToken, Task> removeDisconnectedMember)
    : Eve.Services.ICharacterEntryHook
{
    public async ValueTask<IReadOnlyList<(string Name, Eve.Marshal.PyValue Value)>> GetSessionAttributesAsync(
        Eve.Services.ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        await removeDisconnectedMember(session, characterId, cancellationToken);
        return [
                ("fleetid", Eve.Marshal.PyNone.Instance),
                ("fleetrole", Eve.Marshal.PyNone.Instance),
                ("wingid", Eve.Marshal.PyNone.Instance),
                ("squadid", Eve.Marshal.PyNone.Instance),
            ];
    }

    public async ValueTask OnCharacterLeavingAsync(
        Eve.Services.ClientSession session, long characterId, CancellationToken cancellationToken) =>
        await removeDisconnectedMember(session, characterId, cancellationToken);

    public ValueTask OnCharacterEnteredAsync(
        Eve.Services.ClientSession session, long characterId, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}
