using System.Net;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Eve.Services;

namespace Eve.Host.PublicGateway;

/// <summary>The V24.01 public-gateway Local chat requests and notices (chat/client/local_chat/messenger.py).</summary>
internal sealed class LocalChatGateway
{
    private enum ChannelKind : ulong
    {
        Local = 0,
        Corporation = 1,
        Alliance = 2,
        Fleet = 3,
        Wing = 4,
        Squad = 5,
    }

    private readonly record struct ChannelAddress(ChannelKind Kind, long Id, long ParentId = 0, long RootId = 0);
    private const string Prefix = "eve_public.chat.local.api.";
    private const string GetMembersRequest = Prefix + "GetMembershipListRequest";
    private const string GetMembersResponse = Prefix + "GetMembershipListResponse";
    private const string BroadcastRequest = Prefix + "BroadcastMessageRequest";
    private const string BroadcastResponse = Prefix + "BroadcastMessageResponse";
    private const string MuteResponse = Prefix + "admin.MuteResponse";
    private const string MembershipNotice = Prefix + "MembershipListNotice";
    private const string JoinNotice = Prefix + "JoinNotice";
    private const string LeaveNotice = Prefix + "LeaveNotice";
    private const string MemberRefreshNotice = Prefix + "MembershipRefreshedNotice";
    private const string MessageNotice = Prefix + "MessageBroadcastNotice";
    private const int MaxMessageBytes = 1024;
    private const int MaxMessagesPerWindow = 3;
    private const int MaxMessagesPerChannelWindow = 30;
    private static readonly TimeSpan FloodWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan IdleMemberRemovalTime = TimeSpan.FromSeconds(900);

    private readonly ConnectedSessions _sessions;
    private readonly NoticeHub _notices;
    private readonly Func<long> _nowMs;
    private readonly Func<string, long, long?>? _muteExpiry;
    private readonly Func<string, long, long, long, string, CancellationToken, Task>? _storeMute;
    private readonly ConditionalWeakTable<ClientSession, Queue<DateTimeOffset>> _messageTimes = new();
    private readonly Dictionary<ChannelAddress, Queue<DateTimeOffset>> _channelMessageTimes = [];
    private readonly object _gate = new();
    private readonly Dictionary<long, HashSet<long>> _speakersBySystem = [];
    private readonly Dictionary<(long SystemId, long CharacterId), DateTimeOffset> _lastSpoke = [];
    private readonly Dictionary<long, long> _systemByCharacter = [];
    private readonly Dictionary<ClientSession, long> _characterBySession = new(ReferenceEqualityComparer.Instance);

    public LocalChatGateway(ConnectedSessions sessions, NoticeHub notices, Func<long>? nowMs = null,
        Func<string, long, long?>? muteExpiry = null,
        Func<string, long, long, long, string, CancellationToken, Task>? storeMute = null)
    {
        _sessions = sessions;
        _notices = notices;
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _muteExpiry = muteExpiry;
        _storeMute = storeMute;
        sessions.Added += Track;
        sessions.Removed += Untrack;
        foreach (var session in sessions.Snapshot()) Track(session);
    }

    public IReadOnlyDictionary<string, GatewayHandler> Handlers() => new Dictionary<string, GatewayHandler>(StringComparer.Ordinal)
    {
        [GetMembersRequest] = GetMembershipListAsync,
        [BroadcastRequest] = BroadcastAsync,
        [Prefix + "admin.MuteRequest"] = MuteAsync,
    };

    private async Task<GatewayAnswer> MuteAsync(GatewayRequest request, CancellationToken token)
    {
        var session = ActiveCharacter(request.CharacterId);
        var system = session is null ? 0 : CurrentSystem(session);
        if (session?.CharacterId is not { } actor || system <= 0)
            return new(409, "no active local channel", MuteResponse, []);
        if (!GameMasterRoles.Has(session, GameMasterRoles.Gml | GameMasterRoles.WorldMod))
            return new(403, "local moderation role required", MuteResponse, []);
        var fields = ProtoReader.Fields(request.Payload);
        ulong NestedValue(int field) => ProtoReader.Fields(fields.FirstOrDefault(f => f.Number == field && f.WireType == 2).Bytes)
            .FirstOrDefault(f => f.Number == 1 && f.WireType == 0).Scalar;
        var target = NestedValue(1);
        var seconds = NestedValue(2);
        var now = _nowMs();
        if (target is 0 or > long.MaxValue || !fields.Any(f => f.Number == 2 && f.WireType == 2)
            || seconds > (ulong)((long.MaxValue - now) / 1000))
            return new(400, "invalid mute target or duration", MuteResponse, []);
        if (_storeMute is null) return new(503, "mute storage unavailable", MuteResponse, []);
        await _storeMute(LocalChannelName(system), (long)target, actor,
            seconds == 0 ? 0 : now + (long)seconds * 1000, ReadString(request.Payload, 3), token);
        return new(200, "", MuteResponse, []);
    }

