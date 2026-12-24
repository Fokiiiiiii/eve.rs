using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Modding;

/// <summary>A character in the game. The properties give its present state.</summary>
public sealed class ModPlayer(long characterId, ClientSession session)
{
    public long CharacterId { get; } = characterId;

    /// <summary>The connection of the client, for what the other members do not cover.</summary>
    public ClientSession Session { get; } = session;

    public bool IsOnline => !Session.IsClosed && Session.CharacterId == CharacterId;
    public long? CorporationId => Session.GetInt("corpid");
    public long? AllianceId => Session.GetInt("allianceid");
    public long? SolarSystemId => Session.GetInt("solarsystemid2") ?? Session.GetInt("solarsystemid");
    public long? StationId => Session.GetInt("stationid");
    public long? StructureId => Session.GetInt("structureid");
    public bool IsDocked => Session.DockedLocationId is not null;
    public long? ShipId => Session.GetInt("shipid");
    public bool IsGameMaster => GameMasterRoles.Has(Session, GameMasterRoles.Staff);

    /// <summary>
    /// Shows the player a text on the screen. The client's own <c>CustomNotify</c> message is used
    /// (<c>eve/client/script/parklife/gameui.py</c>, <c>OnRemoteMessage</c>), so it looks like the game's other notices.
    /// </summary>
    public void Notify(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (IsOnline)
            Session.SendNotification("OnRemoteMessage", "clientID", new PyStr("CustomNotify"), new PyDict([new(new PyStr("notify"), new PyStr(text))]));
    }

    /// <summary>Ends the player's connection; the client shows the reason.</summary>
    public void Disconnect(string reason) => Session.RequestDisconnect(reason);
}
