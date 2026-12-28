using Eve.Characters;
using Eve.Corporations;
using Eve.Macho;
using Eve.Marshal;

namespace Eve.Services.Corporations;

[Service("corpmgr")]
public sealed partial class CorpMgrService(
    CorporationStore store,
    PgCharacterStore characters,
    Eve.Inventory.PgItemStore? items = null,
    Eve.Inventory.ItemTypeCatalog? itemTypes = null,
    Eve.Corporations.CorporationOfficeStore? offices = null,
    Func<long, (long SolarSystemId, int? TypeId)?>? resolveAssetLocation = null,
    Func<long, CancellationToken, ValueTask<CorpMgrAggressionSettings?>>? readAggressionSettings = null,
    Func<long, long, long, long, int, CancellationToken, ValueTask<IReadOnlyList<CorpMgrAuditEvent>>>? readAuditEvents = null,
    Func<long, long?, CancellationToken, ValueTask<IReadOnlyList<Eve.Inventory.Item>>>? readAssetWraps = null,
    IReadOnlyDictionary<long, long>? npcCharacterCorporations = null,
    Func<long,CancellationToken,ValueTask<bool>>? readWarEligibility = null)
{
    private async Task<Corporation?> Resolve(ServiceCall call)
    {
        var corporationId = call.Arg(0) switch
        {
            PyInt id when id.Value > 0 => id.Value,
            PyLong id when id.Value > 0 => id.Value,
            _ => 0,
        };
        if (corporationId == 0 && call.Session.CharacterId is { } characterId)
            corporationId = (await characters.GetAsync(characterId, call.Cancellation))?.CorporationId ?? 0;
        return await store.GetAsync(corporationId, call.Cancellation);
    }
    [Method("GetPublicInfo")]
    public async ValueTask<PyValue> GetPublicInfo(ServiceCall call) => await Resolve(call) is { } c
        ? CorporationWire.PublicInfo(c,await store.MemberCountAsync(c.Id,call.Cancellation),
            readWarEligibility is not null && await readWarEligibility(c.Id,call.Cancellation),
            c.IsNpc ? null : await store.IssuedSharesAsync(c.Id,call.Cancellation)) : PyNone.Instance;
    [Method("GetCorporations")]
    public async ValueTask<PyValue> GetCorporations(ServiceCall call) => await Resolve(call) is { } c
        ? CorporationWire.Row(c,await store.MemberCountAsync(c.Id,call.Cancellation),
            readWarEligibility is not null && await readWarEligibility(c.Id,call.Cancellation),
            c.IsNpc ? null : await store.IssuedSharesAsync(c.Id,call.Cancellation)) : PyNone.Instance;
    [Method("GetCorporationIDForCharacter")]
    public async ValueTask<PyValue> GetCorporationIDForCharacter(ServiceCall call)
    {
        var id = call.Arg(0) switch { PyInt n => n.Value,PyLong n => n.Value,_ => 0 };
        if (id > 0 && await characters.GetAsync(id,call.Cancellation) is { CorporationId: > 0 } character)
            return new PyInt(character.CorporationId);
        if (id > 0 && npcCharacterCorporations is { } npcCorporations &&
            npcCorporations.TryGetValue(id, out var npcCorporationId) && npcCorporationId > 0)
            return new PyInt(npcCorporationId);
        if (id > 0 && id != call.Session.CharacterId)
            return PyNone.Instance;
        return new PyInt(call.Session.GetInt("corporationID") ?? call.Session.GetInt("corpid") ?? 1000004);
    }
}