    private Task<GatewayAnswer> GetMembershipListAsync(GatewayRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var characterId = request.CharacterId;
        var session = ActiveCharacter(characterId);
        if (session is null)
            return Task.FromResult(new GatewayAnswer(409, "the active character is not connected", GetMembersResponse, []));

        if (!TryReadChannelKind(request.Payload, 1, out var kind))
            return Task.FromResult(new GatewayAnswer(400, "unknown chat channel", GetMembersResponse, []));
        var channel = ChannelForSession(session, kind);
        if (channel is null)
            return Task.FromResult(new GatewayAnswer(409, "the character is not a member of that chat channel", GetMembersResponse, []));
        var members = VisibleMembers(channel.Value);
        var writer = new ProtoWriter();
        foreach (var member in members)
            writer.Message(1, EncodeCharacter(member));
        WriteChannel(writer, channel.Value, 3);
        return Task.FromResult(new GatewayAnswer(200, "", GetMembersResponse, writer.ToArray()));
    }

    private Task<GatewayAnswer> BroadcastAsync(GatewayRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var session = ActiveCharacter(request.CharacterId);
        if (session is null)
            return Task.FromResult(new GatewayAnswer(409, "the active character is not connected", BroadcastResponse, []));
        if (!TryReadChannelKind(request.Payload, 2, out var kind))
            return Task.FromResult(new GatewayAnswer(400, "unknown chat channel", BroadcastResponse, []));
        var channel = ChannelForSession(session, kind);
        if (channel is null)
            return Task.FromResult(new GatewayAnswer(409, "the character is not a member of that chat channel", BroadcastResponse, []));
        var message = ReadString(request.Payload, 1).Trim();
        if (message.Length == 0 || Encoding.UTF8.GetByteCount(message) > MaxMessageBytes)
            return Task.FromResult(new GatewayAnswer(400, "chat message is empty or too long", BroadcastResponse, []));
        var characterId = session.CharacterId!.Value;
        var now = _nowMs();
        if (kind == ChannelKind.Local && _muteExpiry?.Invoke(LocalChannelName(channel.Value.Id), characterId)
            is { } until && (until == 0 || until > now))
            return Task.FromResult(new GatewayAnswer(403, "character is muted in this local channel", BroadcastResponse, []));
        var sentAt = DateTimeOffset.FromUnixTimeMilliseconds(now);
        if (!PermitMessage(session, sentAt) || kind != ChannelKind.Local && !PermitChannelMessage(channel.Value, sentAt))
            return Task.FromResult(new GatewayAnswer(429, "chat message rate limit exceeded", BroadcastResponse, []));

        var safeMessage = WebUtility.HtmlEncode(message);
        if (kind == ChannelKind.Local)
        {
            bool joined;
            lock (_gate)
            {
                if (!_speakersBySystem.TryGetValue(channel.Value.Id, out var speakers))
                    _speakersBySystem[channel.Value.Id] = speakers = [];
                joined = speakers.Add(characterId);
                _lastSpoke[(channel.Value.Id, characterId)] = DateTimeOffset.UtcNow;
            }

            if (joined && IsDelayed(channel.Value.Id))
                PublishMembershipList(channel.Value.Id, characterId);
        }

        var notice = new ProtoWriter();
        notice.Message(1, EncodeIdentifier(characterId));
        WriteChannel(notice, channel.Value, 4);
        notice.String(3, safeMessage);
        PublishToChannel(channel.Value, MessageNotice, notice.ToArray());
        return Task.FromResult(new GatewayAnswer(200, "", BroadcastResponse, []));
    }

