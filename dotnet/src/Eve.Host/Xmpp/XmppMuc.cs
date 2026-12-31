using System.Text;
using Eve.Services;

namespace Eve.Host.Xmpp;

public sealed partial class XmppChatHub
{
    private const int MaxRoomNameLength = 96;
    private const int MaxNicknameLength = 64;
    private const int MaxRoomMessageCharacters = 2048;
    private const int MaxPlayerSubjectCharacters = 4000;
    private const int MaxRoomJoinsPerConnection = 32;
    private const string MucNamespace = "http://jabber.org/protocol/muc";
    private const string MucUserNamespace = "http://jabber.org/protocol/muc#user";
    private const string DiscoItemsNamespace = "http://jabber.org/protocol/disco#items";
    private const string DiscoInfoNamespace = "http://jabber.org/protocol/disco#info";

    private readonly Dictionary<(string Room, long CharacterId), XmppOccupant> _occupants = [];
    private long _occupancyVersion;
    private readonly Dictionary<long, DateTimeOffset> _lastRoomMessage = [];
    private readonly Dictionary<long, DateTimeOffset> _lastPrivateInvite = [];
    private readonly RecentLocalSpeakers<(string Room, long CharacterId)> _visibleLocalSpeakers;
    private readonly Dictionary<string, string> _roomMotd = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _playerSubjectWrites = new(1, 1);

    internal string ConferenceDomain => $"conference.{Settings.Domain}";

    internal bool IsConferenceDomain(string? domain) =>
        string.Equals(domain, ConferenceDomain, StringComparison.OrdinalIgnoreCase);

    private const string CorporationRoomPrefix = "corp_";

    private static string? CorporationRoom(ClientSession? session) => session?.GetInt("corpid") is { } id && id > 0
        ? CorporationRoomPrefix + Format(id) : null;

    internal string ResolveRoomName(XmppLink link, string room) =>
        room.Equals("corp", StringComparison.OrdinalIgnoreCase)
            ? CorporationRoom(SessionOf(link.CharacterId)) ?? "corp"
            : NormalizeCorporationRoomName(room);

