using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host.Xmpp;

[Service("XmppChatMgr")]
public sealed partial class XmppChatMgrService(XmppChatHub hub)
{
    private const string RookieHelpChannel = "system_263238_263259";

    [Method("Hostname")]
    public PyValue Hostname(ServiceCall call) => new PyStr(hub.Settings.Domain);

    [Method("GetDeprecatedPrefsFallback")]
    public PyValue GetDeprecatedPrefsFallback(ServiceCall call) => new PyStr(hub.Settings.ConnectHost);

    [Method("GetRookieChannel")]
    public PyValue GetRookieChannel(ServiceCall call) => new PyStr(RookieHelpChannel);

    [Method("EnsureResourceWarsChannelExists")]
    public PyValue EnsureResourceWarsChannelExists(ServiceCall call) =>
        hub.EnsureResourceWarsChannel(PositiveId(call.Arg(0))) is { } room ? new PyStr(room) : PyNone.Instance;

    [Method("GetHelpChannel")]
    public PyValue GetHelpChannel(ServiceCall call)
    {
        var languageValue = call.Arg(0) is PyNone ? call.Session.Get("languageID") : call.Arg(0);
        var tag = languageValue switch
        {
            PyStr { Value.Length: <= 32 } text => text.Value,
            PyWString { Value.Length: <= 32 } text => text.Value,
            PyBytes { Value.Length: <= 32 } bytes => JsSemantics.StringValue(bytes),
            _ => null,
        };
        var language = tag?.Split('-', '_')[0].ToLowerInvariant();
        var room = language switch
        {
            "de" => "system_263238_263267",
            "ru" => "system_263238_263301",
            "ja" => "system_263238_263302",
            "fr" => "system_263238_504075",
            "ko" => "system_263238_553782",
            _ => "system_263238_263262",
        };
        return new PyStr(room);
    }

    [Method("SetMotd")]
    public async Task<PyValue> SetMotd(ServiceCall call)
    {
        var room = JsSemantics.StringValue(call.Arg(0)) ?? "";
        var motd = JsSemantics.StringValue(call.Arg(1)) ?? "";
        return await hub.SetOrganizationMotdAsync(call.Session, room, motd, call.Cancellation).ConfigureAwait(false)
            ? PyBool.True
            : PyBool.False;
    }

    [Method("CreatePlayerOwnedChannel")]
    public async Task<PyValue> CreatePlayerOwnedChannel(ServiceCall call)
    {
        var name = JsSemantics.StringValue(call.Arg(0)) ?? "";
        var room = await hub.CreatePlayerChannelAsync(call.Session, name, call.Cancellation).ConfigureAwait(false);
        return room is null ? PyNone.Instance : new PyStr(room);
    }

    [Method("AddCharacterToChannel")]
    public async Task<PyValue> AddCharacterToChannel(ServiceCall call)
    {
        var room = (JsSemantics.StringValue(call.Arg(0)) ?? "").Split('@')[0].Trim();
        var characterId = PositiveId(call.Arg(1));
        var reason = JsSemantics.StringValue(call.Arg(2)) ?? "";
        return await hub.AddCharacterToChannelAsync(call.Session, room, characterId, reason, call.Cancellation).ConfigureAwait(false)
            ? PyBool.True
            : PyBool.False;
    }

    [Method("GrantChannelOwnership")]
    public async Task<PyValue> GrantChannelOwnership(ServiceCall call)
    {
        var room = (JsSemantics.StringValue(call.Arg(0)) ?? "").Split('@')[0].Trim();
        return await hub.GrantPlayerChannelOwnershipAsync(call.Session, room, call.Cancellation).ConfigureAwait(false)
            ? PyBool.True
            : PyBool.False;
    }

    [Method("GMMute")]
    public async Task<PyValue> GMMute(ServiceCall call)
    {
        var room = (JsSemantics.StringValue(call.Arg(0)) ?? "").Split('@')[0].Trim();
        var characterId = PositiveId(call.Arg(1));
        var reason = JsSemantics.StringValue(call.Arg(2)) ?? "";
        var durationSeconds = PositiveId(call.Arg(3));
        return await hub.GmMutePlayerChannelAsync(call.Session, room, characterId, reason, durationSeconds, call.Cancellation)
            .ConfigureAwait(false)
            ? PyBool.True
            : PyBool.False;
    }

    [Method("GMUnmute")]
    public async Task<PyValue> GMUnmute(ServiceCall call)
    {
        var room = (JsSemantics.StringValue(call.Arg(0)) ?? "").Split('@')[0].Trim();
        var characterId = PositiveId(call.Arg(1));
        return await hub.GmUnmutePlayerChannelAsync(call.Session, room, characterId, call.Cancellation)
            .ConfigureAwait(false)
            ? PyBool.True
            : PyBool.False;
    }

    [Method("CreatePrivateChannel")]
    public PyValue CreatePrivateChannel(ServiceCall call)
    {
        var targetCharacterId = PositiveId(call.Arg(0));
        var room = hub.PrivateRoomName(call.Session, targetCharacterId);
        return room is null ? PyNone.Instance : new PyStr(room);
    }

    [Method("ResyncSystemChannelAccess")]
    public PyValue ResyncSystemChannelAccess(ServiceCall call) =>
        Eve.Services.Py.List(hub.ResyncChannels(call.Session).Select(channel => (PyValue)new PyStr(channel)).ToArray());

    private static long PositiveId(PyValue value) => value switch
    {
        PyInt number when number.Value > 0 => number.Value,
        PyLong number when number.Value > 0 => number.Value,
        _ => 0,
    };
}
