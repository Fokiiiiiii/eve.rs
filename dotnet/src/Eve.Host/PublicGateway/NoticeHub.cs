using System.Threading.Channels;
using Eve.Corporations;

namespace Eve.Host.PublicGateway;

/// <summary>
/// An open Notices.Consume stream: the account its bearer token names, and the active character it identified (null until a request
/// names one the account owns). Its frames are the notices routed to it, already in the gRPC framing's message form.
/// </summary>
internal sealed class NoticeSubscriber(long? account, NoticeHub hub, string? connection = null)
{
    public long? Account { get; } = account;

    /// <summary>The HTTP/2 connection the stream is on.</summary>
    public string? Connection { get; } = connection;

    public long? Character
    {
        get => hub.CharacterOf(this);
        set => hub.Identify(this, value);
    }

    public Channel<byte[]> Frames { get; } = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
}

/// <summary>
/// The notices the public gateway pushes to its open Notices.Consume streams. A notice goes to the streams whose identity it is for, as

/// target groups are not published by this host yet.
/// </summary>
internal sealed class NoticeHub
{
    private sealed class DeliveryState
    {
        public HashSet<NoticeSubscriber> Pending { get; } = [];

        public HashSet<NoticeSubscriber> Flushed { get; } = [];

        public bool IsDelivered => Flushed.Count > 0 && Pending.Count == 0;
    }

    private sealed record Receipt((string Key, int Index) Delivery, NoticeSubscriber Subscriber);

    private readonly object _gate = new();
    private readonly Dictionary<NoticeSubscriber, long?> _subscribers = [];
    private readonly Dictionary<long, NoticeSubscriber[]> _byCharacter = [];
    private readonly Dictionary<Guid, HashSet<long>> _freelanceReads = [];
    private readonly Dictionary<(string Key, int Index), DeliveryState> _deliveries = [];
    private readonly Dictionary<byte[], Receipt> _receipts = [];

    public NoticeSubscriber Subscribe(long? account, string? connection = null)
    {
        var subscriber = new NoticeSubscriber(account, this, connection);
        lock (_gate)
            _subscribers.Add(subscriber, null);
        return subscriber;
    }

    internal long? CharacterOf(NoticeSubscriber subscriber)
    {
        lock (_gate)
            return _subscribers.GetValueOrDefault(subscriber);
    }

