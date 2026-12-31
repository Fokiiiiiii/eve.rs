using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Skills;

namespace Eve.Services.Core;

/// <summary>An installed jump clone: where it is (a station, a structure or a ship), its name, and the implant types in it.</summary>
public sealed record JumpCloneRecord(long JumpCloneId, long LocationId, string LocationKind, string Name, IReadOnlyList<int> ImplantTypeIds);

/// <summary>What a character has installed, and the FILETIME of its last clone jump (0 when none).</summary>
public sealed record JumpCloneSnapshot(IReadOnlyList<JumpCloneRecord> Clones, long TimeLastJumpFileTime);

/// <summary>

/// corporation of a structure (its wallet is credited), or the offering pilot of a ship (the journal's counterparty; no wallet is credited).
/// </summary>
public sealed record JumpCloneInstall(long LocationId, string LocationKind, decimal Fee, long OwnerCorporationId = 0, long OfferingCharacterId = 0,
    int ShipCapacity = 0);

/// <summary>A serialized install no longer fits the character's clone limit or the destination bay.</summary>
public sealed class JumpCloneInstallRefusedException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}


public sealed record StructureCloneBay(long StructureId, long OwnerCorporationId, decimal Fee);

/// <summary>The active ship of a pilot and its clone bay: the hull's clone capacity and operational range, and whether a fitted Clone Vat Bay is online.</summary>
public sealed record ShipCloneBay(long ShipId, bool CanReceiveCloneJumps, bool HasCloneVatBay, int Capacity, double MaxOperationalDistance);

/// <summary>The authoritative pose of a ship clone destination in space.</summary>
public sealed record ShipCloneDestination(long ShipId, int SolarSystemId, IReadOnlyList<double> Position,
    IReadOnlyList<double> Direction, double Radius);

/// <summary>
/// The outcome of a clone jump's state change. A refusal names the reason (<c>MUST_LEAVE_SHIP</c>, <c>CLONE_NOT_FOUND</c>,
/// <c>INSUFFICIENT_FUNDS</c>, <c>COOLDOWN_ACTIVE</c>); otherwise the destination coordinates and, for a docked jump, the active capsule ID.
/// </summary>
public sealed record CloneJumpResult(string? Refusal, long StationId = 0, int SolarSystemId = 0, int ConstellationId = 0,
    int RegionId = 0, long StructureId = 0, TrainingUpdate? LearningUpdate = null, long? ShipId = null);


public static class CloneJumpRules
{
    /// <summary>The skills that set the character's jump-clone limit.</summary>
    public static IReadOnlyList<int> CloneLimitSkillIds { get; } = [24242, 33407, 73910];

    /// <summary>The Infomorph Synchronizing skill: each level takes an hour off the cooldown.</summary>
    public const int SynchronizingSkillId = 33399;

    /// <summary>A jump starts a cooldown of 24 hours, less the Infomorph Synchronizing level.</summary>
    public static int CooldownHours(int synchronizingLevel) => Math.Max(0, 24 - synchronizingLevel);

    /// <summary>True while the cooldown from the last jump (a FILETIME, 0 when none) runs at <paramref name="nowFileTime"/>.</summary>
    public static bool CooldownActive(long lastJumpFileTime, int cooldownHours, long nowFileTime) =>
        lastJumpFileTime > 0 && cooldownHours > 0 && lastJumpFileTime + cooldownHours * TimeSpan.TicksPerHour > nowFileTime;
}

/// <summary>The rows and the skill levels the jump clone service reads and writes (the host supplies them from PostgreSQL).</summary>
public interface IJumpCloneStore
{
    bool HasStationCloneFacility(long stationId) => false;

    Task<IReadOnlyList<(long JumpCloneId, long OwnerId)>> ReadShipClonesAsync(long shipId, CancellationToken cancellationToken);
    ValueTask<JumpCloneSnapshot> ReadAsync(long characterId, CancellationToken cancellationToken);
    ValueTask<long?> RenameAsync(long characterId, long jumpCloneId, string name, CancellationToken cancellationToken);
    ValueTask<(long OwnerId, JumpCloneRecord Clone)?> DestroyAsync(long characterId, long activeShipId, long jumpCloneId, CancellationToken cancellationToken);
    ValueTask<int> CountAtStructureAsync(long structureId, CancellationToken cancellationToken);
    ValueTask<int> CloneLimitAsync(long characterId, CancellationToken cancellationToken);
    ValueTask ResetLastJumpAsync(long characterId, CancellationToken cancellationToken);
    ValueTask<int> SkillLevelAsync(long characterId, int typeId, CancellationToken cancellationToken);

    /// <summary>
    /// Installs a clone and records its settlement, with the fee moved, in one transaction. Null when the character cannot pay (nothing is
    /// installed then).
    /// </summary>
    ValueTask<JumpCloneRecord?> InstallAsync(long characterId, JumpCloneInstall install, CancellationToken cancellationToken);

