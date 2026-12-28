using Eve.Macho;
using Eve.Marshal;
using Eve.Ships;
using Eve.Space;

namespace Eve.Services.Space;

public sealed partial class SpaceSessions
{
    public Func<ClientSession, SimDestroyed, Task>? AirDestroyedAsync { get; set; }

    private async Task AirLossAsync(Pilot pilot, SimDestroyed destroyed)
    {
        if (destroyed.ShipId == pilot.ShipId && pilot.TypeId != CharacterShips.CapsuleTypeId)
        {
            pilot.End();
            _pilots.TryRemove(new KeyValuePair<ulong, Pilot>(destroyed.SessionId, pilot));
        }
        if (AirDestroyedAsync is { } lost) await lost(pilot.Session, destroyed);
    }

    public async Task EnsureAirObjectAsync(SimSceneKey scene, long character, long itemId, int objectId,
        int typeId, double[] position, double[] rotation, double? radius, bool visible, bool targetable, CancellationToken ct)
    {
        await _statics.EnsureTypesAsync([typeId], ct);
        var type = _statics.Type(typeId) ?? throw new InvalidDataException($"Missing AIR object type {typeId}");
        var yaw = rotation[0] * Math.PI / 180;
        var pitch = rotation[1] * Math.PI / 180;
        double[] direction = [Math.Sin(yaw) * Math.Cos(pitch), -Math.Sin(pitch), Math.Cos(yaw) * Math.Cos(pitch)];
        var body = new SimAbyssalSceneObject(scene, itemId, typeId, type.GroupId, type.CategoryId, character,
            radius ?? type.Attributes.GetValueOrDefault(162), type.GraphicId, type.Name, position, direction, false);
        if (await _sim.EnsureAirObjectAsync(new(NextSpawnRequest(), body, objectId, rotation, visible, targetable), ct)
            is { } error) throw new InvalidDataException(error);
    }

    public async Task<SimSpawnReply> SpawnAirGuideAsync(string content, SimSceneKey scene, long item,
        int type, double[] position, CancellationToken ct)
    {
        await EnsureNpcTypesAsync([type], ct);
        var hull = SimShips.OfType(item, _statics.Type(type) ?? throw new InvalidDataException("Unknown AIR guide type"));
        return await SpawnAbyssalNpcAsync(content,
            new SimSpawn(NextSpawnRequest(), scene, hull, 0, position, [0, 0, 0], [1, 0, 0], "", SimNpcIdentity.Default), ct);
    }