    internal void Identify(NoticeSubscriber subscriber, long? character)
    {
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(subscriber, out var previous) || previous == character)
                return;
            _subscribers[subscriber] = character;
            if (previous is { } oldId)
                RemoveTarget(oldId, subscriber);
            if (character is { } id)
            {
                // Preserve stream enumeration order across re-identification and slot reuse.
                _byCharacter[id] = _byCharacter.ContainsKey(id)
                    ? [.. _subscribers.Where(pair => pair.Value == id).Select(pair => pair.Key)]
                    : [subscriber];
            }
        }
    }

    /// <summary>
    /// Identifies the streams of an account on a connection by a request that came on it: a client opens its notice stream before it has chosen a
    /// character, and names the character in its requests only.
    /// </summary>
    public void IdentifyConnection(string connection, long? account, long character)
    {
        lock (_gate)
        {
            foreach (var subscriber in _subscribers.Keys.Where(subscriber => subscriber.Connection == connection && subscriber.Account == account).ToArray())
                Identify(subscriber, character);
        }
    }

    private void RemoveTarget(long id, NoticeSubscriber subscriber)
    {
        var targets = _byCharacter[id];
        if (targets.Length == 1)
        {
            _byCharacter.Remove(id);
            foreach (var project in _freelanceReads.Keys.ToArray())
                UnwatchFreelance(id, project);
        }
        else
            _byCharacter[id] = [.. targets.Where(target => target != subscriber)];
    }

    public void Unsubscribe(NoticeSubscriber subscriber)
    {
        lock (_gate)
        {
            if (_subscribers.Remove(subscriber, out var previous) && previous is { } id)
                RemoveTarget(id, subscriber);
            foreach (var (frame, receipt) in _receipts.Where(pair => ReferenceEquals(pair.Value.Subscriber, subscriber)).ToArray())
            {
                _receipts.Remove(frame);
                if (!_deliveries.TryGetValue(receipt.Delivery, out var delivery))
                    continue;
                delivery.Pending.Remove(subscriber);
                if (delivery.Flushed.Count == 0 && delivery.Pending.Count == 0)
                    _deliveries.Remove(receipt.Delivery);
            }
        }
        subscriber.Frames.Writer.TryComplete();
    }

    public long[] ConnectedCharacters()
    {
        lock (_gate)
            return [.. _byCharacter.Keys];
    }

    public bool WatchFreelance(long character, IEnumerable<FreelanceView> projects)
    {
        lock (_gate)
        {
            if (!_byCharacter.ContainsKey(character))
                return false;
            var watching = false;
            foreach (var row in projects)
            {
                if (row.Project.State != ProjectState.Active)
                    continue;
                if (!_freelanceReads.TryGetValue(row.Project.Id, out var readers))
                    _freelanceReads.Add(row.Project.Id, readers = []);
                readers.Add(character);
                watching = true;
            }
            return watching;
        }
    }

    public void UnwatchFreelance(long character, Guid project)
    {
        lock (_gate)
        {
            if (_freelanceReads.TryGetValue(project, out var readers) && readers.Remove(character) && readers.Count == 0)
                _freelanceReads.Remove(project);
        }
    }

    public void EndFreelance(Guid project)
    {
        lock (_gate)
            _freelanceReads.Remove(project);
    }

    public long[] FreelanceReaders(Guid project)
    {
        lock (_gate)
            return _freelanceReads.TryGetValue(project, out var readers) ? [.. readers] : [];
    }

    /// <summary>Sends a notice of a type to the streams of a character, or else of an account.</summary>
    public bool Publish(string typeName, ReadOnlySpan<byte> payload, long? character = null, long? account = null)
    {
        var timestamp = DateTimeOffset.UtcNow;
        NoticeSubscriber[] targets;
        lock (_gate)
        {
            if (character is { } id)
            {
                targets = _byCharacter.GetValueOrDefault(id) ?? [];
                if (account is { } owner)
                {
                    // An account's notice stream can open before its first character RPC.
                    targets = [.. targets, .. _subscribers
                        .Where(entry => entry.Value is null && entry.Key.Account == owner)
                        .Select(entry => entry.Key)];
                }
            }
            else
            {
                targets = account is { } user ? [.. _subscribers.Keys.Where(subscriber => subscriber.Account == user)] : [];
            }
        }
        if (targets.Length == 0)
            return false;
        var frame = GatewayEnvelope.Frame(GatewayEnvelope.EncodeNotice(typeName, payload, character, account, timestamp));
        foreach (var subscriber in targets)
            if (!subscriber.Frames.Writer.TryWrite(frame))
                return false;
        return true;
    }

    /// <summary>Queues a durable notice once per open stream until its frame is flushed by the gateway writer.</summary>
    public bool PublishDurable(string key, int index, string typeName, ReadOnlySpan<byte> payload, long character)
    {
        var frame = GatewayEnvelope.Frame(GatewayEnvelope.EncodeNotice(typeName, payload, character, null, DateTimeOffset.UtcNow));
        lock (_gate)
        {
            var deliveryKey = (key, index);
            if (!_deliveries.TryGetValue(deliveryKey, out var delivery))
            {
                delivery = new DeliveryState();
                _deliveries.Add(deliveryKey, delivery);
            }
            if (delivery.IsDelivered)
                return true;

            var targets = _byCharacter.GetValueOrDefault(character) ?? [];
            foreach (var subscriber in targets)
            {
                if (delivery.Pending.Contains(subscriber) || delivery.Flushed.Contains(subscriber))
                    continue;
                var subscriberFrame = frame.ToArray();
                delivery.Pending.Add(subscriber);
                _receipts.Add(subscriberFrame, new Receipt(deliveryKey, subscriber));
                if (!subscriber.Frames.Writer.TryWrite(subscriberFrame))
                {
                    _receipts.Remove(subscriberFrame);
                    delivery.Pending.Remove(subscriber);
                }
            }

            if (delivery.Flushed.Count == 0 && delivery.Pending.Count == 0)
                _deliveries.Remove(deliveryKey);
            return delivery.IsDelivered || delivery.Pending.Count > 0;
        }
    }

    /// <summary>Records that the authenticated stream's writer flushed this durable notice frame.</summary>
    public void Acknowledge(NoticeSubscriber subscriber, byte[] frame)
    {
        lock (_gate)
        {
            if (!_receipts.TryGetValue(frame, out var receipt) || !ReferenceEquals(receipt.Subscriber, subscriber))
                return;
            _receipts.Remove(frame);
            if (_deliveries.TryGetValue(receipt.Delivery, out var delivery))
            {
                delivery.Pending.Remove(subscriber);
                delivery.Flushed.Add(subscriber);
            }
        }
    }

    public bool IsDelivered(string key, int index)
    {
        lock (_gate)
            return _deliveries.TryGetValue((key, index), out var delivery) && delivery.IsDelivered;
    }

    public void Forget(string key)
    {
        lock (_gate)
        {
            foreach (var deliveryKey in _deliveries.Keys.Where(delivery => delivery.Key == key).ToArray())
                _deliveries.Remove(deliveryKey);
            foreach (var frame in _receipts.Where(pair => pair.Value.Delivery.Key == key).Select(pair => pair.Key).ToArray())
                _receipts.Remove(frame);
        }
    }
}