    /// <summary>The character's ISK balance (for the not-enough-money answer).</summary>
    ValueTask<decimal> IskBalanceAsync(long characterId, CancellationToken cancellationToken);
    /// <summary>
    /// The clone jump, in one transaction: the target clone becomes the body, the body that left keeps its implants in a clone at
    /// the origin (replacing the clone there), the character is in the target's station, the cooldown starts at
    /// <paramref name="nowFileTime"/> and the fee is debited. Nothing changes on a refusal.
    /// </summary>
    ValueTask<CloneJumpResult> JumpAsync(long characterId, long targetCloneId, long originLocationId, string originLocationKind,
        decimal fee, long ownerCorporationId, int cooldownHours, long nowFileTime, CancellationToken cancellationToken);
}

/// <summary>The space side of the clone installs, supplied by the Host: the pilot's active ship, the distance of two ships, the online sessions and the structures' clone bays.</summary>
public interface IJumpCloneSpace
{
    /// <summary>The pilot's active ship and its clone bay; null when the pilot has no active ship.</summary>
    ValueTask<ShipCloneBay?> ActiveShipAsync(ClientSession session, CancellationToken cancellationToken);

    async ValueTask<long?> ActiveShipIdAsync(ClientSession session, CancellationToken cancellationToken) =>
        (await ActiveShipAsync(session, cancellationToken))?.ShipId;

    /// <summary>The surface distance in metres of two ships that are both in space in one solar system; null otherwise.</summary>
    ValueTask<double?> DistanceAsync(ClientSession first, long firstShipId, ClientSession second, long secondShipId, CancellationToken cancellationToken);

    /// <summary>The session of an online character; null when none.</summary>
    ClientSession? SessionOf(long characterId);
    ClientSession? PilotOf(long shipId);

    /// <summary>The clone bay of a structure for the character (a medical or jump clone service it has, and the docking right); null when none.</summary>
    ValueTask<StructureCloneBay?> StructureBayAsync(long characterId, long structureId, CancellationToken cancellationToken);

    /// <summary>The structure's name, for the text of a refusal.</summary>
    ValueTask<string> StructureNameAsync(long structureId, CancellationToken cancellationToken) => ValueTask.FromResult(structureId.ToString());

    /// <summary>Whether the clone lies in Pochven, which no clone can be jumped into from outside.</summary>
    ValueTask<bool> IsInPochvenAsync(JumpCloneRecord clone, CancellationToken cancellationToken) => ValueTask.FromResult(false);

    /// <summary>The active, in-space ship destination and its authoritative pose; null when the ship is unavailable.</summary>
    ValueTask<ShipCloneDestination?> ShipDestinationAsync(long shipId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ShipCloneDestination?>(null);

    /// <summary>Moves a docked capsule into space and runs settlement after the simulator accepts entry, before client notifications.</summary>
    Task<string?> RelocateForCloneJumpAsync(ClientSession session, ShipCloneDestination destination,
        IReadOnlyList<double> position, IReadOnlyList<double> direction,
        Func<CancellationToken, ValueTask<string?>> settle, CancellationToken cancellationToken) =>
        Task.FromResult<string?>("Space is not available right now. Try again in a moment.");
}

/// <summary>The late link to the space side: the Host sets <see cref="Space"/> once the space sessions and the structures exist.</summary>
public sealed class JumpCloneSpaceLink
{
    public IJumpCloneSpace? Space { get; set; }

    public StaffActionAudit? StaffAudit { get; set; }

    /// <summary>Notifies observers after the pilot's docked location changes.</summary>
    public Action<ClientSession, long, long>? DockedLocationChanged { get; set; }

    public Func<long, long, long, IReadOnlyList<int>, CancellationToken, Task>? CloneDeletedNotification { get; set; }

    /// <summary>Announces the skill-queue rebase after a clone jump changes the active implants.</summary>
    public Func<long, TrainingUpdate?, Task>? LearningChanged { get; set; }
}

/// <summary>
/// The jump clone service (<c>jumpCloneSvc</c>, bound per location as <c>Moniker('jumpCloneSvc', (locationID, group))</c>).
/// The clone state the client reads: <c>clones</c> and <c>implants</c> rowsets and the last jump time (eve-logic
/// <c>eve/client/script/ui/services/clonejumpsvc.py</c>, <c>GetCloneState</c>). The clone limit is the sum of the three

/// </summary>
[Service("jumpCloneSvc")]
public sealed partial class JumpCloneService(Func<long> nowUnixMs, IJumpCloneStore? store = null, JumpCloneSpaceLink? spaceLink = null)
{
    private sealed record InstallQuote(long CharacterId, long LocationId, long OwnerCorporationId, decimal Fee);

    private readonly ConditionalWeakTable<ClientSession, InstallQuote> _installQuotes = new();

    /// <summary>The skills that set the clone limit: Infomorph Psychology, Advanced, Elite (one clone per level each).</summary>
    private const int CloneNameMaxLength = 100;


    private const decimal JumpCloneInstallFee = 900000m;
    private const string CloneFacilityRequired = "UI/Medical/Errors/JumpCloneValidationNoCloneBay";

    /// <summary>

    /// an offer does not survive a Host restart, and an installed clone does.
    /// </summary>
    private readonly ConcurrentDictionary<long, ShipCloneOffer> _offers = new();