    private static string NormalizeCorporationRoomName(string room)
    {
        var prefixLength = room.StartsWith(CorporationRoomPrefix, StringComparison.OrdinalIgnoreCase) ? CorporationRoomPrefix.Length
            : room.StartsWith("corpid_", StringComparison.OrdinalIgnoreCase) ? "corpid_".Length : 0;
        return prefixLength > 0 && room.Length <= MaxRoomNameLength && long.TryParse(room.AsSpan(prefixLength), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0
            ? CorporationRoomPrefix + Format(id) : room;
    }

    internal bool TryNormalizeRoomAddress(string address, out string room)
    {
        room = address.Trim();
        var at = room.IndexOf('@');
        if (at >= 0 && (at == 0 || room.IndexOf('@', at + 1) >= 0 || room.Contains('/') || !IsConferenceDomain(room[(at + 1)..])))
        {
            room = "";
            return false;
        }
        if (at >= 0)
            room = room[..at];
        if (!ValidRoomName(room))
            return false;
        room = NormalizeCorporationRoomName(room);
        return true;
    }

    private static bool IsPublicHelpChannel(string room) => room is
        "system_263238_263259" or "system_263238_263262" or "system_263238_263267"
        or "system_263238_263301" or "system_263238_263302" or "system_263238_504075"
        or "system_263238_553782";

    private static string StaticChannelDisplayName(string room) => room switch
    {
        "system_263238_263259" => "Rookie Help",
        "system_263238_263262" => "English Help",
        "system_263238_263267" => "German Help",
        "system_263238_263301" => "Russian Help",
        "system_263238_263302" => "Japanese Help",
        "system_263238_504075" => "French Help",
        "system_263238_553782" => "Korean Help",
        _ => room,
    };

    internal IReadOnlyList<string> DiscoverLocalRooms(XmppLink link)
    {
        var session = SessionOf(link.CharacterId);
        if (session is null) return [];
        return StaticAccessChannels(session)
            .Concat(["system_263238_263259", "system_263238_263262", "system_263238_263267", "system_263238_263301", "system_263238_263302", "system_263238_504075", "system_263238_553782"])
            .Concat(PlayerChannels?.AvailableTo(link.CharacterId, session.GetInt("corpid") ?? 0, session.GetInt("allianceid") ?? 0)
                .Select(channel => channel.RoomName) ?? [])
            .Distinct(StringComparer.Ordinal)
            .OrderBy(room => room, StringComparer.Ordinal)
            .ToArray();
    }

    internal const string LocalRoomUnavailable = "local room does not match the active solar system";

    private bool CanAccessRoom(ClientSession? session, long characterId, string room) =>
        RoomAccessRefusal(session, characterId, room) is null;

    private string? RoomAccessRefusal(ClientSession? session, long characterId, string room)
    {
        if (!ValidRoomName(room))
            return "invalid room name";
        if (session is null)
            return "no active game session for character";
        if (room == "corp" || room.StartsWith(CorporationRoomPrefix, StringComparison.Ordinal))
        {
            var currentRoom = CorporationRoom(session);
            if (currentRoom is null)
                return "active game session has no corporation";
            return room == currentRoom ? null : $"corporation membership mismatch (current room: {currentRoom})";
        }
        if (StaticAccessChannels(session).Contains(room, StringComparer.Ordinal)
            || IsPublicHelpChannel(room) || IsEnsuredResourceWarsRoom(room) || HasPrivateRoomAccess(session, room))
            return null;
        if (LocalChatRooms.IsLocalRoom(room))
            return LocalRoomUnavailable;
        if (room.StartsWith("player_", StringComparison.Ordinal))
            return PlayerChannels is { } channels
                ? channels.JoinRefusal(room, characterId, session.GetInt("corpid") ?? 0, session.GetInt("allianceid") ?? 0)
                : "player room store is not configured";
        if (IsSessionScopedRoom(room))
            return "room does not match active session affiliation";
        if (room.StartsWith("private_", StringComparison.Ordinal))
            return "character is not a participant in the private room";
        return "room is unknown or unavailable to the active session";
    }

    private bool IsEnsuredResourceWarsRoom(string room)
    {
        const string prefix = "resourcewars_";
        return room.StartsWith(prefix, StringComparison.Ordinal)
            && long.TryParse(room.AsSpan(prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var instanceId)
            && instanceId > 0
            && HasResourceWarsInstance(instanceId);
    }

    internal bool TryJoinRoom(XmppLink link, string room, string nickname, string password,
        out IReadOnlyList<XmppOccupant> occupants, bool clearMissingMotd = false)
    {
        if (JoinRoomRefusal(link, room, nickname, password, out occupants, clearMissingMotd: clearMissingMotd) is not { } refusal)
            return true;
        XmppXml.LogFailure("presence", room, refusal.Condition, $"room join: {refusal.Reason}");
        return false;
    }

    internal sealed record RoomJoinFailure(string Condition, string Reason);

    internal async ValueTask<RoomJoinFailure?> JoinRequestedRoomAsync(XmppLink link, string room, string nickname,
        string password, string? requestId, long historySeconds, CancellationToken cancellationToken)
    {
        var blocked = historySeconds > 0 || TryPrivateRoomMembers(room, out _, out _)
            ? await ReadBlockedOwnersAsync(link.CharacterId, cancellationToken).ConfigureAwait(false)
            : [];
        return JoinRoomRefusal(link, room, nickname, password, out _, requestId, historySeconds, blocked);
    }

    private RoomJoinFailure? JoinRoomRefusal(XmppLink link, string room, string nickname, string password,
        out IReadOnlyList<XmppOccupant> occupants, string? requestId = null, long historySeconds = 0,
        IReadOnlyList<long>? blockedOwners = null, bool clearMissingMotd = false)
    {
        occupants = [];
        if (!ValidRoomName(room))
            return new("item-not-found", "invalid room name");
        if (!ValidNickname(nickname))
            return new("not-allowed", "invalid occupant nickname");
        nickname = link.CharacterId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        PruneRoomMembers(room);
        var delayed = LocalChatRooms.IsDelayedRoom(room);
        var hidden = (link.AccountRole & Eve.Services.GameMasterRoles.ChtInvisible) != 0;
        var alreadyJoined = false;
        var self = new XmppOccupant(link, nickname);
        lock (_gate)
        {
            if (!_linkByCharacter.TryGetValue(link.CharacterId, out var bound) || !ReferenceEquals(bound, link))
                return new("forbidden", "XMPP link is no longer bound for character");
            var session = SessionOf(link.CharacterId);
            if (RoomAccessRefusal(session, link.CharacterId, room) is { } refusal)
                return new(refusal is LocalRoomUnavailable or XmppPlayerChannelStore.RoomDoesNotExist
                    ? "forbidden" : "registration-required", refusal);
            var playerChannel = PlayerChannels?.Get(room);
            if (playerChannel is { PasswordRequired: true } && !playerChannel.IsAdministrator(link.CharacterId)
                && !string.Equals(playerChannel.Password, password, StringComparison.Ordinal))
            {
                // V24.02 handles 407 by granting ownership and retrying. Its staff-only 401 handler instead creates a byte-string password.
                var canGrant = session is not null && GameMasterRoles.Has(session, GameMasterRoles.ChatAdministrator | GameMasterRoles.Gml);
                return canGrant
                    ? new("registration-required", "room ownership required to join without a password")
                    : new("not-authorized", "room password missing or incorrect");
            }
            var key = (room, link.CharacterId);
            var isCorporationRoom = room == CorporationRoom(session);
            var isLocalRoom = LocalChatRooms.IsLocalRoom(room);
            var isAutomaticRoom = isCorporationRoom || isLocalRoom;
            if (!isAutomaticRoom && !_occupants.ContainsKey(key)
                && _occupants.Keys.Count(item => item.CharacterId == link.CharacterId
                    && !LocalChatRooms.IsLocalRoom(item.Room)) >= MaxRoomJoinsPerConnection)
                return new("resource-constraint", "room join limit reached for character");
            if (isLocalRoom)
            {
                link.FollowsLocalRoom = true;
                var staleLocalRooms = _occupants.Keys.Where(item => item.CharacterId == link.CharacterId
                    && item.Room != room && LocalChatRooms.IsLocalRoom(item.Room)).ToArray();
                foreach (var stale in staleLocalRooms)
                    LeaveRoom(link, stale.Room, rememberHistory: false);
            }
            if (_occupants.TryGetValue(key, out var current))
            {
                if (!ReferenceEquals(current.Link, link))
                    return new("forbidden", "occupant belongs to a different XMPP link");
                alreadyJoined = true;
                self = current;
            }
            else
            {
                RestoreHistoryPosition(room, self);
                _occupants[key] = self;
                _occupancyVersion++;
                if (AcceptRoomInvite(room, link) is { } historyStart)
                {
                    self.MessageSequence = historyStart;
                    historySeconds = RoomHistoryRetentionSeconds;
                }
            }
            // An explicit join can follow automatic membership; replay its roster to this client.
            if (!alreadyJoined || isAutomaticRoom && requestId is not null)
                occupants = _occupants.Where(pair => pair.Key.Room == room && pair.Key.CharacterId != link.CharacterId
                    && IsDiscoverableOccupant(pair, delayed)).Select(pair => pair.Value).ToArray();

            if (alreadyJoined && (!isAutomaticRoom || requestId is null))
            {
                if (requestId is not null)
                    link.Send(Presence(room, self, link.Jid, selfPresence: true, requestId: requestId));
                ReplayRoomHistory(room, self, historySeconds, blockedOwners);
                return null;
            }
            var userData = UserDataXml(link.CharacterId);
            if (!alreadyJoined && !hidden && !delayed && occupants.Count > 0)
            {
                var joined = PresenceParts(room, self, selfPresence: false, userData: userData);
                foreach (var occupant in occupants)
                    occupant.Link.Send(joined.For(occupant.Link.Jid));
            }
            link.Send(Presence(room, self, link.Jid, selfPresence: true, requestId: requestId, userData: userData));
            foreach (var occupant in occupants)
                link.Send(Presence(room, occupant, link.Jid, selfPresence: false));
            var motd = playerChannel?.Subject ?? _roomMotd.GetValueOrDefault(room);
            if (playerChannel is not null || motd is { Length: > 0 }
                || isCorporationRoom && (motd is not null || clearMissingMotd)
                || room.StartsWith("alliance_", StringComparison.Ordinal))
                link.Send(RoomSubject(room, "admin", link.Jid, motd ?? ""));
            else if (room.StartsWith("fleet_", StringComparison.Ordinal) && FleetChatIsReady(session, room))
                SendFleetSubject(room, link);
            ReplayRoomHistory(room, self, historySeconds, blockedOwners);
            return null;
        }
    }

    internal void LeaveRequestedRoom(XmppLink link, string room)
    {
        lock (_gate)
        {
            if (LocalChatRooms.IsLocalRoom(room) && SessionOf(link.CharacterId) is { } session && room == LocalRoom(session))
                link.FollowsLocalRoom = false;
            LeaveRoom(link, room);
        }
    }

    internal void LeaveRoom(XmppLink link, string room, bool rememberHistory = true)
    {
        lock (_gate)
        {
            var key = (room, link.CharacterId);
            if (!_occupants.TryGetValue(key, out var leaving) || !ReferenceEquals(leaving.Link, link))
                return;
            _occupants.Remove(key);
            _occupancyVersion++;
            if (rememberHistory)
                RememberHistoryPosition(room, leaving);
            else if (_roomHistory.TryGetValue(room, out var history))
                history.Departures.Remove(link.CharacterId);
            var visible = (!LocalChatRooms.IsDelayedRoom(room) || _visibleLocalSpeakers.Remove(key))
                && (link.AccountRole & Eve.Services.GameMasterRoles.ChtInvisible) == 0;
            var remaining = _occupants.Where(pair => pair.Key.Room == room
                && (pair.Value.Link.AccountRole & Eve.Services.GameMasterRoles.ChtInvisible) == 0).Select(pair => pair.Value).ToArray();
            if (remaining.Length == 0 && !_occupants.Keys.Any(key => key.Room == room))
                RetireEmptyResourceWarsChannel(room);
            var userData = UserDataXml(link.CharacterId);
            if (visible && remaining.Length > 0)
            {
                var normalLocal = room.StartsWith("local_", StringComparison.Ordinal);
                var left = PresenceParts(room, leaving, selfPresence: false, available: false, userData: userData);
                foreach (var occupant in remaining)
                {
                    occupant.Link.Send(left.For(occupant.Link.Jid));
                    if (normalLocal)
                        occupant.Link.Send(RoomBody(XmppXml.Escape(RoomJid(room, "admin")), XmppXml.Escape(occupant.Link.Jid),
                            $"{{\"cmd\":\"leave\",\"charid\":{Format(link.CharacterId)}}}", ""));
                }
            }
            link.Send(Presence(room, leaving, link.Jid, selfPresence: true, available: false, userData: userData));
        }
    }

    internal void LeaveAllRooms(XmppLink link)
    {
        string[] rooms;
        lock (_gate)
            rooms = _occupants.Keys.Where(key => key.CharacterId == link.CharacterId).Select(key => key.Room).ToArray();
        foreach (var room in rooms)
            LeaveRoom(link, room);
    }

    internal Func<Eve.Modding.ModChatLine, CancellationToken, Task<string?>>? Moderate { get; set; }

    internal static string? BodyError(string body)
    {
        if (body.Length == 0)
            return "empty message body";
        if (body.Length > MaxRoomMessageCharacters && body.EnumerateRunes().Count() > MaxRoomMessageCharacters)
            return "message exceeds character limit";
        if (body.Any(character => char.IsControl(character) && character is not '\n' and not '\t'))
            return "message contains disallowed control characters";
        return null;
    }

    internal enum RoomMessageResult { Sent, Invalid, Forbidden, RateLimited }

    internal async ValueTask<(RoomMessageResult Result, string Reason)> SendRoomMessageAsync(
        XmppLink link, string room, string body, string? requestId, CancellationToken cancellationToken)
    {
        if (BodyError(body) is { } error)
            return (RoomMessageResult.Invalid, error);
        PruneRoomMembers(room);
        var session = SessionOf(link.CharacterId);
        if (RoomAccessRefusal(session, link.CharacterId, room) is { } refusal)
            return (RoomMessageResult.Forbidden, refusal);
        var playerChannel = PlayerChannels?.Get(room);
        if (playerChannel is not null && !playerChannel.CanSpeak(link.CharacterId,
                session?.GetInt("corpid") ?? 0, session?.GetInt("allianceid") ?? 0))
            return (RoomMessageResult.Forbidden, playerChannel.IsMuted(link.CharacterId)
                ? "character is muted in the player room" : "player room requires speaking membership");

        // The window can send before the explicit join arrives or after the old stream is replaced.
        var isAutomaticRoom = room == CorporationRoom(session) || LocalChatRooms.IsLocalRoom(room);
        if (isAutomaticRoom)
        {
            bool joined;
            lock (_gate)
                joined = _occupants.TryGetValue((room, link.CharacterId), out var occupant) && ReferenceEquals(occupant.Link, link);
            if (!joined && JoinRoomRefusal(link, room, Format(link.CharacterId), "", out _) is { } joinRefusal)
                return (RoomMessageResult.Forbidden, $"implicit room join: {joinRefusal.Reason}");
        }

        XmppOccupant sender;
        XmppOccupant[] recipients;
        long occupancyVersion;
        var visible = (link.AccountRole & Eve.Services.GameMasterRoles.ChtInvisible) == 0;
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (!_linkByCharacter.TryGetValue(link.CharacterId, out var bound) || !ReferenceEquals(bound, link))
                return (RoomMessageResult.Forbidden, "XMPP link is no longer bound for character");
            if (isAutomaticRoom && RoomAccessRefusal(SessionOf(link.CharacterId), link.CharacterId, room) is { } currentRefusal)
                return (RoomMessageResult.Forbidden, currentRefusal);
            if (!_occupants.TryGetValue((room, link.CharacterId), out sender!))
                return (RoomMessageResult.Forbidden, "character is not an occupant of the room");
            if (!ReferenceEquals(sender.Link, link))
                return (RoomMessageResult.Forbidden, "room occupant belongs to a different XMPP link");
            if (_lastRoomMessage.TryGetValue(link.CharacterId, out var last) && now - last < TimeSpan.FromMilliseconds(750))
                return (RoomMessageResult.RateLimited, "per-character message rate limit");
            _lastRoomMessage[link.CharacterId] = now;
            recipients = RoomOccupants(room);
            occupancyVersion = _occupancyVersion;
        }

        var senderIdentity = new ChatSender(link.CharacterId, session?.GetInt("corpid") ?? 0, session?.GetInt("allianceid") ?? 0);
        var from = XmppXml.Escape(RoomJid(room, sender.Nickname));
        var safeBody = XmppXml.Escape(body);
        if (body[0] == '!' && TryCommand is { } tryCommand)
        {
            // the client keeps its own line as undelivered until it hears it back, and the answer belongs below it
            var answers = new CommandAnswers(answer => SendSystemLine(link, room, answer));
            var isCommand = tryCommand(link.Session, link.CharacterId, body, answers.Add);
            if (isCommand)
                link.Send(RoomBody(from, XmppXml.Escape(link.Jid), safeBody, XmppXml.IdAttribute(requestId)));
            answers.Open();
            if (isCommand)
                return (RoomMessageResult.Sent, "");
        }
        if (Moderate is { } moderate)
        {
            var message = await moderate(new(room, link.CharacterId, body, now.ToUnixTimeMilliseconds()), cancellationToken);
            if (message is null)
                return (RoomMessageResult.Forbidden, "message refused by moderation");
            if (message != body)
                safeBody = XmppXml.Escape(message);
        }
        while (true)
        {
            var recipientIds = recipients.Where(recipient => !ReferenceEquals(recipient.Link, link))
                .Select(recipient => recipient.Link.CharacterId).ToArray();
            var blocks = await ReadRoomBlocksAsync(recipientIds, cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (!_occupants.TryGetValue((room, link.CharacterId), out var currentSender) || !ReferenceEquals(currentSender, sender))
                    return (RoomMessageResult.Forbidden, "sender left the room before delivery");
                if (occupancyVersion != _occupancyVersion)
                {
                    occupancyVersion = _occupancyVersion;
                    recipients = RoomOccupants(room);
                    // The block result is sparse; compare membership against all requested IDs.
                    var checkedIds = recipientIds.ToHashSet();
                    if (recipients.Any(recipient => !ReferenceEquals(recipient.Link, link)
                            && !checkedIds.Contains(recipient.Link.CharacterId)))
                        continue;
                }
                DeliverRoomMessage(room, sender, senderIdentity, recipients, blocks, visible, from, safeBody, requestId);
                return (RoomMessageResult.Sent, "");
            }
        }
    }

    /// <summary>Holds the answers of a command back until the client has heard its own line.</summary>
    private sealed class CommandAnswers(Action<string> send)
    {
        private readonly object _gate = new();
        private List<string>? _waiting = [];

        public void Add(string answer)
        {
            lock (_gate)
            {
                if (_waiting is null)
                    send(answer);
                else
                    _waiting.Add(answer);
            }
        }

        public void Open()
        {
            lock (_gate)
            {
                foreach (var answer in _waiting ?? [])
                    send(answer);
                _waiting = null;
            }
        }
    }

    private const int SystemOwnerId = 1; // const.ownerSystem of the client

    /// <summary>
    /// Shows a system line to one or all occupants through the <c>speak</c> command of the room's administrator (<c>xmppchatsvc.py</c>, <c>_HandleMessageFromAdmin</c>).
    /// </summary>
    internal int SendSystem(string room, long? characterId, string speaker, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(speaker);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var line = $"[{speaker}] {text}";
        if (BodyError(line) is not null)
            throw new ArgumentException("Invalid system line.", nameof(text));
        PruneRoomMembers(room);
        lock (_gate)
        {
            var count = 0;
            foreach (var occupant in RoomOccupants(room))
            {
                if (characterId is not null && occupant.Link.CharacterId != characterId)
                    continue;
                SendSystemLine(occupant.Link, room, line);
                count++;
            }
            return count;
        }
    }

    private void SendSystemLine(XmppLink link, string room, string text)
    {
        var command = System.Text.Json.JsonSerializer.Serialize(new { cmd = "speak", charid = SystemOwnerId, messageText = text.Replace("\n", "<br>", StringComparison.Ordinal) });
        link.Send(RoomBody(XmppXml.Escape(RoomJid(room, "admin")), XmppXml.Escape(link.Jid), XmppXml.Escape(command)));
    }

    private XmppOccupant[] RoomOccupants(string room) =>
        _occupants.Where(pair => pair.Key.Room == room).Select(pair => pair.Value).ToArray();

    private void ExpireLocalSpeaker((string Room, long CharacterId) key)
    {
        if (!_occupants.TryGetValue(key, out var speaker))
            return;
        var left = PresenceParts(key.Room, speaker, selfPresence: false, available: false);
        foreach (var observer in RoomOccupants(key.Room))
            if (!ReferenceEquals(observer, speaker))
                observer.Link.Send(left.For(observer.Link.Jid));
    }

    private void DeliverRoomMessage(string room, XmppOccupant sender, ChatSender senderIdentity,
        XmppOccupant[] recipients, IReadOnlyDictionary<long, IReadOnlyList<long>> blocks, bool visible,
        string from, string safeBody, string? requestId)
    {
        var delayed = LocalChatRooms.IsDelayedRoom(room);
        var firstMessage = delayed && visible && _visibleLocalSpeakers.MarkSpoken((room, senderIdentity.CharacterId));
        if (firstMessage)
        {
            foreach (var recipient in recipients)
                if (!ReferenceEquals(recipient, sender)
                    && _visibleLocalSpeakers.Contains((room, recipient.Link.CharacterId))
                    && (recipient.Link.AccountRole & GameMasterRoles.ChtInvisible) == 0)
                    sender.Link.Send(Presence(room, recipient, sender.Link.Jid, selfPresence: false));
        }

        var joined = firstMessage ? PresenceParts(room, sender, selfPresence: false) : default;
        var sequence = ++_messageSequence;
        if (visible)
            RememberRoomMessage(room, sequence, senderIdentity, from, safeBody);
        foreach (var recipient in recipients)
        {
            var self = ReferenceEquals(recipient, sender);
            recipient.MessageSequence = sequence;
            if (!self && blocks.TryGetValue(recipient.Link.CharacterId, out var blocked) && senderIdentity.IsBlockedBy(blocked))
                continue;
            if (firstMessage)
                recipient.Link.Send(self ? Presence(room, sender, recipient.Link.Jid, true) : joined.For(recipient.Link.Jid));
            recipient.Link.Send(RoomBody(from, XmppXml.Escape(recipient.Link.Jid), safeBody,
                self ? XmppXml.IdAttribute(requestId) : ""));
        }
    }

    internal async ValueTask<string?> SetRoomMotdRefusalAsync(XmppLink link, string room, string motd, CancellationToken cancellationToken)
    {
        var session = SessionOf(link.CharacterId);
        if (RoomAccessRefusal(session, link.CharacterId, room) is { } refusal)
            return refusal;
        lock (_gate)
        {
            if (!_occupants.TryGetValue((room, link.CharacterId), out var occupant))
                return "character is not an occupant of the room";
            if (!ReferenceEquals(occupant.Link, link))
                return "room occupant belongs to a different XMPP link";
        }
        if (PlayerChannels is { } channels && channels.Get(room) is { } channel)
        {
            if (!channel.IsAdministrator(link.CharacterId))
                return "room subject requires room administrator authority";
            if ((motd.Length > MaxPlayerSubjectCharacters && motd.EnumerateRunes().Count() > MaxPlayerSubjectCharacters)
                || HasDisallowedChatControls(motd))
                return "invalid room subject";
            await _playerSubjectWrites.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (_gate)
                    if (!_occupants.TryGetValue((room, link.CharacterId), out var current) || !ReferenceEquals(current.Link, link))
                        return "character left the room";
                if (!await channels.SetSubjectAsync(room, link.CharacterId, motd, cancellationToken).ConfigureAwait(false))
                    return "room administrator authority changed";
                lock (_gate)
                    foreach (var recipient in RoomOccupants(room))
                        recipient.Link.Send(RoomSubject(room, "admin", recipient.Link.Jid, motd));
            }
            finally
            {
                _playerSubjectWrites.Release();
            }
            return null;
        }
        if (session is null || !CanSetOrganizationMotd(session, room))
            return "room subject requires chat management authority for the active organization";
        if (!ValidMotd(motd))
            return "room subject exceeds the length limit or contains disallowed control characters";
        return await SetOrganizationMotdAsync(session, room, motd, cancellationToken).ConfigureAwait(false)
            ? null : "active session or authority changed while setting room subject";
    }

