using Eve.Macho;
using Eve.Marshal;

namespace Eve.Services.Dogma;

/// <summary>
/// The calls that start and stop the effects of a ship's modules in space (<c>Activate</c>, <c>Deactivate</c>). The effects run in the space simulation
/// (<see cref="ISpaceModules"/>); this puts the calls to it and a refusal in the message the reference shows.
/// </summary>
public sealed partial class DogmaIMService
{
    private async ValueTask<ModuleResult> ModuleOrderAsync(ServiceCall call, Func<ISpaceModules, Task<ModuleResult?>> order, bool starting)
    {
        if (BoundContextOf(call) is null || modules is null || await order(modules) is not { } result)
        {
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        }
        if (result.Ok)
            return result;
        throw call.Method is "Overload" or "StopOverload" or "OverloadRack" or "StopOverloadRack"
            ? ModuleRefusals.Overload(result)
            : ModuleRefusals.Of(result, starting);
    }

    /// <summary>The effect a call names: a module's by its name, a starbase structure's by its number (the client's <c>const.effectOnlineForStructures</c>).</summary>
    private static string EffectOf(ServiceCall call) =>
        JsSemantics.StringValue(call.Arg(1)) ?? WireRead.Integer(call.Arg(1))?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";

    /// <summary>Whether the call names the module online effect by name or SDE effect ID.</summary>
    private bool IsOnlineEffect(ServiceCall call)
    {
        var effect = EffectOf(call);
        if (string.Equals(effect, "online", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return int.TryParse(effect, System.Globalization.NumberStyles.Integer,
                   System.Globalization.CultureInfo.InvariantCulture, out var effectId)
            && string.Equals(statics.Effect(effectId)?.Name, "online", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <c>Activate(itemID, effectName, target, repeat)</c>: handles the HUD's <c>online</c> effect through the same persisted module switch as <c>SetModuleOnline</c>.
    /// Other effects continue through the module lifecycle service.
    /// </summary>

    [Method("Activate")]
    public async ValueTask<PyValue> Activate(ServiceCall call)
    {
        var itemId = WireRead.Integer(call.Arg(0)) ?? 0;
        var effect = EffectOf(call);
        if (IsOnlineEffect(call))
        {
            var shipId = call.Session.GetInt("shipid") ?? BoundContextOf(call)?.LocationId ?? 0;
            return await SwitchAsync(call, online: true, shipIdOverride: shipId, moduleIdOverride: itemId);
        }
        if (effect is "649" or "650")
        {
            if (changeContainerAnchor is not null && BoundContextOf(call) is { LocationId: var location } &&
                call.Session.GetInt("solarsystemid") == location &&
                await changeContainerAnchor(call.Session, itemId, effect == "649", call.Cancellation))
                return new PyInt(1);
            return None;
        }
        var target = WireRead.Integer(call.Arg(2)) ?? 0;
        var repeat = (int)Math.Clamp(WireRead.Integer(call.Arg(3)) ?? 1, 1, int.MaxValue);
        if (BoundContextOf(call) is not null && call.Session.CharacterId is { } character)
        {
            using var access = Eve.Inventory.PgItemStore.AuthorizeSecureContainerItems(call.Session.SecureContainerGrants(), character,
                call.Session.DockedLocationId ?? call.Session.GetInt("solarsystemid") ?? 0, nowUnixMs());
            if (await activateBooster(character, itemId, effect, call.Session.DockedLocationId, call.Session.GetInt("shipid"), call.Cancellation) is true)
                return new PyInt(1);
        }
        if (await BatteryFireOrderAsync(call, itemId, effect, true, target))
        {
            return new PyInt(1);
        }
        await ModuleOrderAsync(call, m => m.ActivateAsync(call.Session, itemId, effect, target, repeat, call.Cancellation), starting: true);
        return new PyInt(1);
    }

    /// <summary><c>Deactivate(itemID, effectName)</c>: asks for an effect to stop; it does at the end of the cycle it is in.</summary>
    [Method("Deactivate")]
    public async ValueTask<PyValue> Deactivate(ServiceCall call)
    {
        var module = WireRead.Integer(call.Arg(0)) ?? 0;
        var effect = EffectOf(call);
        if (IsOnlineEffect(call))
        {
            var shipId = call.Session.GetInt("shipid") ?? BoundContextOf(call)?.LocationId ?? 0;
            return await SwitchAsync(call, online: false, shipIdOverride: shipId, moduleIdOverride: module);
        }
        if (await BatteryFireOrderAsync(call, module, effect, false, 0))
        {
            return new PyInt(1);
        }
        await ModuleOrderAsync(call, m => m.DeactivateAsync(call.Session, module, effect, call.Cancellation), starting: false);
        return new PyInt(1);
    }

    /// <summary><c>Overload(itemID, effectID)</c>: starts one fitted module's Dogma overload effect.</summary>
[Method("InjectSkillIntoBrain")]
    public ValueTask<PyValue> InjectSkillIntoBrain(ServiceCall call)
    {
        var ids = call.Arg(0) switch
        {
            PyList list => list.Items.Select(WireRead.Integer).OfType<long>().ToArray(),
            PyTuple tuple => tuple.Items.Select(WireRead.Integer).OfType<long>().ToArray(),
            _ => [],
        };
        return injectSkillBooks is null
            ? ValueTask.FromResult(None)
            : new ValueTask<PyValue>(injectSkillBooks(call.Session, ids, call.Cancellation));
    }

    [Method("Overload")]
    public async ValueTask<PyValue> Overload(ServiceCall call)
    {
        var module = WireRead.Integer(call.Arg(0)) ?? 0;
        var effect = (int)Math.Clamp(WireRead.Integer(call.Arg(1)) ?? 0, int.MinValue, int.MaxValue);
        await ModuleOrderAsync(call, modules => modules.OverloadAsync(call.Session, module, effect, true, call.Cancellation), starting: true);
        return InventoryWire.Id(module);
    }

    /// <summary><c>StopOverload(itemID, effectID)</c>: stops a fitted module's overload effect at its cycle boundary.</summary>
    [Method("StopOverload")]
    public async ValueTask<PyValue> StopOverload(ServiceCall call)
    {
        var module = WireRead.Integer(call.Arg(0)) ?? 0;
        var effect = (int)Math.Clamp(WireRead.Integer(call.Arg(1)) ?? 0, int.MinValue, int.MaxValue);
        await ModuleOrderAsync(call, modules => modules.OverloadAsync(call.Session, module, effect, false, call.Cancellation), starting: false);
        return InventoryWire.Id(module);
    }

    /// <summary><c>OverloadRack(itemID)</c>: overloads overloadable online modules in the fitted module's rack.</summary>
    [Method("OverloadRack")]
    public async ValueTask<PyValue> OverloadRack(ServiceCall call)
    {
        var module = WireRead.Integer(call.Arg(0)) ?? 0;
        var result = await ModuleOrderAsync(call, space => space.OverloadRackAsync(call.Session, module, true, call.Cancellation), starting: true);
        return new PyList([.. result.ModuleIds.Select(id => new PyLong(id))]);
    }

    /// <summary><c>StopOverloadRack(itemID)</c>: stops overload in the fitted module's rack.</summary>
    [Method("StopOverloadRack")]
    public async ValueTask<PyValue> StopOverloadRack(ServiceCall call)
    {
        var module = WireRead.Integer(call.Arg(0)) ?? 0;
        var result = await ModuleOrderAsync(call, space => space.OverloadRackAsync(call.Session, module, false, call.Cancellation), starting: false);
        return new PyList([.. result.ModuleIds.Select(id => new PyLong(id))]);
    }
}