    private sealed class ShipCloneOffer(long offeringCharacterId, long targetCharacterId, long shipId)
    {
        public long OfferingCharacterId { get; } = offeringCharacterId;
        public long TargetCharacterId { get; } = targetCharacterId;
        public long ShipId { get; } = shipId;
    }

    [Method("MachoResolveObject")]
    public PyValue MachoResolveObject(ServiceCall _) => new PyInt(MachoMessage.ProxyNodeId);

    [Method("MachoBindObject")]
    public async ValueTask<PyValue> MachoBindObject(ServiceCall call)
    {
        var oid = $"N={MachoMessage.ProxyNodeId}:{BoundObjectIds.Next()}";
        var bound = new PySubStruct(new PySubStream(Py.Tuple(
            new PyStr(oid),
            new PyLong(Py.FileTimeFromUnixMs(nowUnixMs())))));
        PyValue result = PyNone.Instance;
        if (call.Arg(1) is PyTuple { Items.Count: > 0 } nested && JsSemantics.StringValue(nested.Items[0]) is { } method)
        {
            result = await ((IService)this).CallAsync(new ServiceCall
            {
                Method = method,
                Args = nested.Items.Count > 1 ? nested.Items[1] switch { PyTuple tuple => tuple.Items, PyList list => list.Items, _ => [] } : [],
                Kwargs = nested.Items.Count > 2 ? nested.Items[2] : PyNone.Instance,
                Session = call.Session,
                CallId = call.CallId,
                BoundObjectId = oid,
                BoundObjectParameters = call.Arg(0),
                Cancellation = call.Cancellation,
            });
        }
        return Py.Tuple(bound, result);
    }

    [Method("GetCloneState")]
    public async ValueTask<PyValue> GetCloneState(ServiceCall call)
    {
        var snapshot = await Snapshot(call);
        return Py.KeyVal(
            ("clones", CloneRows(snapshot.Clones)),
            ("implants", ImplantRows(snapshot.Clones)),
            ("timeLastJump", new PyLong(snapshot.TimeLastJumpFileTime)));
    }

    /// <summary>The clones installed at the station or structure the character is docked in.</summary>
    [Method("GetStationCloneState")]
    public async ValueTask<PyValue> GetStationCloneState(ServiceCall call)
    {
        var snapshot = await Snapshot(call);
        var location = DockedLocation(call.Session);
        return CloneRows(snapshot.Clones.Where(clone => clone.LocationId == location).ToArray());
    }

    /// <summary>The clones installed in the active ship.</summary>
    [Method("GetShipCloneState")]
    public async ValueTask<PyValue> GetShipCloneState(ServiceCall call)
    {
        PyValue[] rows = [];
        if (call.Session.CharacterId is > 0 && call.Session.GetInt("shipid") is long shipId && shipId > 0)
        {
            var clones = await Store().ReadShipClonesAsync(shipId, call.Cancellation);
            rows = clones.Select(clone => (PyValue)new PyList([
                new PyLong(clone.JumpCloneId), new PyLong(clone.OwnerId), new PyLong(shipId)])).ToArray();
        }
        return Py.Rowset(["jumpCloneID", "ownerID", "locationID"], rows);
    }

    /// <summary>The clones in the structure (or the ship) the character is in; none outside one.</summary>
    [Method("GetNumClonesInPilotsStructure")]
    public async ValueTask<PyValue> GetNumClonesInPilotsStructure(ServiceCall call)
    {
        var structureId = call.Session.GetInt("structureid");
        var shipId = call.Session.GetInt("shipid");
        var location = structureId ?? shipId;
        if (location is not > 0 || call.Session.CharacterId is null)
            return new PyInt(0);
        if (structureId == shipId)
            return new PyInt(await Store().CountAtStructureAsync(location.Value, call.Cancellation));
        var snapshot = await Snapshot(call);
        return new PyInt(snapshot.Clones.Count(clone => clone.LocationId == location));
    }

    /// <summary>
    /// <c>ValidateInstallJumpClone()</c>: the reasons a clone cannot be installed here, as UI labels, or a label with its
    /// arguments. An empty list means the install may go ahead.
    /// </summary>
    [Method("ValidateInstallJumpClone")]
    public async ValueTask<PyValue> ValidateInstallJumpClone(ServiceCall call)
    {
        var errors = new List<PyValue>();
        var location = DockedLocation(call.Session);
        if (call.Session.CharacterId is not { } characterId || location == 0)
        {
            errors.Add(new PyStr("UI/CharacterSheet/CharacterSheetWindow/JumpCloneScroll/JumpNotDockedError"));
            return new PyList([.. errors]);
        }

        var snapshot = await Snapshot(call);
        var limit = await Store().CloneLimitAsync(characterId, call.Cancellation);
        if (limit <= 0)
            errors.Add(new PyStr("UI/Medical/JumpCloneSkillReqNotMet"));
        if (snapshot.Clones.Count >= limit)
        {
            errors.Add(Py.Tuple(new PyStr("UI/Medical/JumpCloneUsageAndCapacity"),
                Py.Dict(("count", new PyInt(snapshot.Clones.Count)), ("limit", new PyInt(limit)))));
        }
        var isStation = IsStationDock(call.Session);
        var hasFacility = isStation
            ? Store().HasStationCloneFacility(location)
            : await StructureBay(characterId, location, call.Cancellation) is not null;
        if (!hasFacility)
            errors.Add(new PyStr(CloneFacilityRequired));
        return new PyList([.. errors]);
    }