    public async Task MoveAirVisitorAsync(ClientSession session, long ship, SimSceneKey room,
        bool entering, double[] position, CancellationToken ct)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot) || pilot.Session != session || pilot.ShipId != ship ||
            pilot.CharacterId != session.CharacterId || pilot.SolarSystemId != room.LocationId || pilot.AbyssalContentId is not null)
            throw new InvalidDataException("Missing AIR visitor");
        var system = SimSceneKey.SolarSystem(room.LocationId);
        var destination = entering ? room : system;
        if (pilot.SimulationScene == destination || !entering && pilot.SimulationScene != room) return;
        if (pilot.SimulationScene != (entering ? system : room))
            throw new InvalidDataException("AIR visitor changed scenes");
        var move = new SimMoveAbyssalParticipant(NextSpawnRequest(), ship, pilot.SimulationScene,
            destination, position, [1, 0, 0]);
        if (await _sim.MoveAbyssalParticipantAsync(move, ct) is { } error) throw new InvalidDataException(error);
        pilot.SimulationScene = destination;
        if (await _sim.BindAsync(id, ct) is { Accepted: false } failed)
            throw new InvalidDataException(failed.Reason);
    }

    public async Task EnterAirAsync(ClientSession session, long character, SimSceneKey scene,
        long capsule, long hull, double[] entry, double[] anchor, CancellationToken ct)
    {
        var id = (ulong)session.SessionId;
        if (session.CharacterId != character || session.IsClosed || scene.InstanceId <= 0)
            throw new InvalidDataException("Invalid AIR participant");
        if (_pilots.TryGetValue(id, out var previous))
        {
            if (!previous.AirParticipant || previous.CharacterId != character ||
                previous.SimulationScene.InstanceId != scene.InstanceId) throw new InvalidDataException("AIR participant already in space");
            if (previous.SimulationScene == scene) return;
            if (previous.AirBoardingHull > 0)
                await _sim.QueueOneWayAsync(new SimLeave(SimUnpilotedSessionBase + (ulong)previous.AirBoardingHull, LeaveWhy.LoggedOff), ct);
            if (await _sim.RemoveAbyssalParticipantAsync(new(NextSpawnRequest(), previous.SimulationScene, previous.ShipId), ct)
                is { Error: { } failure }) throw new InvalidDataException(failure);
            previous.End();
            _pilots.TryRemove(new KeyValuePair<ulong, Pilot>(id, previous));
        }
        var snapshot = await _ships.LoadAsync(character, ct) ?? throw new InvalidDataException("Missing AIR pilot ship");
        if (snapshot.Ship.Id != capsule && snapshot.Ship.Id != hull) throw new InvalidDataException("AIR ship mismatch");
        var ship = await PilotShipSpecAsync(snapshot, ct);
        if (snapshot.Ship.Id == capsule && hull > 0)
        {
            var target = await _ships.LoadShipAsync(character, hull, ct) ?? throw new InvalidDataException("Missing AIR boarding hull");
            var vessel = SimShips.OfType(hull, _statics.Type(target.Ship.TypeId) ?? throw new InvalidDataException("Unknown boarding type"));
            var unpiloted = new SimEnter(SimUnpilotedSessionBase + (ulong)hull, scene, EnterHow.InSpace, 0,
                vessel with { OwnerId = character }, anchor, [1, 0, 0]);
            if (await _sim.EnterAsync(unpiloted, ct) is { } error) throw new InvalidDataException(error);
        }
        try
        {
            if (await _sim.EnterAsync(new SimEnter(id, scene, EnterHow.InSpace, 0, ship, entry, [1, 0, 0]), ct) is { } refusal)
                throw new InvalidDataException(refusal);
        }
        catch
        {
            if (snapshot.Ship.Id == capsule && hull > 0)
                await _sim.QueueOneWayAsync(new SimLeave(SimUnpilotedSessionBase + (ulong)hull, LeaveWhy.LoggedOff), CancellationToken.None);
            throw;
        }
        var pilot = new Pilot(session, character, ship.ShipId, ship.TypeId, scene.LocationId, 0)
        {
            SimulationScene = scene, AirParticipant = true, AirBoardingHull = ship.ShipId == capsule ? hull : 0
        };
        _pilots[id] = pilot;
        WatchPilotSession(session);
        await CompleteBoundObjectReleasesAsync(DetachBoundObjects(session), ct);
        session.Change(("shipid", new PyLong(ship.ShipId)), ("stationid", None), ("stationid2", None),
            ("locationid", new PyInt(scene.LocationId)), ("solarsystemid", new PyInt(scene.LocationId)),
            ("solarsystemid2", new PyInt(scene.LocationId)));
    }

    private async Task<PyValue> BoardAirAsync(Pilot pilot, ClientSession session, long hull, long current, CancellationToken ct)
    {
        if (hull <= 0 || hull != pilot.AirBoardingHull || pilot.ShipId != current ||
            pilot.CharacterId != session.CharacterId || session.GetInt("shipid") != current ||
            pilot.Session != session || pilot.TypeId != CharacterShips.CapsuleTypeId)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        var from = await PositionOfAsync(session, current, ct);
        var to = await PositionOfAsync(session, hull, ct);
        if (from is not { } a || to is not { } b || a.SolarSystemId != b.SolarSystemId ||
            Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2) + Math.Pow(a.Z - b.Z, 2) > 6500d * 6500d)
            throw MachoErrors.ThrowUserError("GenericTooFarAway");
        if (await _ships.BoardInSpaceAsync(pilot.CharacterId, pilot.SolarSystemId, current, hull, pilot.CharacterId, ct) is null)
            throw MachoErrors.ThrowUserError("DeniedShipChanged");
        try
        {
            await _sim.QueueOneWayAsync(new SimLeave(SimUnpilotedSessionBase + (ulong)hull, LeaveWhy.LoggedOff), CancellationToken.None);
            var scene = pilot.SimulationScene;
            if (await _sim.RemoveAbyssalParticipantAsync(new(NextSpawnRequest(), scene, current), CancellationToken.None)
                is { Error: { } failure }) throw new InvalidDataException(failure);
            pilot.End();
            _pilots.TryRemove(new KeyValuePair<ulong, Pilot>((ulong)session.SessionId, pilot));
            await EnterAirAsync(session, pilot.CharacterId, scene, current, hull, [b.X, b.Y, b.Z], [], CancellationToken.None);
            var fitted = await _ships.LoadAsync(pilot.CharacterId, CancellationToken.None)
                ?? throw new InvalidDataException("Missing boarded ship");
            return new Eve.Services.Dogma.DogmaInfo(_statics).ActivationState(fitted, FileTimeNow());
        }
        catch
        {
            session.Close();
            throw;
        }
    }

    public async Task LeaveAirAsync(ClientSession session, long instance, long starter, long station, CancellationToken ct)
    {
        var id = (ulong)session.SessionId;
        if (!_pilots.TryGetValue(id, out var pilot) || !pilot.AirParticipant || pilot.SimulationScene.InstanceId != instance ||
            pilot.Session != session || !_pilots.TryRemove(new KeyValuePair<ulong, Pilot>(id, pilot))) return;
        pilot.End();
        if (pilot.AirBoardingHull > 0)
            await _sim.QueueOneWayAsync(new SimLeave(SimUnpilotedSessionBase + (ulong)pilot.AirBoardingHull, LeaveWhy.LoggedOff), ct);
        var reply = await _sim.RemoveAbyssalParticipantAsync(new(NextSpawnRequest(), pilot.SimulationScene, pilot.ShipId), ct);
        if (reply.Error is not null) _log?.Invoke($"AIR participant cleanup: {reply.Error}");
        if (starter <= 0 || station <= 0 || session.IsClosed || session.CharacterId != pilot.CharacterId) return;
        await CompleteBoundObjectReleasesAsync(DetachBoundObjects(session), ct);
        session.Change(("stationid", new PyInt(station)), ("stationid2", new PyInt(station)),
            ("solarsystemid", None), ("shipid", new PyLong(starter)), ("locationid", new PyInt(station)));
    }
}
