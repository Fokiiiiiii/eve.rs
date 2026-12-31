using System.Buffers.Binary;
using System.Text;

namespace Eve.Space;

public enum SimLinkError
{
    Empty,
    UnknownKind,
    Truncated,
    Trailing,
    Utf8,
    BadValue,
    FrameTooLarge,
}

/// <summary>The peer broke the link protocol; the connection should be closed.</summary>
public sealed class SimLinkException(SimLinkError error, string message) : Exception(message)
{
    public SimLinkError Error { get; } = error;
}

/// <summary>The wire uses little-endian integers and length-prefixed text and byte strings.</summary>
public static partial class SimCodec
{
    public const ushort ProtocolVersion = 139;
    private const int CheckpointBytes = 4 + 8 + 4 * 8 + 3 * 8;

    private static SimStructureCheckpoint? ReadCheckpoint(ref Reader r)
    {
        if (r.Remaining == 0) return null;
        var checkpoint = new SimStructureCheckpoint(r.I32(), r.I64(), ReadCondition(ref r), r.F64(), r.F64(), r.F64());
        static bool Valid(double damage) => double.IsFinite(damage) && damage >= 0;
        if (checkpoint.Condition is not { Damage: >= 0 and <= 1, ArmorDamage: >= 0 and <= 1,
                ShieldCharge: >= 0 and <= 1, Charge: >= 0 and <= 1 } ||
            !Valid(checkpoint.ShieldTaken) || !Valid(checkpoint.ArmorTaken) || !Valid(checkpoint.HullTaken))
            throw new SimLinkException(SimLinkError.BadValue, "structure checkpoint");
        return checkpoint;
    }

    /// <summary>The longest name of a dynamic slim-item field, in bytes (protocol 76).</summary>
    public const int SlimFieldNameMax = 64;
    /// <summary>The longest text of a dynamic slim-item field value, in bytes.</summary>
    public const int SlimFieldTextMax = 256;
    /// <summary>The most items of a tuple value of a dynamic slim-item field.</summary>
    public const int SlimFieldTupleMax = 16;
    /// <summary>How deep a tuple value of a dynamic slim-item field may nest.</summary>
    public const int SlimFieldDepthMax = 4;
    /// <summary>The largest frame either side accepts (1 MiB).</summary>
    public const int MaxFrame = 1 << 20;

    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Decodes a frame's payload: the kind byte and the body (without the length prefix).</summary>
    private static long[] ReadStructureDamageIds(ref Reader r)
    {
        var count = r.U32();
        if (count > MaxStructureDamageCandidates)
            throw new SimLinkException(SimLinkError.BadValue, "too many structure-damage candidate IDs");
        if (count > (uint)(r.Remaining / sizeof(long)))
            throw new SimLinkException(SimLinkError.Truncated, "structure-damage candidate IDs");
        var ids = new long[(int)count];
        var seen = new HashSet<long>();
        for (var index = 0; index < ids.Length; index++)
        {
            var id = r.I64();
            if (id <= 0 || !seen.Add(id))
                throw new SimLinkException(SimLinkError.BadValue, "structure-damage target IDs must be positive and unique");
            ids[index] = id;
        }
        return ids;
    }

    private static bool? ReadOptionalBool(ref Reader r, string name) => r.U8() switch
    {
        0 => false,
        1 => true,
        2 => null,
        _ => throw new SimLinkException(SimLinkError.BadValue, $"bad {name}"),
    };

    private static SimPlaceWreck ReadWreckPlacement(ref Reader r)
    {
        var scene = ReadSceneKey(ref r);
        var wreckId = r.I64();
        var group = r.I32();
        var kind = ReadWreckKind(ref r) ?? throw new SimLinkException(SimLinkError.BadValue, "bad wreck");
        var position = ReadVector(ref r);
        var direction = ReadVector(ref r);
        var radius = r.F64();
        var launcher = r.I64();
        var credit = ReadCredit(ref r);
        var empty = r.U8() switch
        {
            0 => false,
            1 => true,
            _ => throw new SimLinkException(SimLinkError.BadValue, "bad is_empty"),
        };
        var fleet = r.I64();
        var hasAnchor = r.Remaining != 0;
        var anchor = hasAnchor ? (SimContainerAnchor)r.U8() : SimContainerAnchor.Unspecified;
        if (anchor > SimContainerAnchor.Unanchoring ||
            anchor != SimContainerAnchor.Unspecified && (group is not (340 or 448) || scene.InstanceId != 0))
            throw new SimLinkException(SimLinkError.BadValue, "bad container anchor state");
        var persistent = r.Remaining == 0 ? false : r.U8() switch
        {
            1 when anchor == SimContainerAnchor.Unspecified && scene.InstanceId == 0 => true,
            _ => throw new SimLinkException(SimLinkError.BadValue, "bad persistent wreck"),
        };
        if (hasAnchor && anchor == SimContainerAnchor.Unspecified && !persistent)
            throw new SimLinkException(SimLinkError.BadValue, "bad container anchor state");
        return new SimPlaceWreck(scene, wreckId, group, kind, position, direction, radius, launcher, credit, empty, fleet, anchor, persistent);
    }

