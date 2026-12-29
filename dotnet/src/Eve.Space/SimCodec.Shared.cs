using System.Buffers.Binary;
using System.Text;

namespace Eve.Space;

public static partial class SimCodec
{
    private static bool ValidGhostCondition(SimCondition condition) =>
        condition.Damage is >= 0 and <= 1 && condition.ArmorDamage is >= 0 and <= 1 &&
        condition.ShieldCharge is >= 0 and <= 1 && condition.Charge is >= 0 and <= 1;

    private static bool IsPublicMoveId(string? value) => value is { Length: 36 } &&
        value.Select((c, i) => i is 8 or 13 or 18 or 23 ? c == '-' : char.IsAsciiHexDigit(c)).All(valid => valid);

    private static bool ValidCutoffIdentity(ulong id, SimSceneKey scene, long match, long generation, long start, long deadline) => id != 0 && scene.IsValid && scene.InstanceId == 0 && match > 0 && generation > 0 && start > 0 && deadline > start;
    private static bool ValidCutoffStatus(SimTournamentCutoffStatus status, string error) => (byte)status <= 3 && error is not null && ((status == SimTournamentCutoffStatus.Error) == (error.Length > 0));
    private static bool ValidCutoffRoster(IReadOnlyList<SimTournamentCutoffPilot> roster) => roster is { Count: > 0 and <= 256 } && roster.All(p => p.CharacterId > 0 && p.ShipId > 0) && roster.Select(p => p.CharacterId).Distinct().Count() == roster.Count && roster.Select(p => p.ShipId).Distinct().Count() == roster.Count;
    private static bool ValidCutoffEvidence(SimTournamentCutoffStatus status, IReadOnlyList<SimTournamentCutoffItem> items) => items is not null && items.Count <= 256 && ((status == SimTournamentCutoffStatus.Ready) == (items.Count > 0)) && items.All(p => p.CharacterId > 0 && p.ShipId > 0 && (byte)p.Evidence <= 2) && items.Select(p => p.CharacterId).Distinct().Count() == items.Count && items.Select(p => p.ShipId).Distinct().Count() == items.Count;