    internal bool SetOrganizationMotd(ClientSession session, string address, string motd)
    {
        if (!TryNormalizeRoomAddress(address, out var room)
            || !CanSetOrganizationMotd(session, room)
            || !ValidMotd(motd)
            || session.CharacterId is not { } characterId
            || !ReferenceEquals(SessionOf(characterId), session))
            return false;

        XmppOccupant[] recipients;
        lock (_gate)
        {
            _roomMotd[room] = motd;
            recipients = _occupants.Where(pair => pair.Key.Room == room).Select(pair => pair.Value).ToArray();
        }
        foreach (var recipient in recipients)
            recipient.Link.Send(RoomSubject(room, "admin", recipient.Link.Jid, motd));
        return true;
    }

    internal async ValueTask<bool> SetOrganizationMotdAsync(ClientSession session, string address, string motd, CancellationToken cancellationToken)
    {
        if (!TryNormalizeRoomAddress(address, out var room)
            || !CanSetOrganizationMotd(session, room)
            || !ValidMotd(motd)
            || session.CharacterId is not { } characterId
            || !ReferenceEquals(SessionOf(characterId), session))
            return false;

        if (_motdStore is not null)
            await _motdStore.SetAsync(room, motd, cancellationToken).ConfigureAwait(false);
        return SetOrganizationMotd(session, room, motd);
    }