    public static SimMessage Decode(ReadOnlyMemory<byte> payload)
    {
        if (payload.IsEmpty)
        {
            throw new SimLinkException(SimLinkError.Empty, "empty frame");
        }
        var r = new Reader(payload);
        SimMessage message;
        switch (payload.Span[0])
        {
            case Kind.EnsureAbyssalScene:
                {
                    var requestId = r.U64();
                    if (requestId == 0) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal request id");
                    message = new SimEnsureAbyssalScene(requestId, ReadAbyssalSceneSpec(ref r));
                    break;
                }
            case Kind.EnsureAbyssalSceneReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimEnsureAbyssalSceneReply(requestId, error);
                    break;
                }
            case Kind.EnsureAirObject:
                {
                    var air = new SimEnsureAirObject(r.U64(), ReadAbyssalSceneObject(ref r, conduit: false),
                        r.I32(), ReadVector(ref r), ReadFlag(ref r, "AIR visibility"), ReadFlag(ref r, "AIR targeting"));
                    if (!IsAirObject(air)) throw new SimLinkException(SimLinkError.BadValue, "bad AIR object");
                    message = air;
                    break;
                }
            case Kind.EnsureAbyssalSceneObject:
                {
                    var requestId = r.U64();
                    if (requestId == 0) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal scene object request id");
                    message = new SimEnsureAbyssalSceneObject(requestId, ReadAbyssalSceneObject(ref r));
                    break;
                }
            case Kind.EnsureAbyssalSceneObjectReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimEnsureAbyssalSceneObjectReply(requestId, error);
                    break;
                }
            case Kind.EnterPublicParticipant:
                {
                    var id = r.U64(); var operation = r.Text(); var frame = r.Bytes();
                    if (id == 0 || !IsPublicMoveId(operation) || frame.Length < 5 || frame.Span[4] != Kind.Enter ||
                        BinaryPrimitives.ReadUInt32LittleEndian(frame.Span) != frame.Length - 4 || Decode(frame[4..]) is not SimEnter enter ||
                        enter.SessionId == 0 || enter.Ship.ShipId <= 0 || !enter.Scene.IsValid || enter.Scene.InstanceId != 0 || enter.How is not (EnterHow.Anchor or EnterHow.InSpace))
                        throw new SimLinkException(SimLinkError.BadValue, "bad public entry");
                    message = new SimEnterPublicParticipant(id, operation, enter); break;
                }
            case Kind.EnterPublicParticipantReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimEnterPublicParticipantReply(requestId, error); break;
                }
            case Kind.MovePublicParticipant:
                {
                    var id = r.U64(); var operation = r.Text(); var session = r.U64(); var ship = r.I64();
                    var source = ReadSceneKey(ref r); var destination = ReadSceneKey(ref r); var flag = r.U8();
                    if (flag > 1) throw new SimLinkException(SimLinkError.BadValue, "bad public move anchor flag");
                    var anchor = flag == 1;
                    var move = new SimMovePublicParticipant(id, operation, session, ship, source, destination, anchor,
                        anchor ? [] : ReadVector(ref r), anchor ? [] : ReadVector(ref r));
                    if (move.RequestId == 0 || !IsPublicMoveId(move.OperationId) || move.SessionId == 0 || move.ShipId <= 0 ||
                        !move.Source.IsValid || !move.Destination.IsValid || move.Source.InstanceId != 0 || move.Destination.InstanceId != 0 ||
                        (!move.UseAnchor && (!IsVector(move.Position) || !IsVector(move.Direction) || move.Direction.All(v => v == 0))))
                        throw new SimLinkException(SimLinkError.BadValue, "bad public participant move");
                    message = move; break;
                }
            case Kind.MovePublicParticipantReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimMovePublicParticipantReply(requestId, error); break;
                }
            case Kind.MoveAbyssalParticipant:
                {
                    var requestId = r.U64();
                    var shipId = r.I64();
                    var source = ReadSceneKey(ref r);
                    var destination = ReadSceneKey(ref r);
                    var moveFlags = r.U8();
                    if (moveFlags > 3) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal move flags");
                    var preserveSourcePose = (moveFlags & 1) != 0;
                    var sessionHandoff = (moveFlags & 2) != 0;
                    var move = preserveSourcePose
                        ? new SimMoveAbyssalParticipant(requestId, shipId, source, destination, [], [])
                        {
                            PreserveSourcePose = true,
                            SessionHandoff = sessionHandoff,
                        }
                        : new SimMoveAbyssalParticipant(
                            requestId, shipId, source, destination, ReadVector(ref r), ReadVector(ref r))
                        {
                            SessionHandoff = sessionHandoff,
                        };
                    if (!IsAbyssalMove(move)) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal participant move");
                    message = move;
                    break;
                }
            case Kind.MoveAbyssalParticipantReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimMoveAbyssalParticipantReply(requestId, error);
                    break;
                }
            case Kind.RebindAbyssalSession:
                {
                    var rebind = new SimRebindAbyssalSession(r.U64(), r.U64(), r.I64(), ReadSceneKey(ref r));
                    if (!IsAbyssalRebind(rebind)) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal session rebind");
                    message = rebind;
                    break;
                }
            case Kind.RebindAbyssalSessionReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimRebindAbyssalSessionReply(requestId, error);
                    break;
                }
            case Kind.RemoveAbyssalScene:
                {
                    var requestId = r.U64();
                    var scene = ReadSceneKey(ref r);
                    var removal = new SimRemoveAbyssalScene(requestId, scene)
                    {
                        SettledNpcIds = ReadStructureDamageIds(ref r),
                        SettledLootIds = ReadStructureDamageIds(ref r),
                    };
                    if (!IsAbyssalSceneRemoval(removal)) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal scene removal");
                    message = removal;
                    break;
                }
            case Kind.RemoveAbyssalSceneReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimRemoveAbyssalSceneReply(requestId, error);
                    break;
                }
            case Kind.EnsureAbyssalTracePublished:
                {
                    var requestId = r.U64();
                    var actorFlag = r.U8();
                    var actorSessionId = actorFlag switch
                    {
                        0 => (ulong?)null,
                        1 => r.U64(),
                        _ => throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal trace actor flag"),
                    };
                    var solarSystemId = r.I32();
                    var itemId = r.I64();
                    var typeId = r.I32();
                    var groupId = r.I32();
                    var categoryId = r.I32();
                    var ownerId = r.I64();
                    var radius = r.F64();
                    var position = ReadVector(ref r);
                    var velocity = ReadVector(ref r);
                    var direction = ReadVector(ref r);
                    var targetFlag = r.U8();
                    var targetPoint = targetFlag switch
                    {
                        0 => null,
                        1 => ReadVector(ref r),
                        _ => throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal trace target flag"),
                    };
                    var speedFraction = r.F64();
                    var gameModeId = r.I32();
                    var filamentTypeId = r.I32();
                    var difficultyTier = r.I32();
                    var expiresAtMs = r.I64();
                    var trace = new SimAbyssalTrace(
                        solarSystemId, itemId, typeId, groupId, categoryId, ownerId, radius,
                        position, velocity, direction, targetPoint, speedFraction, gameModeId,
                        filamentTypeId, difficultyTier, expiresAtMs);
                    var publication = new SimEnsureAbyssalTracePublished(requestId, actorSessionId, trace);
                    if (!IsAbyssalTracePublication(publication))
                        throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal trace publication");
                    message = publication;
                    break;
                }
            case Kind.EnsureAbyssalTracePublishedReply:
                {
                    var requestId = r.U64();
                    var rawStatus = r.U8();
                    if (!Enum.IsDefined(typeof(SimAbyssalTraceStatus), rawStatus))
                        throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal trace publication status");
                    var status = (SimAbyssalTraceStatus)rawStatus;
                    var recipients = r.I32();
                    var actorNotifiedFlag = r.U8();
                    if (actorNotifiedFlag > 1 || recipients < 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal trace publication receipt");
                    var errorText = r.Text();
                    var error = status == SimAbyssalTraceStatus.Failed ? errorText : null;
                    if (requestId == 0 || (status == SimAbyssalTraceStatus.Failed) != (errorText.Length > 0))
                        throw new SimLinkException(SimLinkError.BadValue, "invalid Abyssal trace publication result");
                    message = new SimEnsureAbyssalTracePublishedReply(requestId, status, recipients, actorNotifiedFlag != 0, error);
                    break;
                }
            case Kind.RemoveAbyssalTrace:
                {
                    var removal = new SimRemoveAbyssalTrace(r.U64(), r.I32(), r.I64());
                    if (!IsAbyssalTraceRemoval(removal))
                        throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal trace removal");
                    message = removal;
                    break;
                }
            case Kind.RemoveAbyssalTraceReply:
                {
                    var requestId = r.U64();
                    var rawStatus = r.U8();
                    if (!Enum.IsDefined(typeof(SimAbyssalTraceStatus), rawStatus))
                        throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal trace removal status");
                    var status = (SimAbyssalTraceStatus)rawStatus;
                    var recipients = r.I32();
                    var errorText = r.Text();
                    var error = status == SimAbyssalTraceStatus.Failed ? errorText : null;
                    if (requestId == 0 || recipients < 0 ||
                        (status == SimAbyssalTraceStatus.Failed) != (errorText.Length > 0))
                        throw new SimLinkException(SimLinkError.BadValue, "invalid Abyssal trace removal result");
                    message = new SimRemoveAbyssalTraceReply(requestId, status, recipients, error);
                    break;
                }
            case Kind.RemoveAbyssalParticipant:
                {
                    var removal = new SimRemoveAbyssalParticipant(r.U64(), ReadSceneKey(ref r), r.I64());
                    if (!IsAbyssalParticipantRemoval(removal))
                        throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal participant removal");
                    message = removal;
                    break;
                }
            case Kind.RemoveAbyssalParticipantReply:
                {
                    var requestId = r.U64();
                    var absentFlag = r.U8();
                    var errorText = r.Text();
                    if (requestId == 0 || absentFlag > 1 || (absentFlag != 0 && errorText.Length > 0))
                        throw new SimLinkException(SimLinkError.BadValue, "invalid Abyssal participant removal result");
                    message = new SimRemoveAbyssalParticipantReply(
                        requestId, absentFlag != 0, errorText.Length == 0 ? null : errorText);
                    break;
                }
            case Kind.EnsureTournamentBeacon:
                {
                    var beacon = new SimEnsureTournamentBeacon(r.U64(), ReadSceneKey(ref r), r.I64(), r.I32(), r.I32(), r.I32(),
                        r.I64(), r.I32(), r.Text(), ReadVector(ref r), r.F64());
                    if (!IsTournamentBeacon(beacon)) throw new SimLinkException(SimLinkError.BadValue, "bad tournament beacon");
                    message = beacon; break;
                }
            case Kind.EnsureTournamentBeaconReply:
                {
                    var id = r.U64(); var status = r.U8(); var reason = r.Text();
                    if (id == 0 || status > 1 || (status == 0 && reason.Length != 0) || (status == 1 && reason.Length == 0))
                        throw new SimLinkException(SimLinkError.BadValue, "bad tournament beacon result");
                    message = new SimEnsureTournamentBeaconReply(id, status == 0 ? null : reason); break;
                }
            case Kind.RemoveTournamentBeacon:
                {
                    var remove = new SimRemoveTournamentBeacon(r.U64(), ReadSceneKey(ref r), r.I64());
                    if (remove.RequestId == 0 || !remove.Scene.IsValid || remove.Scene.InstanceId != 0 || remove.ItemId <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad tournament beacon removal");
                    message = remove; break;
                }
            case Kind.RemoveTournamentBeaconReply:
                {
                    var id = r.U64(); var status = r.U8(); var reason = r.Text();
                    if (id == 0 || status > 1 || (status == 0 && reason.Length != 0) || (status == 1 && reason.Length == 0))
                        throw new SimLinkException(SimLinkError.BadValue, "bad tournament beacon result");
                    message = new SimRemoveTournamentBeaconReply(id, status == 0 ? null : reason); break;
                }
            case 148: case 149: case 150: case 151: case 152: case 153: case 154: case 155:
                message = ReadMetrics(ref r, payload.Span[0]); break;
            case Kind.ReleaseTournamentCutoff:
            case Kind.ReleaseTournamentCutoffReply:
                {
                    var id = r.U64(); var scene = ReadSceneKey(ref r); var match = r.I64(); var generation = r.I64(); var start = r.I64(); var deadline = r.I64();
                    if (!ValidCutoffIdentity(id,scene,match,generation,start,deadline)) throw new SimLinkException(SimLinkError.BadValue,"bad cutoff release identity");
                    if (payload.Span[0] == Kind.ReleaseTournamentCutoff) message = new SimReleaseTournamentCutoff(id,scene,match,generation,start,deadline);
                    else
                    {
                        var status = (SimTournamentCutoffStatus)r.U8(); var error = r.Text();
                        if (status is not (SimTournamentCutoffStatus.Pending or SimTournamentCutoffStatus.Error) || !ValidCutoffStatus(status,error)) throw new SimLinkException(SimLinkError.BadValue,"bad cutoff release status");
                        message = new SimReleaseTournamentCutoffReply(id,scene,match,generation,start,deadline,status,error);
                    }
                    break;
                }
            case Kind.RegisterTournamentCutoff:
            case Kind.RegisterTournamentCutoffReply:
            case Kind.ReadTournamentCutoff:
            case Kind.ReadTournamentCutoffReply:
                {
                    var id = r.U64(); var scene = ReadSceneKey(ref r); var match = r.I64(); var generation = r.I64(); var start = r.I64(); var deadline = r.I64();
                    if (!ValidCutoffIdentity(id,scene,match,generation,start,deadline)) throw new SimLinkException(SimLinkError.BadValue,"bad cutoff identity");
                    var kind = payload.Span[0];
                    if (kind == Kind.RegisterTournamentCutoff)
                    {
                        var count = r.U16(); if (count == 0 || count > 256) throw new SimLinkException(SimLinkError.BadValue,"bad cutoff roster count");
                        var roster = new SimTournamentCutoffPilot[count]; for (var i = 0; i < count; i++) roster[i] = new(r.I64(),r.I64());
                        if (!ValidCutoffRoster(roster)) throw new SimLinkException(SimLinkError.BadValue,"bad cutoff roster");
                        message = new SimRegisterTournamentCutoff(id,scene,match,generation,start,deadline,roster);
                    }
                    else if (kind == Kind.ReadTournamentCutoff) message = new SimReadTournamentCutoff(id,scene,match,generation,start,deadline);
                    else
                    {
                        var status = (SimTournamentCutoffStatus)r.U8();
                        if (kind == Kind.RegisterTournamentCutoffReply)
                        {
                            var error = r.Text(); if (!ValidCutoffStatus(status,error)) throw new SimLinkException(SimLinkError.BadValue,"bad cutoff status");
                            message = new SimRegisterTournamentCutoffReply(id,scene,match,generation,start,deadline,status,error);
                        }
                        else
                        {
                            var count = r.U16(); if (count > 256) throw new SimLinkException(SimLinkError.BadValue,"bad cutoff evidence count");
                            var evidence = new SimTournamentCutoffItem[count]; for (var i = 0; i < count; i++) evidence[i] = new(r.I64(),r.I64(),(SimTournamentCutoffEvidence)r.U8());
                            var error = r.Text(); if (!ValidCutoffStatus(status,error) || !ValidCutoffEvidence(status,evidence)) throw new SimLinkException(SimLinkError.BadValue,"bad cutoff evidence");
                            message = new SimReadTournamentCutoffReply(id,scene,match,generation,start,deadline,status,evidence,error);
                        }
                    }
                    break;
                }
            case Kind.QueryTournamentWreck:
            case Kind.RemoveTournamentWreck:
                {
                    var id = r.U64(); var scene = ReadSceneKey(ref r); var item = r.I64();
                    if (id == 0 || !scene.IsValid || scene.InstanceId != 0 || item <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad tournament wreck request");
                    if (payload.Span[0] == Kind.QueryTournamentWreck) message = new SimQueryTournamentWreck(id, scene, item);
                    else
                    {
                        var owner = r.I64(); var launcher = r.I64(); var type = r.I32(); var center = ReadVector(ref r); var radius = r.F64();
                        if (owner <= 0 || launcher <= 0 || type <= 0 || !IsVector(center) || !double.IsFinite(radius) || radius <= 0)
                            throw new SimLinkException(SimLinkError.BadValue, "bad tournament wreck guard");
                        message = new SimRemoveTournamentWreck(id, scene, item, owner, launcher, type, center, radius);
                    }
                    break;
                }
            case Kind.QueryTournamentWreckReply:
            case Kind.RemoveTournamentWreckReply:
                {
                    var id = r.U64(); var scene = ReadSceneKey(ref r); var item = r.I64(); var status = r.U8(); var error = r.Text();
                    if (id == 0 || !scene.IsValid || scene.InstanceId != 0 || item <= 0 || status > 2 ||
                        (status == 2 && error.Length == 0) || (status != 2 && error.Length != 0))
                        throw new SimLinkException(SimLinkError.BadValue, "bad tournament wreck reply");
                    message = payload.Span[0] == Kind.QueryTournamentWreckReply
                        ? new SimQueryTournamentWreckReply(id, scene, item, status == 1, status == 2 ? error : null)
                        : new SimRemoveTournamentWreckReply(id, scene, item, status == 1, status == 2 ? error : null);
                    break;
                }
            case Kind.RemoveUnpilotedShip:
                {
                    var request = new SimRemoveUnpilotedShip(r.U64(), ReadSceneKey(ref r), r.I64());
                    if (request.RequestId == 0 || !request.Scene.IsValid || request.Scene.InstanceId != 0 || request.ShipId <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad unpiloted ship removal");
                    message = request;
                    break;
                }
            case Kind.RemoveUnpilotedShipReply:
                {
                    var id = r.U64(); var scene = ReadSceneKey(ref r); var ship = r.I64(); var status = r.U8(); var error = r.Text();
                    if (id == 0 || !scene.IsValid || scene.InstanceId != 0 || ship <= 0 || status > 2 ||
                        (status == 2 && error.Length == 0) || (status != 2 && error.Length != 0))
                        throw new SimLinkException(SimLinkError.BadValue, "bad unpiloted ship removal reply");
                    message = new SimRemoveUnpilotedShipReply(id, scene, ship, status == 1, status == 2 ? error : null);
                    break;
                }
            case Kind.RemoveSpawnedShip:
            case Kind.RemoveSpawnedShipReply:
                {
                    var id = r.U64(); var solarSystem = r.I32(); var ship = r.I64();
                    if (id == 0 || solarSystem <= 0 || ship <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad spawned ship removal identity");
                    message = payload.Span[0] == Kind.RemoveSpawnedShip
                        ? new SimRemoveSpawnedShip(id, solarSystem, ship)
                        : new SimRemoveSpawnedShipReply(id, solarSystem, ship, ReadFlag(ref r, "spawned ship removed"));
                    break;
                }
            case Kind.GetVisibleShips:
                {
                    var request = new SimGetVisibleShips(r.U64(), r.U64(), ReadSceneKey(ref r), r.I64(),
                        ReadFlag(ref r, "same grid"));
                    if (request.RequestId == 0 || request.SessionId == 0 || !request.Scene.IsValid || request.ShipId <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad visible ships request");
                    message = request;
                    break;
                }
            case Kind.GetVisibleShipsReply:
                {
                    var id = r.U64();
                    var count = r.U32();
                    if (count > r.Remaining / sizeof(long))
                        throw new SimLinkException(SimLinkError.Truncated, "visible ship IDs");
                    if (id == 0) throw new SimLinkException(SimLinkError.BadValue, "bad visible ships reply");
                    var ships = new long[count];
                    for (var index = 0; index < ships.Length; index++)
                    {
                        ships[index] = r.I64();
                        if (ships[index] <= 0) throw new SimLinkException(SimLinkError.BadValue, "bad visible ship ID");
                    }
                    message = new SimGetVisibleShipsReply(id, ships);
                    break;
                }
            case Kind.GetSceneBody:
                {
                    var request = new SimGetSceneBody(r.U64(), ReadSceneKey(ref r), r.I64());
                    if (request.RequestId == 0 || !request.Scene.IsValid || request.Scene.InstanceId != 0 || request.ItemId <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad scene body request");
                    message = request; break;
                }
            case Kind.GetSceneBodyReply:
                {
                    var id = r.U64(); var scene = ReadSceneKey(ref r); var item = r.I64(); var status = r.U8();
                    if (id == 0 || !scene.IsValid || scene.InstanceId != 0 || item <= 0 || status > 1)
                        throw new SimLinkException(SimLinkError.BadValue, "bad scene body reply identity");
                    var type = status == 0 ? r.I32() : 0; var group = status == 0 ? r.I32() : 0;
                    var category = status == 0 ? r.I32() : 0;
                    var position = status == 0 ? ReadVector(ref r) : Array.Empty<double>();
                    var error = r.Text();
                    if ((status == 0 && (type <= 0 || group <= 0 || category <= 0 || !IsVector(position) || error.Length > 0)) ||
                        (status == 1 && error.Length == 0))
                        throw new SimLinkException(SimLinkError.BadValue, "bad scene body reply");
                    message = new SimGetSceneBodyReply(id, scene, item, type, group, category, position, status == 0 ? null : error);
                    break;
                }
            case Kind.GetDeploymentBalls:
                {
                    var request = new SimGetDeploymentBalls(r.U64(), ReadSceneKey(ref r));
                    if (request.RequestId == 0 || !request.Scene.IsValid || request.Scene.InstanceId != 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad deployment balls request");
                    message = request;
                    break;
                }
            case Kind.GetDeploymentBallsReply:
                {
                    var id = r.U64(); var scene = ReadSceneKey(ref r); var status = r.U8();
                    if (id == 0 || !scene.IsValid || scene.InstanceId != 0 || status > 1)
                        throw new SimLinkException(SimLinkError.BadValue, "bad deployment balls reply identity");
                    var balls = new List<SimDeploymentBall>();
                    if (status == 0)
                    {
                        var count = r.U32();
                        const int BallBytes = 8 + 4 + 3 * 8 + 8 + 1;
                        if (count > (uint)Math.Max(0, r.Remaining - sizeof(ushort)) / BallBytes)
                            throw new SimLinkException(SimLinkError.Truncated, "deployment balls");
                        balls.Capacity = (int)count;
                        for (var index = 0; index < count; index++)
                        {
                            var item = r.I64(); var type = r.I32(); var position = ReadVector(ref r); var radius = r.F64(); var warpFlag = r.U8();
                            if (item <= 0 || type <= 0 || !IsVector(position) || !double.IsFinite(radius) || radius < 0 || warpFlag > 1 || (warpFlag == 1 && radius != 0))
                                throw new SimLinkException(SimLinkError.BadValue, "bad deployment ball");
                            balls.Add(new SimDeploymentBall(item, type, position, radius, warpFlag == 1));
                        }
                    }
                    var error = r.Text();
                    if ((status == 0 && error.Length > 0) || (status == 1 && error.Length == 0))
                        throw new SimLinkException(SimLinkError.BadValue, "invalid deployment balls result");
                    message = new SimGetDeploymentBallsReply(id, scene, balls, status == 1 ? error : null);
                    break;
                }
            case Kind.GetAbyssalParticipantPose:
                {
                    var request = new SimGetAbyssalParticipantPose(r.U64(), ReadSceneKey(ref r), r.I64());
                    if (!IsAbyssalPoseRequest(request))
                        throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal participant pose request");
                    message = request;
                    break;
                }
            case Kind.GetAbyssalParticipantPoseReply:
                {
                    var requestId = r.U64();
                    var scene = ReadSceneKey(ref r);
                    var shipId = r.I64();
                    var resultFlag = r.U8();
                    if (resultFlag > 1)
                        throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal participant pose result flag");
                    var position = resultFlag == 0 ? ReadVector(ref r) : Array.Empty<double>();
                    var direction = resultFlag == 0 ? ReadVector(ref r) : Array.Empty<double>();
                    var errorText = r.Text();
                    if ((resultFlag == 0 && errorText.Length > 0) || (resultFlag == 1 && errorText.Length == 0))
                        throw new SimLinkException(SimLinkError.BadValue, "invalid Abyssal participant pose result");
                    var reply = new SimGetAbyssalParticipantPoseReply(
                        requestId, scene, shipId, position, direction, resultFlag == 0 ? null : errorText);
                    if (!IsAbyssalPoseReply(reply))
                        throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal participant pose");
                    var snapshotFlag = r.U8();
                    if (snapshotFlag > 1) throw new SimLinkException(SimLinkError.BadValue, "bad deployment snapshot flag");
                    if (snapshotFlag == 1)
                    {
                        if (reply.Error is not null || scene.InstanceId != 0) throw new SimLinkException(SimLinkError.BadValue, "bad deployment snapshot scene");
                        var flags = new bool[5];
                        for (var index = 0; index < flags.Length; index++)
                        {
                            var flag = r.U8();
                            if (flag > 1) throw new SimLinkException(SimLinkError.BadValue, "bad deployment state flag");
                            flags[index] = flag != 0;
                        }
                        var count = r.U32();
                        var objects = new List<SimAbyssalDeploymentObject>();
                        var seen = new HashSet<long>();
                        for (uint index = 0; index < count; index++)
                        {
                            var item = new SimAbyssalDeploymentObject(r.I64(), r.I32(), r.F64());
                            if (item.ItemId <= 0 || item.ItemId == shipId || item.TypeId <= 0 || !seen.Add(item.ItemId) || !double.IsFinite(item.CenterDistanceMeters) || item.CenterDistanceMeters is < 0 or > 1_000_000)
                                throw new SimLinkException(SimLinkError.BadValue, "bad deployment object");
                            objects.Add(item);
                        }
                        reply = reply with { Deployment = new(flags[0], flags[1], flags[2], flags[3], flags[4], objects) };
                    }
                    var followingFlag = r.U8();
                    if (followingFlag > 1) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal FOLLOW state flag");
                    if (followingFlag == 1)
                    {
                        if (reply.Error is not null) throw new SimLinkException(SimLinkError.BadValue, "Abyssal FOLLOW state without pose");
                        var following = new SimAbyssalFollowApproach(r.I64(), r.F64(), r.F64());
                        if (following.TargetId <= 0 || !double.IsFinite(following.FollowRangeMeters) || following.FollowRangeMeters < 0 ||
                            !double.IsFinite(following.MaxVelocityMetersPerSecond) || following.MaxVelocityMetersPerSecond <= 0)
                            throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal FOLLOW state");
                        reply = reply with { Following = following };
                    }
                    message = reply;
                    break;
                }
            case Kind.Hello:
                message = new SimHello(r.U16());
                break;
            case Kind.HelloAck:
                message = new SimHelloAck(r.U16(), r.U32());
                break;
            case Kind.HeatProfile:
                message = new SimSetHeatProfile(r.U64(), ReadHeatProfile(ref r));
                break;
            case Kind.ModuleOverheat:
                {
                    var session = r.U64();
                    var module = r.I64();
                    var active = r.U8();
                    if (active > 1) throw new SimLinkException(SimLinkError.BadValue, "bad module overheat state");
                    message = new SimSetModuleOverheat(session, module, active == 1);
                    break;
                }
            case Kind.ModuleOffline:
                message = new SimSetModuleOffline(r.U64(), r.I64());
                break;
            case Kind.RackOverheat:
                {
                    var session = r.U64();
                    var rack = r.U8();
                    var active = r.U8();
                    if (rack > 2 || active > 1) throw new SimLinkException(SimLinkError.BadValue, "bad rack overheat state");
                    message = new SimSetRackOverheat(session, rack, active == 1);
                    break;
                }
            case Kind.Enter:
                {
                    var session = r.U64();
                    var scene = ReadSceneKey(ref r);
                    var how = r.U8() switch
                    {
                        0 => EnterHow.Undock,
                        1 => EnterHow.InSpace,
                        2 => EnterHow.Anchor,
                        _ => throw new SimLinkException(SimLinkError.BadValue, "bad how"),
                    };
                    var station = r.I64();
                    var ship = ReadShip(ref r);
                    var position = how == EnterHow.InSpace
                        ? ReadOptionalVector(ref r) ?? throw new SimLinkException(SimLinkError.BadValue, "in-space entry has no position")
                        : null;
                    var direction = how == EnterHow.InSpace
                        ? ReadOptionalVector(ref r) ?? throw new SimLinkException(SimLinkError.BadValue, "in-space entry has no direction")
                        : null;
                    message = new SimEnter(session, scene, how, station, ship, position, direction);
                    break;
                }
            case Kind.EnterReply:
                {
                    var session = r.U64();
                    var status = r.U8();
                    var reason = r.Text();
                    message = status switch
                    {
                        0 => new SimEnterReply(session, null),
                        1 => new SimEnterReply(session, reason),
                        _ => throw new SimLinkException(SimLinkError.BadValue, "bad status"),
                    };
                    break;
                }
            case Kind.Leave:
                message = new SimLeave(r.U64(), (LeaveWhy)r.U8());
                break;
            case Kind.Bind:
                message = new SimBind(r.U64());
                break;
            case Kind.UpdateState:
                message = new SimUpdateState(r.U64());
                break;
            case Kind.Command:
                {
                    var session = r.U64();
                    var code = r.U8();
                    var args = new double[r.U8()];
                    for (var i = 0; i < args.Length; i++)
                    {
                        args[i] = r.F64();
                    }
                    message = new SimCommand(session, code, args);
                    break;
                }
            case Kind.ShipChanged:
            {
                var session = r.U64();
                var ship = ReadShip(ref r);
                double? chargeGJ = r.U8() switch
                {
                    0 => null,
                    1 => r.F64(),
                    _ => throw new SimLinkException(SimLinkError.BadValue, "ship charge flag"),
                };
                if (chargeGJ is { } charge && (!double.IsFinite(charge) || charge < 0))
                    throw new SimLinkException(SimLinkError.BadValue, "ship charge");
                var count = r.U32();
                if (count > r.Remaining / 28) throw new SimLinkException(SimLinkError.Truncated, "drone weapons");
                var weapons = count == 0 ? null : new SimNpcWeapon[count];
                for (var i = 0; i < count; i++) weapons![i] = ReadWeapon(ref r);
                message = new SimShipChanged(session, ship, chargeGJ, weapons);
                break;
            }
                    case Kind.CrimewatchFlagActive:
                    {
                        var flagSession = r.U64();
                        var flagValue = r.U8();
                        if (flagValue > 1)
                            throw new SimLinkException(SimLinkError.BadValue, "Crimewatch flag value");
                        var isCriminal = flagValue == 1;
                        var expiresAtUnixMs = r.I64();
                        if (flagSession == 0 || expiresAtUnixMs <= 0)
                            throw new SimLinkException(SimLinkError.BadValue, "Crimewatch flag session or expiry");
                        message = new SimCrimewatchFlagActive(flagSession, isCriminal, expiresAtUnixMs);
                        break;
                    }
            case Kind.EmpireSentryOffense:
            {
                var offenseSession = r.U64();
                if (offenseSession == 0)
                    throw new SimLinkException(SimLinkError.BadValue, "Empire sentry offense session");
                message = new SimEmpireSentryOffense(offenseSession);
                break;
            }
            case Kind.Notify:
                message = new SimNotify(r.U64(), r.Text(), r.Text(), r.Bytes());
                break;
            case Kind.ServiceNotify:
                message = new SimServiceNotify(r.U64(), r.Text(), r.Text(), r.Bytes());
                break;
            case Kind.Docked:
                message = new SimDocked(r.U64(), r.I64(), ReadCondition(ref r));
                break;
            case Kind.Condition:
                message = new SimConditionReply(r.U64(), r.U8(), ReadCondition(ref r));
                break;
            case Kind.Refused:
                var refusal = new SimRefused(r.U64(), r.U8(), r.Text());
                message = (refusal.Command, refusal.Reason) switch
                {
                    (SimCommands.Activate, "MODULE_REACTIVATING") => refusal with { Reactivation = (r.I64(), r.I64()) },
                    (SimCommands.Activate, "CLOAK_MODULE_ACTIVE") => refusal with { CloakBlockingModuleType = r.I32() },
                    (SimCommands.CynoJump or SimCommands.ConduitJump, "NOT_ENOUGH_CAPACITOR") => refusal with { JumpCapacitor = (r.F64(), r.F64()) },
                    _ => refusal,
                };
                break;
            case Kind.Accepted:
                message = new SimAccepted(r.U64(), r.U8(), r.I64());
                break;
            case Kind.Position:
                {
                    var sessionId = r.U64();
                    var command = r.U8();
                    var position = ReadVector(ref r);
                    var direction = ReadOptionalVector(ref r);
                    var radius = r.U8() switch
                    {
                        0 => (double?)null,
                        1 => r.F64(),
                        _ => throw new SimLinkException(SimLinkError.BadValue, "bad position radius presence"),
                    };
                    if (radius is { } value && (!double.IsFinite(value) || value < 0))
                        throw new SimLinkException(SimLinkError.BadValue, "bad position radius");
                    message = new SimPosition(sessionId, command, position) { Direction = direction, Radius = radius };
                    break;
                }
            case Kind.DirectionalTargets:
                {
                    var session = r.U64();
                    var command = r.U8();
                    var count = r.U32();
                    // each target is 47 bytes: an id, a kind, a type, a position, a radius and two flags (protocol 54)
                    if (count > r.Remaining / 47)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
                    }
                    var targets = new SimDirectionalTarget[count];
                    for (var i = 0; i < targets.Length; i++)
                    {
                        targets[i] = new SimDirectionalTarget(r.I64(), r.U8(), r.I32(), ReadVector(ref r), r.F64(), r.U8() != 0, r.U8() != 0);
                    }
                    message = new SimDirectionalTargets(session, command, targets);
                    break;
                }
            case Kind.ScanTargets:
                {
                    var session = r.U64();
                    var command = r.U8();
                    var count = r.U32();
                    // each target is 37 bytes: an id, a kind, a type and a position (protocol 52)
                    if (count > r.Remaining / 37)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
                    }
                    var targets = new SimScanTarget[count];
                    for (var i = 0; i < targets.Length; i++)
                    {
                        targets[i] = new SimScanTarget(r.I64(), r.U8(), r.I32(), ReadVector(ref r));
                    }
                    message = new SimScanTargets(session, command, targets);
                    break;
                }
            case Kind.Approaching:
                message = new SimApproaching(r.U64(), r.U8(), r.F64());
                break;
            case Kind.Jumping:
                message = new SimJumping(r.U64(), r.U8(), r.I32(), r.I64());
                break;
            case Kind.Jumped:
                message = new SimJumped(r.U64(), r.I32(), r.I64(), r.I32(), r.I64());
                break;
            case Kind.Destroyed:
                {
                    var destroyed = new SimDestroyed(r.U64(), r.I64(), r.I64(), ReadVector(ref r), ReadVector(ref r), r.F64(),
                        r.I64(), ReadWreckKind(ref r), r.I32(), r.I32());
                    var count = r.U32();
                    const int trailerSize = sizeof(int) + sizeof(long) + sizeof(byte);
                    if (r.Remaining < trailerSize || count > (r.Remaining - trailerSize) / sizeof(long))
                        throw new SimLinkException(SimLinkError.Truncated, "NPC grid character IDs");
                    var characters = new long[count];
                    for (var i = 0; i < characters.Length; i++)
                        characters[i] = r.I64();
                    message = destroyed with { OnGridCharacterIds = characters, SolarSystemId = r.I32(), OccurredAtFiletime = r.I64(),
                        SimulationOwned = ReadFlag(ref r, "simulation-owned ship") };
                    break;
                }
            case Kind.Respawn:
                message = new SimRespawn(r.U64(), ReadShip(ref r), ReadVector(ref r), ReadVector(ref r));
                break;
            case Kind.PlaceWreck:
                message = ReadWreckPlacement(ref r);
                break;
            case Kind.EnsureAbyssalEnvironmentObject:
                {
                    var requestId = r.U64();
                    var contentId = r.Text();
                    var body = ReadAbyssalSceneObject(ref r, conduit: false);
                    var environment = new SimEnsureAbyssalEnvironmentObject(requestId, contentId,
                        new SimAbyssalEnvironmentObject(body, r.F64(), ReadAbyssalPointDefense(ref r)));
                    if (!IsAbyssalEnvironmentObject(environment)) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal environment object");
                    message = environment;
                    break;
                }
            case Kind.EnsureAbyssalEnvironmentObjectReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimEnsureAbyssalEnvironmentObjectReply(requestId, error);
                    break;
                }
            case Kind.AbyssalFieldMembership:
                {
                    var scene = ReadSceneKey(ref r);
                    var sourceId = r.I64();
                    var shipId = r.I64();
                    var sessionId = r.U64();
                    var inside = r.U8() switch { 0 => false, 1 => true, _ => throw new SimLinkException(SimLinkError.BadValue, "bad field membership flag") };
                    var membership = new SimAbyssalFieldMembership(scene, sourceId, shipId, sessionId, inside);
                    if (!IsAbyssalFieldMembership(membership)) throw new SimLinkException(SimLinkError.BadValue, "bad field membership");
                    message = membership;
                    break;
                }
            case Kind.RefreshAbyssalNpc:
                {
                    var refresh = new SimRefreshAbyssalNpc(r.U64(), ReadSceneKey(ref r), r.U64(), ReadShip(ref r), ReadIdentity(ref r));
                    if (!IsAbyssalNpcRefresh(refresh)) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal NPC refresh");
                    message = refresh;
                    break;
                }
            case Kind.RefreshAbyssalNpcReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimRefreshAbyssalNpcReply(requestId, error);
                    break;
                }
            case Kind.EnsureAbyssalRewardCache:
                {
                    var cache = new SimEnsureAbyssalRewardCache(r.U64(), r.Text(), ReadSceneKey(ref r), ReadShip(ref r), ReadVector(ref r), ReadVector(ref r));
                    if (!IsAbyssalRewardCache(cache)) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal reward cache");
                    message = cache;
                    break;
                }
            case Kind.EnsureAbyssalRewardCacheReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimEnsureAbyssalRewardCacheReply(requestId, error);
                    break;
                }
            case Kind.EnsureAbyssalLootContainer:
                {
                    var container = new SimEnsureAbyssalLootContainer(r.U64(), r.Text(), ReadWreckPlacement(ref r));
                    if (!IsAbyssalLootContainer(container)) throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal loot container");
                    message = container;
                    break;
                }
            case Kind.EnsureAbyssalLootContainerReply:
                {
                    var (requestId, error) = ReadAbyssalResult(ref r);
                    message = new SimEnsureAbyssalLootContainerReply(requestId, error);
                    break;
                }
            case Kind.Spawn:
                {
                    var requestId = r.U64();
                    var abyssalContentId = r.U8() switch
                    {
                        0 => null,
                        1 => r.Text(),
                        _ => throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal content id flag"),
                    };
                    var scene = ReadSceneKey(ref r);
                    if ((scene.InstanceId > 0) != (abyssalContentId is not null)
                        || (abyssalContentId is { } contentId && !Guid.TryParse(contentId, out _)))
                        throw new SimLinkException(SimLinkError.BadValue, "bad Abyssal NPC spawn identity");
                    var ship = ReadShip(ref r);
                    var anchor = r.I64();
                    var position = ReadVector(ref r);
                    var velocity = ReadVector(ref r);
                    var direction = ReadVector(ref r);
                    var behavior = r.Text();
                    message = new SimSpawn(requestId, scene, ship, anchor, position, velocity, direction, behavior, ReadIdentity(ref r), abyssalContentId);
                    break;
                }
            case Kind.SpawnReply:
                {
                    var requestId = r.U64();
                    message = r.U8() switch
                    {
                        0 => new SimSpawnReply(requestId, r.U64(), null),
                        1 => new SimSpawnReply(requestId, null, r.Text()),
                        _ => throw new SimLinkException(SimLinkError.BadValue, "bad status"),
                    };
                    break;
                }
            case Kind.LaunchDrone:
                message = new SimLaunchDrone(r.U64(), r.U64(), ReadShip(ref r), ReadOptionalWeapon(ref r), r.I32(), r.F64(), r.F64(), r.F64(), new SimDroneWorkProfile(r.F64(), r.F64(), r.F64(), r.F64(), r.F64()), ReadOptionalDroneEffect(ref r));
                break;
            case Kind.DroneCommand:
                {
                    var session = r.U64();
                    var command = r.U8();
                    var target = r.I64();
                    var count = r.U32();
                    if (r.Remaining < 8 || count > (r.Remaining - 8) / 8)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
                    }
                    var drones = new long[count];
                    for (var i = 0; i < drones.Length; i++)
                    {
                        drones[i] = r.I64();
                    }
                    message = new SimDroneCommand(session, command, target, drones, r.F64());
                    break;
                }
            case Kind.DroneResults:
                {
                    var session = r.U64();
                    var command = r.U8();
                    var count = r.U32();
                    if (count > r.Remaining / 10)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
                    }
                    var results = new SimDroneResult[count];
                    for (var i = 0; i < results.Length; i++)
                    {
                        results[i] = new SimDroneResult(r.I64(), r.Text());
                    }
                    message = new SimDroneResults(session, command, results);
                    break;
                }
            case Kind.DroneScooped:
                message = new SimDroneScooped(r.U64(), r.I64(), ReadCondition(ref r));
                break;
            case Kind.DroneReleased:
                message = new SimDroneReleased(r.U64(), r.I64(), ReadVector(ref r));
                break;
            case Kind.LaunchFighter:
                {
                    var requestId = r.U64();
                    var session = r.U64();
                    var ship = ReadShip(ref r);
                    var graphic = r.I32();
                    var cruise = r.F64();
                    var members = r.I32();
                    if (members is < 1 or > 64)
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "the squadron has no members");
                    }
                    message = new SimLaunchFighter(requestId, session, ship, graphic, cruise, members);
                }
                break;
            case Kind.FighterSize:
                message = new SimFighterSize(r.U64(), r.I64(), r.I32());
                break;
            case Kind.UpdateEffect:
            {
                var (session, module) = (r.U64(), r.I64());
                var (duration, capacitor) = (r.F64(), r.F64());
                if (!double.IsFinite(duration) || duration <= 0 || !double.IsFinite(capacitor) || capacitor < 0)
                {
                    throw new SimLinkException(SimLinkError.BadValue, "update effect");
                }
                var turret = r.U8() switch
                {
                    0 => null,
                    1 => ReadTurret(ref r),
                    _ => throw new SimLinkException(SimLinkError.BadValue, "update turret"),
                };
                var changes = ReadChanges(ref r);
                var action = r.U8() switch
                {
                    0 => null,
                    1 => ReadAction(ref r),
                    _ => throw new SimLinkException(SimLinkError.BadValue, "update action"),
                };
                var fallback = r.F64();
                if (!double.IsFinite(fallback) || fallback < 0)
                    throw new SimLinkException(SimLinkError.BadValue, "update fallback cost");
                var off = r.U8() switch
                {
                    0 => null,
                    1 => ReadNumbers(ref r),
                    _ => throw new SimLinkException(SimLinkError.BadValue, "update off numbers"),
                };
                message = new SimUpdateEffect(session, module, duration, capacitor, turret, changes, action, fallback, off);
                break;
            }
            case Kind.BuffState:
                {
                    var session = r.U64();
                    var ship = r.I64();
                    var count = r.U32();
                    // an entry takes 20 bytes, so a count the frame cannot hold is refused before anything is read for it
                    if (count > r.Remaining / 20)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "buff state count");
                    }
                    var entries = new SimBuffEntry[count];
                    for (var i = 0; i < entries.Length; i++)
                    {
                        var (collection, value, remaining) = (r.I32(), r.F64(), r.F64());
                        if (!double.IsFinite(value) || !double.IsFinite(remaining) || remaining < 0)
                        {
                            throw new SimLinkException(SimLinkError.BadValue, "buff state");
                        }
                        entries[i] = new SimBuffEntry(collection, value, remaining);
                    }
                    message = new SimBuffState(session, ship, entries);
                    break;
                }
            case Kind.FighterOrder:
                {
                    var session = r.U64();
                    var command = r.U8();
                    var target = r.I64();
                    var count = r.U32();
                    if (r.Remaining < 8 || count > (r.Remaining - 8) / 8)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
                    }
                    var fighters = new long[count];
                    for (var i = 0; i < fighters.Length; i++)
                    {
                        fighters[i] = r.I64();
                    }
                    message = new SimFighterOrder(session, command, target, fighters, r.F64());
                    break;
                }
            case Kind.FighterResults:
                {
                    var session = r.U64();
                    var command = r.U8();
                    var count = r.U32();
                    if (count > r.Remaining / 10)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
                    }
                    var results = new SimFighterResult[count];
                    for (var i = 0; i < results.Length; i++)
                    {
                        results[i] = new SimFighterResult(r.I64(), r.Text());
                    }
                    message = new SimFighterResults(session, command, results);
                    break;
                }
            case Kind.FighterLanded:
                message = new SimFighterLanded(r.U64(), r.I64());
                break;
            case Kind.FighterReleased:
                message = new SimFighterReleased(r.U64(), r.I64(), ReadVector(ref r));
                break;
            case Kind.EcmBurst:
                {
                    var session = r.U64();
                    var ship = r.I64();
                    var count = r.U32();
                    if (count > r.Remaining / 9)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
                    }
                    var reached = new SimBurstReach[count];
                    for (var i = 0; i < reached.Length; i++)
                    {
                        var target = r.I64();
                        var jammed = r.U8() switch
                        {
                            0 => false,
                            1 => true,
                            _ => throw new SimLinkException(SimLinkError.BadValue, "ecm burst jam flag"),
                        };
                        reached[i] = new SimBurstReach(target, jammed);
                    }
                    message = new SimEcmBurst(session, ship, reached);
                    break;
                }
            case Kind.SmartbombHit:
                {
                    var session = r.U64();
                    var ship = r.I64();
                    var module = r.I64();
                    var count = r.U32();
                    if (count > r.Remaining / 20)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
                    }
                    var targets = new SimSmartbombTarget[count];
                    for (var i = 0; i < targets.Length; i++) targets[i] = new SimSmartbombTarget(r.I64(), r.I64(), r.I32());
                    message = new SimSmartbombHit(session, ship, module, targets);
                    break;
                }
            case Kind.FighterGotoPoint:
                {
                    var session = r.U64();
                    var count = r.U32();
                    if (r.Remaining < 8 || count > (r.Remaining - 8) / 8)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
                    }
                    var fighters = new long[count];
                    for (var i = 0; i < fighters.Length; i++)
                    {
                        fighters[i] = r.I64();
                    }
                    message = new SimFighterGotoPoint(session, fighters, ReadVector(ref r));
                }
                break;
            case Kind.DroneWorkCycle:
                message = new SimDroneWorkCycle(r.U64(), r.I64(), r.I64(), r.I32(), r.I64(), r.I64(), r.U64(), r.U8(), r.F64(), r.F64(), r.F64(), r.F64(), r.F64());
                break;
            case Kind.DroneWorkResult:
                {
                    var session = r.U64();
                    var drone = r.I64();
                    var target = r.I64();
                    var cycleId = r.U64();
                    var accepted = r.U8();
                    var reason = r.Text();
                    var unitsRemaining = r.I64();
                    var deliveredUnits = r.I64();
                    var complete = r.U8();
                    var depletedUnits = r.I64();
                    if (cycleId == 0 || accepted > 1 || unitsRemaining < 0 || deliveredUnits < 0 || complete > 1 || depletedUnits < 0)
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad drone work result");
                    }
                    message = new SimDroneWorkResult(
                        session, drone, target, cycleId, accepted == 1, reason, unitsRemaining, deliveredUnits, complete == 1, depletedUnits);
                    break;
                }
            case Kind.RemoteRepairCycle:
                {
                    var session = r.U64();
                    var module = r.I64();
                    var target = r.I64();
                    var cycleId = r.U64();
                    var cycleNumber = r.I32();
                    var cycleAtMs = r.I64();
                    var cycleDurationMs = r.I64();
                    var endsAfterCycle = r.U8();
                    var baseAmount = r.F64();
                    var bonusPerCycle = r.F64();
                    var bonusMax = r.F64();
                    if (cycleId == 0 || cycleNumber <= 0 || cycleDurationMs <= 0 || endsAfterCycle > 1 || !double.IsFinite(baseAmount) || baseAmount < 0 || !double.IsFinite(bonusPerCycle) || bonusPerCycle < 0 || !double.IsFinite(bonusMax) || bonusMax < 0)
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad remote repair cycle");
                    }
                    message = new SimRemoteRepairCycle(session, module, target, cycleId, cycleNumber, cycleAtMs, cycleDurationMs, endsAfterCycle == 1, baseAmount, bonusPerCycle, bonusMax);
                    break;
                }
            case Kind.RemoteRepairCycleResult:
                {
                    var session = r.U64();
                    var module = r.I64();
                    var target = r.I64();
                    var cycleId = r.U64();
                    var accepted = r.U8();
                    var reason = r.Text();
                    var amount = r.F64();
                    if (cycleId == 0 || accepted > 1 || !double.IsFinite(amount) || amount < 0)
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad remote repair cycle result");
                    }
                    message = new SimRemoteRepairCycleResult(session, module, target, cycleId, accepted == 1, reason, amount);
                    break;
                }
            case Kind.ModuleWorkCycle:
                {
                    var session = r.U64();
                    var character = r.I64();
                    var ship = r.I64();
                    var system = r.I32();
                    var module = r.I64();
                    var target = r.I64();
                    var cycleId = r.U64();
                    var command = r.U8();
                    var mining = r.F64();
                    var wasteMultiplier = r.F64();
                    var wasteProbability = r.F64();
                    var critProbability = r.F64();
                    var critMultiplier = r.F64();
                    var accessBonus = r.F64();
                    var wasteRoll = r.F64();
                    var roundingRoll = r.F64();
                    var critRoll = r.F64();
                    var recipients = ReadRecipients(ref r);
                    var chargeTypeId = r.I32();
                    // Waste is a percent. Critical chance and rolls are fractions.
                    if (cycleId == 0 || command is not (SimDroneCommands.MineRepeatedly or SimDroneCommands.Salvage or SimModuleWorkCommands.ConsumeFuel
                            or SimModuleWorkCommands.ScanCargo or SimModuleWorkCommands.ScanShip or SimModuleWorkCommands.Burst or SimModuleWorkCommands.Panic
                            or SimModuleWorkCommands.Entosis)
                        || new[] { mining, wasteMultiplier, critMultiplier, accessBonus }.Any(n => !double.IsFinite(n) || n < 0)
                        || !double.IsFinite(wasteProbability) || wasteProbability is < 0 or > 100
                        || !double.IsFinite(critProbability) || critProbability is < 0 or > 1
                        || new[] { wasteRoll, roundingRoll, critRoll }.Any(roll => !double.IsFinite(roll) || roll < 0 || roll >= 1)
                        || (command == SimDroneCommands.MineRepeatedly && mining <= 0)
                        // a fuel cycle, a scan and an entosis link carry no mining numbers: they ask for fuel, reveal a target or settle a capture only
                        || (command is SimModuleWorkCommands.ConsumeFuel or SimModuleWorkCommands.ScanCargo or SimModuleWorkCommands.ScanShip or SimModuleWorkCommands.Burst or SimModuleWorkCommands.Panic or SimModuleWorkCommands.Entosis
                            && new[] { mining, wasteMultiplier, wasteProbability, critProbability, critMultiplier, accessBonus }.Any(n => n != 0))
                        // only a command burst names ships: the ships in reach of its cycle
                        || (command is not (SimModuleWorkCommands.Burst or SimModuleWorkCommands.Panic) && recipients is { Count: > 0 })
                        || (command == SimModuleWorkCommands.Burst ? chargeTypeId <= 0 : chargeTypeId != 0))
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad module work cycle");
                    }
                    message = new SimModuleWorkCycle(
                        session, character, ship, system, module, target, cycleId, command, mining, wasteMultiplier, wasteProbability, critProbability,
                        critMultiplier, accessBonus, wasteRoll, roundingRoll, critRoll, recipients, chargeTypeId);
                    break;
                }
            case Kind.ModuleWorkResult:
                {
                    var session = r.U64();
                    var module = r.I64();
                    var target = r.I64();
                    var cycleId = r.U64();
                    var accepted = r.U8();
                    var reason = r.Text();
                    var remaining = r.I64();
                    var delivered = r.I64();
                    var complete = r.U8();
                    var depletedUnits = r.I64();
                    if (cycleId == 0 || accepted > 1 || complete > 1 || depletedUnits < 0)
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad module work result");
                    }
                    message = new SimModuleWorkResult(session, module, target, cycleId, accepted == 1, reason, remaining, delivered, complete == 1, depletedUnits);
                    break;
                }
            case Kind.StructureDamageCandidatesRequest:
            case Kind.StructureDamageCandidatesResult:
                {
                    var session = r.U64();
                    var structure = r.I64();
                    var module = r.I64();
                    var effect = r.I32();
                    var activationNonce = r.U64();
                    var controlLeaseGeneration = r.I64();
                    var cycle = r.U64();
                    var pulseHopOrdinal = r.U32();
                    if (session == 0 || structure <= 0 || module <= 0 || effect <= 0 || activationNonce == 0 || controlLeaseGeneration <= 0 || cycle == 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad structure-damage correlation");
                    var targets = ReadStructureDamageIds(ref r);
                    if (payload.Span[0] == Kind.StructureDamageCandidatesRequest)
                    {
                        message = new SimStructureDamageCandidatesRequest(session, structure, module, effect, activationNonce, controlLeaseGeneration, cycle, pulseHopOrdinal, targets);
                    }
                    else
                    {
                        var result = new SimStructureDamageCandidatesResult(session, structure, module, effect, activationNonce, controlLeaseGeneration, cycle, pulseHopOrdinal, targets);
                        if (r.Remaining > 0)
                        {
                            if (r.U8() != StructureFieldPartitionExtensionVersion)
                                throw new SimLinkException(SimLinkError.BadValue, "structure-field partition extension");
                            var moved = ReadStructureDamageIds(ref r);
                            var held = ReadStructureDamageIds(ref r);
                            if (!StructureFieldPartitionIsValid(targets, moved, held))
                                throw new SimLinkException(SimLinkError.BadValue, "structure-field target partition");
                            result = result with { FieldMovedTargetIds = moved, FieldHeldTargetIds = held };
                        }
                        message = result;
                    }
                    break;
                }
            case Kind.ModuleEnded:
                {
                    var session = r.U64();
                    var module = r.I64();
                    var reason = r.U8();
                    if (reason is < SimModuleEndReasons.Done or > SimModuleEndReasons.NoFuel)
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad module end reason");
                    }
                    message = new SimModuleEnded(session, module, reason);
                    break;
                }
            case Kind.ModuleActivityRefresh:
                message = new SimModuleActivityRefresh(r.U64(), r.I64());
                break;
            case Kind.DetonateGhostSite:
                {
                    var site = r.U64();
                    var system = r.I32();
                    var positions = new IReadOnlyList<double>[r.U16()];
                    for (var index = 0; index < positions.Length; index++)
                        positions[index] = ReadVector(ref r);
                    if (site == 0 || system <= 0 || positions.Length == 0 || !positions.All(IsVector))
                        throw new SimLinkException(SimLinkError.BadValue, "ghost site detonation");
                    message = new SimDetonateGhostSite(site, system, positions);
                    break;
                }
            case Kind.DetonateGhostSiteReply:
                {
                    var site = r.U64();
                    var applied = r.U8();
                    var survivors = new SimGhostSiteSurvivor[r.U16()];
                    if (site == 0 || applied > 1 || (applied == 0 && survivors.Length != 0))
                        throw new SimLinkException(SimLinkError.BadValue, "ghost site detonation reply");
                    for (var index = 0; index < survivors.Length; index++)
                    {
                        var shipId = r.I64();
                        var condition = ReadCondition(ref r);
                        if (shipId <= 0 || !ValidGhostCondition(condition))
                            throw new SimLinkException(SimLinkError.BadValue, "ghost site survivor");
                        survivors[index] = new SimGhostSiteSurvivor(shipId, condition);
                    }
                    message = new SimDetonateGhostSiteReply(site, applied == 1, survivors);
                    break;
                }
            case Kind.GhostExplosion:
                {
                    var system = r.I32();
                    var position = ReadVector(ref r);
                    if (system <= 0 || !position.All(double.IsFinite))
                        throw new SimLinkException(SimLinkError.BadValue, "ghost explosion");
                    message = new SimGhostExplosion(system, position);
                    break;
                }
            case Kind.IncursionPenalty:
                {
                    var system = r.I32();
                    var penalty = r.F64();
                    if (system <= 0 || !(penalty is >= 0 and <= 0.5))
                        throw new SimLinkException(SimLinkError.BadValue, "incursion penalty");
                    message = new SimIncursionPenalty(system, penalty);
                    break;
                }
            case Kind.Destroy:
                message = new SimDestroy(r.I64(), ReadCredit(ref r));
                break;
            case Kind.Targets:
                {
                    var session = r.U64();
                    var command = r.U8();
                    var pending = r.U8() switch
                    {
                        0 => false,
                        1 => true,
                        _ => throw new SimLinkException(SimLinkError.BadValue, "bad pending"),
                    };
                    var count = r.U32();
                    // a target takes 8 bytes, so a count the frame cannot hold is refused before anything is allocated for it
                    if (count > r.Remaining / 8)
                    {
                        throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
                    }
                    var targets = new long[count];
                    for (var i = 0; i < targets.Length; i++)
                    {
                        targets[i] = r.I64();
                    }
                    message = new SimTargets(session, command, pending, targets);
                    break;
                }
            case Kind.TargetRefused:
                message = new SimTargetRefused(r.U64(), r.U8(), r.Text(), r.I32(), r.F64(), r.F64(), r.I64());
                break;
            case Kind.Activate:
                message = new SimActivate(r.U64(), ReadEffect(ref r));
                break;
            case Kind.ChargeSpent:
                {
                    var session = r.U64();
                    var module = r.I64();
                    var rounds = r.I64();
                    var chargeType = r.I32();
                    double? damage = r.U8() switch
                    {
                        0 => null,
                        1 => r.F64(),
                        _ => throw new SimLinkException(SimLinkError.BadValue, "bad crystal damage"),
                    };
                    if (chargeType == 0 && damage is not null || chargeType > 0 && damage is null || chargeType < 0
                        || damage is { } value && (!double.IsFinite(value) || value < 0))
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad crystal wear report");
                    }
                    message = new SimChargeSpent(session, module, rounds, chargeType, damage);
                    break;
                }
            case Kind.AdjustCharge:
                {
                    var request = r.U64();
                    var session = r.U64();
                    var module = r.I64();
                    var type = r.I32();
                    var op = r.U8();
                    var (first, second) = (r.I64(), r.I64());
                    var crystalWear = ReadCrystalWear(ref r);
                    message = new SimAdjustCharge(request, session, module, type, op switch
                    {
                        0 => new SimChargeOp.Add(first, second, crystalWear),
                        1 when crystalWear is null => new SimChargeOp.Remove(first),
                        1 => throw new SimLinkException(SimLinkError.BadValue, "remove charge has crystal wear"),
                        _ => throw new SimLinkException(SimLinkError.BadValue, "charge op"),
                    });
                    break;
                }
            case Kind.ChargeAdjusted:
                {
                    var request = r.U64();
                    var running = r.U8() switch
                    {
                        0 => false,
                        1 => true,
                        _ => throw new SimLinkException(SimLinkError.BadValue, "running"),
                    };
                    message = new SimChargeAdjusted(request, running, r.I64(), r.I64(), r.I32(), ReadCrystalWear(ref r));
                    break;
                }
            case Kind.PlaceContainer:
                {
                    var session = r.U64();
                    var container = r.I64();
                    var kind = ReadWreckKind(ref r) ?? throw new SimLinkException(SimLinkError.BadValue, "bad container");
                    message = new SimPlaceContainer(session, container, kind, r.F64(), r.I64(), ReadCredit(ref r), r.F64())
                    {
                        ExpectedScene = r.U8() switch
                        {
                            0 => null,
                            1 => ReadSceneKey(ref r),
                            _ => throw new SimLinkException(SimLinkError.BadValue, "bad expected scene flag"),
                        },
                    };
                    break;
                }
            case Kind.Arrived:
                message = new SimArrived(r.U64(), r.I64(), ReadVector(ref r));
                break;
            case Kind.WarpExited:
                message = new SimWarpExited(r.U64());
                break;
            case Kind.PlaceForceField:
                {
                    var field = r.I64();
                    var tower = r.I64();
                    if (field <= 0 || tower <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "force field id");
                    var solarSystem = r.I32();
                    var type = r.I32();
                    var group = r.I32();
                    var displayName = r.Text();
                    var position = ReadVector(ref r);
                    var radius = r.F64();
                    if (!ValidForceFieldPlacement(position, radius))
                        throw new SimLinkException(SimLinkError.BadValue, "bad force field placement");
                    message = new SimPlaceForceField(field, tower, solarSystem, type, group, displayName, position, radius);
                    break;
                }
            case Kind.ForceFieldPlaced:
                {
                    var field = r.I64();
                    if (field <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "force field id");
                    message = new SimForceFieldPlaced(field, r.Text());
                    break;
                }
            case Kind.RemoveForceField:
                {
                    var tower = r.I64();
                    if (tower <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "force field tower");
                    message = new SimRemoveForceField(tower, r.I32());
                    break;
                }
            case Kind.ForceFieldRemoved:
                {
                    var tower = r.I64();
                    if (tower <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "force field tower");
                    message = new SimForceFieldRemoved(tower, r.Text());
                    break;
                }
            case Kind.SetForceFieldAccess:
                {
                    var tower = r.I64();
                    if (tower <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "force field tower");
                    var solarSystem = r.I32();
                    var corporation = r.I32();
                    var alliance = r.I32();
                    var allowCorporation = ReadFlag(ref r, "allow corporation");
                    var allowAlliance = ReadFlag(ref r, "allow alliance");
                    message = new SimSetForceFieldAccess(tower, solarSystem, corporation, alliance, allowCorporation, allowAlliance);
                    break;
                }
            case Kind.ShipForceFieldPassword:
                {
                    var session = r.U64();
                    var tower = r.I64();
                    if (tower <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "force field tower");
                    var solarSystem = r.I32();
                    var matched = ReadFlag(ref r, "matched");
                    message = new SimShipForceFieldPassword(session, tower, solarSystem, matched);
                    break;
                }
            case Kind.PlaceBattery:
                {
                    var battery = r.I64();
                    var solarSystem = r.I32();
                    var type = r.I32();
                    var group = r.I32();
                    var name = r.Text();
                    var holder = r.U64();
                    var position = ReadVector(ref r);
                    var radius = r.F64();
                    var scanResolution = r.F64();
                    var maxTargetRange = r.F64();
                    var maxLockedTargets = r.I32();
                    var online = ReadFlag(ref r, "online");
                    if (!ValidBatteryPlacement(position, radius, scanResolution, maxTargetRange))
                        throw new SimLinkException(SimLinkError.BadValue, "bad battery placement");
                    message = new SimPlaceBattery(battery, solarSystem, type, group, name, holder, position, radius, scanResolution,
                        maxTargetRange, maxLockedTargets, online);
                    break;
                }
            case Kind.BatteryPlaced:
                message = new SimBatteryPlaced(r.I64(), r.Text());
                break;
            case Kind.BatteryTarget:
                {
                    var request = r.U64();
                    var battery = r.I64();
                    var solarSystem = r.I32();
                    var order = r.U8();
                    if (order is < 1 or > 4) throw new SimLinkException(SimLinkError.BadValue, "battery order");
                    message = new SimBatteryTarget(request, battery, solarSystem, order, r.I64());
                    break;
                }
            case Kind.BatteryFire:
                {
                    var request = r.U64();
                    var battery = r.I64();
                    var solarSystem = r.I32();
                    var on = ReadFlag(ref r, "on");
                    message = new SimBatteryFire(request, battery, solarSystem, on, r.I64());
                    break;
                }
            case Kind.BatteryFired:
                {
                    var request = r.U64();
                    var battery = r.I64();
                    var reason = r.Text();
                    var active = ReadFlag(ref r, "active");
                    message = new SimBatteryFired(request, battery, reason, active, r.I64());
                    break;
                }
            case Kind.SentryPolicy:
                {
                    var tower = r.I64();
                    var solarSystem = r.I32();
                    var online = ReadFlag(ref r, "sentry online");
                    var standing = ReadOptionalFinite(ref r, "sentry standing");
                    var securityStatus = ReadOptionalFinite(ref r, "sentry security status");
                    var war = ReadFlag(ref r, "sentry war");
                    var highSecurity = ReadFlag(ref r, "sentry high security");
                    var ownerCorporation = r.I64();
                    var ownerAlliance = r.I64();
                    message = new SimSentryPolicy(tower, solarSystem, online, standing, securityStatus, war, highSecurity, ownerCorporation, ownerAlliance);
                    break;
                }
            case Kind.SentryBattery:
                {
                    var battery = r.I64();
                    var solarSystem = r.I32();
                    var tower = r.I64();
                    var cycle = r.Remaining == 0 ? 0 : r.F64();
                    var damage = r.Remaining == 0 ? 0 : r.F64();
                    double[]? components = r.Remaining == 0 ? null : [r.F64(), r.F64(), r.F64(), r.F64()];
                    message = new SimSentryBattery(battery, solarSystem, tower, cycle, damage, components);
                    break;
                }
            case Kind.SentryShotRequest:
                message = new SimSentryShotRequest(r.U64(), r.I64(), r.I32(), r.I64());
                break;
            case Kind.SentryShotAuthorization:
                message = new SimSentryShotAuthorization(r.U64(), r.I64(), r.I32(), r.I32(), [r.F64(), r.F64(), r.F64(), r.F64()]);
                break;
            case Kind.SentryPilot:
                {
                    var tower = r.I64();
                    var solarSystem = r.I32();
                    var ship = r.I64();
                    var corporation = r.I64();
                    var alliance = r.I64();
                    var securityStatus = ReadOptionalFinite(ref r, "sentry pilot security status");
                    var standing = r.F64();
                    if (!double.IsFinite(standing)) throw new SimLinkException(SimLinkError.BadValue, "bad sentry pilot standing");
                    var atWar = ReadFlag(ref r, "sentry pilot war");
                    message = new SimSentryPilot(tower, solarSystem, ship, corporation, alliance, securityStatus, standing, atWar, r.Remaining == 0 ? 0 : r.I64());
                    break;
                }
            case Kind.BatteryTargets:
                {
                    var request = r.U64();
                    var battery = r.I64();
                    var reason = r.Text();
                    var pending = ReadFlag(ref r, "pending");
                    var count = r.U32();
                    // a target takes 8 bytes: a count the frame cannot hold is refused before anything is allocated for it
                    if (count > r.Remaining / 8) throw new SimLinkException(SimLinkError.Truncated, "battery targets");
                    var targets = new long[count];
                    for (var index = 0; index < count; index++) targets[index] = r.I64();
                    message = new SimBatteryTargets(request, battery, reason, pending, targets);
                    break;
                }
            case Kind.ContainerPlaced:
                message = new SimContainerPlaced(r.U64(), r.I64(), ReadVector(ref r), ReadVector(ref r));
                break;
            case Kind.ChangeWreck:
                {
                    var session = r.U64();
                    var wreck = r.I64();
                    message = new SimChangeWreck(session, wreck, ReadOptionalBool(ref r, "is_empty"), ReadOptionalBool(ref r, "abandoned"));
                    break;
                }
            case Kind.RemoveWreck:
                message = new SimRemoveWreck(r.I64(), r.I32());
                break;
            case Kind.Deployed:
                {
                    var system = r.I32();
                    var deployable = r.I64();
                    var name = r.Text();
                    var type = r.I32();
                    var group = r.I32();
                    var position = ReadVector(ref r);
                    var radius = r.F64();
                    var owner = r.I64();
                    var corporation = r.I32();
                    var alliance = r.I32();
                    var ship = r.I64();
                    var lifetime = r.F64();
                    if (!(double.IsFinite(lifetime) && lifetime >= 0 && double.IsFinite(radius) && radius >= 0))
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad deployed");
                    }
                    message = new SimDeployed(system, deployable, name, type, group, position, radius, owner, corporation, alliance, ship, lifetime);
                    break;
                }
            case Kind.RemoveDeployed:
                message = new SimRemoveDeployed(r.I64());
                break;
            case Kind.RemoveCynoBeacon:
                {
                    var system = r.I32();
                    var structureBeacon = r.I64();
                    if (system <= 0 || structureBeacon <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad cyno beacon removal");
                    message = new SimRemoveCynoBeacon(system, structureBeacon);
                    break;
                }
            case Kind.TractorWreck:
                {
                    var system = r.I32();
                    var wreck = r.I64();
                    var position = ReadVector(ref r);
                    var empty = r.U8();
                    if (system <= 0 || wreck <= 0 || position.Any(x => !double.IsFinite(x)) || empty > 1)
                        throw new SimLinkException(SimLinkError.BadValue, "bad tractor wreck update");
                    message = new SimTractorWreck(system, wreck, position, empty == 1);
                    break;
                }
            case Kind.RemoteDecloakPing:
                {
                    var system = r.I32();
                    var observatory = r.I64();
                    if (system <= 0 || observatory <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "bad decloak ping");
                    message = new SimRemoteDecloakPing(system, observatory);
                    break;
                }
            case Kind.SimDamageableEntityUpserted:
                {
                    var system = r.I32();
                    var entity = r.I64();
                    var type = r.I32();
                    var owner = r.I64();
                    var corporation = r.I64();
                    var alliance = r.I64();
                    var faction = r.I64();
                    if (system <= 0 || entity <= 0 || type <= 0 || owner < 0 || corporation < 0 || alliance < 0 || faction < 0)
                        throw new SimLinkException(SimLinkError.BadValue, "damageable entity identity");
                    message = new SimDamageableEntityUpserted(system, entity, type, owner, corporation, alliance, faction);
                    break;
                }
            case Kind.SimDamageableEntityRemoved:
                {
                    var system = r.I32();
                    var entity = r.I64();
                    if (system <= 0 || entity <= 0)
                        throw new SimLinkException(SimLinkError.BadValue, "damageable entity removal");
                    message = new SimDamageableEntityRemoved(system, entity);
                    break;
                }
            case Kind.PlaceProbe:
                {
                    var probe = r.I64();
                    var system = r.I32();
                    var name = r.Text();
                    var type = r.I32();
                    var group = r.I32();
                    var position = ReadVector(ref r);
                    var radius = r.F64();
                    var owner = r.I64();
                    var corporation = r.I32();
                    var alliance = r.I32();
                    var ship = r.I64();
                    if (!(double.IsFinite(radius) && radius >= 0))
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad probe");
                    }
                    var flight = ReadOptionalVector(ref r) is { } velocity ? new SimProbeFlight(velocity, ReadVector(ref r)) : null;
                    message = new SimPlaceProbe(probe, system, name, type, group, position, radius, owner, corporation, alliance, ship, flight);
                    break;
                }
            case Kind.PlaceWormhole:
                {
                    var wormhole = r.I64();
                    var system = r.I32();
                    var name = r.Text();
                    var type = r.I32();
                    var group = r.I32();
                    var position = ReadVector(ref r);
                    var radius = r.F64();
                    var destinationSystem = r.I32();
                    var destinationEnd = r.I64();
                    var destinationClass = r.I32();
                    var nebulaType = r.I32();
                    var wormholeAge = r.I32();
                    var wormholeSize = r.F64();
                    var maxShipJumpMass = r.I32();
                    var destinationPosition = ReadVector(ref r);
                    var destinationRadius = r.F64();
                    var maxJumpMassKg = r.F64();
                    if (!(double.IsFinite(radius) && radius >= 0 && double.IsFinite(destinationRadius) && destinationRadius >= 0
                          && double.IsFinite(maxJumpMassKg) && maxJumpMassKg >= 0 && double.IsFinite(wormholeSize)
                          && wormholeSize is >= 0 and <= 1 && wormholeAge is >= 0 and <= 4 && maxShipJumpMass is >= 1 and <= 4 && nebulaType >= 0))
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad wormhole");
                    }
                    message = new SimPlaceWormhole(wormhole, system, name, type, group, position, radius, destinationSystem, destinationEnd,
                        destinationClass, nebulaType, wormholeAge, wormholeSize, maxShipJumpMass, destinationPosition, destinationRadius, maxJumpMassKg);
                    break;
                }
            case Kind.RemoveWormhole:
                message = new SimRemoveWormhole(r.I64());
                break;
            case Kind.PlaceStructure:
                {
                    var structure = r.I64();
                    var system = r.I32();
                    var name = r.Text();
                    var type = r.I32();
                    var group = r.I32();
                    var position = ReadVector(ref r);
                    var radius = r.F64();
                    var owner = r.I64();
                    var corporation = r.I32();
                    var alliance = r.I32();
                    var health = ReadStructureHealth(ref r);
                    var status = ReadStructureStatus(ref r);
                    var planet = r.I64();
                    var modules = ReadStructureModules(ref r);
                    var closestMoonId = r.I64();
                    var jumpBridgeDestination = r.I32();
                    var yaw = r.F64();
                    if (!double.IsFinite(yaw) || !(double.IsFinite(radius) && radius >= 0) || structure <= 0 || system <= 0 || type <= 0 || group <= 0 || owner <= 0 ||
                        closestMoonId < 0 || jumpBridgeDestination < 0)
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad structure");
                    }
                    message = new SimPlaceStructure(structure, system, name, type, group, position, radius, owner, corporation, alliance, health, status, planet,
                        modules, closestMoonId, jumpBridgeDestination, r.Remaining is 0 or CheckpointBytes ? null : ReadCondition(ref r),
                        ReadCheckpoint(ref r), yaw);
                    break;
                }
            case Kind.SetStructureMoonMiningState:
                {
                    var system = r.I32();
                    var structure = r.I64();
                    var moon = r.I64();
                    var modules = ReadStructureModules(ref r);
                    if (system <= 0 || structure <= 0 || moon < 0)
                        throw new SimLinkException(SimLinkError.BadValue, "structure moon-mining state");
                    message = new SimSetStructureMoonMiningState(system, structure, moon, modules);
                    break;
                }
            case Kind.UpsertMoonChunk:
                {
                    var chunk = r.I64();
                    var system = r.I32();
                    var name = r.Text();
                    var type = r.I32();
                    var group = r.I32();
                    var category = r.I32();
                    var owner = r.I64();
                    var graphic = r.I32();
                    var position = ReadVector(ref r);
                    var direction = ReadVector(ref r);
                    var radius = r.F64();
                    var structure = r.I64();
                    var module = r.I64();
                    var moduleType = r.I32();
                    var moon = r.I64();
                    var phase = r.Text();
                    var phaseStarted = r.I64();
                    if (chunk <= 0 || system <= 0 || type <= 0 || group <= 0 || category <= 0 || owner <= 0 || graphic <= 0 ||
                        structure <= 0 || !ValidMoonChunkModule(module, moduleType) || moon <= 0 || phaseStarted <= 0 ||
                        !ValidMoonChunkPhase(phase) || !double.IsFinite(radius) || radius <= 0 ||
                        position.Any(value => !double.IsFinite(value)) || direction.Any(value => !double.IsFinite(value)))
                        throw new SimLinkException(SimLinkError.BadValue, "moon chunk");
                    message = new SimUpsertMoonChunk(chunk, system, name, type, group, category, owner, graphic, position, direction, radius,
                        structure, module, moduleType, moon, phase, phaseStarted);
                    break;
                }
            case Kind.RemoveMoonChunk:
                {
                    var system = r.I32();
                    var chunk = r.I64();
                    var effect = r.I32();
                    if (system <= 0 || chunk <= 0 || effect is not (0 or 3))
                        throw new SimLinkException(SimLinkError.BadValue, "moon chunk removal");
                    message = new SimRemoveMoonChunk(system, chunk, effect);
                    break;
                }
            case Kind.ControlStructure:
                {
                    var session = r.U64();
                    var system = r.I32();
                    var structure = r.I64();
                    var character = r.I64();
                    var active = ReadFlag(ref r, "structure control");
                    var controlLeaseGeneration = r.I64();
                    if (system <= 0 || structure < 0 || character < 0 || controlLeaseGeneration < 0 || (active && (structure == 0 || character == 0 || controlLeaseGeneration == 0)))
                        throw new SimLinkException(SimLinkError.BadValue, "structure control");
                    message = new SimControlStructure(session, system, structure, character, active, controlLeaseGeneration);
                    break;
                }
            case Kind.TetherPolicy:
                {
                    var session = r.U64();
                    var blocked = r.U64();
                    var lease = r.U64();
                    var count = r.U32();
                    if (count > int.MaxValue || count > r.Remaining / 16)
                        throw new SimLinkException(SimLinkError.Truncated, "tether candidates");
                    var candidates = new SimTetherCandidate[(int)count];
                    for (var index = 0; index < candidates.Length; index++)
                    {
                        var structure = r.I64();
                        var range = r.F64();
                        if (structure <= 0 || !double.IsFinite(range) || range <= 0)
                            throw new SimLinkException(SimLinkError.BadValue, "tether candidate");
                        candidates[index] = new(structure, range);
                    }
                    message = new SimTetherPolicy(session, blocked, lease, candidates);
                    break;
                }
            case Kind.ShipForceFieldHarmonic:
                {
                    var session = r.U64();
                    var ship = r.I64();
                    var harmonic = r.I64();
                    if (ship <= 0 || harmonic == 0 || harmonic < -1)
                        throw new SimLinkException(SimLinkError.BadValue, "ship force field harmonic");
                    message = new SimShipForceFieldHarmonic(session, ship, harmonic);
                    break;
                }
            case Kind.TetherChanged:
                {
                    var session = r.U64();
                    var previous = r.I64();
                    var structure = r.I64();
                    var repairing = ReadFlag(ref r, "tether repair");
                    if (previous < 0 || structure < 0 || (structure == 0 && repairing))
                        throw new SimLinkException(SimLinkError.BadValue, "tether state");
                    message = new SimTetherChanged(session, previous, structure, repairing);
                    break;
                }
            case Kind.StructureDamaged:
                {
                    var structure = r.I64();
                    var depleted = r.U8();
                    if (depleted > 3)
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "structure layer");
                    }
                    var overThreshold = ReadFlag(ref r, "structure damage");
                    SimStructureAttack? attack = null;
                    if (r.Remaining is not (0 or CheckpointBytes))
                    {
                        attack = new SimStructureAttack(r.I64(), r.I32(), r.F64(), r.F64(), r.F64());
                        if (attack.AggressorId < 0 || (attack.AggressorId == 0 && attack.State is not (210 or 212 or 220 or 222)) || !(attack.Shield is >= 0 and <= 1
                            && attack.Armor is >= 0 and <= 1 && attack.Hull is >= 0 and <= 1))
                            throw new SimLinkException(SimLinkError.BadValue, "structure attack");
                    }
                    message = new SimStructureDamaged(structure, depleted, overThreshold, attack, ReadCheckpoint(ref r));
                    break;
                }
            case Kind.RemoveStructure:
                message = new SimRemoveStructure(r.I64());
                break;
            case Kind.SetStructureState:
                {
                    var system = r.I32();
                    var structure = r.I64();
                    message = new SimSetStructureState(system, structure, ReadStructureStatus(ref r));
                    break;
                }
            case Kind.RemoveProbe:
                message = new SimRemoveProbe(r.I64());
                break;
            case Kind.PlaceDisruptor:
            case Kind.PlaceInhibitor:
            case Kind.PlaceCynoBeacon:
            case Kind.PlaceObservatory:
            case Kind.PlaceControlTower:
            case Kind.PlaceDeadspacePocket:
            case Kind.PlaceAccelerationGate:
                {
                    var deployable = r.I64();
                    var system = r.I32();
                    var name = r.Text();
                    var type = r.I32();
                    var group = r.I32();
                    var position = ReadVector(ref r);
                    var radius = r.F64();
                    var range = r.F64();
                    var active = ReadFlag(ref r, "disruptor");
                    var owner = r.I64();
                    var corporation = r.I32();
                    var alliance = r.I32();
                    var ship = r.I64();
                    if (!(double.IsFinite(radius) && radius >= 0 && double.IsFinite(range) && range >= 0))
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad disruptor");
                    }
                    message = payload.Span[0] switch
                    {
                        Kind.PlaceInhibitor => new SimPlaceInhibitor(deployable, system, name, type, group, position, radius, range, active, owner, corporation, alliance, ship),
                        Kind.PlaceCynoBeacon => new SimPlaceCynoBeacon(deployable, system, name, type, group, position, radius, active, owner, corporation, alliance, ship),
                        Kind.PlaceObservatory => new SimPlaceObservatory(deployable, system, name, type, group, position, radius, active, owner, corporation, alliance, ship),
                        Kind.PlaceControlTower => new SimPlaceControlTower(deployable, system, name, type, group, position, radius, active, owner, corporation, alliance, ship),
                        Kind.PlaceDeadspacePocket => new SimPlaceDeadspacePocket(deployable, system, name, position, radius),
                        Kind.PlaceAccelerationGate => new SimPlaceAccelerationGate(deployable, system, name, type, group, position, radius),
                        _ => new SimPlaceDisruptor(deployable, system, name, type, group, position, radius, range, active, owner, corporation, alliance, ship),
                    };
                    break;
                }
            case Kind.PlaceBattlefieldScoreboard:
                {
                    var deployable = r.I64();
                    var system = r.I32();
                    var name = r.Text();
                    var type = r.I32();
                    var group = r.I32();
                    var position = ReadVector(ref r);
                    var radius = r.F64();
                    if (!(double.IsFinite(radius) && radius >= 0))
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad scoreboard");
                    }
                    message = new SimPlaceBattlefieldScoreboard(deployable, system, name, type, group, position, radius);
                    break;
                }
            case Kind.PlaceCapturePoint:
                {
                    var deployable = r.I64();
                    var system = r.I32();
                    var name = r.Text();
                    var type = r.I32();
                    var group = r.I32();
                    var position = ReadVector(ref r);
                    var radius = r.F64();
                    var attacker = r.I32();
                    var occupier = r.I32();
                    var nextPointTime = r.I64();
                    if (!(double.IsFinite(radius) && radius >= 0) || attacker < 0 || occupier < 0 || nextPointTime < 0)
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad capture point");
                    }
                    message = new SimPlaceCapturePoint(deployable, system, name, type, group, position, radius, attacker, occupier, nextPointTime);
                    break;
                }
            case Kind.SetDisruptorActive:
                message = new SimSetDisruptorActive(r.I64(), ReadFlag(ref r, "disruptor"));
                break;
            case Kind.PlaceAnalysisBeacon:
                {
                    var deployable = r.I64();
                    var system = r.I32();
                    var name = r.Text();
                    var type = r.I32();
                    var group = r.I32();
                    var position = ReadVector(ref r);
                    var radius = r.F64();
                    var owner = r.I64();
                    var corporation = r.I32();
                    var alliance = r.I32();
                    var ship = r.I64();
                    var state = ReadAnalysisBeaconState(ref r);
                    if (!(double.IsFinite(radius) && radius >= 0))
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad analysis beacon");
                    }
                    message = new SimPlaceAnalysisBeacon(deployable, system, name, type, group, position, radius, owner, corporation, alliance, ship, state);
                    break;
                }
            case Kind.SetAnalysisBeaconState:
                message = new SimSetAnalysisBeaconState(r.I64(), ReadAnalysisBeaconState(ref r));
                break;
            case Kind.SetSlimField:
                {
                    var itemId = r.I64();
                    var name = r.Text();
                    if (name.Length == 0 || Encoding.UTF8.GetByteCount(name) > SlimFieldNameMax)
                    {
                        throw new SimLinkException(SimLinkError.BadValue, "bad slim field name");
                    }
                    var value = ReadSlimValue(ref r, 0);
                        message = new SimSetSlimField(itemId, name, value, r.Remaining == 0 ? null : r.U64());
                    break;
                }
            case Kind.Measured:
                {
                    var session = r.U64();
                    var command = r.U8();
                    message = new SimMeasured(session, command, r.U8() switch
                    {
                        0 => null,
                        1 => r.F64(),
                        _ => throw new SimLinkException(SimLinkError.BadValue, "bad distance"),
                    });
                    break;
                }
            case var other:
                throw new SimLinkException(SimLinkError.UnknownKind, $"unknown message kind {other}");
        }
        r.Finish();
        return message;
    }
}