    private static class Kind
    {
        public const byte Hello = 1;
        public const byte HelloAck = 2;
        public const byte Enter = 3;
        public const byte Leave = 4;
        public const byte Bind = 5;
        public const byte UpdateState = 6;
        public const byte Command = 7;
        public const byte ShipChanged = 8;
        public const byte CrimewatchFlagActive = 140;
        public const byte EmpireSentryOffense = 161;
        /// <summary>The simulation confirms an active offensive module effect (protocol 97).</summary>
        public const byte ModuleActivityRefresh = 162;
        public const byte Notify = 9;
        public const byte ServiceNotify = 125;
        public const byte GetSceneBody = 126;
        public const byte GetSceneBodyReply = 127;
        public const byte GetDeploymentBalls = 166;
        public const byte GetDeploymentBallsReply = 167;
        public const byte PlaceBattery = 168;
        public const byte BatteryPlaced = 169;
        public const byte BatteryTarget = 170;
        public const byte BatteryTargets = 171;
        public const byte SentryShotRequest = 172;
        public const byte SentryShotAuthorization = 173;
        /// <summary>Starts or stops a battery's fire at a target it holds (protocol 104).</summary>
        public const byte BatteryFire = 190;
        /// <summary>The answer to <see cref="BatteryFire"/> (protocol 104).</summary>
        public const byte BatteryFired = 191;
        /// <summary>Protocol 103: the host puts an online POS control tower's force field in its system's scene.</summary>
        public const byte PlaceForceField = 180;
        /// <summary>The answer to <see cref="PlaceForceField"/>: an empty reason means the field is in the scene.</summary>
        public const byte ForceFieldPlaced = 181;
        /// <summary>The host takes a tower's force field out of its system's scene.</summary>
        public const byte RemoveForceField = 182;
        /// <summary>The answer to <see cref="RemoveForceField"/>: an empty reason means the field was taken out.</summary>
        public const byte ForceFieldRemoved = 183;
        /// <summary>Protocol 103: the host sets who a tower's force field admits by corporation and alliance. No answer.</summary>
        public const byte SetForceFieldAccess = 184;
        /// <summary>Protocol 103: the host says whether a pilot's ship password matches a tower's. No answer.</summary>
        public const byte ShipForceFieldPassword = 185;
        /// <summary>Protocol 106: the host sets a tower's sentry policy (thresholds, war, high-security gate, owner). No answer.</summary>
        public const byte SentryPolicy = 192;
        /// <summary>Protocol 106: the host binds a battery to a tower's sentry policy (tower 0 unbinds it). No answer.</summary>
        public const byte SentryBattery = 193;
        /// <summary>Protocol 106: what the host knows of a pilot's ship toward a tower's policy (ship 0 forgets the tower's pilots). No answer.</summary>
        public const byte SentryPilot = 194;
        public const byte RemoveSpawnedShip = 195;
        public const byte RemoveSpawnedShipReply = 196;
        /// <summary>The simulation says a pilot's ship harmonic changed: the admitted tower it is inside, or -1 (protocol 105).</summary>
        public const byte ShipForceFieldHarmonic = 186;
        public const byte EnsureTournamentBeacon = 128;
        public const byte EnsureTournamentBeaconReply = 129;
        public const byte RemoveTournamentBeacon = 130;
        public const byte RemoveTournamentBeaconReply = 131;
        public const byte QueryTournamentWreck = 132;
        public const byte QueryTournamentWreckReply = 133;
        public const byte RemoveTournamentWreck = 134;
        public const byte RemoveTournamentWreckReply = 135;
        public const byte MovePublicParticipant = 136;
        public const byte MovePublicParticipantReply = 137;
        public const byte EnterPublicParticipant = 138;
        public const byte EnterPublicParticipantReply = 139;
        public const byte GetVisibleShips = 197;
        public const byte TractorWreck = 201;
        public const byte GetVisibleShipsReply = 198;
        public const byte RegisterTournamentCutoff = 142;
        public const byte RegisterTournamentCutoffReply = 143;
        public const byte ReadTournamentCutoff = 144;
        public const byte ReadTournamentCutoffReply = 145;
        public const byte ReleaseTournamentCutoff = 146;
        public const byte ReleaseTournamentCutoffReply = 147;
        public const byte RemoveUnpilotedShip = 156;
        public const byte RemoveUnpilotedShipReply = 157;
        public const byte UpsertMoonChunk = 158;
        public const byte RemoveMoonChunk = 159;
        public const byte SetStructureMoonMiningState = 160;
        public const byte Docked = 10;
        public const byte Refused = 11;
        public const byte Accepted = 12;
        public const byte EnterReply = 13;
        public const byte Approaching = 14;
        public const byte Jumping = 15;
        public const byte Jumped = 16;
        public const byte Targets = 17;
        public const byte TargetRefused = 18;
        public const byte Activate = 19;
        public const byte Condition = 20;
        public const byte Destroyed = 21;
        public const byte Spawn = 22;
        public const byte SpawnReply = 23;
        public const byte LaunchDrone = 36;
        public const byte DroneCommand = 37;
        public const byte DroneResults = 38;
        public const byte DroneScooped = 39;
        public const byte DroneReleased = 40;
        public const byte HeatProfile = 41;
        public const byte ModuleOverheat = 42;
        public const byte ModuleOffline = 43;
        public const byte RackOverheat = 44;
        public const byte GhostExplosion = 200;
        public const byte DetonateGhostSite = 202;
        public const byte DetonateGhostSiteReply = 203;
        public const byte IncursionPenalty = 199;
        public const byte Destroy = 24;
        public const byte Respawn = 25;
        public const byte PlaceWreck = 26;
        public const byte ChargeSpent = 27;
        public const byte PlaceContainer = 28;
        public const byte ContainerPlaced = 29;
        public const byte ChangeWreck = 30;
        public const byte RemoveWreck = 31;
        public const byte Measured = 32;
        public const byte AdjustCharge = 33;
        public const byte ChargeAdjusted = 34;
        public const byte Arrived = 35;
        /// <summary>The ship has left warp and can take movement orders during its coast (protocol 100).</summary>
        public const byte WarpExited = 165;
        public const byte PlaceAsteroid = 45;
        public const byte DroneWorkCycle = 46;
        public const byte DroneWorkResult = 47;
        public const byte RemoteRepairCycle = 48;
        public const byte RemoteRepairCycleResult = 49;
        public const byte Position = 50;
        public const byte ModuleWorkCycle = 51;
        public const byte ModuleWorkResult = 52;
        public const byte ModuleEnded = 53;
        public const byte LaunchFighter = 54;
        public const byte FighterOrder = 55;
        public const byte FighterResults = 56;
        public const byte FighterLanded = 57;
        public const byte FighterReleased = 58;
        public const byte FighterGotoPoint = 59;
        public const byte FighterSize = 60;

/// <summary>Protocol 38 (FP-C4b, FP-C5): a refresh of a running effect (host to simulation).</summary>
public const byte UpdateEffect = 61;

