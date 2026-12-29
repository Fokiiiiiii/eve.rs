using Eve.Marshal;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host;

/// <summary>Tracks live scanMgr listeners and sends the state returned by the bound scan manager.</summary>
public sealed class SignalTrackerRegistrationProvider(CharacterSessions sessions)
{
    private readonly object _gate = new();
    private readonly Dictionary<long, SystemState> _systems = new();
    private readonly Dictionary<long, (long Id, SystemState State)> _byCharacter = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public Func<long, CancellationToken, ValueTask<PyValue>>? ReadFullState { get; set; }
    public Func<long, long, CancellationToken, ValueTask<PyList?>>? ReadPrivateState { get; set; }
    public Func<CancellationToken, ValueTask<Func<long, CancellationToken, ValueTask<PyValue>>>>? PrepareRefresh { get; set; }

    public async ValueTask<PyValue> RegisterAsync(
        ServiceCall call, Func<long, CancellationToken, ValueTask<PyValue>> readFullState)
    {
        ArgumentNullException.ThrowIfNull(call);
        var characterId = call.Session.CharacterId ?? 0;
        var systemId = GetSystemId(call.Session);
        if (characterId <= 0 || systemId <= 0)
            return PyNone.Instance;

        var registration = new Registration(call.Session);
        if (!IsCurrent(characterId, systemId, registration))
            return PyNone.Instance;

        SystemState system;
        long revision;
        lock (_gate)
        {
            if (!_systems.TryGetValue(systemId, out system!))
                _systems.Add(systemId, system = new SystemState());
            system.Readers++;
            revision = system.Revision;
        }

        PyValue initialState;
        try
        {
            initialState = await readFullState(systemId, call.Cancellation);
            if (ReadPrivateState is { } readPrivate)
                registration.PrivateState = await readPrivate(characterId, systemId, call.Cancellation);
            lock (_gate)
            {
                if (initialState is PyNone || !IsCurrent(characterId, systemId, registration))
                    return PyNone.Instance;
                if (_byCharacter.TryGetValue(characterId, out var prior) && prior.Id != systemId)
                {
                    prior.State.Registrations.Remove(characterId);
                    RemoveIfEmpty(prior.Id, prior.State);
                }
                _byCharacter[characterId] = (systemId, system);
                system.Registrations[characterId] = registration;
            }
        }
        finally
        {
            lock (_gate)
            {
                system.Readers--;
                RemoveIfEmpty(systemId, system);
            }
        }

        call.Session.AfterResponse(() =>
        {
            lock (_gate)
            {
                if (!ReferenceEquals(system.Registrations.GetValueOrDefault(characterId), registration) ||
                    !IsCurrent(characterId, systemId, registration))
                    return;

                // A refresh may have completed during the read or while the RPC reply was being sent.
                var current = system.Revision != revision ? system.FullState ?? initialState : initialState;
                var replace = system.Revision != revision ||
                    (system.FullState is not null && !Equals(system.FullState, current));
                SendFullState(registration, systemId, IncursionAnomalyService.MergePrivateSites(current, registration.PrivateState), replace);
                system.FullState ??= current;
                registration.Ready = true;
                registration.NeedsFullState = !Equals(system.FullState, current);
            }
        });
        return PyNone.Instance;
    }