    private static bool ValidMotd(string motd)
    {
        const int maxOrganizationMotdCharacters = 4000;
        return (motd.Length <= maxOrganizationMotdCharacters || motd.EnumerateRunes().Count() <= maxOrganizationMotdCharacters)
            && !HasDisallowedChatControls(motd);
    }

    private static bool HasDisallowedChatControls(string text) =>
        text.Any(character => char.IsControl(character) && character is not '\n' and not '\t');

    private static bool CanSetOrganizationMotd(ClientSession session, string room)
    {
        if (room == CorporationRoom(session))
            return ((session.GetInt("corprole") ?? 0) &
                (Eve.Corporations.CorporationRoles.Director | Eve.Corporations.CorporationRoles.ChatManager)) != 0;
        if (session.GetInt("allianceid") is { } allianceId && allianceId > 0 && room == $"alliance_{allianceId}")
            return IsCorporationDirector(session);
        return false;
    }

    private static bool IsCorporationDirector(ClientSession session) =>
        ((long)(session.GetInt("corprole") ?? 0) & Eve.Corporations.CorporationRoles.Director) != 0;

    private string RoomSubject(string room, string nickname, string to, string motd) =>
        $"<message from='{XmppXml.Escape(RoomJid(room, nickname))}' to='{XmppXml.Escape(to)}' type='groupchat'><subject>{XmppXml.Escape(motd)}</subject></message>";

    internal string LocalRoomItemsXml(XmppLink link, string? node)
    {
        const string searchPrefix = "byname/";
        var search = node?.StartsWith(searchPrefix, StringComparison.OrdinalIgnoreCase) == true
            // The client XML-escapes the display name before quoting the node attribute.
            ? System.Net.WebUtility.HtmlDecode(node[searchPrefix.Length..]).Trim()
            : null;
        if (search == "" || (search is null && node is not (null or "" or "forme")))
            return "";

        var items = DiscoverLocalRooms(link).Select(room =>
        {
            var channel = PlayerChannels?.Get(room);
            var displayName = channel?.DisplayName ?? StaticChannelDisplayName(room);
            if (search is not null && !displayName.Equals(search, StringComparison.OrdinalIgnoreCase))
                return "";
            var affiliation = channel is null ? "" : channel.IsOwner(link.CharacterId) ? "owner" : "member";
            var itemNode = affiliation.Length == 0 ? "" : $" node='{affiliation}'";
            return $"<item jid='{XmppXml.Escape(room + "@" + ConferenceDomain)}' name='{XmppXml.Escape(displayName)}'{itemNode}/>";
        });
        return string.Concat(items);
    }

    internal bool TryReadRoomDiscovery(XmppLink link, string room, bool info, bool conferenceNode, out string xml)
    {
        xml = "";
        var session = SessionOf(link.CharacterId);
        var channel = PlayerChannels?.Get(room);
        var canAccess = CanAccessRoom(session, link.CharacterId, room);
        // A player room's name is also requested to display a failed join to a known public room.
        if (!canAccess && !(info && conferenceNode && channel is { MembersOnly: false }))
            return false;

        PruneRoomMembers(room);
        lock (_gate)
        {
            var delayed = LocalChatRooms.IsDelayedRoom(room);
            var occupants = _occupants.Where(pair => canAccess && pair.Key.Room == room && IsDiscoverableOccupant(pair, delayed));
            if (info)
            {
                var name = channel?.DisplayName ?? StaticChannelDisplayName(room);
                xml = $"<identity category='conference' type='text' name='{XmppXml.Escape(name)}'/><feature var='{MucNamespace}'/>"
                    + "<x xmlns='jabber:x:data' type='result'><field var='muc#roominfo_occupants'>"
                    + $"<value>{Format(occupants.Count())}</value></field></x>";
            }
            else
            {
                xml = string.Concat(occupants.Select(pair =>
                    $"<item jid='{XmppXml.Escape(RoomJid(room, pair.Value.Nickname))}' name='{XmppXml.Escape(pair.Value.Nickname)}'/>"));
            }
            return true;
        }
    }

