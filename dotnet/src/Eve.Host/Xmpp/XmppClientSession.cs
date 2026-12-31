using System.Text;

namespace Eve.Host.Xmpp;

/// <summary>
/// The protocol state of one client connection: the stream, SASL PLAIN with the character id and the chat token, resource
/// binding and the session request. The stanzas after that are handled by the chat rooms.
/// </summary>
internal sealed class XmppClientSession(XmppChatHub hub, Action<string> send, Action<string?> closeWith)
{
    public const int MaxAuthenticationTextChars = 512;

    private enum Phase
    {
        AwaitingSasl,
        AwaitingBind,
        Bound,
    }

    private Phase _phase = Phase.AwaitingSasl;
    private long _characterId;
    private XmppLink? _link;
    private bool _announcedAvailability;

    /// <summary>True once SASL succeeded: the connection then has no idle deadline.</summary>
    public bool Authenticated => _phase != Phase.AwaitingSasl;

      private bool _streamRestartRequested;

      public bool ConsumeStreamRestartRequest()
      {
          var requested = _streamRestartRequested;
          _streamRestartRequested = false;
          return requested;
      }

    public void OnStreamOpened()
    {
        send($"<?xml version='1.0'?><stream:stream from='{XmppXml.Escape(hub.Settings.Domain)}' version='1.0' xmlns='jabber:client' xmlns:stream='http://etherx.jabber.org/streams'>");
        send(_phase == Phase.AwaitingSasl
            ? $"<stream:features><mechanisms xmlns='{XmppXml.SaslNamespace}'><mechanism>PLAIN</mechanism></mechanisms></stream:features>"
            : $"<stream:features><bind xmlns='{XmppXml.BindNamespace}'/><session xmlns='{XmppXml.SessionNamespace}'/></stream:features>");
    }