        /// <summary>The timed buffs of a ship of this session (protocol 43, track C6), host to simulation.</summary>
        public const byte BuffState = 62;
        public const byte Deployed = 63;
        public const byte RemoveDeployed = 64;
        public const byte PlaceProbe = 65;
        public const byte RemoveProbe = 66;
        public const byte PlaceDisruptor = 68;
        public const byte SetDisruptorActive = 69;
        public const byte PlaceAnalysisBeacon = 78;
        public const byte SetAnalysisBeaconState = 79;
        public const byte SetSlimField = 95;
        public const byte PlaceCapturePoint = 96;
        public const byte PlaceBattlefieldScoreboard = 97;
        public const byte PlaceInhibitor = 70;
        public const byte ScanTargets = 71;
        public const byte DirectionalTargets = 72;
        public const byte PlaceCynoBeacon = 73;
        /// <summary>The host puts an Upwell structure in space with its slim state (protocol 59).</summary>
        public const byte PlaceStructure = 74;
        /// <summary>The host takes a structure out of space (protocol 59).</summary>
        public const byte RemoveStructure = 75;
        /// <summary>The host changes a structure's slim state (protocol 59).</summary>
        public const byte SetStructureState = 76;
        /// <summary>The simulation says a hit emptied a layer of a structure or paused its repair (simulation to host, protocol 60).</summary>
        public const byte StructureDamaged = 77;
        public const byte TetherPolicy = 80;
        public const byte TetherChanged = 81;
        public const byte ControlStructure = 84;
        public const byte PlaceWormhole = 82;
        public const byte RemoveWormhole = 83;

/// <summary>Protocol 46 (FP-C7): an ECM burst reached ships; the ship that ran it and each ship reached, with whether its roll jammed it (simulation to host).</summary>
        public const byte EcmBurst = 67;
        public const byte StructureDamageCandidatesRequest = 85;
        public const byte StructureDamageCandidatesResult = 86;
        public const byte RemoveCynoBeacon = 87;
        public const byte SimDamageableEntityUpserted = 88;
        public const byte SimDamageableEntityRemoved = 89;
        public const byte PlaceObservatory = 90;
        public const byte RemoteDecloakPing = 91;
        public const byte PlaceControlTower = 92;
        public const byte PlaceDeadspacePocket = 93;
        public const byte PlaceAccelerationGate = 94;
        public const byte EnsureAbyssalScene = 98;
        public const byte EnsureAbyssalSceneReply = 99;
        public const byte MoveAbyssalParticipant = 100;
        public const byte MoveAbyssalParticipantReply = 101;
        public const byte RebindAbyssalSession = 102;
        public const byte RebindAbyssalSessionReply = 103;
        public const byte RemoveAbyssalScene = 104;
        public const byte RemoveAbyssalSceneReply = 105;
        public const byte EnsureAbyssalTracePublished = 106;
        public const byte EnsureAbyssalTracePublishedReply = 107;
        public const byte RemoveAbyssalTrace = 108;
        public const byte RemoveAbyssalTraceReply = 109;
        public const byte RemoveAbyssalParticipant = 110;
        public const byte RemoveAbyssalParticipantReply = 111;
        /// <summary>The simulation reports smartbomb victims to the Host for Crimewatch (protocol 98).</summary>
        public const byte SmartbombHit = 164;
        public const byte GetAbyssalParticipantPose = 112;
        public const byte GetAbyssalParticipantPoseReply = 113;
        public const byte EnsureAirObject = 252;
        public const byte EnsureAbyssalSceneObject = 114;
        public const byte EnsureAbyssalSceneObjectReply = 115;
        public const byte EnsureAbyssalRewardCache = 116;
        public const byte EnsureAbyssalRewardCacheReply = 117;
        public const byte EnsureAbyssalLootContainer = 118;
        public const byte EnsureAbyssalLootContainerReply = 119;
        public const byte EnsureAbyssalEnvironmentObject = 120;
        public const byte EnsureAbyssalEnvironmentObjectReply = 121;
        public const byte AbyssalFieldMembership = 122;
        public const byte RefreshAbyssalNpc = 123;
        public const byte RefreshAbyssalNpcReply = 124;
    }