    private bool IsDiscoverableOccupant(KeyValuePair<(string Room, long CharacterId), XmppOccupant> pair, bool delayed) =>
        (!delayed || _visibleLocalSpeakers.Contains(pair.Key))
        && (pair.Value.Link.AccountRole & GameMasterRoles.ChtInvisible) == 0;

    internal static string ConferenceInfoXml() =>
        $"<identity category='conference' type='text'/><feature var='{DiscoItemsNamespace}'/><feature var='{DiscoInfoNamespace}'/><feature var='{MucNamespace}'/><feature var='muc_temporary'/><feature var='muc_open'/>";

    internal string? ReadRoomAdminItemsRefusal(XmppLink link, string room, string queryAttribute, string queryValue, out string xml)
    {
        xml = "";
        if (RoomAccessRefusal(SessionOf(link.CharacterId), link.CharacterId, room) is { } refusal)
            return refusal;
        var playerChannel = PlayerChannels?.Get(room);
        var actorIsAdmin = playerChannel?.IsAdministrator(link.CharacterId) == true;
        var actorIsStaff = (link.AccountRole & (Eve.Services.GameMasterRoles.ChatAdministrator | Eve.Services.GameMasterRoles.Gml)) != 0;
        if (!actorIsAdmin && !actorIsStaff)
            return "room administrator or chat staff authority is required";
        if (queryAttribute is not ("affiliation" or "role")
            || queryAttribute == "affiliation" && queryValue is not ("owner" or "admin" or "member" or "outcast")
            || queryAttribute == "role" && queryValue is not ("moderator" or "participant" or "visitor"))
            return "invalid affiliation or role filter for room administration query";

        if (playerChannel is not null)
        {
            var live = LiveRoomOccupants(room);
            IEnumerable<long> characterIds = (queryAttribute, queryValue) switch
            {
                ("affiliation", "owner") => playerChannel.OwnerCharacterIds.Append(playerChannel.OwnerCharacterId),
                ("affiliation", "admin") => playerChannel.AdminCharacterIds.Concat(live
                    .Where(occupant => (occupant.Link.AccountRole & (Eve.Services.GameMasterRoles.ChatAdministrator | Eve.Services.GameMasterRoles.Gml)) != 0)
                    .Select(occupant => occupant.Link.CharacterId)),
                ("affiliation", "member") => playerChannel.InvitedCharacterIds.Where(id => !playerChannel.IsBanned(id))
                    .Concat(playerChannel.AllowedCorporationIds).Concat(playerChannel.AllowedAllianceIds),
                ("affiliation", "outcast") => playerChannel.DeniedCharacterIds
                    .Concat(playerChannel.DeniedCorporationIds).Concat(playerChannel.DeniedAllianceIds),
                ("role", "visitor") => playerChannel.MutedCharacterIds.Concat(playerChannel.TemporaryMutedCharacterIds)
                    .Concat(live.Select(occupant => occupant.Link.CharacterId)
                        .Where(id => RoleFor(playerChannel, id, SessionOf(id)) == "visitor")),
                ("role", "moderator") => playerChannel.OwnerCharacterIds.Append(playerChannel.OwnerCharacterId)
                    .Concat(playerChannel.AdminCharacterIds).Concat(live
                        .Where(occupant => (occupant.Link.AccountRole & (Eve.Services.GameMasterRoles.ChatAdministrator | Eve.Services.GameMasterRoles.Gml)) != 0)
                        .Select(occupant => occupant.Link.CharacterId)),
                ("role", "participant") => playerChannel.InvitedCharacterIds.Concat(playerChannel.VoicedCharacterIds)
                    .Concat(live.Select(occupant => occupant.Link.CharacterId))
                    .Where(id => RoleFor(playerChannel, id, SessionOf(id)) == "participant"),
                _ => [],
            };
            xml = string.Concat(characterIds.Where(id => id > 0).Distinct().Order()
                .Select(id =>
                {
                    var textId = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var jid = $"{textId}@{link.Domain}";
                    return queryAttribute == "affiliation"
                        ? $"<item jid='{XmppXml.Escape(jid)}' nick='{textId}' affiliation='{AffiliationFor(playerChannel, id)}'/>"
                        : $"<item jid='{XmppXml.Escape(jid)}' nick='{textId}' role='{RoleFor(playerChannel, id, SessionOf(id))}'/>";
                }).ToArray());
            return null;
        }

        lock (_gate)
        {
            xml = string.Concat(_occupants
                .Where(pair => pair.Key.Room == room
                    && (pair.Value.Link.AccountRole & Eve.Services.GameMasterRoles.ChtInvisible) == 0)
                .Select(pair =>
                {
                    var occupant = pair.Value;
                    var staff = (occupant.Link.AccountRole & (Eve.Services.GameMasterRoles.ChatAdministrator | Eve.Services.GameMasterRoles.Gml)) != 0;
                    var affiliation = staff ? "admin" : "member";
                    var role = staff ? "moderator" : "participant";
                    var actual = queryAttribute == "affiliation" ? affiliation : role;
                    if (actual != queryValue)
                        return "";
                    var jid = $"{occupant.Link.CharacterId.ToString(System.Globalization.CultureInfo.InvariantCulture)}@{occupant.Link.Domain}";
                    return $"<item jid='{XmppXml.Escape(jid)}' affiliation='{affiliation}' role='{role}'/>";
                })
                .ToArray());
        }
        return null;
    }

    private string? PlayerRoomAdminRefusal(XmppLink link, XmppPlayerChannel channel, bool requireOwner = false)
    {
        if (SessionOf(link.CharacterId) is not { } session || !ReferenceEquals(SessionOf(link.CharacterId), session))
            return "no current game session for character";
        if (requireOwner)
            return channel.IsOwner(link.CharacterId) ? null : "room owner authority is required";
        var staff = (link.AccountRole & (Eve.Services.GameMasterRoles.ChatAdministrator | Eve.Services.GameMasterRoles.Gml)) != 0;
        return channel.IsAdministrator(link.CharacterId) || staff ? null : "room administrator or chat staff authority is required";
    }

    internal string? ReadPlayerRoomConfigRefusal(XmppLink link, string room, out string xml)
    {
        xml = "";
        if (PlayerChannels?.Get(room) is not { } channel)
            return "player room does not exist";
        if (PlayerRoomAdminRefusal(link, channel) is { } refusal)
            return refusal;

        if (!channel.IsOwner(link.CharacterId)
            && (link.AccountRole & (GameMasterRoles.ChatAdministrator | GameMasterRoles.Gml)) == 0)
            return null;

        static string Field(string name, string value, bool boolean = false) =>
            $"<field var='{name}'{(boolean ? " type='boolean'" : " type='text-single'")}><value>{XmppXml.Escape(value)}</value></field>";
        xml = "<query xmlns='http://jabber.org/protocol/muc#owner'><x xmlns='jabber:x:data' type='form'>"
            + "<field var='FORM_TYPE' type='hidden'><value>http://jabber.org/protocol/muc#roomconfig</value></field>"
            + Field("muc#roomconfig_roomname", channel.DisplayName)
            + Field("muc#roomconfig_roomdesc", channel.Description)
            + Field("muc#roomconfig_passwordprotectedroom", channel.PasswordRequired ? "1" : "0", true)
            + Field("muc#roomconfig_roomsecret", channel.Password)
            + Field("muc#roomconfig_membersonly", channel.MembersOnly ? "1" : "0", true)
            + Field("muc#roomconfig_allowinvites", channel.AllowInvites ? "1" : "0", true)
            + Field("members_by_default", channel.MembersByDefault ? "1" : "0", true)
            + Field("muc#roomconfig_persistentroom", "1", true)
            + "</x></query>";
        return null;
    }