    [Method("SetJumpCloneName")]
    public async ValueTask<PyValue> SetJumpCloneName(ServiceCall call)
    {
        var (characterId, clone) = (call.Session.CharacterId ?? 0, Number(call.Arg(0)) ?? 0);
        var name = (JsSemantics.StringValue(call.Arg(1)) ?? string.Empty).Trim();
        if (name.Length > CloneNameMaxLength)
            name = name[..CloneNameMaxLength];
        if (characterId == 0 || clone == 0 || await Store().RenameAsync(characterId, clone, name, call.Cancellation) is not { } location)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Jump clone not found")));
        Invalidate(call.Session, location, characterId);
        return PyNone.Instance;
    }

    [Method("DestroyInstalledClone")]
    public async ValueTask<PyValue> DestroyInstalledClone(ServiceCall call)
    {
        var characterId = call.Session.CharacterId ?? 0;
        var cloneId = Number(call.Arg(0)) ?? 0;
        var shipId = call.Session.GetInt("shipid") ?? 0;
        if (characterId == 0 || cloneId == 0 || await Store().DestroyAsync(characterId, shipId, cloneId, call.Cancellation) is not { } removed)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Jump clone not found")));
        if (spaceLink?.CloneDeletedNotification is { } notifyDeleted)
            await notifyDeleted(removed.OwnerId, characterId, cloneId, removed.Clone.ImplantTypeIds, call.Cancellation);
        var space = spaceLink?.Space;
        var owner = removed.OwnerId == characterId ? call.Session : space?.SessionOf(removed.OwnerId);
        if (owner is not null)
            Invalidate(owner, removed.Clone.LocationId, removed.OwnerId);
        if (removed.Clone.LocationKind == "ship")
        {
            var pilot = call.Session.GetInt("shipid") == removed.Clone.LocationId ? call.Session : space?.PilotOf(removed.Clone.LocationId);
            if (pilot is not null && !ReferenceEquals(pilot, owner))
                InvalidateShip(pilot, removed.Clone.LocationId, removed.OwnerId);
        }
        return PyNone.Instance;
    }

    /// <summary>Clears the clone jump cooldown. Only the client's developer menu (insider.py) calls it, so a player's account may not.</summary>
    [Method("ResetLastCloneJumpTime")]
    public async ValueTask<PyValue> ResetLastCloneJumpTime(ServiceCall call)
    {
        if (call.Session.CharacterId is not { } characterId ||
            !GameMasterRoles.Has(call.Session, GameMasterRoles.Staff | GameMasterRoles.Programmer))
            return PyNone.Instance;
        return spaceLink?.StaffAudit is { } audit
            ? await audit(call, "jumpCloneSvc.ResetLastCloneJumpTime", FormattableString.Invariant($"character:{characterId}"), ResetAsync)
            : await ResetAsync();

        async ValueTask<PyValue> ResetAsync()
        {
            await Store().ResetLastJumpAsync(characterId, call.Cancellation);
            Invalidate(call.Session, DockedLocation(call.Session), characterId);
            return PyNone.Instance;
        }
    }

    /// <summary>
    /// <c>InstallCloneInStation()</c> and <c>InstallCloneInStructure()</c>: installs a clone of the character at the place it is docked in

    /// the client's NotEnoughMoney.
    /// </summary>
    [Method("InstallCloneInStation")]
    public async ValueTask<PyValue> InstallCloneInStation(ServiceCall call) => await Install(call);

    [Method("InstallCloneInStructure")]
    public async ValueTask<PyValue> InstallCloneInStructure(ServiceCall call) => await Install(call);

    /// <summary>
    /// <c>GetPriceForClone()</c>: the fee of an install here: the structure's clone bay fee where the character may use it, else the install fee

    /// </summary>
    [Method("GetPriceForClone")]
    public async ValueTask<PyValue> GetPriceForClone(ServiceCall call)
    {
        var location = DockedLocation(call.Session);
        var character = call.Session.CharacterId;
        var (fee, owner) = await CloneJumpFee(call);
        if (owner > 0 && character is { } characterId && location == DockedLocation(call.Session))
            _installQuotes.AddOrUpdate(call.Session, new InstallQuote(characterId, location, owner, fee));
        return new PyReal((double)fee);
    }

    /// <summary>
    /// <c>OfferShipCloneInstallation(charID)</c>: the pilot of a ship with a Clone Vat Bay offers the target pilot a clone installed in the ship