    private const int MaxStructureDamageCandidates = 4096;
    private const int MaxAbyssalModifiers = 256;
    private const int MaxAbyssalFields = 64;
    private const int MaxAbyssalBoundaryPoints = 64;
    private const byte StructureFieldPartitionExtensionVersion = 1;

    private static bool IsVector(IReadOnlyList<double> vector) =>
        vector.Count == 3 && vector.All(double.IsFinite);

    /// <summary>What a battery placement carries that the link can read: finite numbers only (protocol 102; the simulation refuses what it cannot use).</summary>
    private static bool ValidBatteryPlacement(IReadOnlyList<double> position, double radius, double scanResolution, double maxTargetRange) =>
        position.Count == 3 && position.All(double.IsFinite) && double.IsFinite(radius) && double.IsFinite(scanResolution) &&
        double.IsFinite(maxTargetRange);

    /// <summary>What a force field placement carries that the link can read: finite numbers only (protocol 104; the simulation refuses a radius it cannot use).</summary>
    private static bool ValidForceFieldPlacement(IReadOnlyList<double> position, double radius) =>
        position.Count == 3 && position.All(double.IsFinite) && double.IsFinite(radius);

    private static bool ValidDeploymentBalls(IReadOnlyList<SimDeploymentBall> balls) =>
        balls is not null && balls.Count <= 8192 && balls.All(ball => ball.ItemId > 0 && ball.TypeId > 0 && IsVector(ball.Position) &&
            double.IsFinite(ball.Radius) && ball.Radius >= 0 && (!ball.IsWarpInPoint || ball.Radius == 0));

    private static bool IsSceneKey(SimSceneKey scene) => scene.IsValid;

    private static bool IsTournamentBeacon(SimEnsureTournamentBeacon m) =>
        m.RequestId > 0 && m.Scene.IsValid && m.Scene.InstanceId == 0 && m.ItemId > 0 && m.TypeId > 0 &&
        m.GroupId > 0 && m.CategoryId > 0 && m.OwnerId > 0 && m.GraphicId > 0 && !string.IsNullOrEmpty(m.Name) &&
        System.Text.Encoding.UTF8.GetByteCount(m.Name) <= ushort.MaxValue && IsVector(m.Position) &&
        double.IsFinite(m.Radius) && m.Radius > 0 && float.IsFinite((float)m.Radius) && (float)m.Radius != 0;

