using Eve.Macho;
using Eve.Marshal;
using Eve.Space;

namespace Eve.Services.Space;

public sealed class FleetLoginHook(Func<ClientSession, long, CancellationToken, Task> removeDisconnectedMember,
    Func<ClientSession, long, CancellationToken, Task>? clearStaleOnLogin = null,
    Func<ClientSession, long, CancellationToken, Task>? markDisconnected = null)
    : Eve.Services.ICharacterEntryHook
{
    public async ValueTask<IReadOnlyList<(string Name, Eve.Marshal.PyValue Value)>> GetSessionAttributesAsync(
        Eve.Services.ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        await (clearStaleOnLogin ?? removeDisconnectedMember)(session, characterId, cancellationToken);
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

    public Task OnSessionDisconnectedAsync(ClientSession session, long characterId, CancellationToken cancellationToken) =>
        (markDisconnected ?? removeDisconnectedMember)(session, characterId, cancellationToken);

    public ValueTask OnCharacterEnteredAsync(
        Eve.Services.ClientSession session, long characterId, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}