    private void Track(ClientSession session)
    {
        session.AttributesChanged += OnAttributesChanged;
        session.Closed += () => Untrack(session);
        var systemId = CurrentSystem(session);
        if (session.CharacterId is { } characterId && systemId > 0)
            EnterSystem(session, characterId, systemId);
    }

    private void Untrack(ClientSession session)
    {
        session.AttributesChanged -= OnAttributesChanged;
        if (session.CharacterId is { } characterId)
            LeaveSystem(session, characterId);
        _messageTimes.Remove(session);
    }

    private void OnAttributesChanged(ClientSession session, IReadOnlyList<string> changed)
    {
        var characterChanged = changed.Contains("charid", StringComparer.Ordinal);
        var systemChanged = changed.Contains("solarsystemid2", StringComparer.Ordinal)
            || changed.Contains("solarsystemid", StringComparer.Ordinal);
        var affiliationChanged = changed.Any(name => name is "corpid" or "allianceid" or "warfactionid" or "accountRole" or "role");
        if (!characterChanged && !systemChanged && !affiliationChanged)
            return;

        long? oldCharacter;
        lock (_gate)
            oldCharacter = _characterBySession.GetValueOrDefault(session);
        var newCharacter = session.CharacterId;
        var nextSystem = CurrentSystem(session);
        if (oldCharacter != newCharacter)
        {
            if (oldCharacter is > 0) LeaveSystem(session, oldCharacter.Value);
            if (newCharacter is > 0 && nextSystem > 0) EnterSystem(session, newCharacter.Value, nextSystem);
            return;
        }
        if (newCharacter is not { } characterId) return;

        long? previousSystem;
        lock (_gate)
            previousSystem = _systemByCharacter.GetValueOrDefault(characterId);
        if (previousSystem != nextSystem)
        {
            if (previousSystem is > 0) LeaveSystem(session, characterId);
            if (nextSystem > 0) EnterSystem(session, characterId, nextSystem);
        }
        else if (affiliationChanged && nextSystem > 0 && VisibleMembers(nextSystem).Any(member => member.CharacterId == characterId))
        {
            var notice = new ProtoWriter();
            notice.Message(1, EncodeCharacter(session));
            notice.Message(2, EncodeIdentifier(nextSystem));
            PublishToSystem(nextSystem, MemberRefreshNotice, notice.ToArray());
        }
    }

    private void EnterSystem(ClientSession session, long characterId, long systemId)
    {
        lock (_gate)
        {
            _systemByCharacter[characterId] = systemId;
            _characterBySession[session] = characterId;
        }
        if (!IsDelayed(systemId))
        {
            var notice = new ProtoWriter();
            notice.Message(1, EncodeCharacter(session));
            notice.Message(2, EncodeIdentifier(systemId));
            PublishToSystem(systemId, JoinNotice, notice.ToArray(), characterId);
            PublishMembershipList(systemId, characterId);
        }
    }

    private void LeaveSystem(ClientSession session, long characterId)
    {
        long systemId;
        var notifyMembers = false;
        lock (_gate)
        {
            if (!_systemByCharacter.Remove(characterId, out systemId)) return;
            if (_characterBySession.TryGetValue(session, out var activeCharacter) && activeCharacter == characterId)
                _characterBySession.Remove(session);
            notifyMembers = !IsDelayed(systemId);
            if (_speakersBySystem.TryGetValue(systemId, out var speakers))
            {
                notifyMembers |= speakers.Remove(characterId);
                _lastSpoke.Remove((systemId, characterId));
                if (speakers.Count == 0) _speakersBySystem.Remove(systemId);
            }
        }
        if (!notifyMembers) return;
        var notice = new ProtoWriter();
        notice.Message(1, EncodeIdentifier(characterId));
        notice.Message(2, EncodeIdentifier(systemId));
        PublishToSystem(systemId, LeaveNotice, notice.ToArray(), characterId);
        PublishMembershipList(systemId);
    }