    private static bool IsAbyssalSceneSpec(SimAbyssalSceneSpec spec)
    {
        if (!spec.Scene.IsValid || spec.Scene.InstanceId <= 0 || spec.ExpiryFileTime <= 0 ||
            !IsVector(spec.Boundary.Center) || !double.IsFinite(spec.Boundary.RadiusMeters) || spec.Boundary.RadiusMeters <= 0 ||
            spec.Boundary.TickIntervalMs <= 0 || spec.Boundary.TerminalExposureMs <= 0 ||
            spec.Boundary.DamageCurve.Count is < 1 or > MaxAbyssalBoundaryPoints ||
            spec.Environment.GlobalModifiers.Count > MaxAbyssalModifiers || spec.Environment.Fields.Count > MaxAbyssalFields)
        {
            return false;
        }

        static bool ValidModifiers(IReadOnlyList<SimAbyssalAttributeModifier> modifiers) =>
            modifiers.Count <= MaxAbyssalModifiers && modifiers.All(modifier =>
                modifier.AttributeId > 0 && Enum.IsDefined(modifier.Operation) && double.IsFinite(modifier.Value));

        if (!ValidModifiers(spec.Environment.GlobalModifiers)) return false;
        foreach (var field in spec.Environment.Fields)
        {
            if (!IsVector(field.Center) || !double.IsFinite(field.RadiusMeters) || field.RadiusMeters <= 0 ||
                !ValidModifiers(field.Modifiers)) return false;
        }

        var previousDistance = -1d;
        foreach (var point in spec.Boundary.DamageCurve)
        {
            if (!double.IsFinite(point.DistanceOutsideMeters) || point.DistanceOutsideMeters < 0 ||
                point.DistanceOutsideMeters <= previousDistance || !double.IsFinite(point.AppliedDamagePerSecond) ||
                point.AppliedDamagePerSecond < 0) return false;
            previousDistance = point.DistanceOutsideMeters;
        }
        return true;
    }

    private static bool IsAbyssalMove(SimMoveAbyssalParticipant move)
    {
        var roomTransition = move.Source.InstanceId > 0 && move.Source.InstanceId == move.Destination.InstanceId &&
            move.Source.RoomIndex != move.Destination.RoomIndex;
        var entry = move.Source.InstanceId == 0 && move.Destination.InstanceId > 0;
        var originReturn = move.Source.InstanceId > 0 && move.Destination.InstanceId == 0;
        var poseIsValid = move.PreserveSourcePose
            ? roomTransition && move.Position.Count == 0 && move.Direction.Count == 0
            : IsVector(move.Position) && IsVector(move.Direction) && move.Direction.Any(value => value != 0);
        var sessionHandoffIsValid = !move.SessionHandoff || entry || originReturn;
        return move.RequestId > 0 && move.ShipId > 0 &&
            move.Source.IsValid && move.Destination.IsValid && (roomTransition || entry || originReturn) &&
            poseIsValid && sessionHandoffIsValid;
    }

    private static bool IsAirObject(SimEnsureAirObject request) =>
        request is { RequestId: > 0, ObjectId: > 0, Body: var body } && body.Scene.IsValid &&
        body.Scene.InstanceId > 0 && body.ItemId > 0 && body.TypeId > 0 && body.GroupId > 0 &&
        body.CategoryId > 0 && body.OwnerId > 0 && body.Radius >= 0 && float.IsFinite((float)body.Radius) &&
        !string.IsNullOrEmpty(body.Name) && System.Text.Encoding.UTF8.GetByteCount(body.Name) <= ushort.MaxValue &&
        IsVector(body.Position) && IsVector(body.Direction) && IsVector(request.Rotation);

