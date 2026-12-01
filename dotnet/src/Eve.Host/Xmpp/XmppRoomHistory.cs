namespace Eve.Host.Xmpp;

public sealed partial class XmppChatHub
{
    private const int RoomHistoryCapacity = 100;
    private const int RoomHistoryRetentionSeconds = 900;
    private static readonly TimeSpan RoomHistoryRetention = TimeSpan.FromSeconds(RoomHistoryRetentionSeconds);
    private readonly Dictionary<string, RoomHistory> _roomHistory = new(StringComparer.Ordinal);
    private DateTimeOffset _nextHistorySweep;
    private long _messageSequence;

    private sealed class RoomHistory
    {
        public Queue<RoomHistoryMessage> Messages { get; } = new();
        public Dictionary<long, (long Sequence, DateTimeOffset LeftAt)> Departures { get; } = [];
        public HashSet<long> PrivateParticipants { get; } = [];
    }

    private sealed record RoomHistoryMessage(long Sequence, DateTimeOffset SentAt, ChatSender Sender, string From, string Body);

    // All history access is under the room gate, together with the live delivery position.
    private RoomHistory GetRoomHistory(string room, DateTimeOffset now)
    {
        if (now >= _nextHistorySweep)
        {
            _nextHistorySweep = now.AddMinutes(1);
            var cutoff = now - RoomHistoryRetention;
            foreach (var (key, history) in _roomHistory)
            {
                while (history.Messages.TryPeek(out var message) && message.SentAt < cutoff)
                    history.Messages.Dequeue();
                foreach (var (id, position) in history.Departures)
                    if (position.LeftAt < cutoff)
                        history.Departures.Remove(id);
                if (history.Messages.Count == 0 && history.Departures.Count == 0
                    && (history.PrivateParticipants.Count == 0 || !_occupants.Keys.Any(occupant => occupant.Room == key)))
                    _roomHistory.Remove(key);
            }
        }
        if (!_roomHistory.TryGetValue(room, out var current))
            _roomHistory.Add(room, current = new RoomHistory());
        return current;
    }

    private void RestoreHistoryPosition(string room, XmppOccupant occupant)
    {
        occupant.MessageSequence = _messageSequence;
        if (_roomHistory.TryGetValue(room, out var history)
            && history.Departures.Remove(occupant.Link.CharacterId, out var position)
            && position.LeftAt >= DateTimeOffset.UtcNow - RoomHistoryRetention)
            occupant.MessageSequence = position.Sequence;
    }

    private void RememberHistoryPosition(string room, XmppOccupant occupant)
    {
        var now = DateTimeOffset.UtcNow;
        GetRoomHistory(room, now).Departures[occupant.Link.CharacterId] = (occupant.MessageSequence, now);
    }

    private void RememberRoomMessage(string room, long sequence, ChatSender sender, string from, string body)
    {
        var sentAt = DateTimeOffset.UtcNow;
        var messages = GetRoomHistory(room, sentAt).Messages;
        if (messages.Count == RoomHistoryCapacity)
            messages.Dequeue();
        messages.Enqueue(new RoomHistoryMessage(sequence, sentAt, sender, from, body));
    }

    private void ReplayRoomHistory(string room, XmppOccupant occupant, long historySeconds, IReadOnlyList<long>? blockedOwners)
    {
        if (historySeconds <= 0 || !_roomHistory.TryGetValue(room, out var history))
            return;
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-Math.Min(historySeconds, RoomHistoryRetentionSeconds));
        var recipient = XmppXml.Escape(occupant.Link.Jid);
        foreach (var message in history.Messages)
        {
            if (message.Sequence <= occupant.MessageSequence || message.SentAt < cutoff
                || message.Sender.CharacterId == occupant.Link.CharacterId
                || blockedOwners is not null && message.Sender.IsBlockedBy(blockedOwners))
                continue;
            occupant.Link.Send(RoomBody(message.From, recipient, message.Body));
        }
        occupant.MessageSequence = _messageSequence;
    }

    private static string RoomBody(string from, string recipient, string body, string id = "") =>
        $"<message from='{from}' to='{recipient}' type='groupchat'{id}><body>{body}</body></message>";
}