    /// <summary>Handles one complete element under the stream.</summary>
    public void OnStanza(XmppElement element) =>
        OnStanzaAsync(element, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public async ValueTask OnStanzaAsync(XmppElement element, CancellationToken cancellationToken)
    {
        if (_phase != Phase.Bound && element.Name is "presence" or "message")
        {
            LogStanzaFailure(element, "not-authorized", "XMPP resource has not been bound");
            closeWith("not-authorized");
            return;
        }

        switch (element.Name)
        {
            case "auth":
                Authenticate(element);
                break;
            case "iq":
                await OnIqAsync(element, cancellationToken).ConfigureAwait(false);
                break;
            case "presence":
                await OnPresenceAsync(element, cancellationToken).ConfigureAwait(false);
                break;
            case "message":
                await OnMessageAsync(element, cancellationToken);
                break;
            default:
                if (_phase != Phase.Bound)
                {
                    XmppXml.LogFailure("stream", null, "not-authorized", "unexpected element before resource binding");
                    closeWith("not-authorized");
                }
                break;
        }
    }

    private async ValueTask OnPresenceAsync(XmppElement stanza, CancellationToken cancellationToken)
    {
        var target = stanza.Attribute("to");
        var type = stanza.Attribute("type");
        if (target is null && type is null or "unavailable")
        {
            if (type is null && !_announcedAvailability && _link is { } ready)
            {
                _announcedAvailability = true;
                var jid = XmppXml.Escape(ready.Jid);
                // The retail handler announces login on the first response after sending initial presence.
                send($"<presence from='{jid}' to='{jid}'/>");
                hub.JoinCurrentCorporationRoom(ready);
                hub.JoinCurrentLocalRoom(ready);
            }
            return;
        }

        if (_link is not { } link)
        {
            StanzaError(stanza, "cancel", "item-not-found", "no bound XMPP link");
            return;
        }
        if (RoomAddressRefusal(target, out var room, out var nickname, requireNickname: true) is { } addressRefusal)
        {
            StanzaError(stanza, "cancel", "item-not-found", addressRefusal);
            return;
        }
        room = hub.ResolveRoomName(link, room);

        if (type == "unavailable")
        {
            hub.LeaveRequestedRoom(link, room);
            return;
        }

        var muc = stanza.Child("x");
        var password = muc?.Child("password")?.Text ?? "";
        var historySeconds = long.TryParse(muc?.Child("history")?.Attribute("seconds"),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds) ? seconds : 0;
        if (await hub.JoinRequestedRoomAsync(link, room, nickname, password, stanza.Attribute("id"), historySeconds,
                cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            var errorType = refusal.Condition switch
            {
                "resource-constraint" => "wait",
                "forbidden" => "cancel",
                _ => "auth",
            };
            StanzaError(stanza, errorType, refusal.Condition, $"room join: {refusal.Reason}");
        }
    }

    private async ValueTask OnMessageAsync(XmppElement stanza, CancellationToken cancellationToken)
    {
        if (_link is not { } link)
        {
            StanzaError(stanza, "cancel", "feature-not-implemented", "no bound XMPP link");
            return;
        }
        if (RoomAddressRefusal(stanza.Attribute("to"), out var room, out _, requireNickname: false) is { } addressRefusal)
        {
            StanzaError(stanza, "cancel", "feature-not-implemented", addressRefusal);
            return;
        }
        room = hub.ResolveRoomName(link, room);

        var muc = stanza.Children.FirstOrDefault(child => child.Name == "x"
            && child.Attribute("xmlns") == "http://jabber.org/protocol/muc#user");
        var invite = muc?.Child("invite");
        if (invite is not null)
        {
            var target = invite.Attribute("to")?.Split('@')[0];
            var reason = invite.Child("reason")?.Text ?? "";
            if (!long.TryParse(target, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var targetCharacterId))
                StanzaError(stanza, "cancel", "not-allowed", "invite target has no numeric character ID");
            else if (await hub.RoomInviteRefusalAsync(link, room, targetCharacterId, reason, cancellationToken).ConfigureAwait(false) is { } refusal)
                StanzaError(stanza, "cancel", "not-allowed", refusal);
            return;
        }
        if (muc?.Child("decline") is { } decline)
        {
            var target = decline.Attribute("to")?.Split('@')[0];
            if (long.TryParse(target, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var inviterId))
                hub.DeclineRoomInvite(link, room, inviterId, decline.Child("reason")?.Text ?? "");
            return;
        }

        if (stanza.Attribute("type") != "groupchat")
        {
            StanzaError(stanza, "cancel", "feature-not-implemented", "message type is not groupchat or an invite");
            return;
        }
        if (stanza.Child("subject") is { } subject)
        {
            if (await hub.SetRoomMotdRefusalAsync(link, room, subject.Text, cancellationToken).ConfigureAwait(false) is { } refusal)
                StanzaError(stanza, "auth", "not-allowed", refusal);
            return;
        }
        var body = stanza.Child("body")?.Text ?? "";
        var (result, detail) = await hub.SendRoomMessageAsync(link, room, body, stanza.Attribute("id"), cancellationToken);
        switch (result)
        {
            case XmppChatHub.RoomMessageResult.Invalid:
                StanzaError(stanza, "wait", "resource-constraint", detail, "Invalid message body");
                break;
            case XmppChatHub.RoomMessageResult.Forbidden:
                StanzaError(stanza, "auth", "forbidden", detail);
                break;
            case XmppChatHub.RoomMessageResult.RateLimited:
                StanzaError(stanza, "wait", "resource-constraint", detail, "Rate limited");
                break;
        }
    }

    private string? RoomAddressRefusal(string? address, out string room, out string nickname, bool requireNickname)
    {
        room = "";
        nickname = "";
        if (address is null)
            return "missing room JID";
        var at = address.IndexOf('@');
        var slash = address.IndexOf('/');
        var domainEnd = slash < 0 ? address.Length : slash;
        if (at <= 0 || domainEnd <= at + 1)
            return "malformed room JID";
        if (!hub.IsConferenceDomain(address[(at + 1)..domainEnd]))
            return "room JID does not use the configured conference domain";
        if (requireNickname && (slash < 0 || slash == address.Length - 1))
            return "room presence JID is missing an occupant nickname";
        room = address[..at];
        if (slash >= 0)
            nickname = address[(slash + 1)..];
        return null;
    }

    private static void LogStanzaFailure(XmppElement stanza, string condition, string reason, string? roomAddress = null)
    {
        var address = roomAddress ?? stanza.Attribute("to");
        var room = address is not null && (roomAddress is not null || address.Contains('@'))
            ? XmppXml.Local(XmppXml.Bare(address)) : null;
        XmppXml.LogFailure(stanza.Name, room, condition, reason);
    }

    private void StanzaError(XmppElement stanza, string errorType, string condition, string reason, string? text = null)
    {
        LogStanzaFailure(stanza, condition, reason);
        var idAttribute = XmppXml.IdAttribute(stanza.Attribute("id"));
        var source = XmppXml.Escape(stanza.Attribute("to") ?? hub.Settings.Domain);
        var from = _link?.Jid;
        var fromAttribute = from is null ? "" : $" to='{XmppXml.Escape(from)}'";
        send($"<{stanza.Name} type='error' from='{source}'{idAttribute}{fromAttribute}>{ErrorPayload(errorType, condition, text)}</{stanza.Name}>");
    }

    private static string ErrorPayload(string type, string condition, string? text = null)
    {
        var code = condition switch
        {
            "not-authorized" => "401",
            "forbidden" => "403",
            "item-not-found" => "404",
            "not-allowed" => "405",
            "registration-required" => "407",
            "resource-constraint" => "500",
            "feature-not-implemented" => "501",
            _ => throw new ArgumentOutOfRangeException(nameof(condition)),
        };
        var detail = text is null ? "" : $"<text xmlns='{XmppXml.StanzasNamespace}'>{XmppXml.Escape(text)}</text>";
        return $"<error type='{type}' code='{code}'><{condition} xmlns='{XmppXml.StanzasNamespace}'/>{detail}</error>";
    }

    /// <summary>Called once the stream ends, after the connection is gone: the character's link (if bound) is released.</summary>
    public void OnClosed()
    {
        if (_link is { } link)
        {
            hub.LeaveAllRooms(link);
            hub.Unbind(link);
        }
    }

    private void Authenticate(XmppElement element)
    {
        if (_phase != Phase.AwaitingSasl)
        {
            XmppXml.LogFailure("auth", null, "not-authorized", "SASL was already completed on this stream");
            closeWith("not-authorized");
            return;
        }
        if (element.Attribute("mechanism") != "PLAIN")
        {
            Fail("invalid-mechanism", "unsupported SASL mechanism");
            return;
        }
        if (element.Text.Length > MaxAuthenticationTextChars)
        {
            Fail("invalid-mechanism", "SASL payload exceeds length limit");
            return;
        }
        if (!TryDecodePlain(element.Text, out var user, out var token) || !long.TryParse(user, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var characterId)
            || characterId <= 0)
        {
            Fail("not-authorized", "invalid SASL PLAIN payload or character ID");
            return;
        }
        if (!hub.Authenticate(characterId, token))
        {
            Fail("not-authorized", "SASL credentials did not match an active character session");
            return;
        }
        _characterId = characterId;
        _phase = Phase.AwaitingBind;
        _streamRestartRequested = true;
        send($"<success xmlns='{XmppXml.SaslNamespace}'/>");
    }

    private void Fail(string condition, string reason)
    {
        XmppXml.LogFailure("auth", null, condition, reason);
        send($"<failure xmlns='{XmppXml.SaslNamespace}'><{condition}/></failure>");
        closeWith(null);
    }

    private async ValueTask OnIqAsync(XmppElement iq, CancellationToken cancellationToken)
    {
        var id = iq.Attribute("id") ?? "";
        var type = iq.Attribute("type");
        var child = iq.Children.FirstOrDefault();
        if (_phase == Phase.AwaitingSasl)
        {
            Error(iq, "auth", "not-authorized", "IQ received before SASL authentication");
            return;
        }
        if (type is "set" && child?.Name == "bind" && _phase == Phase.AwaitingBind)
        {
            var requested = child.Child("resource")?.Text.Trim() ?? "";
            var resource = requested.Length > 0 && requested.Length <= 64 ? requested : "eveclient";
            var link = await hub.BindAsync(_characterId, resource, send, () => closeWith(null), cancellationToken).ConfigureAwait(false);
            if (link is null)
            {
                Error(iq, "cancel", "item-not-found", "authenticated character has no current game session to bind");
                return;
            }
            _link = link;
            _phase = Phase.Bound;
            send($"<iq type='result' id='{XmppXml.Escape(id)}'><bind xmlns='{XmppXml.BindNamespace}'><jid>{XmppXml.Escape(link.Jid)}</jid></bind></iq>");
            return;
        }
        if (type is "set" && child?.Name == "session" && _phase == Phase.Bound)
        {
            send($"<iq type='result' id='{XmppXml.Escape(id)}'/>");
            return;
        }
        if (type == "get" && child?.Name == "query" && child.Attribute("xmlns") == "urn:xmpp:eve_user_data"
            && _phase == Phase.Bound && _link is { } userDataLink)
        {
            var requestedJid = child.Attribute("jid") ?? userDataLink.Jid;
            var userData = await hub.ReadChatUserDataAsync(XmppXml.CharacterId(requestedJid), cancellationToken).ConfigureAwait(false);
            var userDataXml = hub.UserDataXml(XmppXml.CharacterId(requestedJid), userData);
            send($"<iq type='result' id='{XmppXml.Escape(id)}' from='{XmppXml.Escape(hub.Settings.Domain)}' to='{XmppXml.Escape(userDataLink.Jid)}'><query xmlns='urn:xmpp:eve_user_data' jid='{XmppXml.Escape(requestedJid)}'>{userDataXml}</query></iq>");
            return;
        }
        if ((type is "set" or "get") && child?.Name == "query"
            && child.Attribute("xmlns") is "urn:xmpp:expiring_record" or "urn:xmpp:expiring_record#search"
            && _phase == Phase.Bound && _link is { } restrictionLink
            && string.Equals(iq.Attribute("to"), hub.Settings.Domain, StringComparison.OrdinalIgnoreCase))
        {
            var roomAddress = child.Attribute("room") ?? "";
            var room = "";
            var hasRoom = !roomAddress.Contains('/') && hub.TryNormalizeRoomAddress(roomAddress, out room);
            var reason = hasRoom ? "unsupported temporary restriction IQ type and namespace" : "invalid room JID for temporary restrictions";
            if (hasRoom && type == "get" && child.Attribute("xmlns") == "urn:xmpp:expiring_record#search")
            {
                var category = child.Attribute("category")?.ToLowerInvariant() ?? "";
                var (items, refusal) = await hub.ReadPlayerRoomTemporaryRestrictionsAsync(restrictionLink, room, category, cancellationToken).ConfigureAwait(false);
                if (refusal is null)
                {
                    var canonicalRoom = $"{room}@{hub.ConferenceDomain}";
                    send($"<iq type='result' id='{XmppXml.Escape(id)}' from='{XmppXml.Escape(hub.Settings.Domain)}' to='{XmppXml.Escape(restrictionLink.Jid)}'><query xmlns='urn:xmpp:expiring_record#search' room='{XmppXml.Escape(canonicalRoom)}' category='{XmppXml.Escape(category)}'>{items}</query></iq>");
                    return;
                }
                reason = refusal;
            }
            else if (hasRoom && type == "set" && child.Attribute("xmlns") == "urn:xmpp:expiring_record")
            {
                var jid = child.Attribute("jid") ?? "";
                var jidAt = jid.IndexOf('@');
                var targetIdText = jidAt > 0 && jid.IndexOf('@', jidAt + 1) < 0
                    && string.Equals(jid[(jidAt + 1)..], restrictionLink.Domain, StringComparison.OrdinalIgnoreCase)
                    ? jid[..jidAt] : "";
                var category = child.Attribute("category")?.ToLowerInvariant() ?? "";
                var action = child.Attribute("action")?.ToLowerInvariant() ?? "";
                var hasDuration = long.TryParse(child.Attribute("duration"), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var durationSeconds);
                var validTargetAndAction = long.TryParse(targetIdText, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var targetCharacterId)
                    && targetCharacterId > 0 && action is "set" or "delete"
                    && (action == "delete" || hasDuration && durationSeconds > 0);
                reason = "invalid temporary restriction target, action or duration";
                if (validTargetAndAction)
                {
                    var refusal = await hub.SetPlayerRoomTemporaryRestrictionRefusalAsync(restrictionLink, room, targetCharacterId,
                        category, action, hasDuration ? durationSeconds : 0, cancellationToken).ConfigureAwait(false);
                    if (refusal is null)
                    {
                        send($"<iq type='result' id='{XmppXml.Escape(id)}' from='{XmppXml.Escape(hub.Settings.Domain)}' to='{XmppXml.Escape(restrictionLink.Jid)}'/>");
                        return;
                    }
                    reason = refusal;
                }
            }
            LogStanzaFailure(iq, "not-authorized", reason, roomAddress);
            send($"<iq type='error' id='{XmppXml.Escape(id)}' from='{XmppXml.Escape(hub.Settings.Domain)}' to='{XmppXml.Escape(restrictionLink.Jid)}'>{ErrorPayload("cancel", "not-authorized")}</iq>");
            return;
        }
        if (type == "set" && child?.Name == "query" && child.Attribute("xmlns") == "http://jabber.org/protocol/muc#admin"
            && _phase == Phase.Bound && _link is { } adminSetLink)
        {
            var to = iq.Attribute("to") ?? "";
            var at = to.IndexOf('@');
            var item = child.Child("item");
            var targetJid = item?.Attribute("jid");
            var targetAt = targetJid?.IndexOf('@') ?? -1;
            var targetIdText = targetAt > 0 && targetJid!.IndexOf('@', targetAt + 1) < 0
                && string.Equals(targetJid[(targetAt + 1)..], adminSetLink.Domain, StringComparison.OrdinalIgnoreCase)
                ? targetJid[..targetAt]
                : targetJid is null ? item?.Attribute("nick") : null;
            if (at <= 0 || !hub.IsConferenceDomain(to[(at + 1)..]) || item is null
                || !long.TryParse(targetIdText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var targetCharacterId)
                || targetCharacterId <= 0)
            {
                Error(iq, "auth", "not-allowed", "invalid room JID or character target for room administration");
                return;
            }
            var refusal = await hub.SetPlayerRoomAdminItemRefusalAsync(adminSetLink, to[..at], targetCharacterId, item, cancellationToken).ConfigureAwait(false);
            if (refusal is null)
            {
                send($"<iq type='result' id='{XmppXml.Escape(id)}' from='{XmppXml.Escape(to)}' to='{XmppXml.Escape(adminSetLink.Jid)}'/>");
                return;
            }
            Error(iq, "cancel", "not-authorized", refusal);
            return;
        }
        var unsupportedReason = "unsupported IQ type or payload";
        if (type == "get" && child?.Name == "query" && child.Attribute("xmlns") == "http://jabber.org/protocol/muc#admin"
            && _phase == Phase.Bound && _link is { } adminQueryLink)
        {
            var to = iq.Attribute("to") ?? "";
            var at = to.IndexOf('@');
            var item = child.Child("item");
            unsupportedReason = "invalid room JID or missing item for room administration query";
            if (at > 0 && hub.IsConferenceDomain(to[(at + 1)..]) && item is not null)
            {
                var queryAttribute = item.Attribute("affiliation") is not null ? "affiliation" : "role";
                var queryValue = item.Attribute(queryAttribute) ?? "";
                var room = to[..at];
                var refusal = hub.ReadRoomAdminItemsRefusal(adminQueryLink, room, queryAttribute, queryValue, out var items);
                if (refusal is null)
                {
                    send($"<iq type='result' id='{XmppXml.Escape(id)}'><query xmlns='http://jabber.org/protocol/muc#admin'>{items}</query></iq>");
                    return;
                }
                unsupportedReason = refusal;
            }
        }
        if ((type is "get" or "set") && child?.Name == "query" && child.Attribute("xmlns") == "http://jabber.org/protocol/muc#owner"
            && _phase == Phase.Bound && _link is { } ownerLink)
        {
            var to = iq.Attribute("to") ?? "";
            var at = to.IndexOf('@');
            var reason = "invalid room JID for room owner request";
            if (at > 0 && !to.Contains('/') && hub.IsConferenceDomain(to[(at + 1)..]) && hub.TryNormalizeRoomAddress(to, out var room))
            {
                if (type == "get")
                {
                    var refusal = hub.ReadPlayerRoomConfigRefusal(ownerLink, room, out var config);
                    if (refusal is null)
                    {
                        send($"<iq type='result' id='{XmppXml.Escape(id)}' from='{XmppXml.Escape(to)}' to='{XmppXml.Escape(ownerLink.Jid)}'>{config}</iq>");
                        return;
                    }
                    reason = refusal;
                }
                else
                {
                    var refusal = child.Child("destroy") is not null
                        ? await hub.DestroyPlayerRoomRefusalAsync(ownerLink, room, cancellationToken).ConfigureAwait(false)
                        : await hub.ConfigurePlayerRoomRefusalAsync(ownerLink, room, child, cancellationToken).ConfigureAwait(false);
                    if (refusal is null)
                    {
                        send($"<iq type='result' id='{XmppXml.Escape(id)}' from='{XmppXml.Escape(to)}' to='{XmppXml.Escape(ownerLink.Jid)}'/>");
                        return;
                    }
                    reason = refusal;
                }
            }
            Error(iq, "auth", "not-allowed", reason);
            return;
        }
        if (type == "get" && child?.Name == "query" && _phase == Phase.Bound && _link is { } bound)
        {
            const string discoInfo = "http://jabber.org/protocol/disco#info";
            const string discoItems = "http://jabber.org/protocol/disco#items";
            var to = iq.Attribute("to") ?? "";
            var ns = child.Attribute("xmlns");
            var node = child.Attribute("node");
            var conference = hub.IsConferenceDomain(to);
            if (conference && ns == discoItems)
            {
                SendDiscovery(discoItems, hub.LocalRoomItemsXml(bound, node), node);
                return;
            }
            if (conference && ns == discoInfo && string.IsNullOrEmpty(node))
            {
                SendDiscovery(discoInfo, XmppChatHub.ConferenceInfoXml());
                return;
            }
            if ((ns == discoInfo || ns == discoItems) && (conference ? ns == discoInfo : to.Contains('@')))
            {
                var address = conference ? node ?? "" : to;
                if (hub.TryNormalizeRoomAddress(address, out var room) &&
                    hub.TryReadRoomDiscovery(bound, hub.ResolveRoomName(bound, room), ns == discoInfo, conference, out var payload))
                    SendDiscovery(ns, payload, node);
                else
                    Error(iq, "cancel", "item-not-found", "room discovery is unavailable");
                return;
            }

            void SendDiscovery(string xmlns, string payload, string? resultNode = null)
            {
                var nodeAttribute = resultNode is null ? "" : $" node='{XmppXml.Escape(resultNode)}'";
                send($"<iq type='result' id='{XmppXml.Escape(id)}' from='{XmppXml.Escape(to)}' to='{XmppXml.Escape(bound.Jid)}'><query xmlns='{xmlns}'{nodeAttribute}>{payload}</query></iq>");
            }
        }
        Error(iq, "cancel", "feature-not-implemented", unsupportedReason);
    }

    private void Error(XmppElement iq, string errorType, string condition, string reason)
    {
        LogStanzaFailure(iq, condition, reason);
        var id = iq.Attribute("id") ?? "";
        var to = iq.Attribute("from");
        var toAttribute = to is null ? "" : $" to='{XmppXml.Escape(to)}'";
        send($"<iq type='error' id='{XmppXml.Escape(id)}'{toAttribute}>{ErrorPayload(errorType, condition)}</iq>");
    }

    /// <summary>SASL PLAIN: base64 of <c>authzid NUL authcid NUL password</c>. The authcid is the character id.</summary>
    private static bool TryDecodePlain(string base64, out string user, out string token)
    {
        user = "";
        token = "";
        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(base64.Trim());
        }
        catch (FormatException)
        {
            return false;
        }
        var parts = Encoding.UTF8.GetString(decoded).Split('\0');
        if (parts.Length != 3)
            return false;
        user = parts[1];
        token = parts[2];
        return user.Length > 0 && token.Length > 0;
    }
}