    private static bool IsAbyssalSceneObject(SimAbyssalSceneObject sceneObject) =>
        sceneObject.Scene.IsValid && sceneObject.Scene.InstanceId > 0 &&
        sceneObject.ItemId > 0 &&
        sceneObject.GroupId == 366 && sceneObject.CategoryId == 2 && sceneObject.OwnerId > 0 &&
        (sceneObject.Scene.LocationId is >= 34_000_000 and <= 34_999_999
            ? sceneObject.TypeId == 80_944 && sceneObject.GraphicId > 0 && double.IsFinite(sceneObject.Radius) && sceneObject.Radius > 0
            : sceneObject.TypeId is 47_685 or 47_686 && sceneObject.Radius == 5_000.0 &&
              sceneObject.GraphicId == (sceneObject.TypeId == 47_685 ? 22_130 : 22_131)) &&
        !string.IsNullOrWhiteSpace(sceneObject.Name) &&
        IsVector(sceneObject.Position) && IsVector(sceneObject.Direction) &&
        sceneObject.Direction.Any(value => value != 0);

    private static bool IsAbyssalSceneObjectRequest(SimEnsureAbyssalSceneObject request) =>
        request.RequestId > 0 && IsAbyssalSceneObject(request.Object);

    private static bool IsAbyssalEnvironmentObject(SimEnsureAbyssalEnvironmentObject request)
    {
        var body = request.Object.Body;
        if (request.RequestId == 0 || !IsCanonicalContentId(request.ContentId) || !body.Scene.IsValid || body.Scene.InstanceId <= 0 ||
            body.ItemId <= 0 || body.TypeId <= 0 || body.GroupId <= 0 || body.CategoryId <= 0 || body.OwnerId <= 0 ||
            !double.IsFinite(body.Radius) || body.Radius < 0 || body.GraphicId < 0 || string.IsNullOrWhiteSpace(body.Name) ||
            !IsVector(body.Position) || !IsVector(body.Direction) || body.Direction.All(value => value == 0) ||
            !double.IsFinite(request.Object.EffectRadiusMeters) || request.Object.EffectRadiusMeters < 0) return false;
        if (request.Object.PointDefense is not { } pulse) return true;
        static bool Ids(IReadOnlyList<int> ids) => ids.Count <= 4096 && ids.All(id => id > 0) && ids.Distinct().Count() == ids.Count;
        return pulse.TickIntervalMs > 0 && request.Object.EffectRadiusMeters > 0 && pulse.TypeListId > 0 &&
            pulse.Damage.Count == 4 && pulse.Damage.All(value => double.IsFinite(value) && value >= 0) &&
            !string.IsNullOrWhiteSpace(pulse.EffectName) &&
            new[] { pulse.IncludedCategories, pulse.IncludedGroups, pulse.IncludedTypes, pulse.ExcludedCategories, pulse.ExcludedGroups, pulse.ExcludedTypes }.All(Ids);
    }

    private static bool IsAbyssalFieldMembership(SimAbyssalFieldMembership membership) =>
        membership.Scene.IsValid && membership.Scene.InstanceId > 0 && membership.SourceItemId > 0 && membership.ShipId > 0 && membership.SessionId > 0;

    private static bool IsAbyssalNpcRefresh(SimRefreshAbyssalNpc refresh) =>
        refresh.RequestId > 0 && refresh.Scene.IsValid && refresh.Scene.InstanceId > 0 && refresh.SessionId >= (1UL << 62) &&
        refresh.Ship.ShipId > 0 && refresh.Ship.CharacterId == 0 && refresh.Identity.Wreck is null && !refresh.Identity.HostWreck;

    private static bool IsCanonicalContentId(string contentId) =>
        Guid.TryParse(contentId, out var id) && string.Equals(id.ToString("D"), contentId, StringComparison.Ordinal);

    private static bool IsAbyssalRewardCache(SimEnsureAbyssalRewardCache cache) =>
        cache.RequestId > 0 && IsCanonicalContentId(cache.ContentId) && cache.Scene.IsValid && cache.Scene.InstanceId > 0 &&
        cache.Entity.ShipId > 0 && cache.Entity.CharacterId == 0 && cache.Entity.OwnerId > 0 &&
        cache.Entity.TypeId is 47_951 or 49_689 or 49_661 or 49_662 && cache.Entity.GroupId == 2_009 && cache.Entity.CategoryId == 11 &&
        cache.Entity.Vitals is { StructureHp: > 0 } && cache.Entity.MaxVelocity == 0 && cache.Entity.Modules.Count == 0 &&
        IsVector(cache.Position) && IsVector(cache.Direction) && cache.Direction.Any(value => value != 0);

