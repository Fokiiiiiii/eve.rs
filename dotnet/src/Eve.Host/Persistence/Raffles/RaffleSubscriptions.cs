using Eve.Services;

namespace Eve.Host.Persistence;

internal sealed class RaffleSubscriptions
{
    private readonly object _gate = new();
    private readonly Dictionary<long, ClientSession> _tickets = new();
    private readonly Dictionary<long, Dictionary<long, ClientSession>> _raffles = new();
    private readonly Dictionary<ClientSession, HashSet<long>> _bySession = new();

    internal int ActiveRaffleCount
    {
        get { lock (_gate) return _raffles.Count; }
    }

    public void Subscribe(ClientSession session, long? raffleId)
    {
        lock (_gate)
        {
            if (session.IsClosed)
                return;
            if (!_bySession.TryGetValue(session, out var raffles))
            {
                session.Closed += () => Forget(session);
                // Close can precede the subscription or invoke the callback while we hold the gate.
                if (session.IsClosed)
                    return;
                _bySession.Add(session, raffles = []);
            }
            if (raffleId is not { } id)
            {
                _tickets.TryAdd(session.SessionId, session);
                return;
            }
            if (!_raffles.TryGetValue(id, out var subscribers))
                _raffles.Add(id, subscribers = new());
            if (subscribers.TryAdd(session.SessionId, session))
                raffles.Add(id);
        }
    }

    public void Unsubscribe(ClientSession session, long? raffleId)
    {
        lock (_gate)
        {
            if (raffleId is not { } id)
            {
                Remove(_tickets, session);
                return;
            }
            if (_bySession.TryGetValue(session, out var raffles) && raffles.Remove(id))
                RemoveRaffle(id, session);
        }
    }

    public void AddRecipients(long raffleId, Dictionary<long, ClientSession> recipients)
    {
        lock (_gate)
        {
            foreach (var pair in _tickets)
                recipients[pair.Key] = pair.Value;
            if (_raffles.TryGetValue(raffleId, out var subscribers))
                foreach (var pair in subscribers)
                    recipients[pair.Key] = pair.Value;
        }
    }

    private void Forget(ClientSession session)
    {
        lock (_gate)
        {
            Remove(_tickets, session);
            if (_bySession.Remove(session, out var raffles))
                foreach (var id in raffles)
                    RemoveRaffle(id, session);
        }
    }

    private void RemoveRaffle(long id, ClientSession session)
    {
        var subscribers = _raffles[id];
        Remove(subscribers, session);
        if (subscribers.Count == 0)
            _raffles.Remove(id);
    }

    private static void Remove(Dictionary<long, ClientSession> subscribers, ClientSession session)
    {
        if (ReferenceEquals(subscribers.GetValueOrDefault(session.SessionId), session))
            subscribers.Remove(session.SessionId);
    }
}