    internal async ValueTask<string?> ConfigurePlayerRoomRefusalAsync(XmppLink link, string room, XmppElement query, CancellationToken cancellationToken)
    {
        if (PlayerChannels is not { } channels || channels.Get(room) is not { } channel)
            return "player room does not exist";
        if (PlayerRoomAdminRefusal(link, channel) is { } refusal)
            return refusal;

        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var form = query.Child("x");
        if (form is null || form.Attribute("xmlns") != "jabber:x:data" || form.Attribute("type") != "submit")
            return "missing submitted room configuration form";
        foreach (var field in form.Children.Where(child => child.Name == "field"))
        {
            if (field.Attribute("var") is not { } name || field.Children.Count(child => child.Name == "value") != 1
                || !fields.TryAdd(name, field.Child("value")!.Text))
                return "unnamed, repeated or non-scalar room configuration field";
        }
        if (fields.GetValueOrDefault("FORM_TYPE") != "http://jabber.org/protocol/muc#roomconfig")
            return "invalid room configuration form type";

        static bool ReadBool(Dictionary<string, string> values, string key, bool current, out bool value)
        {
            value = current;
            if (!values.TryGetValue(key, out var text)) return true;
            if (text is "1" || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)) { value = true; return true; }
            if (text is "0" || string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)) { value = false; return true; }
            return false;
        }
        if (!ReadBool(fields, "muc#roomconfig_passwordprotectedroom", channel.PasswordRequired, out var passwordRequired)
            || !ReadBool(fields, "muc#roomconfig_membersonly", channel.MembersOnly, out var membersOnly)
            || !ReadBool(fields, "members_by_default", channel.MembersByDefault, out var membersByDefault)
            || !ReadBool(fields, "muc#roomconfig_allowinvites", channel.AllowInvites, out var allowInvites))
            return "invalid boolean room configuration field";
        var displayName = fields.GetValueOrDefault("muc#roomconfig_roomname", channel.DisplayName);
        var description = fields.GetValueOrDefault("muc#roomconfig_roomdesc", channel.Description);
        var password = passwordRequired ? fields.GetValueOrDefault("muc#roomconfig_roomsecret", channel.Password) : "";
        if (!await channels.ConfigureAsync(room, displayName, description, password, passwordRequired, membersOnly,
                membersByDefault, cancellationToken, fields.ContainsKey("muc#roomconfig_allowinvites") ? allowInvites : null).ConfigureAwait(false))
            return "player room store refused the configuration update";

        lock (_gate)
        {
            if (password != channel.Password || passwordRequired != channel.PasswordRequired || membersOnly != channel.MembersOnly)
                _roomHistory.Remove(room);
        }
        RefreshRoomPresence(room, channel);
        if (!string.Equals(displayName.Trim(), channel.DisplayName, StringComparison.Ordinal))
        {
            var roomAddress = XmppXml.Escape($"{room}@{ConferenceDomain}");
            lock (_gate)
                foreach (var recipient in RoomOccupants(room))
                    recipient.Link.Send($"<message from='{roomAddress}' to='{XmppXml.Escape(recipient.Link.Jid)}' type='groupchat'><x xmlns='{MucUserNamespace}'><status code='104'/></x></message>");
        }
        return null;
    }

    internal async ValueTask<string?> DestroyPlayerRoomRefusalAsync(XmppLink link, string room, CancellationToken cancellationToken)
    {
        if (PlayerChannels is not { } channels || channels.Get(room) is not { } channel)
            return "player room does not exist";
        if (PlayerRoomAdminRefusal(link, channel, requireOwner: true) is { } refusal)
            return refusal;
        if (!await channels.DeleteAsync(room, cancellationToken).ConfigureAwait(false))
            return "player room store did not delete the room";
        SchedulePlayerRestrictionExpiry();
        PruneRoomMembers(room);
        lock (_gate)
            _roomHistory.Remove(room);
        return null;
    }

    internal async ValueTask<bool> SetPlayerRoomOwnerAsync(
        XmppLink link,
        string room,
        long targetCharacterId,
        CancellationToken cancellationToken)
    {
        var session = SessionOf(link.CharacterId);
        var channel = PlayerChannels?.Get(room);
        var staff = (link.AccountRole & (Eve.Services.GameMasterRoles.ChatAdministrator | Eve.Services.GameMasterRoles.Gml)) != 0;
        if (session is null || !ReferenceEquals(SessionOf(link.CharacterId), session)
            || channel is null || !channel.IsOwner(link.CharacterId) && !staff || targetCharacterId <= 0)
            return false;
        if (!await PlayerChannels!.SetOwnerAsync(room, targetCharacterId, cancellationToken).ConfigureAwait(false))
            return false;

        RefreshRoomPresence(room, channel);
        return true;
    }

    internal async ValueTask<string?> SetPlayerRoomAdminItemRefusalAsync(
        XmppLink link,
        string room,
        long targetCharacterId,
        XmppElement item,
        CancellationToken cancellationToken)
    {
        if (targetCharacterId <= 0)
            return "invalid character target for room administration";
        if (PlayerChannels is not { } channels || channels.Get(room) is not { } channel)
            return "player room does not exist";
        if (PlayerRoomAdminRefusal(link, channel) is { } refusal)
            return refusal;
        var staff = (link.AccountRole & (Eve.Services.GameMasterRoles.ChatAdministrator | Eve.Services.GameMasterRoles.Gml)) != 0;

        if (item.Attribute("affiliation") is { } affiliation)
        {
            var reason = item.Child("reason")?.Text.Trim();
            if (reason is "corporation" or "alliance")
            {
                if (affiliation is not ("member" or "outcast" or "none"))
                    return "unsupported organization affiliation for room administration";
                if (await channels.SetOrganizationAffiliationAsync(room, targetCharacterId,
                        alliance: reason == "alliance", affiliation: affiliation, cancellationToken: cancellationToken).ConfigureAwait(false) is null)
                    return "player room store refused the organization affiliation update";
                RefreshRoomPresence(room, channel);
                return null;
            }

            if (affiliation is not ("owner" or "admin" or "member" or "outcast" or "none"))
                return "unsupported character affiliation for room administration";
            var actorIsOwner = channel.IsOwner(link.CharacterId) || staff;
            if ((affiliation is "owner" or "admin") && !actorIsOwner)
                return "granting owner or administrator requires owner or chat staff authority";
            if ((channel.IsOwner(targetCharacterId) || channel.AdminCharacterIds.Contains(targetCharacterId)) && !actorIsOwner)
                return "changing an owner or administrator requires owner or chat staff authority";
            if (channel.OwnerCharacterId == targetCharacterId && affiliation != "owner" && channel.OwnerCharacterIds.Count == 0)
                return "cannot remove the last room owner";

            if (await channels.SetAffiliationAsync(room, targetCharacterId, affiliation,
                    reason: item.Child("reason")?.Text.Trim() ?? "", byCharacterId: link.CharacterId,
                    cancellationToken: cancellationToken).ConfigureAwait(false) is null)
                return "player room store refused the character affiliation update";
            SchedulePlayerRestrictionExpiry();
            RefreshRoomPresence(room, channel);
            return null;
        }

        var role = item.Attribute("role");
        if (role is not ("visitor" or "participant" or "none"))
            return "unsupported character role for room administration";
        if ((channel.IsOwner(targetCharacterId) || channel.AdminCharacterIds.Contains(targetCharacterId))
            && !channel.IsOwner(link.CharacterId) && !staff)
            return "changing an owner or administrator role requires owner or chat staff authority";
        if (role == "none")
        {
            XmppLink? target;
            lock (_gate)
                target = _occupants.TryGetValue((room, targetCharacterId), out var occupant) ? occupant.Link : null;
            if (target is not null) LeaveRoom(target, room);
            return null;
        }
        if (await channels.SetRoleAsync(room, targetCharacterId, role,
                reason: item.Child("reason")?.Text.Trim() ?? "", byCharacterId: link.CharacterId,
                cancellationToken: cancellationToken, grantSpeakingMembership: true).ConfigureAwait(false) is null)
            return "player room store refused the character role update";
        SchedulePlayerRestrictionExpiry();
        RefreshRoomPresence(room, channel, targetCharacterId);
        return null;
    }

    internal async ValueTask<string?> SetPlayerRoomTemporaryRestrictionRefusalAsync(
        XmppLink link,
        string room,
        long targetCharacterId,
        string category,
        string action,
        long durationSeconds,
        CancellationToken cancellationToken)
    {
        if (targetCharacterId <= 0 || category is not ("ban" or "mute") || action is not ("set" or "delete"))
            return "invalid temporary restriction target, category or action";
        if (PlayerChannels is not { } channels || channels.Get(room) is not { } channel)
            return "player room does not exist";
        if (PlayerRoomAdminRefusal(link, channel) is { } refusal)
            return refusal;
        if (!channel.IsOwner(link.CharacterId) && channel.IsAdministrator(targetCharacterId))
            return "restricting a room administrator requires owner authority";

        if (action == "set")
        {
            if (await channels.SetTemporaryRestrictionAsync(room, targetCharacterId, category, durationSeconds,
                    "", link.CharacterId, cancellationToken).ConfigureAwait(false) is null)
                return "player room store refused the temporary restriction";
        }
        else
            await channels.DeleteRestrictionAsync(room, targetCharacterId, category, cancellationToken).ConfigureAwait(false);

        SchedulePlayerRestrictionExpiry();
        RefreshRoomPresence(room, channel, category == "mute" ? targetCharacterId : null);
        return null;
    }

    // The deadline is durable; the notification only concerns occupants on this process.
    private void SchedulePlayerRestrictionExpiry()
    {
        const string timerKey = "xmpp.player-restrictions.expire";
        if (_localTimers is null)
            return;
        lock (_gate)
        {
            if (PlayerChannels?.TimeUntilRestrictionExpiry() is { } delay)
                _localTimers.Set(timerKey, delay, ExpirePlayerRestrictions);
            else
                _localTimers.Cancel(timerKey);
        }
    }

    private void ExpirePlayerRestrictions()
    {
        if (PlayerChannels is not { } channels)
            return;
        lock (_gate)
        {
            var expired = channels.TakeExpiredRestrictions();
            SchedulePlayerRestrictionExpiry();
            foreach (var mutes in expired.Where(restriction => restriction.Category == "mute").GroupBy(restriction => restriction.ChannelId))
            {
                var room = $"player_{Format(mutes.Key)}";
                if (channels.Get(room) is not { } channel)
                    continue;
                var recipients = RoomOccupants(room);
                foreach (var mute in mutes)
                {
                    if (!_occupants.TryGetValue((room, mute.CharacterId), out var occupant))
                        continue;
                    var session = SessionOf(mute.CharacterId);
                    var status = PresenceRole(channel, occupant.Link);
                    if (status.Role != "participant"
                        || channel.IsBanned(mute.CharacterId, session?.GetInt("corpid") ?? 0, session?.GetInt("allianceid") ?? 0))
                        continue;

                    var hidden = (occupant.Link.AccountRole & GameMasterRoles.ChtInvisible) != 0;
                    var data = UserDataXml(mute.CharacterId);
                    foreach (var recipient in recipients)
                    {
                        var self = ReferenceEquals(recipient.Link, occupant.Link);
                        if (self || !hidden && (recipient.Link.AccountRole & GameMasterRoles.ChtInvisible) == 0)
                            recipient.Link.Send(Presence(room, occupant, recipient.Link.Jid, self, status: status, userData: data));
                    }
                }
            }
        }
    }

    internal async ValueTask<(string Items, string? Refusal)> ReadPlayerRoomTemporaryRestrictionsAsync(
        XmppLink link,
        string room,
        string category,
        CancellationToken cancellationToken)
    {
        if (category is not ("ban" or "mute"))
            return ("", "invalid temporary restriction search category");
        if (PlayerChannels is not { } channels || channels.Get(room) is not { } channel)
            return ("", "player room does not exist");
        if (PlayerRoomAdminRefusal(link, channel) is { } refusal)
            return ("", refusal);

        var restrictions = await channels.ListTemporaryRestrictionsAsync(room, category, cancellationToken)
            .ConfigureAwait(false);
        var items = new List<string>(restrictions.Count);
        foreach (var restriction in restrictions)
        {
            var target = restriction.CharacterId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var targetData = await ReadChatUserDataAsync(restriction.CharacterId, cancellationToken).ConfigureAwait(false);
            var name = targetData?.CharacterName ?? target;
            var attributes = new StringBuilder()
                .Append(" jid='").Append(XmppXml.Escape(target)).Append('@').Append(XmppXml.Escape(link.Domain)).Append("'")
                .Append(" nick='").Append(target).Append("'")
                .Append(" name='").Append(XmppXml.Escape(name)).Append("'");
            if (restriction.Reason.Length > 0)
                attributes.Append(" reason='").Append(XmppXml.Escape(restriction.Reason)).Append("'");
            if (restriction.CreatedAtMs > 0)
                attributes.Append(" created_at_ms='").Append(restriction.CreatedAtMs.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("'");
            if (restriction.ExpiresAtMs is { } expiresAtMs)
                attributes.Append(" expires_at_ms='").Append(expiresAtMs.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("'");
            if (restriction.ByCharacterId > 0)
            {
                var by = restriction.ByCharacterId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                attributes.Append(" by='").Append(by).Append("' by_jid='").Append(by).Append('@')
                    .Append(XmppXml.Escape(link.Domain)).Append("'");
            }
            items.Add("<item" + attributes + "/>");
        }
        return (string.Concat(items).TrimEnd(), null);
    }

    private string RoomJid(string room, string nickname) => $"{room}@{ConferenceDomain}/{nickname}";

    private readonly record struct AddressedPresence(string Prefix, string Suffix)
    {
        public string For(string jid) => string.Concat(Prefix, XmppXml.Escape(jid), Suffix);
    }

    private string Presence(string room, XmppOccupant occupant, string to, bool selfPresence, bool available = true,
        string? requestId = null, (string Affiliation, string Role)? status = null, string? userData = null) =>
        PresenceParts(room, occupant, selfPresence, available, requestId, status, userData).For(to);

    private AddressedPresence PresenceParts(string room, XmppOccupant occupant, bool selfPresence, bool available = true,
        string? requestId = null, (string Affiliation, string Role)? status = null, string? userData = null)
    {
        var from = $"{room}@conference.{occupant.Link.Domain}/{occupant.Nickname}";
        var (affiliation, role) = status ?? PresenceRole(PlayerChannels?.Get(room), occupant.Link);
        if (!available) role = "none";
        var type = available ? "" : " type='unavailable'";
        userData ??= UserDataXml(occupant.Link.CharacterId);
        var self = selfPresence ? "<status code='110'/>" : "";
        var reason = selfPresence && role == "visitor"
            ? PlayerChannels?.ActiveRestriction(room, occupant.Link.CharacterId, "mute")?.Reason : null;
        var itemEnd = string.IsNullOrEmpty(reason) ? "/>" : $"><reason>{XmppXml.Escape(reason)}</reason></item>";
        return new($"<presence from='{XmppXml.Escape(from)}' to='",
            $"'{type}{XmppXml.IdAttribute(requestId)}>{userData}<x xmlns='{MucUserNamespace}'><item affiliation='{affiliation}' role='{role}' jid='{XmppXml.Escape(occupant.Link.Jid)}'{itemEnd}{self}</x></presence>");
    }

    internal IReadOnlyList<string> ResyncChannels(ClientSession session)
    {
        var channels = StaticAccessChannels(session);
        if (session.CharacterId is not { } characterId || characterId <= 0)
            return channels;
        var active = ReferenceEquals(SessionOf(characterId), session);
        string[] staleRooms;
        lock (_gate)
        {
            staleRooms = _occupants.Keys.Where(key => key.CharacterId == characterId
                && (!active || !CanAccessRoom(session, characterId, key.Room)))
                .Select(key => key.Room).Distinct(StringComparer.Ordinal).ToArray();
        }
        foreach (var room in staleRooms)
        {
            XmppLink? link;
            lock (_gate)
                link = _occupants.TryGetValue((room, characterId), out var occupant) ? occupant.Link : null;
            if (link is not null)
                LeaveRoom(link, room, rememberHistory: false);
        }
        return channels;
    }

    private void PruneRoomMembers(string room)
    {
        XmppOccupant[] occupants;
        lock (_gate)
            occupants = _occupants.Where(pair => pair.Key.Room == room).Select(pair => pair.Value).ToArray();
        foreach (var occupant in occupants)
        {
            var session = SessionOf(occupant.Link.CharacterId);
            if (!CanAccessRoom(session, occupant.Link.CharacterId, room))
                LeaveRoom(occupant.Link, room, rememberHistory: false);
        }
    }

    private XmppOccupant[] LiveRoomOccupants(string room)
    {
        lock (_gate)
            return _occupants.Where(pair => pair.Key.Room == room
                && (pair.Value.Link.AccountRole & Eve.Services.GameMasterRoles.ChtInvisible) == 0)
                .Select(pair => pair.Value).ToArray();
    }

    private static string AffiliationFor(XmppPlayerChannel channel, long characterId) =>
        channel.IsOwner(characterId) ? "owner"
        : channel.AdminCharacterIds.Contains(characterId) ? "admin"
        : channel.DeniedCharacterIds.Contains(characterId) || channel.DeniedCorporationIds.Contains(characterId)
            || channel.DeniedAllianceIds.Contains(characterId) ? "outcast" : "member";

    private static string RoleFor(XmppPlayerChannel channel, long characterId, ClientSession? session = null) =>
        channel.IsBanned(characterId) ? "none"
        : channel.IsAdministrator(characterId) ? "moderator"
        : channel.CanSpeak(characterId, session?.GetInt("corpid") ?? 0, session?.GetInt("allianceid") ?? 0)
            ? "participant" : "visitor";

    private (string Affiliation, string Role) PresenceRole(XmppPlayerChannel? channel, XmppLink link)
    {
        if (channel?.IsOwner(link.CharacterId) == true) return ("owner", "moderator");
        if (channel?.IsAdministrator(link.CharacterId) == true
            || (link.AccountRole & (GameMasterRoles.ChatAdministrator | GameMasterRoles.Gml)) != 0)
            return ("admin", "moderator");
        return ("member", channel is null ? "participant" : RoleFor(channel, link.CharacterId, SessionOf(link.CharacterId)));
    }

    private void RefreshRoomPresence(string room, XmppPlayerChannel before, long? roleTarget = null)
    {
        PruneRoomMembers(room);
        var after = PlayerChannels?.Get(room);
        var occupants = LiveRoomOccupants(room);
        foreach (var occupant in occupants)
        {
            if (roleTarget is not null && roleTarget != occupant.Link.CharacterId) continue;
            var status = PresenceRole(after, occupant.Link);
            if (PresenceRole(before, occupant.Link) == status) continue;
            var data = UserDataXml(occupant.Link.CharacterId);
            foreach (var recipient in occupants)
                recipient.Link.Send(Presence(room, occupant, recipient.Link.Jid, ReferenceEquals(occupant.Link, recipient.Link),
                    status: status, userData: data));
        }
    }

    internal string? PrivateRoomName(ClientSession caller, long targetCharacterId)
    {
        if (caller.CharacterId is not { } callerCharacterId || callerCharacterId <= 0
            || !ReferenceEquals(SessionOf(callerCharacterId), caller))
            return null;
        return PrivateChannelName(callerCharacterId, targetCharacterId);
    }

    internal async Task<string?> CreatePlayerChannelAsync(ClientSession session, string displayName, CancellationToken cancellationToken)
    {
        if (PlayerChannels is null || session.CharacterId is not { } characterId || characterId <= 0
            || !ReferenceEquals(SessionOf(characterId), session))
            return null;
        var channel = await PlayerChannels.CreateAsync(characterId, displayName, cancellationToken).ConfigureAwait(false);
        return channel?.RoomName;
    }

    internal async Task<bool> GrantPlayerChannelOwnershipAsync(ClientSession session, string room, CancellationToken cancellationToken)
    {
        if (PlayerChannels is null || session.CharacterId is not { } characterId || characterId <= 0
            || !ReferenceEquals(SessionOf(characterId), session)
            || !Eve.Services.GameMasterRoles.Has(session, Eve.Services.GameMasterRoles.ChatAdministrator | Eve.Services.GameMasterRoles.Gml))
            return false;
        return await PlayerChannels.SetOwnerAsync(room, characterId, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<bool> AddCharacterToChannelAsync(
        ClientSession session,
        string room,
        long targetCharacterId,
        string reason,
        CancellationToken cancellationToken)
    {
        if (PlayerChannels is null || session.CharacterId is not { } inviterId || inviterId <= 0
            || targetCharacterId <= 0 || targetCharacterId == inviterId || !ValidInviteReason(reason)
            || !ReferenceEquals(SessionOf(inviterId), session)
            || !GameMasterRoles.Has(session, GameMasterRoles.ChatAdministrator | GameMasterRoles.Gml)
            || PlayerChannels.Get(room) is null)
            return false;

        if (SessionOf(targetCharacterId) is null)
            return false;
        XmppLink? target;
        lock (_gate)
        {
            if (!_linkByCharacter.TryGetValue(targetCharacterId, out target))
                return false;
        }
        if (await IsCharacterBlockedByAsync(targetCharacterId, inviterId, cancellationToken).ConfigureAwait(false))
            return false;
        if (!await PlayerChannels.InviteAsync(room, targetCharacterId, cancellationToken).ConfigureAwait(false))
            return false;

        SendInviteStanza(room, target, inviterId, "invite", reason);
        return true;
    }

    internal async Task<bool> GmMutePlayerChannelAsync(
        ClientSession session,
        string room,
        long targetCharacterId,
        string reason,
        long durationSeconds,
        CancellationToken cancellationToken)
    {
        if (PlayerChannels is null || session.CharacterId is not { } actorId || actorId <= 0
            || targetCharacterId <= 0 || !ReferenceEquals(SessionOf(actorId), session)
            || !Eve.Services.GameMasterRoles.Has(session, Eve.Services.GameMasterRoles.ChatAdministrator | Eve.Services.GameMasterRoles.Gml)
            || PlayerChannels.Get(room) is not { } channel)
            return false;
        if (await PlayerChannels.SetTemporaryRestrictionAsync(room, targetCharacterId, "mute", durationSeconds, reason,
                actorId, cancellationToken).ConfigureAwait(false) is null)
            return false;
        SchedulePlayerRestrictionExpiry();
        RefreshRoomPresence(room, channel, targetCharacterId);
        return true;
    }

    internal async Task<bool> GmUnmutePlayerChannelAsync(
        ClientSession session,
        string room,
        long targetCharacterId,
        CancellationToken cancellationToken)
    {
        if (PlayerChannels is null || session.CharacterId is not { } actorId || actorId <= 0
            || targetCharacterId <= 0 || !ReferenceEquals(SessionOf(actorId), session)
            || !Eve.Services.GameMasterRoles.Has(session, Eve.Services.GameMasterRoles.ChatAdministrator | Eve.Services.GameMasterRoles.Gml)
            || PlayerChannels.Get(room) is not { } channel)
            return false;
        if (await PlayerChannels.SetRoleAsync(room, targetCharacterId, "participant", "", actorId, cancellationToken)
                .ConfigureAwait(false) is null)
            return false;
        SchedulePlayerRestrictionExpiry();
        RefreshRoomPresence(room, channel, targetCharacterId);
        return true;
    }

    internal static string? PrivateChannelName(long callerCharacterId, long targetCharacterId)
    {
        if (callerCharacterId <= 0 || targetCharacterId <= 0 || callerCharacterId == targetCharacterId)
            return null;
        var first = Math.Min(callerCharacterId, targetCharacterId);
        var second = Math.Max(callerCharacterId, targetCharacterId);
        return $"private_{first}_{second}";
    }

    private static bool TryPrivateRoomMembers(string room, out long first, out long second)
    {
        first = 0;
        second = 0;
        if (!room.StartsWith("private_", StringComparison.Ordinal))
            return false;
        var parts = room.Split('_');
        return parts.Length == 3 && parts[0] == "private"
            && long.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out first)
            && long.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out second)
            && first > 0 && second > first;
    }

    private static bool ValidRoomName(string room) => room.Length is > 0 and <= MaxRoomNameLength
        && room.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    private static bool ValidNickname(string nickname) => nickname.Length is > 0 and <= MaxNicknameLength
        && nickname.All(character => !char.IsControl(character) && character is not '/' and not '@');

    internal sealed record XmppOccupant(XmppLink Link, string Nickname)
    {
        public long MessageSequence { get; set; }
    }
}
