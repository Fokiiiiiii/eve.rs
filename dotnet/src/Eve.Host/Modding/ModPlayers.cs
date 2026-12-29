using Eve.Characters;
using Eve.Modding;
using Eve.Services;

namespace Eve.Host.Modding;

/// <summary>
/// Follows the sessions with a character and tells the mods what players do. The handlers run beside the client's call, one after the other for each player, so a slow or failing mod
/// holds up neither the login nor other players.
/// </summary>
internal sealed class ModPlayers(CharacterSessions sessions, PgCharacterStore characters) : ICharacterEntryHook
{
    internal enum Signal { Entered, Left, Docked, Undocked, SolarSystemChanged }

    private sealed class Tracked(ModPlayer player)
    {
        public ModPlayer Player { get; } = player;
        public bool Docked { get; set; } = player.IsDocked;
        public long? SolarSystem { get; set; } = player.SolarSystemId;
    }

    private readonly object _gate = new();
    private readonly Dictionary<ClientSession, Tracked> _tracked = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<long, Task> _queues = [];
    private readonly List<(Signal Signal, Func<ModPlayer, CancellationToken, Task> Handler, IModLog Log)> _handlers = [];
    private readonly CancellationTokenSource _stop = new();

    internal CharacterSessions Sessions { get; } = sessions;
    internal ModWindows Windows { get; } = new(sessions);
    internal PgCharacterStore Characters { get; } = characters;

    internal IModPlayers For(ModRegistrations registrations, IModLog log) => new Facet(this, registrations, log);

    public ValueTask OnCharacterEnteredAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Leave(session);
            var tracked = new Tracked(new ModPlayer(characterId, session));
            _tracked.Add(session, tracked);
            session.AttributesChanged += OnAttributesChanged;
            session.Closed += () => Leave(session);
            Windows.Enter(tracked.Player);
            Raise(tracked, Signal.Entered);
        }
        if (session.IsClosed)
            Leave(session);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnCharacterLeavingAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        Leave(session);
        return ValueTask.CompletedTask;
    }

    public ValueTask OnCharacterLoggedOffAsync(ClientSession session, long characterId, CancellationToken cancellationToken)
    {
        Leave(session);
        return ValueTask.CompletedTask;
    }

    private void Leave(ClientSession session)
    {
        lock (_gate)
        {
            if (!_tracked.Remove(session, out var tracked))
                return;
            session.AttributesChanged -= OnAttributesChanged;
            Windows.Leave(session);
            Raise(tracked, Signal.Left);
        }
    }

    private void OnAttributesChanged(ClientSession session, IReadOnlyList<string> names)
    {
        lock (_gate)
        {
            if (!_tracked.TryGetValue(session, out var tracked))
                return;
            if (!tracked.Player.IsOnline)
            {
                Leave(session);
                return;
            }
            var system = tracked.Player.SolarSystemId ?? tracked.SolarSystem;
            if (system != tracked.SolarSystem)
            {
                tracked.SolarSystem = system;
                Raise(tracked, Signal.SolarSystemChanged);
            }
            var docked = tracked.Player.IsDocked;
            if (docked != tracked.Docked)
            {
                tracked.Docked = docked;
                Raise(tracked, docked ? Signal.Docked : Signal.Undocked);
            }
        }
    }

    private void Raise(Tracked tracked, Signal signal)
    {
        var handlers = _handlers.Where(entry => entry.Signal == signal).ToArray();
        if (handlers.Length == 0 || _stop.IsCancellationRequested)
            return;
        var characterId = tracked.Player.CharacterId;
        var previous = _queues.GetValueOrDefault(characterId) ?? Task.CompletedTask;
        var queued = Task.Run(async () =>
        {
            await previous;
            foreach (var (_, handler, log) in handlers)
            {
                try { await handler(tracked.Player, _stop.Token); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                catch (Exception error) { log.Error($"the handler of {signal} failed", error); }
            }
        });
        _queues[characterId] = queued;
        _ = queued.ContinueWith(_ =>
        {
            lock (_gate)
                if (_queues.TryGetValue(characterId, out var current) && ReferenceEquals(current, queued))
                    _queues.Remove(characterId);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    internal void Stop()
    {
        Windows.Stop();
        _stop.Cancel();
    }

    private sealed class Facet(ModPlayers players, ModRegistrations registrations, IModLog log) : IModPlayers
    {
        private static IReadOnlyList<ModPlayer> Players(IEnumerable<ClientSession> sessions) =>
            [.. sessions.Select(session => session.CharacterId is { } character ? new ModPlayer(character, session) : null).OfType<ModPlayer>()];

        public IReadOnlyList<ModPlayer> Online => Players(players.Sessions.All());
        public ModPlayer? Find(long characterId) => players.Sessions.Of(characterId) is { } session ? new ModPlayer(characterId, session) : null;
        public IReadOnlyList<ModPlayer> InSolarSystem(long solarSystemId) => Players(players.Sessions.InSolarSystem(solarSystemId));
        public IReadOnlyList<ModPlayer> InStation(long stationId) => Players(players.Sessions.InStation(stationId));

        public Task<long?> FindIdByNameAsync(string name, CancellationToken cancellationToken) => players.Characters.FindIdByNameAsync(name, cancellationToken);

        public async Task<string?> NameOfAsync(long characterId, CancellationToken cancellationToken) =>
            (await players.Characters.GetAsync(characterId, cancellationToken))?.Name;

        public int Broadcast(string text)
        {
            var online = Online;
            foreach (var player in online)
                player.Notify(text);
            return online.Count;
        }

        public void OnEntered(Func<ModPlayer, CancellationToken, Task> handler) => On(Signal.Entered, handler);
        public void OnLeft(Func<ModPlayer, CancellationToken, Task> handler) => On(Signal.Left, handler);
        public void OnDocked(Func<ModPlayer, CancellationToken, Task> handler) => On(Signal.Docked, handler);
        public void OnUndocked(Func<ModPlayer, CancellationToken, Task> handler) => On(Signal.Undocked, handler);
        public void OnSolarSystemChanged(Func<ModPlayer, CancellationToken, Task> handler) => On(Signal.SolarSystemChanged, handler);

        private void On(Signal signal, Func<ModPlayer, CancellationToken, Task> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            registrations.Add(() => players._handlers.Add((signal, handler, log)));
        }
    }
}