    /// </summary>
    [Method("OfferShipCloneInstallation")]
    public async ValueTask<PyValue> OfferShipCloneInstallation(ServiceCall call)
    {
        var offering = call.Session.CharacterId ?? 0;
        var target = Number(call.Arg(0)) ?? 0;
        var space = Space();
        var ship = await space.ActiveShipAsync(call.Session, call.Cancellation);
        if (offering == 0 || target == 0 || ship is null)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Clone install target unavailable")));
        if (!ship.CanReceiveCloneJumps || !ship.HasCloneVatBay)
            throw MachoErrors.ThrowUserError("InviteClone1");
        if (space.SessionOf(target) is not { } targetSession)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Clone install target unavailable")));
        var targetShip = await space.ActiveShipIdAsync(targetSession, call.Cancellation);
        if (!await InCloneRange(space, call.Session, ship, targetSession, targetShip, call.Cancellation))
            throw MachoErrors.ThrowUserError("InviteClone2");

        _offers[target] = new ShipCloneOffer(offering, target, ship.ShipId);
        targetSession.SendNotification("OnShipJumpCloneInstallationOffered", "clientID", OfferPayload(offering, target, ship.ShipId));
        return PyNone.Instance;
    }

    /// <summary>
    /// <c>AcceptShipCloneInstallation()</c>: the target pilot accepts the offer. The clone is installed in the offering ship, the fee is paid,

    /// </summary>
    [Method("AcceptShipCloneInstallation")]
    public async ValueTask<PyValue> AcceptShipCloneInstallation(ServiceCall call)
    {
        var target = call.Session.CharacterId ?? 0;
        if (!_offers.TryGetValue(target, out var offer))
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Clone install offer expired")));
        var space = Space();
        var offeringSession = space.SessionOf(offer.OfferingCharacterId);
        var offeringShip = offeringSession is null ? null : await space.ActiveShipAsync(offeringSession, call.Cancellation);
        var targetShip = await space.ActiveShipIdAsync(call.Session, call.Cancellation);
        if (offeringSession is null || offeringShip is null || offeringShip.ShipId != offer.ShipId
            || !await InCloneRange(space, offeringSession, offeringShip, call.Session, targetShip, call.Cancellation))
        {
            CancelFailedAcceptance(offer, offeringSession);
            throw MachoErrors.ThrowUserError("InviteClone2");
        }

        if (!offeringShip.CanReceiveCloneJumps || !offeringShip.HasCloneVatBay)
        {
            CancelFailedAcceptance(offer, offeringSession);
            throw MachoErrors.ThrowUserError("InviteClone1");
        }

        var snapshot = await Snapshot(call);
        if (snapshot.Clones.Count(clone => clone.LocationKind == "ship" && clone.LocationId == offer.ShipId) >= offeringShip.Capacity)
        {
            CancelFailedAcceptance(offer, offeringSession);
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Clone bay is full")));
        }
        if (snapshot.Clones.Count >= await Store().CloneLimitAsync(target, call.Cancellation))
        {
            CancelFailedAcceptance(offer, offeringSession);
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("UI/Medical/JumpCloneSkillReqNotMet")));
        }

        var install = new JumpCloneInstall(offer.ShipId, "ship", JumpCloneInstallFee, 0, offer.OfferingCharacterId, offeringShip.Capacity);
        try
        {
            if (await Store().InstallAsync(target, install, call.Cancellation) is null)
            {
                CancelFailedAcceptance(offer, offeringSession);
                throw await NotEnoughMoney(target, install.Fee, call.Cancellation);
            }
        }
        catch (JumpCloneInstallRefusedException refused)
        {
            CancelFailedAcceptance(offer, offeringSession);
            throw InstallRefusal(refused);
        }
        _offers.TryRemove(new KeyValuePair<long, ShipCloneOffer>(target, offer));

