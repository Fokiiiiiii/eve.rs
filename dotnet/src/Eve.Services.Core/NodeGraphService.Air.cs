using System.Runtime.CompilerServices;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Services.Core;

public sealed partial class NodeGraphService
{
    internal IAirGraphRuntime? Runtime { get; set; }

    // storylines/common/airnpeconstants.py identifies the AIR client master. Chapter graphs are its children.
    private const int AirMaster = 716;
    private const int AirEntryChild = 725;
    private readonly ConditionalWeakTable<ClientSession, AirGraph> _air = new();

    // An unset checkpoint and CHECKPOINT_1_1_01 are the only entry points for scene 1.1.
    internal bool CanStartAir(int checkpoint) => callback is not null && checkpoint is 0 or 12;

    private static bool IsAirGraph(PyValue value) => value is
        PyInt { Value: AirMaster or AirEntryChild } or PyLong { Value: AirMaster or AirEntryChild };

    private bool AcceptGraphCall(ServiceCall call) =>
        _air.TryGetValue(call.Session, out var graph) ? graph.Matches(call) : !IsAirGraph(call.Arg(0));

    public static string? GraphText(PyValue value) => value switch
    {
        PyStr text => text.Value,
        PyBytes bytes => System.Text.Encoding.UTF8.GetString(bytes.Value.Span),
        PyWString wide => wide.Value,
        _ => null,
    };

    private sealed class AirGraph(long character)
    {
        public long Character { get; } = character;
        public PyStr ServerId { get; } = new(Guid.NewGuid().ToString("N"));
        public PyStr ClientId { get; } = new(Guid.NewGuid().ToString("N"));
        public Dictionary<string, PyValue> Values { get; } = new(StringComparer.Ordinal);

        public bool Matches(ServiceCall call) =>
            call.Session.CharacterId == Character && !call.Session.IsClosed &&
            IsAirGraph(call.Arg(0)) &&
            GraphText(call.Arg(1)) == ServerId.Value;

        public PyDict Blackboard() => new([.. Values.Select(pair =>
            new KeyValuePair<PyValue, PyValue>(new PyStr(pair.Key), pair.Value))]);
    }

    internal void StartAir(ClientSession session, long character, AirNpeCharacterState state)
    {
        lock (_air)
        {
            if (session.IsClosed || session.CharacterId != character)
                return;
            if (_air.TryGetValue(session, out var prior))
            {
                if (prior.Character == character)
                    return;
                StopAir(session);
            }
            var graph = new AirGraph(character);
            graph.Values["server_graph_instance_id"] = graph.ServerId;
            graph.Values["character_id"] = new PyInt(character);
            if (state.BirthStationId is > 0)
                graph.Values["birth_station_id"] = new PyInt(state.BirthStationId.Value);
            if (state.BirthSystemId is > 0)
                graph.Values["birth_system_id"] = new PyInt(state.BirthSystemId.Value);
            if (session.GetInt("solarsystemid2") is { } system)
                graph.Values["solar_system_id"] = new PyInt(system);
            // Only the entry scene is known for a newly active tutorial. No client message advances a checkpoint.
            graph.Values["active_scene"] = new PyStr("1.1");
            _air.Add(session, graph);
            session.AttributesChanged += AirSessionChanged;
            session.SendNotification("OnStartClientNodeGraph", "charid", new PyInt(AirMaster), graph.ClientId, graph.Blackboard());
            session.SendNotification("OnClientNodeGraphMessage", "charid", graph.ClientId, new PyStr("server_start_scene"), graph.Values["active_scene"]);
        }
    }

    private void AirSessionChanged(ClientSession session, IReadOnlyList<string> names)
    {
        lock (_air)
        {
            if (!_air.TryGetValue(session, out var graph))
                return;
            if (graph.Character != session.CharacterId)
            {
                StopAir(session);
                return;
            }
            if (names.Contains("solarsystemid2") && session.GetInt("solarsystemid2") is { } system)
            {
                var value = new PyInt(system);
                graph.Values["solar_system_id"] = value;
                session.SendNotification("OnClientNodeGraphUpdate", "charid", graph.ClientId,
                    Py.Dict(("solar_system_id", value)));
            }
        }
    }

    internal void StopAir(ClientSession session)
    {
        Runtime?.Detach(session);
        lock (_air)
        {
            if (!_air.TryGetValue(session, out var graph))
                return;
            session.AttributesChanged -= AirSessionChanged;
            _air.Remove(session);
            session.SendNotification("OnStopClientNodeGraph", "charid", graph.ClientId);
        }
    }

    private PyValue ReadBlackboard(ServiceCall call)
    {
        lock (_air)
        {
            return _air.TryGetValue(call.Session, out var graph) && graph.Matches(call) &&
                GraphText(call.Arg(2)) is { } key && graph.Values.TryGetValue(key, out var value)
                ? value : PyNone.Instance;
        }
    }
}
