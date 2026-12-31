using Eve.Macho;
using Eve.Marshal;

namespace Eve.Services.Dogma;

public sealed partial class DogmaIMService
{
    /// <summary><c>InjectImplant(itemID)</c>: plugs an implant into the pilot's slot (the client's Plug In).</summary>
    [Method("InjectImplant")]
    public async ValueTask<PyValue> InjectImplant(ServiceCall call)
    {
        await AugmentationsOf().InjectImplantAsync(call.Session, CharacterOf(call), WireRead.Integer(call.Arg(0)) ?? 0, call.Cancellation);
        return None;
    }

    /// <summary><c>DestroyImplant(itemID)</c>: removes an implant the pilot wears (the client's Unplug, which destroys it).</summary>
    [Method("DestroyImplant")]
    public async ValueTask<PyValue> DestroyImplant(ServiceCall call)
    {
        await AugmentationsOf().DestroyImplantAsync(call.Session, CharacterOf(call), WireRead.Integer(call.Arg(0)) ?? 0, call.Cancellation);
        return None;
    }

    /// <summary><c>UseBooster(itemID, locationID)</c>: consumes a booster (the client's Consume).</summary>
    [Method("UseBooster")]
    public async ValueTask<PyValue> UseBooster(ServiceCall call)
    {
        var location = WireRead.Integer(call.Arg(1)) ?? 0;
        await AugmentationsOf().UseBoosterAsync(call.Session, CharacterOf(call), WireRead.Integer(call.Arg(0)) ?? 0, location > 0 ? location : null, call.Cancellation);
        return None;
    }

    private PilotAugmentationRpc AugmentationsOf() =>
        augmentations ?? throw new InvalidOperationException("The pilot augmentation provider is missing.");

    private static long CharacterOf(ServiceCall call) =>
        call.Session.CharacterId ?? throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("No character is selected.")));
}
