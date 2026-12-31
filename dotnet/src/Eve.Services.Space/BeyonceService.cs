using Eve.Macho;
using Eve.Marshal;
using Eve.Services.Space.Scanning;
using Eve.Space;

namespace Eve.Services.Space;

public sealed record ScanBookmarkTarget(long SolarSystemId, double X, double Y, double Z);

public sealed record BookmarkWarpTarget(long SolarSystemId, long? ItemId, double? X, double? Y, double? Z);

public readonly record struct AnomalyWarpTarget(long? ItemId, WarpCoordinates? Point);

[Service("beyonce")]
public sealed partial class BeyonceService(SpaceSessions space, Func<long> nowUnixMs, FleetStore? fleetStore = null,
    Func<long, ClientSession?>? sessionForCharacter = null, SpaceContainers? containers = null) : IBoundObjectReleaseHandler
{
    private readonly Binding _binding = new(nowUnixMs);

    private static PyValue None => PyNone.Instance;

    public void OnBoundObjectReleased(string oid, ClientSession? session) => _binding.Release(oid);

    private static double? Number(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        PyReal number => number.Value,
        _ => null,
    };

    /// <summary>
    /// The activity of a <c>DungeonInstanceIdentifier</c> of the mode "external activity": an object whose state holds the mode and, as its value, a <c>uuid.UUID</c>,
    /// whose own state is one whole number. Null for anything else.
    /// </summary>
    internal static Guid? ExternalActivity(PyValue value)
    {
        if (State(value, "evedungeons.common.instance_identifier.DungeonInstanceIdentifier") is not { } identifier
            || JsSemantics.PlainText(identifier.GetValueOrDefault("_mode") ?? PyNone.Instance) != "_MODE_EXTERNAL_ACTIVITY"
            || State(identifier.GetValueOrDefault("_value"), "uuid.UUID")?.GetValueOrDefault("int") is not { } whole)
            return null;
        System.Numerics.BigInteger? number = whole switch
        {
            PyInt small => small.Value,
            PyLong large => large.Value,
            PyBigInteger wide => wide.Value,
            PyBigUnsigned wide => new(wide.Bytes, isUnsigned: true), // what the decoder makes of a positive number this large, little-endian
            _ => null,
        };
        if (number is not { Sign: >= 0 } id || id.GetByteCount(isUnsigned: true) > 16)
            return null;
        var bytes = new byte[16];
        var digits = id.ToByteArray(isUnsigned: true, isBigEndian: true);
        digits.CopyTo(bytes, 16 - digits.Length);
        return new Guid(bytes, bigEndian: true);

        static Dictionary<string, PyValue>? State(PyValue? value, string className) =>
            value is PyObjectEx { Kind: ObjectExKind.Ex2, Header: PyTuple { Items: [PyTuple { Items: [PyToken token] }, PyDict state] } } && token.Value == className
                ? state.Entries.Where(entry => entry.Key is PyStr or PyBytes).ToDictionary(entry => JsSemantics.PlainText(entry.Key)!, entry => entry.Value)
                : null;
    }

    /// <summary>Resolves an active bookmark the caller may use. The host supplies the access-checked lookup.</summary>
    public Func<ServiceCall, long, CancellationToken, Task<BookmarkWarpTarget?>>? BookmarkTargetForCharacter { get; set; }

    /// <summary>The persisted, owner-scoped launch point. The caller system is passed so the owner can reject remote launches.</summary>
    public Func<long, long, int, CancellationToken, Task<WarpCoordinates?>>? LaunchTargetForCharacter { get; set; }

    /// <summary>Resolves a V24 moon ID to its authoritative moon-mining point in the pilot's current system.</summary>
    public Func<long, int, CancellationToken, Task<WarpCoordinates?>>? MoonMiningPointForSystem { get; set; }

    /// <summary>Resolves an active universe site instance to its current-system warp point.</summary>
    public Func<long, int, CancellationToken, Task<WarpCoordinates?>>? EpicInstanceForSystem { get; set; }

    /// <summary>Whether a character has a mercenary den by that id in the system.</summary>
    public Func<long, long, int, bool>? OwnsMercenaryDen { get; set; }

    /// <summary>Where the site of an activity of the public gateway is, for its owner in the system of the activity; it is made when nobody has warped there yet.</summary>
    public Func<ClientSession, Guid, int, CancellationToken, Task<WarpCoordinates?>>? ExternalActivitySite { get; set; }

    /// <summary>Resolves a published anomaly by its overlay item ID or its scanner code in the pilot's system.</summary>
    public Func<int, long, string?, CancellationToken, Task<WarpCoordinates?>>? AnomalyWarpForSystem { get; set; }

    /// <summary>Resolves the entrance of an active anomaly and publishes its gate when it has one.</summary>
    public Func<int, long, string?, CancellationToken, Task<AnomalyWarpTarget?>>? AnomalyEntranceForSystem { get; set; }

    /// <summary>Publishes a scanned cosmic site's containers before the warp is sent to the simulation.</summary>
    public Func<int, long, CancellationToken, Task>? RestoreScanSiteContainersAsync { get; set; }

    public Func<long[], int[], CancellationToken, Task<Dictionary<(long CharacterId, int TypeId), int>>>? FormationSkillLevels { get; init; }

    /// <summary>The live cosmic signatures the probe scanner reads in each system.</summary>
    public ICosmicSiteSource? ScanSites { get; set; }

    /// <summary>The access checked bookmark store writer from the host composition.</summary>
    public Func<ServiceCall, ScanBookmarkTarget, long, string?, string?, int, long?, ValueTask<PyValue>>? SaveBookmarkScanResult { get; set; }

    /// <summary>Resolves a live ballpark target to the coordinates saved by the bookmark writer.</summary>
    public Func<ServiceCall, long, CancellationToken, Task<ScanBookmarkTarget?>>? ResolveBookmarkLocationTarget { get; set; }

    /// <summary>The live can/wreck rights owner used by the entity service and this bound client command.</summary>
    public Eve.Services.Ships.ISpaceContainers? SpaceContainers { get; set; }

    private static WarpCoordinates? Coordinates(PyValue value)
    {
        if (value is PyObject objectValue)
        {
            return Coordinates(objectValue.Args);
        }
        if (value is PyTuple tuple && tuple.Items.Count >= 3
            && Number(tuple.Items[0]) is { } tx
            && Number(tuple.Items[1]) is { } ty
            && Number(tuple.Items[2]) is { } tz)
        {
            return new WarpCoordinates(0, tx, ty, tz);
        }
        if (value is PyList list && list.Items.Count >= 3
            && Number(list.Items[0]) is { } lx
            && Number(list.Items[1]) is { } ly
            && Number(list.Items[2]) is { } lz)
        {
            return new WarpCoordinates(0, lx, ly, lz);
        }

        var entries = value switch
        {
            PyDict dictionary => dictionary.Entries,
            PyObjectEx objectEx => objectEx.Dict,
            _ => null,
        };
        if (entries is null)
        {
            return null;
        }

        double? Field(string name)
        {
            foreach (var entry in entries)
            {
                if (JsSemantics.PlainText(entry.Key) == name)
                {
                    return Number(entry.Value);
                }
            }
            return null;
        }

        return Field("x") is { } x && Field("y") is { } y && Field("z") is { } z
            ? new WarpCoordinates(0, x, y, z)
            : null;
    }

    /// <summary>The proxy node serves every ballpark.</summary>
    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall call) => new PyInt(MachoMessage.ProxyNodeId);

    /// <summary>
    /// <c>MachoBindObject((solarSystemID, groupID), (method, args, kwargs))</c>: binds the ballpark of the solar system the ship is in. Once the
    /// simulation sends the scene before the answer is returned.
    /// </summary>
    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        if (Binding.PlaceOf(call.Arg(0)) is not { } place || call.Session.GetInt("solarsystemid") != place
            || space is not null && !space.IsInSpace(call.Session) && !space.IsStructureObserver(call.Session))
        {
            var (refusedBound, _) = _binding.Bind(call.Session);
            return Py.Tuple(refusedBound, None);
        }
        var (bound, oid) = _binding.Bind(call.Session);
        try
        {
            var result = await Binding.NestedAsync(this, call, oid);
            if (space is not null && !await space.BindAsync(call.Session, call.Cancellation))
                throw new InvalidOperationException($"The simulation refused ballpark bind for session {call.Session.SessionId}.");
            return Py.Tuple(bound, result);
        }
        catch
        {
            _binding.Release(oid);
            throw;
        }
    }

    [Method("BookmarkLocation")]
    public async ValueTask<PyValue> BookmarkLocation(ServiceCall call)
    {
        var itemId = BookmarkInteger(call.Arg(0));
        var folderId = BookmarkInteger(call.Arg(1));
        var expiry = BookmarkInteger(call.Arg(4));
        var name = BookmarkText(call.Arg(2));
        var note = BookmarkText(call.Arg(3));
        if (call.Session.CharacterId is not > 0 || itemId is not > 0 || folderId is not > 0
            || expiry is null or < int.MinValue or > int.MaxValue || name is null || note is null)
        {
            throw Eve.Services.MachoErrors.ThrowUserError("BookmarkNotAvailable");
        }

        var resolve = ResolveBookmarkLocationTarget ?? throw new InvalidOperationException("Live bookmark target resolution is not configured.");
        var target = await resolve(call, itemId.Value, call.Cancellation);
        var solarSystemId = call.Session.GetInt("solarsystemid") ?? 0;
        if (target is not { } resolved || solarSystemId <= 0 || resolved.SolarSystemId != solarSystemId
            || !double.IsFinite(resolved.X) || !double.IsFinite(resolved.Y) || !double.IsFinite(resolved.Z))
        {
            throw Eve.Services.MachoErrors.ThrowUserError("BookmarkNotAvailable");
        }

        var save = SaveBookmarkScanResult ?? throw new InvalidOperationException("Bookmark storage is not configured.");
        return await save(call, resolved, folderId.Value, name, note, (int)expiry.Value, BookmarkSubfolderId(call));
    }

    [Method("BookmarkScanResult")]
    public async ValueTask<PyValue> BookmarkScanResult(ServiceCall call)
    {
        var locationId = BookmarkInteger(call.Arg(0));
        var folderId = BookmarkInteger(call.Arg(4));
        var expiryValue = BookmarkInteger(call.Arg(5));
        var name = BookmarkText(call.Arg(1));
        var note = BookmarkText(call.Arg(2));
        if (call.Session.CharacterId is not > 0 || locationId is not > 0 or > int.MaxValue
            || call.Session.GetInt("solarsystemid") != locationId
            || folderId is not > 0 || expiryValue is null or < int.MinValue or > int.MaxValue
            || name is null || note is null)
        {
            throw Eve.Services.MachoErrors.ThrowUserError("BookmarkNotAvailable");
        }

        var (siteId, siteCode) = ScanSiteId(call.Arg(3));
        if (siteId is <= 0 || siteCode is not null and "")
        {
            throw Eve.Services.MachoErrors.ThrowUserError("BookmarkNotAvailable");
        }
        var save = SaveBookmarkScanResult ?? throw new InvalidOperationException("Scan bookmark storage is not configured.");
        var systemId = (int)locationId.Value;
        var position = siteId is { } targetId ? space?.WarpAuthority.Resolve(call.Session, systemId, targetId) : null;
        if (position is null)
        {
            var sites = ScanSites ?? throw new InvalidOperationException("Cosmic signature source is not configured.");
            var candidates = await sites.SitesInAsync(systemId, call.Cancellation);
            var site = siteId is { } numericId
                ? candidates.FirstOrDefault(candidate => candidate.IsSignature && candidate.TargetId == numericId)
                : candidates.FirstOrDefault(candidate => candidate.IsSignature && string.Equals(candidate.Code, siteCode, StringComparison.OrdinalIgnoreCase));
            position = site?.Position;
        }
        if (position is not { Length: >= 3 }
            || !double.IsFinite(position[0]) || !double.IsFinite(position[1]) || !double.IsFinite(position[2]))
        {
            throw Eve.Services.MachoErrors.ThrowUserError("BookmarkNotAvailable");
        }

        var subfolderId = BookmarkSubfolderId(call);
        return await save(call, new ScanBookmarkTarget(systemId, position[0], position[1], position[2]),
            folderId.Value, name, note, (int)expiryValue.Value, subfolderId);
    }

    private static long? BookmarkInteger(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => null,
    };

    private static long? BookmarkSubfolderId(ServiceCall call)
    {
        var value = call.Kwarg("subfolderID");
        if (value is null or PyNone)
        {
            return null;
        }
        var id = BookmarkInteger(value);
        if (id is not > 0)
        {
            throw Eve.Services.MachoErrors.ThrowUserError("BookmarkSubfolderNoLongerThere");
        }
        return id;
    }

    private static string? BookmarkText(PyValue value) =>
        value is PyNone ? "" : Eve.Macho.JsSemantics.StringValue(value);

    private static (long? Id, string? Code) ScanSiteId(PyValue value)
    {
        if (BookmarkInteger(value) is { } number)
        {
            return (number, null);
        }
        var text = BookmarkText(value)?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return (null, null);
        }
        return long.TryParse(text, out var id) ? (id, null) : (null, text);
    }

    /// <summary>The host can provide the live bubble lookup when the simulation exposes it.</summary>
    public Func<ServiceCall, long, CancellationToken, ValueTask<long?>>? BubbleIdForItem { get; set; }

    [Method("AdminGetBubbleID")]
    public async ValueTask<PyValue> AdminGetBubbleID(ServiceCall call)
    {
        var itemId = call.Arg(0) switch
        {
            PyInt integer => integer.Value,
            PyLong integer => integer.Value,
            _ => 0,
        };
        if (itemId <= 0 || !GameMasterRoles.Has(call.Session, GameMasterRoles.Staff))
            return None;

        var bubbleId = BubbleIdForItem is { } lookup
            ? await lookup(call, itemId, call.Cancellation)
            : call.Session.GetInt("shipid") == itemId
                ? call.Session.GetInt("ballparkid")
                : null;
        return bubbleId is > 0 ? new PyLong(bubbleId.Value) : None;
    }

    /// <summary>The host supplies the persisted cyno jammer activation time for a solar system.</summary>
    public Func<long, CancellationToken, ValueTask<long?>>? CynoJammerOnlineSimTimeForSystem { get; set; }

    [Method("GetCynoJammerState")]
    public async ValueTask<PyValue> GetCynoJammerState(ServiceCall call)
    {
        var solarSystemId = call.Session.GetInt("solarsystemid2") ?? 0;
        if (solarSystemId == 0)
            solarSystemId = call.Session.GetInt("solarsystemid") ?? 0;
        if (solarSystemId <= 0 || CynoJammerOnlineSimTimeForSystem is null)
            return None;

        var activationFileTime = await CynoJammerOnlineSimTimeForSystem(solarSystemId, call.Cancellation);
        return activationFileTime is { } fileTime ? new PyLong(fileTime) : None;
    }

    /// <summary><c>GetFormations()</c>: the formations a fleet can fly in, which the client keeps for the length of the session.</summary>
    [Method("GetFormations")]
    public PyValue GetFormations(ServiceCall call) => ObjectCaching.MethodResult(Formations(), nowUnixMs());

    [Method("GetCapacityOfSiphon")]
    public async ValueTask<PyValue> GetCapacityOfSiphon(ServiceCall call)
    {
        if (!_binding.Owns(call))
            return None;

        var itemId = call.Arg(0) switch { PyInt id => id.Value, PyLong id => id.Value, _ => 0 };
        var (capacity, used) = itemId > 0 && containers is not null
            ? await containers.ReadSiphonCapacityAsync(call.Session, itemId, call.Cancellation)
            : (0d, 0d);
        return Py.KeyVal(("capacity", new PyReal(capacity)), ("used", new PyReal(used)));
    }

    private static PyValue Formations()
    {
        static PyValue Point(int x, int y, int z) => Py.Tuple(new PyInt(x), new PyInt(y), new PyInt(z));
        return Py.Tuple(
            Py.Tuple(new PyStr("Diamond"), Py.Tuple(Point(100, 0, 0), Point(0, 100, 0), Point(-100, 0, 0), Point(0, -100, 0))),
            Py.Tuple(new PyStr("Arrow"), Py.Tuple(Point(100, 0, -50), Point(50, 0, 0), Point(-100, 0, -50), Point(-50, 0, 0)))
        );
    }

    /// <summary><c>UpdateStateRequest()</c>: the client wants the state of every ball again.</summary>
    [Method("UpdateStateRequest")]
    public async ValueTask<PyValue> UpdateStateRequest(ServiceCall call)
    {
        if (_binding.Owns(call))
        {
            await space.UpdateStateAsync(call.Session, call.Cancellation);
        }
        return None;
    }

    /// <summary><c>CmdSetSpeedFraction(fraction)</c>: how much of its top speed the ship is to fly at.</summary>
    [Method("CmdSetSpeedFraction")]
    public async ValueTask<PyValue> CmdSetSpeedFraction(ServiceCall call)
    {
        if (_binding.Owns(call) && Number(call.Arg(0)) is { } fraction)
        {
            await space.QueueCommandAsync(call.Session, SimCommands.SetSpeedFraction, call.Cancellation, fraction);
        }
        return None;
    }

    /// <summary><c>CmdGotoDirection(x, y, z)</c>: fly along this direction.</summary>
    [Method("CmdGotoDirection")]
    public async ValueTask<PyValue> CmdGotoDirection(ServiceCall call)
    {
        if (_binding.Owns(call) && Number(call.Arg(0)) is { } x && Number(call.Arg(1)) is { } y && Number(call.Arg(2)) is { } z)
        {
            await space.QueueCommandAsync(call.Session, SimCommands.GotoDirection, call.Cancellation, x, y, z);
        }
        return None;
    }

    [Method("CmdGotoPoint")]
    public async ValueTask<PyValue> CmdGotoPoint(ServiceCall call)
    {
        if (_binding.Owns(call) && !space.IsStructureObserver(call.Session) &&
            Number(call.Arg(0)) is { } x && Number(call.Arg(1)) is { } y && Number(call.Arg(2)) is { } z &&
            double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
        {
            await space.QueueCommandAsync(call.Session, SimCommands.ApproachBookmark, call.Cancellation, x, y, z);
        }
        return None;
    }

    /// <summary>Manual flight supplies a world-space heading through the same Destiny movement as <c>CmdGotoDirection</c>.</summary>
    [Method("CmdSteerDirection")]
    public ValueTask<PyValue> CmdSteerDirection(ServiceCall call)
    {
        if (Number(call.Arg(0)) is not { } x || Number(call.Arg(1)) is not { } y || Number(call.Arg(2)) is not { } z
            || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) || (x == 0 && y == 0 && z == 0))
            return ValueTask.FromResult(None);

        return CmdGotoDirection(call);
    }

    /// <summary><c>CmdStop()</c>: slow to a stop.</summary>
    [Method("CmdStop")]
    public async ValueTask<PyValue> CmdStop(ServiceCall call)
    {
        if (_binding.Owns(call))
        {
            await space.QueueCommandAsync(call.Session, SimCommands.Stop, call.Cancellation);
        }
        return None;
    }

    /// <summary><c>CmdFollowBall(targetID, range)</c>: go to a body and stay <c>range</c> metres off it.</summary>
    [Method("CmdFollowBall")]
    public async ValueTask<PyValue> CmdFollowBall(ServiceCall call)
    {
        if (_binding.Owns(call) && Number(call.Arg(0)) is { } target)
        {
            await space.QueueCommandAsync(call.Session, SimCommands.FollowBall, call.Cancellation, target, Number(call.Arg(1)) ?? 0);
        }
        return None;
    }

    [Method("CmdFleetRegroup")]
    public async ValueTask<PyValue> CmdFleetRegroup(ServiceCall call)
    {
        var commander = call.Session;
        if (!_binding.Owns(call) || commander.CharacterId is not { } characterId ||
            sessionForCharacter is null || fleetStore is null || !space.IsInSpace(commander) ||
            space.ShipIdOf(commander) is not { } shipId || space.IsCloaked(commander) ||
            await fleetStore.FleetIdForCharacterAsync(characterId, call.Cancellation) is not { } fleetId ||
            await fleetStore.SnapshotAsync(fleetId, call.Cancellation) is not { } fleet ||
            fleet.Members.FirstOrDefault(member => member.CharacterId == characterId) is not { } issuer ||
            issuer.Role is not (FleetStore.Leader or FleetStore.WingCommander or FleetStore.SquadCommander))
            return None;

        var isOnGrid = await space.GridRecipientsAsync(commander, call.Cancellation);
        foreach (var member in fleet.Members)
        {
            if (space.ShipIdOf(commander) != shipId || space.IsCloaked(commander) || !space.IsInSpace(commander))
                break;
            if (!member.AcceptsFleetRegroups || !FleetStore.IsInCommandChain(issuer, member) ||
                sessionForCharacter(member.CharacterId) is not { } follower || follower.CharacterId != member.CharacterId ||
                !isOnGrid(follower))
                continue;

            await space.FollowForFleetRegroupAsync(follower, shipId, call.Cancellation);
        }
        return None;
    }

    [Method("CmdFleetTagTarget")]
    public async ValueTask<PyValue> CmdFleetTagTarget(ServiceCall call)
    {
        var characterId = call.Session.CharacterId;
        var itemId = call.Arg(0) switch
        {
            PyInt number => number.Value,
            PyLong number => number.Value,
            _ => 0,
        };
        var tag = JsSemantics.StringValue(call.Arg(1));
        if (!_binding.Owns(call) || characterId is not > 0 || itemId <= 0 ||
            call.Arg(1) is not PyNone && (tag is not { Length: 1 } || !char.IsAsciiLetterOrDigit(tag[0])) ||
            fleetStore is null ||
            await fleetStore.FleetIdForCharacterAsync(characterId.Value, call.Cancellation) is not { } fleetId ||
            await fleetStore.SnapshotAsync(fleetId, call.Cancellation) is not { } fleet ||
            fleet.Members.FirstOrDefault(member => member.CharacterId == characterId) is not { } issuer ||
            !FleetStore.IsCommanderOrBoss(issuer))
            return None;

        fleetStore.SetTargetTag(fleetId, itemId, tag, tags =>
        {
            foreach (var member in fleet.Members)
            {
                var recipient = member.CharacterId == characterId ? call.Session : sessionForCharacter?.Invoke(member.CharacterId);
                if (recipient?.CharacterId == member.CharacterId && recipient.GetInt("fleetid") == fleetId)
                    recipient.SendNotification("OnFleetStateChange", "charid", tags);
            }
        });
        return None;
    }

    /// <summary><c>CmdGotoBookmark(bookmarkID)</c>: approach its live item or saved point.</summary>
    [Method("CmdGotoBookmark")]
    public async ValueTask<PyValue> CmdGotoBookmark(ServiceCall call)
    {
        if (!_binding.Owns(call))
            return None;

        var bookmarkId = call.Arg(0) switch
        {
            PyInt value => value.Value,
            PyLong value => value.Value,
            _ => 0L,
        };
        if (bookmarkId <= 0 || BookmarkTargetForCharacter is not { } resolve
            || await resolve(call, bookmarkId, call.Cancellation) is not { } bookmark
            || bookmark.SolarSystemId != space.SolarSystemOf(call.Session))
        {
            throw Eve.Services.MachoErrors.ThrowUserError("BookmarkNotAvailable");
        }

        var itemId = bookmark.ItemId.GetValueOrDefault();
        double[] args;
        if (bookmark is { X: double x, Y: double y, Z: double z }
            && double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
        {
            args = itemId > 0 ? [itemId, x, y, z] : [x, y, z];
        }
        else if (itemId > 0)
        {
            args = [itemId];
        }
        else
        {
            throw Eve.Services.MachoErrors.ThrowUserError("BookmarkNotAvailable");
        }
        await space.QueueCommandAsync(call.Session, SimCommands.ApproachBookmark, call.Cancellation, args);
        return None;
    }

    /// <summary><c>CmdOrbit(targetID, distance)</c>: circle a body <c>distance</c> metres off it.</summary>
    [Method("CmdOrbit")]
    public async ValueTask<PyValue> CmdOrbit(ServiceCall call)
    {
        if (_binding.Owns(call) && Number(call.Arg(0)) is { } target)
        {
            await space.QueueCommandAsync(call.Session, SimCommands.Orbit, call.Cancellation, target, Number(call.Arg(1)) ?? 0);
        }
        return None;
    }

    /// <summary><c>CmdAlignTo(targetID)</c> (or <c>dstID=</c>): turn towards a body or an active bookmark and fly at it.</summary>
    [Method("CmdAlignTo")]
    public async ValueTask<PyValue> CmdAlignTo(ServiceCall call)
    {
        var target = Number(call.Arg(0)) is { } positional && positional != 0
            ? positional
            : call.Kwarg("dstID") is { } named ? Number(named) : null;
        if (!_binding.Owns(call))
        {
            return None;
        }
        if (target is > 0)
        {
            await space.QueueCommandAsync(call.Session, SimCommands.AlignTo, call.Cancellation, target.Value);
            return None;
        }

        if (call.Kwarg("bookmarkID") is not { } rawBookmarkId || Number(rawBookmarkId) is not { } bookmarkId || bookmarkId <= 0
            || BookmarkTargetForCharacter is not { } resolveBookmark
            || await resolveBookmark(call, (long)bookmarkId, call.Cancellation) is not { } bookmark
            || bookmark.SolarSystemId != space.SolarSystemOf(call.Session))
        {
            return None;
        }

        if (bookmark.ItemId is > 0)
        {
            await space.QueueCommandAsync(call.Session, SimCommands.AlignTo, call.Cancellation, bookmark.ItemId.Value);
        }
        else if (bookmark.X is { } x && bookmark.Y is { } y && bookmark.Z is { } z
            && double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z)
            && space.ShipIdOf(call.Session) is { } shipId
            && await space.PositionOfAsync(call.Session, shipId, call.Cancellation) is { } ship
            && ship.SolarSystemId == bookmark.SolarSystemId)
        {
            var dx = x - ship.X;
            var dy = y - ship.Y;
            var dz = z - ship.Z;
            var length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (double.IsFinite(length) && length > 0)
            {
                await space.QueueCommandAsync(call.Session, SimCommands.GotoDirection, call.Cancellation, dx / length, dy / length, dz / length);
            }
        }
        return None;
    }

    /// <summary>
    /// <c>CmdWarpToStuff(type, target, minRange=)</c>: resolves system bodies, bookmarks, authorized fleet characters, in-system positions,
    /// scan results, live current-system launches, epic instances, and moon-mining points. Unsupported or stale destinations produce the client's warp refusal.
    /// </summary>
    [Method("CmdWarpToStuff")]
    public async ValueTask<PyValue> CmdWarpToStuff(ServiceCall call)
    {
        if (!_binding.Owns(call))
        {
            return None;
        }

        if (space.IsInAbyssalRun(call.Session))
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(SpaceSessions.AbyssalWarpBlockedMessage)));
        var type = JsSemantics.PlainText(call.Arg(0));
        var activity = type == "externalDungeon" ? ExternalActivity(call.Arg(1)) : null;
        if (activity is null && type is not ("item" or "bookmark" or "char" or "position" or "coords" or "scan" or "launch" or "epinstance" or "moonMiningPoint" or "mercenaryDen"))
        {
            throw WarpRefusal();
        }

        var coordinateSubject = type is "position" or "coords";
        var coordinate = coordinateSubject ? Coordinates(call.Arg(1)) : null;
        var ownerOnly = false;

        var scanCode = type == "scan" ? JsSemantics.StringValue(call.Arg(1)) : null;
        var requestedTarget = coordinateSubject || scanCode is not null || activity is not null ? null : Number(call.Arg(1));
        if (coordinateSubject)
        {
            if (coordinate is not { } parsedPoint
                || !double.IsFinite(parsedPoint.X)
                || !double.IsFinite(parsedPoint.Y)
                || !double.IsFinite(parsedPoint.Z))
            {
                throw WarpRefusal();
            }
        }
        else if (scanCode is not null)
        {
            if (scanCode.Trim().Length == 0)
            {
                throw WarpRefusal();
            }
        }
        else if (activity is null && (requestedTarget is not { } targetNumber
            || !double.IsFinite(targetNumber)
            || targetNumber <= 0
            || targetNumber > long.MaxValue
            || targetNumber != Math.Truncate(targetNumber)))
        {
            throw WarpRefusal();
        }
        var targetId = requestedTarget is { } number ? (long)number : 0;
        var range = call.Kwarg("minRange") is { } named ? Number(named) ?? 0 : 0;
        if (!double.IsFinite(range) || range < 0)
        {
            throw WarpRefusal();
        }
        var fleetWarp = call.Kwarg("fleet") switch
        {
            PyBool flag => flag.Value,
            PyInt integer => integer.Value != 0,
            PyLong integer => integer.Value != 0,
            _ => false
        };
        var characterId = call.Session.CharacterId ?? call.Session.GetInt("charid") ?? 0;
        var callerShip = call.Session.GetInt("shipid");
        var callerSystem = space.SolarSystemOf(call.Session);

        FleetSnapshot? fleet = null;
        FleetMemberSnapshot? requester = null;
        if (fleetWarp || type == "char")
        {
            (fleet, requester) = await ReadWarpFleetAsync(characterId, fleetWarp, call.Cancellation);
        }

        if (coordinateSubject)
        {
            if (callerSystem is not { } systemId || coordinate is not { } position)
            {
                throw WarpRefusal();
            }
            coordinate = position with { SolarSystemId = systemId };
        }
        else if (type == "bookmark")
        {
            if (characterId <= 0 || callerSystem is not { } systemId
                || BookmarkTargetForCharacter is not { } resolveBookmark
                || await resolveBookmark(call, targetId, call.Cancellation) is not { } bookmark
                || bookmark.SolarSystemId != systemId)
            {
                throw WarpRefusal();
            }
            if (bookmark.ItemId is > 0)
            {
                targetId = bookmark.ItemId.Value;
            }
            else if (bookmark.X is { } x && bookmark.Y is { } y && bookmark.Z is { } z
                && double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
            {
                coordinate = new WarpCoordinates(systemId, x, y, z);
            }
            else
            {
                throw WarpRefusal();
            }
        }
        else if (type == "launch")
        {
            if (characterId <= 0 || callerSystem is not { } launchSystem
                || LaunchTargetForCharacter is not { } resolveLaunch
                || await resolveLaunch(characterId, targetId, launchSystem, call.Cancellation) is not { } launch
                || launch.SolarSystemId != launchSystem
                || !double.IsFinite(launch.X)
                || !double.IsFinite(launch.Y)
                || !double.IsFinite(launch.Z))
            {
                throw WarpRefusal();
            }
            coordinate = launch;
        }
        else if (activity is { } activityId)
        {
            if (callerSystem is not { } activitySystem || ExternalActivitySite is null
                || await ExternalActivitySite(call.Session, activityId, activitySystem, call.Cancellation) is not { } place)
            {
                throw WarpRefusal();
            }
            coordinate = place;
        }
        else if (type == "mercenaryDen")
        {
            // the den itself is the target; its window offers the warp to its owner only
            if (callerSystem is not { } denSystem || OwnsMercenaryDen?.Invoke(characterId, targetId, denSystem) != true)
            {
                throw WarpRefusal();
            }
        }
        else if (type is "epinstance" or "moonMiningPoint")
        {
            var resolver = type == "epinstance" ? EpicInstanceForSystem : MoonMiningPointForSystem;
            if (callerSystem is not { } destinationSystem
                || resolver is null
                || await resolver(targetId, destinationSystem, call.Cancellation) is not { } destination
                || destination.SolarSystemId != destinationSystem
                || !double.IsFinite(destination.X)
                || !double.IsFinite(destination.Y)
                || !double.IsFinite(destination.Z))
            {
                throw WarpRefusal();
            }
            coordinate = destination;
        }
        else if (type == "scan")
        {
            if (callerSystem is not { } scanSystem)
            {
                throw WarpRefusal();
            }
            var destination = space.WarpAuthority.ResolveDestination(call.Session, scanSystem,
                scanCode ?? targetId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (destination is { Position: var place, SiteId: var siteId, OwnerOnly: var privateSignature })
            {
                if (siteId is { } site)
                {
                    ownerOnly = privateSignature;
                    if (ownerOnly)
                    {
                        if (space.ProbeScans is not { } scans ||
                            !(await scans.ReadPrivateSitesAsync(scanSystem, call.Session.CharacterId ?? 0, call.Cancellation))
                                .Any(candidate => candidate.IsSignature && candidate.TargetId == site &&
                                    string.Equals(candidate.Code, scanCode?.Trim(), StringComparison.OrdinalIgnoreCase)))
                            throw WarpRefusal();
                    }
                    else
                    {
                        if (ScanSites is { } scanSites &&
                            !(await scanSites.SitesInAsync(scanSystem, call.Cancellation)).Any(candidate =>
                                candidate.TargetId == site && string.Equals(candidate.Code, scanCode?.Trim(), StringComparison.OrdinalIgnoreCase)))
                            throw WarpRefusal();
                        if (RestoreScanSiteContainersAsync is { } restore)
                            await restore(scanSystem, site, call.Cancellation);
                    }
                }
                coordinate = new WarpCoordinates(scanSystem, place[0], place[1], place[2]);
            }
            else if (AnomalyWarpForSystem is { } resolveAnomaly
                && await resolveAnomaly(scanSystem, targetId, scanCode, call.Cancellation) is { } anomaly
                && anomaly.SolarSystemId == scanSystem)
            {
                coordinate = anomaly;
            }
            else if (AnomalyEntranceForSystem is { } resolveEntrance
                && await resolveEntrance(scanSystem, targetId, scanCode, call.Cancellation) is { } entrance)
            {
                targetId = entrance.ItemId ?? targetId;
                coordinate = entrance.Point;
            }
            else if (space.ProbeScans is { } missionScans &&
                (await missionScans.ReadPrivateSitesAsync(scanSystem, call.Session.CharacterId ?? 0, call.Cancellation))
                    .FirstOrDefault(site => !site.IsSignature && (scanCode is null ? site.TargetId == targetId
                        : string.Equals(site.Code, scanCode.Trim(), StringComparison.OrdinalIgnoreCase)))
                    is { Position: [var x, var y, var z] })
            {
                coordinate = new WarpCoordinates(scanSystem, x, y, z);
                ownerOnly = true;
            }
            else
            {
                throw WarpRefusal();
            }
        }
        else if (type == "item" && callerSystem is { } itemSystem && AnomalyWarpForSystem is { } resolveAnomalyItem
            && await resolveAnomalyItem(itemSystem, targetId, null, call.Cancellation) is { } anomalyItem
            && anomalyItem.SolarSystemId == itemSystem)
        {
            // The overlay's site ID names content, even when there is no ball with that ID in the scene.
            coordinate = anomalyItem;
        }
        else if (type == "item" && callerSystem is { } entranceSystem && AnomalyEntranceForSystem is { } resolveEntranceItem
            && await resolveEntranceItem(entranceSystem, targetId, null, call.Cancellation) is { } entranceItem)
        {
            targetId = entranceItem.ItemId ?? targetId;
            coordinate = entranceItem.Point;
        }
        else if (type == "char")
        {
            var targetCharacterId = targetId;
            if (sessionForCharacter?.Invoke(targetCharacterId) is { } abyssalTarget && space.IsInAbyssalRun(abyssalTarget))
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(SpaceSessions.AbyssalFleetWarpBlockedMessage)));
            if (fleet is null || fleet.Members.All(member => member.CharacterId != targetCharacterId)
                || sessionForCharacter?.Invoke(targetCharacterId) is not { } targetSession
                || targetSession.CharacterId != targetCharacterId
                || callerSystem is not { } targetSystem
                || space.SolarSystemOf(targetSession) != targetSystem
                || space.ShipIdOf(targetSession) is not { } targetShipId)
            {
                throw WarpRefusal();
            }
            targetId = targetShipId;
        }

        if (call.Session.GetInt("shipid") != callerShip || space.SolarSystemOf(call.Session) != callerSystem)
            throw WarpRefusal();
        if (!fleetWarp || ownerOnly)
        {
            return coordinate is { } destinationPoint
                ? await space.WarpToPointAsync(call.Session, destinationPoint.X, destinationPoint.Y, destinationPoint.Z, range, call.Cancellation)
                : await space.WarpAsync(call.Session, targetId, range, call.Cancellation);
        }
        if (fleet is null || requester is null) throw WarpRefusal();
        return await WarpFleetAsync(call.Session, fleet, requester, callerSystem, targetId, coordinate, range,
            call.Kwarg("fleetFormationSettings"), call.Cancellation);
    }

    private async Task<(FleetSnapshot, FleetMemberSnapshot)> ReadWarpFleetAsync(long characterId, bool command, CancellationToken token)
    {
        if (fleetStore is null || characterId <= 0 ||
            await fleetStore.FleetIdForCharacterAsync(characterId, token) is not { } fleetId ||
            await fleetStore.SnapshotAsync(fleetId, token) is not { } fleet ||
            fleet.Members.FirstOrDefault(member => member.CharacterId == characterId) is not { } requester ||
            (command && requester.Role is not (FleetStore.Leader or FleetStore.WingCommander or FleetStore.SquadCommander)))
            throw WarpRefusal();
        return (fleet, requester);
    }

    public async ValueTask WarpFleetToLocationAsync(ClientSession commander, int systemId, long itemId,
        WarpCoordinates? coordinate, double range, PyValue formation, CancellationToken token)
    {
        if (space.IsInAbyssalRun(commander))
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(SpaceSessions.AbyssalWarpBlockedMessage)));
        var (fleet, requester) = await ReadWarpFleetAsync(commander.CharacterId ?? commander.GetInt("charid") ?? 0, true, token);
        if (space.SolarSystemOf(commander) != systemId) return;
        await WarpFleetAsync(commander, fleet, requester, systemId, itemId, coordinate, range, formation, token);
    }

    private async ValueTask<PyValue> WarpFleetAsync(ClientSession commander, FleetSnapshot fleet, FleetMemberSnapshot requester,
        int? callerSystem, long targetId, WarpCoordinates? coordinate, double range, PyValue? formationValue,
        CancellationToken token)
    {
        var characterId = requester.CharacterId;
        if (sessionForCharacter is null || callerSystem is not { } warpSystem)
        {
            throw WarpRefusal();
        }

        var scopedMembers = fleet.Members.Where(member => requester.Role switch
        {
            FleetStore.Leader => true,
            FleetStore.WingCommander => member.WingId == requester.WingId,
            FleetStore.SquadCommander => member.WingId == requester.WingId && member.SquadId == requester.SquadId,
            _ => false
        });
        if (!scopedMembers.Any(member => member.CharacterId == characterId))
        {
            throw WarpRefusal();
        }

        var settings = FleetWarpFormation.Parse(formationValue);
        var recipients = scopedMembers
            .Where(member => member.CharacterId == characterId || member.AcceptsFleetWarp)
            .Select(member => (
                Member: member,
                Session: member.CharacterId == characterId ? commander : sessionForCharacter(member.CharacterId)))
            .Where(recipient => recipient.Session is { } session && space.SolarSystemOf(session) == warpSystem &&
                (settings is null || recipient.Member.CharacterId == characterId || !space.IsWarping(session)))
            .OrderBy(recipient => recipient.Member.CharacterId == characterId ? 0 : 1)
            .ToArray();

        if (formationValue is not null && formationValue != PyNone.Instance && settings is null)
        {
            throw WarpRefusal();
        }
        if (settings is { } requestedFormation)
        {
            var formationSkillLevel = 0;
            var distanceSkillLevel = 0;
            if (requestedFormation.Type != 0 && FormationSkillLevels is { } readSkills)
            {
                var formationSkill = FleetWarpFormation.FormationSkillTypeId;
                var distanceSkill = FleetWarpFormation.FormationDistanceSkillTypeId;
                var skills = await readSkills([characterId],
                    requestedFormation.Type is >= 1 and <= 4 ? [formationSkill, distanceSkill] : [formationSkill], token);
                formationSkillLevel = skills.GetValueOrDefault((characterId, formationSkill));
                distanceSkillLevel = skills.GetValueOrDefault((characterId, distanceSkill));
            }
            if (!FleetWarpFormation.Available(requestedFormation, formationSkillLevel, distanceSkillLevel))
            {
                throw WarpRefusal();
            }
        }
        Dictionary<long, WarpCoordinates> formationDestinations = [];
        if (settings is { } formation)
        {
            var commanderShip = space.ShipIdOf(commander);
            if (commanderShip is not { } commanderShipId
                || await space.PositionOfAsync(commander, commanderShipId, token) is not { } commanderStart)
            {
                throw WarpRefusal();
            }
            var landingPoint = coordinate is { } requestedPoint
                ? FleetWarpFormation.LandingPoint(requestedPoint, commanderStart, range)
                : await space.WarpTargetPointAsync(commander, targetId, range, token);
            if (landingPoint is not { } landing)
            {
                throw WarpRefusal();
            }

            Dictionary<long, WarpCoordinates> starts = [];
            if (formation.Type == 5)
            {
                foreach (var recipient in recipients.Where(item => item.Member.CharacterId != characterId))
                {
                    if (recipient.Session is not { } memberSession
                        || space.ShipIdOf(memberSession) is not { } shipId
                        || await space.PositionOfAsync(memberSession, shipId, token) is not { } memberStart)
                    {
                        continue;
                    }
                    starts[recipient.Member.CharacterId] = memberStart;
                }
            }

            var followerCount = recipients.Count(item => item.Member.CharacterId != characterId);
            var followerIndex = 0;
            foreach (var recipient in recipients.Where(item => item.Member.CharacterId != characterId))
            {
                starts.TryGetValue(recipient.Member.CharacterId, out var memberStart);
                if (FleetWarpFormation.Destination(
                    formation,
                    followerIndex++,
                    followerCount,
                    commanderStart,
                    landing,
                    starts.ContainsKey(recipient.Member.CharacterId) ? memberStart : null) is { } destination)
                {
                    formationDestinations[recipient.Member.CharacterId] = destination;
                }
            }
        }

        MachoWrappedException? requesterRefusal = null;
        foreach (var recipient in recipients)
        {
            if (recipient.Session is not { } session)
            {
                continue;
            }
            try
            {
                bool accepted;
                if (recipient.Member.CharacterId != characterId
                    && settings is not null)
                {
                    if (!formationDestinations.TryGetValue(recipient.Member.CharacterId, out var destination))
                    {
                        continue;
                    }
                    accepted = await space.TryWarpToPointAsync(session, destination.X, destination.Y, destination.Z, 0, token);
                }
                else if (coordinate is { } fleetPoint)
                {
                    accepted = await space.TryWarpToPointAsync(session, fleetPoint.X, fleetPoint.Y, fleetPoint.Z, range, token);
                }
                else
                {
                    accepted = await space.TryWarpAsync(session, targetId, range, token);
                }
                if (accepted && recipient.Member.CharacterId != characterId)
                {
                    List<System.Collections.Generic.KeyValuePair<PyValue, PyValue>> warpInfo =
                    [
                        new(new PyStr("leader"), Py.Tuple(new PyInt(2), new PyLong(characterId)))
                    ];
                    if (targetId > 0)
                        warpInfo.Add(new(new PyStr("celestialID"), new PyLong(targetId)));
                    session.SendNotification("OnRemoteMessage", "clientID", new PyStr("FleetWarp"), new PyDict(warpInfo));
                }
            }
            catch (MachoWrappedException error) when (recipient.Member.CharacterId == characterId)
            {
                requesterRefusal = error;
            }
            catch (MachoWrappedException)
            {
                // A single member's warp refusal must not stop the rest of the command scope.
            }
        }
        if (requesterRefusal is not null)
        {
            throw requesterRefusal;
        }
        return None;
    }

    private static MachoWrappedException WarpRefusal() =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("You cannot warp there right now.")));

    /// <summary>Autopilot requests a 10 km arrival and approaches if that warp is too short.</summary>
    [Method("CmdWarpToStuffAutopilot")]
    public async ValueTask<PyValue> CmdWarpToStuffAutopilot(ServiceCall call)
    {
        if (!_binding.Owns(call))
        {
            return None;
        }
        var target = Number(call.Arg(0)) ?? 0;
        return await space.AutopilotWarpAsync(call.Session, (long)target, call.Cancellation);
    }

    /// <summary>
    /// <c>CmdStargateJump(fromGate, toGate, shipID)</c>: go into a stargate. The client ignores the reply and learns of the session change separately.
    /// </summary>
    [Method("CmdStargateJump")]
    public async ValueTask<PyValue> CmdStargateJump(ServiceCall call)
    {
        if (!_binding.Owns(call) || Number(call.Arg(0)) is not { } gate)
            return None;
        await space.JumpAsync(call.Session, (long)gate, (long)(Number(call.Arg(1)) ?? 0), (long)(Number(call.Arg(2)) ?? 0), call.BoundObjectId, call.Cancellation);
        return None;
    }

    /// <summary>
    /// <c>CmdJumpToFleetModuleBeacon(charID, beaconID, solarsystemID)</c>: the jump drive to the cynosural field a fleet member lit (the beacon is the field, and
    /// its lighter is the character). The answer is the bound object and the time the ship can be used from again.
    /// </summary>
    [Method("CmdJumpToFleetModuleBeacon")]
    public async ValueTask<PyValue> CmdJumpToFleetModuleBeacon(ServiceCall call) =>
        _binding.Owns(call) && space.JumpDrive is { } drive && Number(call.Arg(0)) is { } lighter && Number(call.Arg(1)) is { } beacon && Number(call.Arg(2)) is { } system
            ? await drive.JumpToFieldAsync(call.Session, (long)beacon, (long)lighter, (int)system, call.BoundObjectId, call.Cancellation)
            : None;

    /// <summary>
    /// <c>CmdJumpToFleetDeployableBeacon(deployableID, solarsystemID, beaconID)</c>: the jump drive to a cynosural field of the fleet by its deployable id.
    /// </summary>
    [Method("CmdJumpToFleetDeployableBeacon")]
    public async ValueTask<PyValue> CmdJumpToFleetDeployableBeacon(ServiceCall call) =>
        _binding.Owns(call) && space.JumpDrive is { } drive && Number(call.Arg(0)) is { } field && Number(call.Arg(1)) is { } system
            ? await drive.JumpToFieldAsync(call.Session, (long)field, 0, (int)system, call.BoundObjectId, call.Cancellation)
            : None;

    /// <summary>
    /// <c>CmdBridgeToFleetModuleBeacon(charID, beaconID, solarsystemID)</c>: the bridging ship opens a jump bridge to the cynosural field a fleet member lit (the
    /// beacon is the field). The client does not read an answer, so none is given.
    /// </summary>
    [Method("CmdBridgeToFleetModuleBeacon")]
    public async ValueTask<PyValue> CmdBridgeToFleetModuleBeacon(ServiceCall call)
    {
        if (_binding.Owns(call) && space.Bridges is { } bridges && Number(call.Arg(1)) is { } beacon && Number(call.Arg(2)) is { } system)
        {
            await bridges.OpenAsync(call.Session, (long)beacon, (int)system, call.Cancellation);
        }
        return None;
    }

    /// <summary>
    /// <c>CmdBridgeToFleetDeployableBeacon(deployableID, solarsystemID, beaconID)</c>: the bridging ship opens a jump bridge to the field of that deployable id.
    /// </summary>
    [Method("CmdBridgeToFleetDeployableBeacon")]
    public async ValueTask<PyValue> CmdBridgeToFleetDeployableBeacon(ServiceCall call)
    {
        if (_binding.Owns(call) && space.Bridges is { } bridges && Number(call.Arg(0)) is { } field && Number(call.Arg(1)) is { } system)
        {
            await bridges.OpenAsync(call.Session, (long)field, (int)system, call.Cancellation);
        }
        return None;
    }

    /// <summary>
    /// <c>CmdGroupJumpToFleetModuleBeacon(charID, beaconID, solarsystemID)</c>: the anchor makes a conduit jump to the cynosural field a fleet member lit,
    /// and the fleet ships in its 10 km go with it.
    /// </summary>
    [Method("CmdGroupJumpToFleetModuleBeacon")]
    public async ValueTask<PyValue> CmdGroupJumpToFleetModuleBeacon(ServiceCall call) =>
        _binding.Owns(call) && space.Conduits is { } conduits && Number(call.Arg(0)) is { } lighter && Number(call.Arg(1)) is { } beacon && Number(call.Arg(2)) is { } system
            ? await conduits.GroupJumpAsync(call.Session, (long)beacon, (int)system, call.BoundObjectId, call.Cancellation, (long)lighter)
            : None;

    /// <summary>
    /// <c>CmdGroupJumpToFleetDeployableBeacon(deployableID, solarsystemID, beaconID)</c>: the conduit jump to the field of that deployable id.
    /// </summary>
    [Method("CmdGroupJumpToFleetDeployableBeacon")]
    public async ValueTask<PyValue> CmdGroupJumpToFleetDeployableBeacon(ServiceCall call) =>
        _binding.Owns(call) && space.Conduits is { } conduits && Number(call.Arg(0)) is { } field && Number(call.Arg(1)) is { } system
            ? await conduits.GroupJumpAsync(call.Session, (long)field, (int)system, call.BoundObjectId, call.Cancellation)
            : None;

    /// <summary>
    /// <c>CmdJumpThroughFleet(otherCharID, otherShipID, beaconID, solarsystemID)</c>: the session's ship passes through the bridge of the ship
    /// <c>otherShipID</c> to the field <c>beaconID</c> in <c>solarsystemID</c>.
    /// </summary>
    [Method("CmdJumpThroughFleet")]
    public async ValueTask<PyValue> CmdJumpThroughFleet(ServiceCall call) =>
        _binding.Owns(call) && space.Bridges is { } bridges && Number(call.Arg(1)) is { } bridgeShip && Number(call.Arg(2)) is { } beacon && Number(call.Arg(3)) is { } system
            ? await bridges.JumpThroughAsync(call.Session, (long)bridgeShip, (long)beacon, (int)system, call.BoundObjectId, call.Cancellation)
            : None;

    public Func<ClientSession, int, long, bool, CancellationToken, Task>? SetStructureSelfDestructAsync { get; set; }

    [Method("CmdSelfDestructStructure")]
    public ValueTask<PyValue> CmdSelfDestructStructure(ServiceCall call) => ChangeStructureSelfDestructAsync(call, abort: false);

    [Method("CmdAbortSelfDestructStructure")]
    public ValueTask<PyValue> CmdAbortSelfDestructStructure(ServiceCall call) => ChangeStructureSelfDestructAsync(call, abort: true);

    private async ValueTask<PyValue> ChangeStructureSelfDestructAsync(ServiceCall call, bool abort)
    {
        if (!_binding.Owns(call) ||
            (call.Session.GetInt("solarsystemid2") ?? call.Session.GetInt("solarsystemid")) is not (> 0 and <= int.MaxValue and var systemId) ||
            !space.IsInPublicSystem(call.Session, systemId) ||
            TransferId(call.Arg(0)) is not (> 0 and var itemId))
            return None;

        var change = SetStructureSelfDestructAsync
            ?? throw new InvalidOperationException("Structure self-destruct is not configured.");
        await change(call.Session, (int)systemId, itemId, abort, call.Cancellation);
        return None;
    }

    public Func<ClientSession, int, long, long, long, CancellationToken, Task>? TransferCorpAssetOwnershipAsync { get; set; }

    [Method("CmdTransferCorpAssetOwnership")]
    public async ValueTask<PyValue> CmdTransferCorpAssetOwnership(ServiceCall call)
    {
        if (!_binding.Owns(call)
            || (call.Session.GetInt("solarsystemid2") ?? call.Session.GetInt("solarsystemid")) is not (> 0 and <= int.MaxValue and var systemId)
            || !space.IsInPublicSystem(call.Session, systemId)
            || TransferId(call.Arg(0)) is not (> 0 and var itemId)
            || TransferId(call.Arg(1)) is not (> 0 and var oldOwnerId)
            || TransferId(call.Arg(2)) is not (> 0 and var newOwnerId)
            || oldOwnerId == newOwnerId)
            return None;

        var transfer = TransferCorpAssetOwnershipAsync
            ?? throw new InvalidOperationException("Corporation asset transfer is not configured.");
        await transfer(call.Session, (int)systemId, itemId, oldOwnerId, newOwnerId, call.Cancellation);
        return None;
    }

    private static long? TransferId(PyValue value) => value switch
    {
        PyInt small => small.Value,
        PyLong large when large.Value >= long.MinValue && large.Value <= long.MaxValue => (long)large.Value,
        _ => null,
    };

    /// <summary>The client abandons loot rights for one or more wrecks; their contents stay in place.</summary>
    [Method("CmdAbandonLoot")]
    public async ValueTask<PyValue> CmdAbandonLoot(ServiceCall call)
    {
        if (!_binding.Owns(call))
            return None;
        var containers = SpaceContainers ?? throw new InvalidOperationException("Space container custody is not configured.");
        await containers.AbandonLootAsync(call.Session, SpaceDrones.IdsOf(call.Arg(0)), call.Cancellation);
        return None;
    }

    /// <summary>
    /// <c>CmdDock(stationID, shipID)</c>: dock at a station. The client learns of the session change separately.
    /// </summary>
    [Method("CmdDock")]
    public async ValueTask<PyValue> CmdDock(ServiceCall call)
    {
        if (_binding.Owns(call) && Number(call.Arg(0)) is { } station)
        {
            return await space.DockAsync(call.Session, (long)station, call.Cancellation);
        }
        return None;
    }
}