    private void PublishMembershipList(long systemId, long? recipientCharacterId = null)
    {
        var notice = new ProtoWriter();
        foreach (var member in VisibleMembers(systemId))
            notice.Message(1, EncodeCharacter(member));
        notice.Message(2, EncodeIdentifier(systemId));
        if (recipientCharacterId is { } characterId)
            _notices.Publish(MembershipNotice, notice.ToArray(), character: characterId);
        else
            PublishToSystem(systemId, MembershipNotice, notice.ToArray());
    }

    private void PublishToSystem(long systemId, string type, byte[] payload, long? exceptCharacter = null)
    {
        foreach (var session in _sessions.Snapshot())
        {
            if (session.CharacterId is not { } characterId || characterId == exceptCharacter || CurrentSystem(session) != systemId)
                continue;
            _notices.Publish(type, payload, character: characterId);
        }
    }

    private void PublishToChannel(ChannelAddress channel, string type, byte[] payload, long? exceptCharacter = null)
    {
        if (channel.Kind == ChannelKind.Local)
        {
            PublishToSystem(channel.Id, type, payload, exceptCharacter);
            return;
        }

        foreach (var session in _sessions.Snapshot())
        {
            if (session.CharacterId is not { } characterId || characterId == exceptCharacter
                || ChannelForSession(session, channel.Kind) != channel)
                continue;
            _notices.Publish(type, payload, character: characterId);
        }
    }

    private IReadOnlyList<ClientSession> VisibleMembers(long systemId) => VisibleMembers(new ChannelAddress(ChannelKind.Local, systemId));

    private IReadOnlyList<ClientSession> VisibleMembers(ChannelAddress channel)
    {
        var current = _sessions.Snapshot()
            .Where(s => s.CharacterId is > 0 && ChannelForSession(s, channel.Kind) == channel && Classification(s) != 1)
            .GroupBy(s => s.CharacterId!.Value)
            .Select(g => g.First())
            .ToDictionary(s => s.CharacterId!.Value);
        if (channel.Kind != ChannelKind.Local || !IsDelayed(channel.Id))
            return [.. current.Values];
        lock (_gate)
        {
            if (!_speakersBySystem.TryGetValue(channel.Id, out var speakers)) return [];
            var now = DateTimeOffset.UtcNow;
            speakers.RemoveWhere(id =>
            {
                var stale = !_lastSpoke.TryGetValue((channel.Id, id), out var lastSpoke)
                    || now - lastSpoke >= IdleMemberRemovalTime;
                if (stale) _lastSpoke.Remove((channel.Id, id));
                return stale || !current.ContainsKey(id);
            });
            if (speakers.Count == 0) _speakersBySystem.Remove(channel.Id);
            return [.. speakers.Where(current.ContainsKey).Select(id => current[id])];
        }
    }

    internal bool PermitMessage(ClientSession session, DateTimeOffset now)
    {
        // A broadcast already in flight can reach this point after Untrack.
        var times = _messageTimes.GetValue(session, static _ => new Queue<DateTimeOffset>());
        lock (times)
        {
            while (times.Count > 0 && now - times.Peek() >= FloodWindow)
                times.Dequeue();
            if (times.Count >= MaxMessagesPerWindow) return false;
            times.Enqueue(now);
            return true;
        }
    }