    private static bool IsAbyssalLootContainer(SimEnsureAbyssalLootContainer request) =>
        request.RequestId > 0 && IsCanonicalContentId(request.ContentId) && request.Container.Scene.IsValid &&
        request.Container.Scene.InstanceId > 0 && request.Container.WreckId > 0 && request.Container.GroupId > 0 &&
        request.Container.Credit.CharacterId > 0 && double.IsFinite(request.Container.Radius) && request.Container.Radius > 0 &&
        IsVector(request.Container.Position) && IsVector(request.Container.Direction) && request.Container.Direction.Any(value => value != 0);

    private static bool IsAbyssalTrace(SimAbyssalTrace trace) =>
        trace.SolarSystemId > 0 && trace.ItemId > 0 &&
        trace.TypeId == 48_964 && trace.GroupId == 1_991 && trace.CategoryId == 2 &&
        trace.OwnerId > 0 && double.IsFinite(trace.Radius) && trace.Radius > 0 &&
        IsVector(trace.Position) && IsVector(trace.Velocity) &&
        IsVector(trace.Direction) && trace.Direction.Any(value => value != 0) &&
        (trace.TargetPoint is null || IsVector(trace.TargetPoint)) &&
        double.IsFinite(trace.SpeedFraction) && trace.GameModeId is >= 1 and <= 3 &&
        trace.FilamentTypeId > 0 && trace.DifficultyTier is >= 0 and <= 6 && trace.ExpiresAtMs > 0;

    private static bool IsAbyssalTracePublication(SimEnsureAbyssalTracePublished publication) =>
        publication.RequestId > 0 &&
        (publication.ActorSessionId is null or > 0) &&
        IsAbyssalTrace(publication.Trace);

    private static bool IsAbyssalTraceRemoval(SimRemoveAbyssalTrace removal) =>
        removal.RequestId > 0 && removal.SolarSystemId > 0 && removal.ItemId > 0;

    private static bool IsAbyssalParticipantRemoval(SimRemoveAbyssalParticipant removal) =>
        removal.RequestId > 0 && removal.Scene.IsValid && removal.Scene.InstanceId > 0 && removal.ShipId > 0;

    private static bool IsAbyssalSceneRemoval(SimRemoveAbyssalScene removal)
    {
        static bool Ids(IReadOnlyList<long> ids) => ids.Count <= 4096 && ids.All(id => id > 0) && ids.Distinct().Count() == ids.Count;
        return removal.RequestId > 0 && removal.Scene.IsValid && removal.Scene.InstanceId > 0 &&
            Ids(removal.SettledNpcIds) && Ids(removal.SettledLootIds) && !removal.SettledNpcIds.Intersect(removal.SettledLootIds).Any();
    }

    private static bool IsAbyssalPoseRequest(SimGetAbyssalParticipantPose request) =>
        request.RequestId > 0 && request.Scene.IsValid && request.ShipId > 0;

    private static bool IsAbyssalPoseReply(SimGetAbyssalParticipantPoseReply reply) =>
        reply.RequestId > 0 && reply.Scene.IsValid && reply.ShipId > 0 &&
        (reply.Following is null || reply.Error is null && reply.Following.TargetId > 0 &&
            double.IsFinite(reply.Following.FollowRangeMeters) && reply.Following.FollowRangeMeters >= 0 &&
            double.IsFinite(reply.Following.MaxVelocityMetersPerSecond) && reply.Following.MaxVelocityMetersPerSecond > 0) &&
        (reply.Error is not null ||
         IsVector(reply.Position) && IsVector(reply.Direction) && reply.Direction.Any(value => value != 0));

    private static bool IsAbyssalRebind(SimRebindAbyssalSession rebind) =>
        rebind.RequestId > 0 && rebind.SessionId > 0 && rebind.ShipId > 0 &&
        rebind.Scene.IsValid;

