using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Ships;

namespace Eve.Services.Dogma;

/// <summary>
/// The scanner probe launch (<c>LaunchProbes(moduleID, count)</c>). The probes and the checks are the ships' and space's
/// (<see cref="ISpaceProbes"/>); this puts the call to them.
/// </summary>
public sealed partial class DogmaIMService
{
    [Method("LaunchProbes")]
    public async ValueTask<PyValue> LaunchProbes(ServiceCall call)
    {
        if (BoundContextOf(call) is null || call.Session.CharacterId is null || WireRead.Integer(call.Arg(0)) is not { } moduleId)
        {
            return None;
        }
        var count = (int)Math.Clamp(WireRead.Integer(call.Arg(1)) ?? 1, 1, 1000);
        if (probes is null)
        {
            throw new InvalidOperationException("The scanner probe provider is missing.");
        }
        await probes.LaunchAsync(call.Session, moduleId, count, call.Cancellation);
        return None;
    }
}