        // the reference's order: the pilot, then the offering pilot, then the clone caches
        var payload = OfferPayload(offer.OfferingCharacterId, target, offer.ShipId);
        call.Session.SendNotification("OnShipJumpCloneInstallationDone", "clientID", payload);
        offeringSession.SendNotification("OnShipJumpCloneInstallationDone", "clientID", payload);
        Invalidate(call.Session, offer.ShipId, target);
        InvalidateShip(offeringSession, offer.ShipId, target);
        return PyNone.Instance;
    }

    private void CancelFailedAcceptance(ShipCloneOffer offer, ClientSession? offeringSession)
    {
        if (_offers.TryRemove(new KeyValuePair<long, ShipCloneOffer>(offer.TargetCharacterId, offer)))
            offeringSession?.SendNotification("OnShipJumpCloneInstallationCanceled", "clientID",
                OfferPayload(offer.OfferingCharacterId, offer.TargetCharacterId, offer.ShipId));
    }

    /// <summary>
    /// <c>CancelShipCloneInstallation()</c>: either pilot cancels the offer that involves it; both hear

    /// </summary>
    [Method("CancelShipCloneInstallation")]
    public PyValue CancelShipCloneInstallation(ServiceCall call)
    {
        var caller = call.Session.CharacterId ?? 0;
        var offer = _offers.Values.FirstOrDefault(candidate => candidate.TargetCharacterId == caller)
            ?? _offers.Values.FirstOrDefault(candidate => candidate.OfferingCharacterId == caller);
        if (offer is null)
            return PyNone.Instance;
        _offers.TryRemove(offer.TargetCharacterId, out _);
        var payload = OfferPayload(offer.OfferingCharacterId, offer.TargetCharacterId, offer.ShipId);
        call.Session.SendNotification("OnShipJumpCloneInstallationCanceled", "clientID", payload);
        var otherPilot = caller == offer.OfferingCharacterId ? offer.TargetCharacterId : offer.OfferingCharacterId;
        var otherSession = spaceLink?.Space?.SessionOf(otherPilot);
        if (otherSession is not null && !ReferenceEquals(otherSession, call.Session))
            otherSession.SendNotification("OnShipJumpCloneInstallationCanceled", "clientID", payload);
        return PyNone.Instance;
    }


    /// <summary>

    /// <c>performCloneJump</c>, <c>buildCloneJumpState</c>). A remote jump checks the cooldown, stores the departing body
    /// alongside any other clones, and charges the current clone bay fee once.
    /// </summary>
    [Method("CloneJump")]
    public async ValueTask<PyValue> CloneJump(ServiceCall call)
    {
        var current = DockedLocation(call.Session);
        if (call.Session.CharacterId is not { } characterId || characterId <= 0 || current == 0)
            throw MachoErrors.ThrowUserError("NotAtStation");
        if (!IsStationDock(call.Session))
            await RequireStructureBayAsync(characterId, current, call.Cancellation);
        var destination = Number(call.Arg(0)) ?? 0;
        var cloneId = Number(call.Arg(1)) ?? 0;
        var confirmed = call.Arg(3) is PyBool { Value: true };
        var snapshot = await Snapshot(call);
        var target = snapshot.Clones.FirstOrDefault(clone => clone.JumpCloneId == cloneId && (destination == 0 || clone.LocationId == destination))
            ?? throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Jump clone not found")));
        var now = Py.FileTimeFromUnixMs(nowUnixMs());
        var cooldownHours = 0;
        var targetBay = target.LocationKind == "structure"
            ? await RequireStructureBayAsync(characterId, target.LocationId, call.Cancellation) : null;
        if (target.LocationId != current)
        {
            if (spaceLink?.Space is { } space && await space.IsInPochvenAsync(target, call.Cancellation))
                throw MachoErrors.ThrowUserError("CloneJumpTriglavianSpace");
            var level = await Store().SkillLevelAsync(characterId, CloneJumpRules.SynchronizingSkillId, call.Cancellation);
            cooldownHours = CloneJumpRules.CooldownHours(level);
            if (CloneJumpRules.CooldownActive(snapshot.TimeLastJumpFileTime, cooldownHours, now))
                throw CloneJumpCooldown();
        }
        if (targetBay is not null && !confirmed)
            throw MachoErrors.ThrowUserError("JumpCheckIntoStructure", ("structureID", new PyLong(targetBay.StructureId)));

        var (fee, ownerCorporationId) = await CloneJumpFee(call);
        var approved = call.Arg(2) switch
        {
            PyReal real => real.Value,
            PyLong integer => integer.Value,
            PyInt integer => integer.Value,
            _ => double.NaN,
        };
        if (!double.IsFinite(approved) || approved < (double)fee)
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("The clone jump fee has changed. Start the jump again to review the current fee.")));
        if (_installQuotes.TryGetValue(call.Session, out var quote) && quote.CharacterId == characterId &&
            quote.LocationId == current && quote.OwnerCorporationId == ownerCorporationId && (double)quote.Fee == approved)
            fee = quote.Fee;
        var originLocationKind = IsStationDock(call.Session) ? "station" : "structure";
        using var locationChange = call.Session.BeginLocationChange();
        if (target.LocationKind == "ship")
        {
            if (!confirmed)
                throw MachoErrors.ThrowUserError("JumpCheckIntoShip", ("shipID", new PyLong(target.LocationId)));

            var shipDestination = await Space().ShipDestinationAsync(target.LocationId, call.Cancellation);
            if (shipDestination is null || shipDestination.ShipId != target.LocationId || shipDestination.SolarSystemId <= 0 ||
                shipDestination.Position.Count != 3 || shipDestination.Direction.Count != 3 ||
                shipDestination.Position.Any(value => !double.IsFinite(value)) || shipDestination.Direction.Any(value => !double.IsFinite(value)) ||
                !double.IsFinite(shipDestination.Radius) || shipDestination.Radius < 0)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Jump clone not found")));

            var headingLength = Math.Sqrt(shipDestination.Direction.Sum(value => value * value));
            if (!double.IsFinite(headingLength) || headingLength <= 0)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Jump clone not found")));
            var direction = shipDestination.Direction.Select(value => value / headingLength).ToArray();
            var offsetMeters = Math.Max(2_500d, shipDestination.Radius + 1_500d);
            var position = shipDestination.Position.Select((value, index) => value - direction[index] * offsetMeters).ToArray();
            CloneJumpResult? shipJump = null;
            var relocationError = await Space().RelocateForCloneJumpAsync(call.Session, shipDestination, position, direction, async token =>
            {
                shipJump = await Store().JumpAsync(characterId, target.JumpCloneId, current, originLocationKind, fee, ownerCorporationId,
                    cooldownHours, now, token);
                return shipJump.Refusal is null ? null : "The clone jump settlement was refused.";
            }, call.Cancellation);
            if (shipJump?.Refusal is { } shipRefusal)
                await ThrowCloneJumpRefusal(shipRefusal, characterId, fee, call.Cancellation);
            if (relocationError is not null)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(relocationError)));

            Invalidate(call.Session, current, characterId);
            if (target.LocationId != current)
                Invalidate(call.Session, target.LocationId, characterId);
            if (Space().PilotOf(target.LocationId) is { } captain && !ReferenceEquals(captain, call.Session))
                InvalidateShip(captain, target.LocationId, characterId);
            await TellImplantsChangedAsync(call.Session, characterId, shipJump?.LearningUpdate);
            call.Session.SendNotification("OnJumpCloneTransitionCompleted", "clientID");
            return PyNone.Instance;
        }

        var result = await Store().JumpAsync(characterId, target.JumpCloneId, current, originLocationKind, fee, ownerCorporationId,
            cooldownHours, now, call.Cancellation);
        if (result.Refusal is not null)
            await ThrowCloneJumpRefusal(result.Refusal, characterId, fee, call.Cancellation);
        var previousStationId = call.Session.GetInt("stationid") ?? call.Session.GetInt("stationID") ?? 0;
        var previousStructureId = call.Session.GetInt("structureid") ?? call.Session.GetInt("structureID") ?? 0;
        var isStructure = result.StructureId > 0;
        CharacterSessionRelocation.Docked(call.Session, isStructure ? result.StructureId : result.StationId,
            result.SolarSystemId, result.ConstellationId, result.RegionId, result.ShipId, isStructure);
        spaceLink?.DockedLocationChanged?.Invoke(call.Session, previousStationId, previousStructureId);
        Invalidate(call.Session, current, characterId);
        if (target.LocationId != current)
            Invalidate(call.Session, target.LocationId, characterId);
        await TellImplantsChangedAsync(call.Session, characterId, result.LearningUpdate);
        call.Session.SendNotification("OnJumpCloneTransitionCompleted", "clientID");
        return PyNone.Instance;
    }

    private async ValueTask<StructureCloneBay> RequireStructureBayAsync(long characterId, long structureId, CancellationToken cancellationToken) =>
        await Space().StructureBayAsync(characterId, structureId, cancellationToken)
            ?? throw MachoErrors.ThrowUserError("StructureCloneBayDenied",
                ("structureName", new PyStr(await Space().StructureNameAsync(structureId, cancellationToken))));

    private async Task TellImplantsChangedAsync(ClientSession session, long characterId, TrainingUpdate? learningUpdate)
    {
        session.SendNotification("OnServerImplantsChanged", "clientID", new PyList([]));
        if (spaceLink?.LearningChanged is { } announce)
            await announce(characterId, learningUpdate);
    }

    private async ValueTask<PyValue> Install(ServiceCall call)
    {
        var location = DockedLocation(call.Session);
        if (call.Session.CharacterId is not { } characterId || location == 0)
            throw MachoErrors.ThrowUserError("NotAtStation");
        if (await ValidateInstallJumpClone(call) is PyList { Items.Count: > 0 } problems)
        {
            var first = problems.Items[0];
            var label = first is PyStr text ? text.Value : (first as PyTuple)?.Items[0] is PyStr tupleLabel ? tupleLabel.Value : "UI/Medical/Errors/UnknownValidationError";
            if (label == CloneFacilityRequired)
                throw MachoErrors.ThrowUserError("JumpCharNoCloneBayHere");
            throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(label)));
        }

        JumpCloneInstall install;
        if (IsStationDock(call.Session))
        {
            install = new JumpCloneInstall(location, "station", JumpCloneInstallFee);
        }
        else
        {
            var bay = await StructureBay(characterId, location, call.Cancellation)
                ?? throw MachoErrors.ThrowUserError("JumpCharNoCloneBayHere");
            if (!_installQuotes.TryGetValue(call.Session, out var quote) || quote.CharacterId != characterId ||
                quote.LocationId != location || quote.OwnerCorporationId != bay.OwnerCorporationId || quote.Fee < bay.Fee)
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify",
                    new PyStr("The clone installation fee must be confirmed. Start the installation again to review the current fee.")));
            install = new JumpCloneInstall(location, "structure", quote.Fee, bay.OwnerCorporationId);
        }
        try
        {
            if (await Store().InstallAsync(characterId, install, call.Cancellation) is null)
                throw await NotEnoughMoney(characterId, install.Fee, call.Cancellation);
        }
        catch (JumpCloneInstallRefusedException refused)
        {
            throw InstallRefusal(refused);
        }
        Invalidate(call.Session, location, characterId);
        return PyNone.Instance;
    }

    /// <summary>The not-enough-money refusal with the fee and the character's balance (the client's NotEnoughMoney).</summary>
    private async ValueTask<MachoWrappedException> NotEnoughMoney(long characterId, decimal fee, CancellationToken cancellationToken)
    {
        var balance = await Store().IskBalanceAsync(characterId, cancellationToken);
        return MachoErrors.ThrowUserError("NotEnoughMoney", ("amount", new PyReal((double)fee)), ("balance", new PyReal((double)balance)));
    }

    private async ValueTask<(decimal Fee, long OwnerCorporationId)> CloneJumpFee(ServiceCall call)
    {
        var location = DockedLocation(call.Session);
        if (!IsStationDock(call.Session) && call.Session.CharacterId is { } characterId
            && await StructureBay(characterId, location, call.Cancellation) is { } bay)
            return (bay.Fee, bay.OwnerCorporationId);
        return (JumpCloneInstallFee, 0);
    }

    private IJumpCloneStore Store() => store ?? throw new InvalidOperationException("the jump clones are not wired on this server");

    private IJumpCloneSpace Space() => spaceLink?.Space ?? throw new InvalidOperationException("the ship and structure clones are not wired on this server");

    private static MachoWrappedException InstallRefusal(JumpCloneInstallRefusedException refused)
    {
        if (refused.Reason == "STATION_CLONE_FACILITY_UNAVAILABLE")
            return MachoErrors.ThrowUserError("JumpCharNoCloneBayHere");
        return MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(refused.Reason switch
        {
            "SKILL_REQUIRED" => "UI/Medical/JumpCloneSkillReqNotMet",
            "CLONE_LIMIT" => "UI/Medical/JumpCloneUsageAndCapacity",
            "SHIP_CAPACITY" => "Clone bay is full",
            _ => "Jump clone installation unavailable",
        })));
    }

    private static MachoWrappedException CloneJumpCooldown() =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", Py.Tuple(new PyInt(101),
            new PyStr("UI/CharacterSheet/CharacterSheetWindow/JumpCloneScroll/JumpCooldownError"))));

    private async ValueTask ThrowCloneJumpRefusal(string refusal, long characterId, decimal fee, CancellationToken cancellationToken)
    {
        switch (refusal)
        {
            case "MUST_LEAVE_SHIP":
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("You must leave your ship before jumping clones")));
            case "INSUFFICIENT_FUNDS":
                throw await NotEnoughMoney(characterId, fee, cancellationToken);
            case "COOLDOWN_ACTIVE":
                throw CloneJumpCooldown();
            default:
                throw MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr("Jump clone not found")));
        }
    }

    private async ValueTask<StructureCloneBay?> StructureBay(long characterId, long structureId, CancellationToken cancellationToken) =>
        spaceLink?.Space is { } space ? await space.StructureBayAsync(characterId, structureId, cancellationToken) : null;


    private static async ValueTask<bool> InCloneRange(IJumpCloneSpace space, ClientSession offering, ShipCloneBay ship, ClientSession target, long? targetShip, CancellationToken cancellationToken)
    {
        if (ship.MaxOperationalDistance <= 0 || targetShip is null)
            return false;
        return await space.DistanceAsync(offering, ship.ShipId, target, targetShip.Value, cancellationToken) is { } distance
            && distance <= ship.MaxOperationalDistance;
    }

    private static PyList OfferPayload(long offeringCharacterId, long targetCharacterId, long shipId) =>
        new([new PyLong(offeringCharacterId), new PyLong(targetCharacterId), new PyLong(shipId), new PyInt(0)]);

    private async ValueTask<JumpCloneSnapshot> Snapshot(ServiceCall call) =>
        call.Session.CharacterId is { } characterId
            ? await Store().ReadAsync(characterId, call.Cancellation)
            : new JumpCloneSnapshot([], 0);

    /// <summary>The station or structure the session is docked in (the ship is not a dock); 0 in space.</summary>
    private static long DockedLocation(ClientSession session)
    {
        var station = (long?)session.GetInt("stationid");
        if (station is > 0)
            return station.Value;
        var structure = (long?)session.GetInt("structureid");
        return structure is > 0 && structure != (long?)session.GetInt("shipid") ? structure.Value : 0;
    }

    private static bool IsStationDock(ClientSession session) => (long?)session.GetInt("stationid") is > 0;

    private static PyValue CloneRows(IReadOnlyList<JumpCloneRecord> clones) => Py.Rowset(
        ["jumpCloneID", "locationID", "cloneName"],
        clones.Select(clone => (PyValue)new PyList([new PyLong(clone.JumpCloneId), new PyLong(clone.LocationId), new PyWString(clone.Name)])).ToArray());

    private static PyValue ImplantRows(IReadOnlyList<JumpCloneRecord> clones) => Py.Rowset(
        ["jumpCloneID", "typeID"],
        clones.SelectMany(clone => clone.ImplantTypeIds.Select(typeId =>
            (PyValue)new PyList([new PyLong(clone.JumpCloneId), new PyInt(typeId)]))).ToArray());


    private static void Invalidate(ClientSession session, long locationId, long ownerId)
    {
        session.SendNotification("OnJumpCloneCacheInvalidated", "clientID");
        if (locationId == 0)
            return;
        session.SendNotification("OnStationJumpCloneCacheInvalidated", "clientID", new PyLong(locationId), new PyLong(ownerId));
        InvalidateShip(session, locationId, ownerId);
    }

    private static void InvalidateShip(ClientSession session, long locationId, long ownerId) =>
        session.SendNotification("OnShipJumpCloneCacheInvalidated", "clientID", new PyLong(locationId), new PyLong(ownerId));

    private static long? Number(PyValue value) => value switch { PyInt i => i.Value, PyLong l => l.Value, PyReal r => (long)r.Value, _ => null };
}
