using System.Text;
using Eve.Services;

namespace Eve.Host.Xmpp;

public sealed partial class XmppChatHub
{
    private readonly Dictionary<(string Room, XmppLink Invitee, long InviterId), (XmppLink Inviter, long? HistoryStart)> _pendingRoomInvites = [];

    private bool HasPrivateRoomAccess(ClientSession? session, string room)
    {
        if (session?.CharacterId is not { } characterId || !TryPrivateRoomMembers(room, out var first, out var second))
            return false;
        if (characterId == first || characterId == second)
            return true;
        lock (_gate)
            return _roomHistory.TryGetValue(room, out var history) && history.PrivateParticipants.Contains(characterId)
                || _linkByCharacter.TryGetValue(characterId, out var link)
                && _pendingRoomInvites.Keys.Any(key => key.Room == room && ReferenceEquals(key.Invitee, link));
    }

    private long? AcceptRoomInvite(string room, XmppLink invitee)
    {
        if (_pendingRoomInvites.Count == 0)
            return null;
        long? start = null;
        foreach (var key in _pendingRoomInvites.Keys.Where(key => key.Room == room && ReferenceEquals(key.Invitee, invitee)).ToArray())
        {
            if (_pendingRoomInvites.Remove(key, out var invite) && invite.HistoryStart is { } sequence
                && (start is null || sequence < start))
                start = sequence;
        }
        if (start is not null && TryPrivateRoomMembers(room, out var first, out var second)
            && invitee.CharacterId != first && invitee.CharacterId != second)
            GetRoomHistory(room, DateTimeOffset.UtcNow).PrivateParticipants.Add(invitee.CharacterId);
        return start;
    }

    internal async ValueTask<string?> RoomInviteRefusalAsync(XmppLink inviter, string room, long targetCharacterId,
        string reason, CancellationToken cancellationToken)
    {
        if (targetCharacterId <= 0 || targetCharacterId == inviter.CharacterId)
            return "invalid invite target";
        if (!ValidInviteReason(reason))
            return "invalid invite reason";
        var privateRoom = TryPrivateRoomMembers(room, out _, out _);
        var playerRoom = PlayerChannels?.Get(room);
        if (!privateRoom && playerRoom is null)
            return "room does not accept player invitations";
        var inviterSession = SessionOf(inviter.CharacterId);
        var inviteeSession = SessionOf(targetCharacterId);
        if (inviteeSession is null)
        {
            NotifyPrivateInviteUnavailable();
            return "invited character has no active game session";
        }
        var needsEnabledInvites = playerRoom?.IsAdministrator(inviter.CharacterId) != true;
        if (playerRoom is not null)
        {
            if (needsEnabledInvites && !playerRoom.AllowInvites)
                return "room does not allow invitations from members";
            if (playerRoom.IsBanned(targetCharacterId, inviteeSession.GetInt("corpid") ?? 0, inviteeSession.GetInt("allianceid") ?? 0))
                return "invited character is banned from the room";
        }

        XmppLink invitee;
        lock (_gate)
        {
            if (!CanSendRoomInvite(inviter, room, inviterSession))
                return "inviter does not have access to the room";
            if (!_linkByCharacter.TryGetValue(targetCharacterId, out invitee!))
            {
                NotifyPrivateInviteUnavailable();
                return "invited character has no bound XMPP link";
            }
            if (privateRoom)
            {
                var now = DateTimeOffset.UtcNow;
                if (_lastPrivateInvite.TryGetValue(inviter.CharacterId, out var lastInvite)
                    && now - lastInvite < TimeSpan.FromSeconds(1))
                {
                    NotifyPrivateInviteUnavailable();
                    return "per-character private invite rate limit";
                }
                _lastPrivateInvite[inviter.CharacterId] = now;
            }
        }

        if (await IsCharacterBlockedByAsync(targetCharacterId, inviter.CharacterId, cancellationToken).ConfigureAwait(false))
        {
            NotifyPrivateInviteUnavailable();
            return "invited character blocks the inviter";
        }
        if (playerRoom is not null
            && !await PlayerChannels!.InviteAsync(room, targetCharacterId, cancellationToken, needsEnabledInvites).ConfigureAwait(false))
            return "room store refused the invitation";

        lock (_gate)
        {
            if (!CanSendRoomInvite(inviter, room, SessionOf(inviter.CharacterId))
                || !ReferenceEquals(_linkByCharacter.GetValueOrDefault(targetCharacterId), invitee))
            {
                NotifyPrivateInviteUnavailable();
                return "room invitation could no longer be delivered";
            }
            var key = (room, invitee, inviter.CharacterId);
            _pendingRoomInvites.TryAdd(key, (inviter,
                privateRoom && !_occupants.ContainsKey((room, targetCharacterId)) ? _messageSequence : null));
            SendInviteStanza(room, invitee, inviter.CharacterId, "invite", reason);
        }
        return null;

        void NotifyPrivateInviteUnavailable()
        {
            if (!privateRoom)
                return;
            lock (_gate)
                if (CanSendRoomInvite(inviter, room, SessionOf(inviter.CharacterId))
                    && !_pendingRoomInvites.Keys.Any(key => key.Room == room
                        && key.Invitee.CharacterId == targetCharacterId && key.InviterId == inviter.CharacterId))
                    SendInviteStanza(room, inviter, targetCharacterId, "decline", "blocked");
        }
    }

    private bool CanSendRoomInvite(XmppLink inviter, string room, ClientSession? session) =>
        _occupants.TryGetValue((room, inviter.CharacterId), out var occupant)
        && ReferenceEquals(occupant.Link, inviter) && CanAccessRoom(session, inviter.CharacterId, room);

    internal void DeclineRoomInvite(XmppLink invitee, string room, long inviterId, string reason)
    {
        if (!ValidInviteReason(reason))
            return;
        lock (_gate)
            if (ReferenceEquals(_linkByCharacter.GetValueOrDefault(invitee.CharacterId), invitee)
                && _pendingRoomInvites.Remove((room, invitee, inviterId), out var invite)
                && ReferenceEquals(_linkByCharacter.GetValueOrDefault(inviterId), invite.Inviter))
                SendInviteStanza(room, invite.Inviter, invitee.CharacterId, "decline", reason);
    }

    private void ForgetRoomInvites(XmppLink link)
    {
        foreach (var (key, invite) in _pendingRoomInvites)
            if (ReferenceEquals(key.Invitee, link) || ReferenceEquals(invite.Inviter, link))
                _pendingRoomInvites.Remove(key);
    }

    private static bool ValidInviteReason(string reason) => Encoding.UTF8.GetByteCount(reason) <= 256
        && !reason.Any(character => char.IsControl(character) && character is not '\n' and not '\t');

    private void SendInviteStanza(string room, XmppLink recipient, long senderId, string kind, string reason)
    {
        var safeReason = reason.Length == 0 ? "" : $"<reason>{XmppXml.Escape(reason)}</reason>";
        var roomJid = XmppXml.Escape($"{room}@{ConferenceDomain}");
        var senderJid = XmppXml.Escape($"{Format(senderId)}@{Settings.Domain}");
        recipient.Send($"<message from='{roomJid}' to='{XmppXml.Escape(recipient.Jid)}'><x xmlns='{MucUserNamespace}'><{kind} from='{senderJid}'>{safeReason}</{kind}></x></message>");
    }
}