    /// <summary>Publishes a real producer snapshot to registered characters still in that solar system.</summary>
    public ValueTask PublishFullStateAsync(
        long systemId,
        PyValue fullState,
        bool shouldRemoveOldSites = false,
        CancellationToken cancellationToken = default)
    {
        if (systemId <= 0 || fullState is PyNone)
            return ValueTask.CompletedTask;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_systems.TryGetValue(systemId, out var system))
                UpdateSystem(systemId, system, fullState, publishFullState: true, shouldRemoveOldSites);
        }
        return ValueTask.CompletedTask;
    }

    public async ValueTask RefreshAsync(CancellationToken cancellationToken = default)
    {
        var readFullState = ReadFullState;
        var prepare = PrepareRefresh;
        if (readFullState is null && prepare is null)
            return;

        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            KeyValuePair<long, SystemState>[] active;
            lock (_gate)
            {
                foreach (var (systemId, system) in _systems.ToArray())
                    Prune(systemId, system);
                active = [.. _systems.Where(pair => pair.Value.Registrations.Count > 0)];
            }

            if (active.Length == 0)
                return;
            if (prepare is not null)
                readFullState = await prepare(cancellationToken);

            foreach (var (systemId, system) in active)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fullState = await readFullState!(systemId, cancellationToken);
                if (fullState is PyNone)
                    continue;

                Dictionary<Registration, PyList?>? privateStates = null;
                if (ReadPrivateState is { } readPrivate)
                {
                    KeyValuePair<long, Registration>[] registrations;
                    lock (_gate)
                        registrations = [.. system.Registrations];
                    privateStates = new();
                    foreach (var (character, registration) in registrations)
                        if (IsCurrent(character, systemId, registration))
                            privateStates[registration] = await readPrivate(character, systemId, cancellationToken);
                }

                lock (_gate)
                {
                    if (ReferenceEquals(_systems.GetValueOrDefault(systemId), system))
                        UpdateSystem(systemId, system, fullState, publishFullState: false, shouldRemoveOldSites: true, privateStates);
                }
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private void UpdateSystem(long systemId, SystemState system, PyValue current, bool publishFullState, bool shouldRemoveOldSites,
        Dictionary<Registration, PyList?>? privateStates = null)
    {
        Prune(systemId, system);
        var previous = system.FullState;
        var sharedChanged = !Equals(previous, current);
        var sharedUpdates = !publishFullState && sharedChanged ? StateChanges(previous, current) : null;
        var discoveries = sharedChanged ? NewSiteEvents(previous, current) : [];
        foreach (var registration in system.Registrations.Values)
        {
            var oldPrivate = registration.PrivateState;
            if (privateStates is not null && privateStates.TryGetValue(registration, out var newPrivate))
                registration.PrivateState = newPrivate;
            if (!registration.Ready)
                continue;

            var combined = IncursionAnomalyService.MergePrivateSites(current, registration.PrivateState);
            var changed = sharedChanged || !Equals(oldPrivate, registration.PrivateState);
            var updates = sharedUpdates;
            if (!publishFullState && changed && (oldPrivate is not null || registration.PrivateState is not null))
                updates = StateChanges(previous is null ? null : IncursionAnomalyService.MergePrivateSites(previous, oldPrivate), combined);
            if (registration.NeedsFullState || publishFullState || (changed && updates is null))
                SendFullState(registration, systemId, combined, registration.NeedsFullState || shouldRemoveOldSites);
            else if (updates is not null)
                foreach (var (name, added, removed) in updates)
                    registration.Session.SendNotification(name, "charid", Py.Number(systemId), added, removed);
            foreach (var (name, value) in discoveries)
                registration.Session.SendNotification(name, "solarsystemid2", value);
            registration.NeedsFullState = false;
        }
        system.FullState = current;
        system.Revision++;
    }

    private static void SendFullState(Registration registration, long systemId, PyValue state, bool replace)
    {
        if (replace)
            registration.Session.SendNotification("OnSignalTrackerFullState", "charid", Py.Number(systemId), state, PyBool.True);
        else
            registration.Session.SendNotification("OnSignalTrackerFullState", "charid", Py.Number(systemId), state);
    }

    private static List<(string Name, PyValue Value)> NewSiteEvents(PyValue? previous, PyValue current)
    {
        List<(string, PyValue)> events = [];
        if (previous is not PyList oldState || current is not PyList newState ||
            oldState.Items.Count != 4 || newState.Items.Count != 4)
            return events;

        for (var index = 0; index < 2; index++)
        {
            if (oldState.Items[index] is not PyDict oldSites || newState.Items[index] is not PyDict newSites)
                continue;
            var existing = oldSites.Entries.Select(entry => entry.Key).ToHashSet();
            foreach (var entry in newSites.Entries.Where(entry => !existing.Contains(entry.Key)))
            {
                if (index == 0)
                    events.Add(("OnCosmicAnomalyAdded", entry.Value));
                else if (entry.Value is PyObject { Args: PyDict fields } &&
                    fields.Entries.FirstOrDefault(field => field.Key is PyStr { Value: "targetID" }).Value is PyStr target &&
                    !string.IsNullOrWhiteSpace(target.Value))
                    events.Add(("OnCosmicSignatureAdded", target));
            }
        }
        return events;
    }

    private static List<(string Name, PyDict Added, PyList Removed)>? StateChanges(PyValue? previous, PyValue current)
    {
        if (previous is not PyList oldState || current is not PyList newState ||
            oldState.Items.Count != 4 || newState.Items.Count != 4 ||
            oldState.Items[2] is not PyDict oldStaticSites || newState.Items[2] is not PyDict newStaticSites ||
            !Equals(oldStaticSites, newStaticSites))
            return null;

        List<(string, PyDict, PyList)> updates = [];
        foreach (var (index, notification) in new[]
        {
            (0, "OnSignalTrackerAnomalyUpdate"),
            (1, "OnSignalTrackerSignatureUpdate"),
            (3, "OnSignalTrackerStructureUpdate"),
        })
        {
            if (oldState.Items[index] is not PyDict oldSites || newState.Items[index] is not PyDict newSites)
                return null;

            var oldById = oldSites.Entries.ToDictionary(entry => entry.Key, entry => entry.Value);
            var newById = newSites.Entries.ToDictionary(entry => entry.Key, entry => entry.Value);
            var added = newSites.Entries
                .Where(entry => !oldById.TryGetValue(entry.Key, out var prior) || !Equals(prior, entry.Value))
                .ToArray();
            var removed = oldSites.Entries
                .Where(entry => !newById.ContainsKey(entry.Key))
                .Select(entry => entry.Key)
                .ToArray();
            if (added.Length == 0 && removed.Length == 0)
                continue;

            updates.Add((notification, new PyDict(added), new PyList(removed)));
        }
        return updates;
    }

    private void Prune(long systemId, SystemState system)
    {
        foreach (var (characterId, registration) in system.Registrations)
            if (!IsCurrent(characterId, systemId, registration))
            {
                system.Registrations.Remove(characterId);
                _byCharacter.Remove(characterId);
            }
        RemoveIfEmpty(systemId, system);
    }

    private void RemoveIfEmpty(long systemId, SystemState system)
    {
        if (system.Readers == 0 && system.Registrations.Count == 0)
            _systems.Remove(systemId);
    }

    private bool IsCurrent(long characterId, long systemId, Registration registration) =>
        !registration.Session.IsClosed &&
        ReferenceEquals(sessions.Of(characterId), registration.Session) &&
        GetSystemId(registration.Session) == systemId;

    private static long GetSystemId(ClientSession session)
    {
        long? systemId = session.GetInt("solarsystemid2");
        if (systemId is > 0)
            return systemId.GetValueOrDefault();
        long? fallback = session.GetInt("solarsystemid");
        return fallback.GetValueOrDefault() > 0 ? fallback.GetValueOrDefault() : 0;
    }

    private sealed class SystemState
    {
        public Dictionary<long, Registration> Registrations { get; } = new();
        public PyValue? FullState;
        public int Readers;
        public long Revision;
    }

    private sealed class Registration(ClientSession session)
    {
        public ClientSession Session { get; } = session;
        public PyList? PrivateState;
        public bool Ready;
        public bool NeedsFullState;
    }
}