    private bool PermitChannelMessage(ChannelAddress channel, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_channelMessageTimes.TryGetValue(channel, out var times))
                _channelMessageTimes[channel] = times = new Queue<DateTimeOffset>();
            while (times.Count > 0 && now - times.Peek() >= FloodWindow)
                times.Dequeue();
            if (times.Count >= MaxMessagesPerChannelWindow) return false;
            times.Enqueue(now);
            return true;
        }
    }

    private ClientSession? ActiveCharacter(long? characterId) => characterId is { } id
        ? _sessions.Snapshot().FirstOrDefault(s => s.CharacterId == id)
        : null;

    private static ChannelAddress? ChannelForSession(ClientSession session, ChannelKind kind)
    {
        var id = kind switch
        {
            ChannelKind.Local => CurrentSystem(session),
            ChannelKind.Corporation => session.GetInt("corpid") ?? 0,
            ChannelKind.Alliance => session.GetInt("allianceid") ?? 0,
            ChannelKind.Fleet => session.GetInt("fleetid") ?? 0,
            ChannelKind.Wing => session.GetInt("wingid") ?? 0,
            ChannelKind.Squad => session.GetInt("squadid") ?? 0,
            _ => 0,
        };
        if (id <= 0) return null;
        var parent = kind switch
        {
            ChannelKind.Wing or ChannelKind.Squad => session.GetInt("fleetid") ?? 0,
            _ => 0,
        };
        var root = kind == ChannelKind.Squad ? session.GetInt("wingid") ?? 0 : 0;
        if (kind is ChannelKind.Wing or ChannelKind.Squad && parent <= 0) return null;
        if (kind == ChannelKind.Squad && root <= 0) return null;
        return new ChannelAddress(kind, id, parent, root);
    }

    private static bool TryReadChannelKind(ReadOnlyMemory<byte> payload, int number, out ChannelKind kind)
    {
        var field = ProtoReader.Fields(payload).FirstOrDefault(f => f.Number == number && f.WireType == 0);
        if (field.Number != number)
        {
            kind = ChannelKind.Local;
            return true;
        }
        if (Enum.IsDefined(typeof(ChannelKind), field.Scalar))
        {
            kind = (ChannelKind)field.Scalar;
            return true;
        }
        kind = ChannelKind.Local;
        return false;
    }

    private static void WriteChannel(ProtoWriter writer, ChannelAddress channel, int kindField)
    {
        writer.Message(2, EncodeIdentifier(channel.Id));
        writer.Uint(kindField, (ulong)channel.Kind);
        if (channel.ParentId > 0) writer.Message(kindField + 1, EncodeIdentifier(channel.ParentId));
        if (channel.RootId > 0) writer.Message(kindField + 2, EncodeIdentifier(channel.RootId));
    }

    private static long CurrentSystem(ClientSession session) => session.GetInt("solarsystemid2") ?? session.GetInt("solarsystemid") ?? 0;
    private const long ZarzakhSystemId = 30_100_000;
    private static bool IsDelayed(long systemId) => systemId is ZarzakhSystemId or (>= 31_000_000 and <= 31_999_999);

      internal static string LocalChannelName(long systemId) =>
          $"{(IsDelayed(systemId) ? "wormhole" : "local")}_{systemId}";

    internal static bool IsDelayedLocalChannel(string channelName) =>
        channelName.StartsWith("wormhole_", StringComparison.Ordinal)
        && long.TryParse(channelName["wormhole_".Length..], out var systemId)
        && IsDelayed(systemId);

    private static string ReadString(ReadOnlyMemory<byte> payload, int number)
    {
        var field = ProtoReader.Fields(payload).FirstOrDefault(f => f.Number == number && f.WireType == 2);
        return field.Number == number ? Encoding.UTF8.GetString(field.Bytes.Span) : "";
    }

    private static byte[] EncodeIdentifier(long sequential)
    {
        var writer = new ProtoWriter();
        writer.Uint(1, (ulong)sequential);
        return writer.ToArray();
    }

    private static byte[] EncodeCharacter(ClientSession session)
    {
        var character = new ProtoWriter();
        character.Message(1, EncodeIdentifier(session.CharacterId ?? 0));
        character.Message(2, EncodeIdentifier(session.GetInt("corpid") ?? 0));
        var alliance = session.GetInt("allianceid") ?? 0;
        if (alliance > 0) character.Message(4, EncodeIdentifier(alliance)); else character.Bool(3, true);
        var faction = session.GetInt("warfactionid") ?? 0;
        if (faction > 0) character.Message(6, EncodeIdentifier(faction)); else character.Bool(5, true);
        character.Uint(7, (ulong)Classification(session));
        return character.ToArray();
    }

    private static int Classification(ClientSession session)
    {
        var role = session.GetInt("accountRole") ?? 0;
        if ((role & GameMasterRoles.ChtInvisible) != 0) return 1;
        if ((role & GameMasterRoles.PinkChat) != 0) return 6;
        if ((role & GameMasterRoles.Qa) != 0) return 2;
        if ((role & (GameMasterRoles.Gml | GameMasterRoles.Gmh | GameMasterRoles.Gms | GameMasterRoles.Admin)) != 0) return 4;
        if ((role & (GameMasterRoles.Centurion | GameMasterRoles.Legioneer)) != 0) return 5;
        return 0;
    }
}