    private static bool StructureFieldPartitionIsValid(
        IReadOnlyList<long> allowed,
        IReadOnlyList<long> moved,
        IReadOnlyList<long> held)
    {
        if (allowed.Count != moved.Count + held.Count)
        {
            return false;
        }

        var allowedIds = new HashSet<long>();
        foreach (var id in allowed)
        {
            if (id <= 0 || !allowedIds.Add(id))
            {
                return false;
            }
        }

        var partition = new HashSet<long>();
        foreach (var id in moved)
        {
            if (id <= 0 || !allowedIds.Contains(id) || !partition.Add(id))
            {
                return false;
            }
        }
        foreach (var id in held)
        {
            if (id <= 0 || !allowedIds.Contains(id) || !partition.Add(id))
            {
                return false;
            }
        }

        return partition.Count == allowedIds.Count;
    }

    private ref struct Reader(ReadOnlyMemory<byte> data)
    {
        private readonly ReadOnlyMemory<byte> _data = data;
        private int _at = 1; // after the kind byte

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || _data.Length - _at < count)
            {
                throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
            }
            var slice = _data.Span.Slice(_at, count);
            _at += count;
            return slice;
        }

        public byte U8() => Take(1)[0];

        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));

        public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

        public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

        public double F64() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

        public string Text() => BoundedText(ushort.MaxValue);

        public string BoundedText(int maximum)
        {
            var length = U16();
            if (length > maximum) throw new SimLinkException(SimLinkError.BadValue, "text exceeds its limit");
            var bytes = Take(length);
            try
            {
                return Strict.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new SimLinkException(SimLinkError.Utf8, "text is not UTF-8");
            }
        }

        public ReadOnlyMemory<byte> Bytes()
        {
            var length = U32();
            if (length > int.MaxValue || _data.Length - _at < (int)length)
            {
                throw new SimLinkException(SimLinkError.Truncated, "the frame ends before the message does");
            }
            var slice = _data.Slice(_at, (int)length);
            _at += (int)length;
            return slice;
        }

        public int Remaining => _data.Length - _at;

        public void Finish()
        {
            if (_at != _data.Length)
            {
                throw new SimLinkException(SimLinkError.Trailing, "bytes follow the end of the message");
            }
        }
    }

    private sealed class Writer
    {
        private readonly MemoryStream _out = new();

        public void U8(byte value) => _out.WriteByte(value);

        private void Put(Action<Span<byte>> write, int size)
        {
            Span<byte> buffer = stackalloc byte[size];
            write(buffer);
            _out.Write(buffer);
        }

        public void U16(ushort value) => Put(b => BinaryPrimitives.WriteUInt16LittleEndian(b, value), 2);

        public void U32(uint value) => Put(b => BinaryPrimitives.WriteUInt32LittleEndian(b, value), 4);

        public void I32(int value) => Put(b => BinaryPrimitives.WriteInt32LittleEndian(b, value), 4);

        public void U64(ulong value) => Put(b => BinaryPrimitives.WriteUInt64LittleEndian(b, value), 8);

        public void I64(long value) => Put(b => BinaryPrimitives.WriteInt64LittleEndian(b, value), 8);

        public void F64(double value) => Put(b => BinaryPrimitives.WriteDoubleLittleEndian(b, value), 8);

        public void Text(string text)
        {
            var bytes = Strict.GetBytes(text);
            if (bytes.Length > ushort.MaxValue)
            {
                throw new ArgumentException("text is longer than a u16 length allows", nameof(text));
            }
            U16((ushort)bytes.Length);
            _out.Write(bytes);
        }

        public void Bytes(ReadOnlySpan<byte> bytes)
        {
            U32((uint)bytes.Length);
            _out.Write(bytes);
        }

        public void Raw(ReadOnlySpan<byte> bytes) => _out.Write(bytes);

        public byte[] ToArray() => _out.ToArray();
    }
}
