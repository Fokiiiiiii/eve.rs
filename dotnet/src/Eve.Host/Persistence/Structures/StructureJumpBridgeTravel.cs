using Eve.Dogma;
using Eve.Events;
using Eve.Host.Persistence;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Scheduler;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using System.Runtime.CompilerServices;

namespace Eve.Host;

/// <summary>Executes the V24 Ansiblex RPC against the persisted structures, inventory and wallet.</summary>
internal sealed class StructureJumpBridgeTravel(
    NpgsqlDataSource database,
    StructureStore structures,
    PgItemStore items,
    DogmaStatic dogma,
    PersistenceStructureDirectoryReadModel directory,
    SpaceSessions? space,
    SolarSystemCatalog systems,
    WalletTransactions wallets,
    EventBus events,
    DurableScheduler scheduler,
    Func<long, CancellationToken, Task<long?>>? fuelReturnStation,
    AnsiblexComponent? component)
{
    private sealed record AcceptedJump(long SourceStructureId, PyValue Result);

    private sealed class SessionJumpState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public AcceptedJump? Accepted { get; set; }
    }

    private readonly ConditionalWeakTable<ClientSession, SessionJumpState> _sessionJumps = new();

    private const int AnsiblexTypeId = 35_841;
    private const int JumpBridgeServiceId = StructureServiceIds.JumpBridge;
    private const int JumpBridgeServiceSettingId = 34;
    internal const int LiquidOzoneTypeId = 16_273;
    private const int StructureFuelBayFlag = 172;
    private const int JournalRefType = 140;
    private const double MaximumRangeLy = 5;
    private const double MaximumShipMassKg = 1_480_000_000;
    private const int CorporationWalletKey = 1_001;
    internal const string RefundJobKind = "space.ansiblex.refund";

    private sealed record ReservedFuel(long ItemId, long OwnerId, long Quantity);
    private sealed record Reservation(long StructureId, long CharacterId, long CorporationId, decimal Fee, ReservedFuel[] Fuel,
        double CapacitorSpent = 0);
    private sealed record CapacitorChanged(long StructureId, long Revision);
    private const string CapacitorChangedTopic = "structure.ansiblex.capacitor_changed";

    public void RegisterRecovery()
    {
        scheduler.Register(RefundJobKind, RefundAsync);
        if (space is null)
            return;
        space.ReadJumpBridgeInfo = ReadComponentAsync;
        events.Subscribe("structure.ansiblex.capacitor_scene", [CapacitorChangedTopic], async (context, token) =>
        {
            var change = context.Event.Payload<CapacitorChanged>()
                ?? throw new InvalidDataException("Missing Ansiblex capacitor update.");
            if (!await space.SetJumpBridgeChargeRevisionAsync(change.StructureId, change.Revision, token))
                throw new SimUnavailableException("The Ansiblex capacitor update could not be sent.");
        }, startAt: StartAt.Beginning);
    }

    internal async ValueTask<PyValue> ReadComponentAsync(ServiceCall call, long structureId)
    {
        if (space is null || !space.IsInSpace(call.Session) || space.ShipIdOf(call.Session) is null)
            return PyNone.Instance;
        var travel = await directory.GetJumpBridgeTravelStateAsync(call, structureId, call.Cancellation);
        if (travel is not { CharacterHasAccess: true } || space.SolarSystemOf(call.Session) != travel.SolarSystemId ||
            await structures.GetAsync(structureId, call.Cancellation) is not { TypeId: AnsiblexTypeId, Snapshot.DestroyedMs: 0 } record ||
            record.SolarSystemId != travel.SolarSystemId)
            return PyNone.Instance;

        var at = scheduler.Now;
        var (capacity, recharge) = await CapacitorModelAsync(call.Cancellation);
        var available = AnsiblexCapacitor.Read(record, capacity, at).ChargeAt(at, capacity, recharge);
        var validShip = await ShipCanUseBridgeAsync(call.Session, call.Cancellation);
        return new PyObjectEx(ObjectExKind.Ex1, Py.Tuple(
            new PyToken("jumpbridge.common.jump_bridge_authorized_info.JumpBridgeAuthorizedInfo"),
            Py.Tuple(validShip ? PyBool.True : PyBool.False, new PyReal(available))), [], []);
    }

    private async ValueTask<bool> ShipCanUseBridgeAsync(ClientSession session, CancellationToken token)
    {
        if (space is null || await space.ActiveShipMassAsync(session, token) is not { } mass || mass > MaximumShipMassKg ||
            space.ShipTypeIdOf(session) is not { } typeId)
            return false;
        if (component is null)
            return true;
        await dogma.EnsureTypesAsync([typeId], token);
        return !await dogma.TypeListNamesAsync(component.RestrictionTypeList, typeId, token);
    }

    private async ValueTask<(double Capacity, double RechargeMs)> CapacitorModelAsync(CancellationToken token)
    {
        await dogma.EnsureTypesAsync([AnsiblexTypeId], token);
        var type = dogma.Type(AnsiblexTypeId);
        var capacity = type?.Attributes.GetValueOrDefault(482) ?? 0;
        var recharge = type?.Attributes.GetValueOrDefault(55) ?? 0;
        return (double.IsFinite(capacity) && capacity > 0 ? capacity : 0,
            double.IsFinite(recharge) && recharge > 0 ? recharge : 0);
    }

    private async Task SaveChargeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId,
        AnsiblexCapacitor before, double charge, long at, CancellationToken token)
    {
        var revision = checked(before.Revision + 1);
        await structures.SaveAnsiblexCapacitorAsync(connection, transaction, structureId, charge, at, revision, token);
        await events.PublishInTransactionAsync(connection, transaction, CapacitorChangedTopic,
            new CapacitorChanged(structureId, revision), $"structure:{structureId}", token);
    }

    private async Task RefundAsync(JobContext job, CancellationToken token)
    {
        var reservation = job.Payload<Reservation>() ?? throw new InvalidDataException("Missing Ansiblex payment.");
        if (job.Key is not { } refundKey ||
            reservation.StructureId <= 0 || reservation.CharacterId <= 0 || reservation.CorporationId <= 0 ||
            reservation.Fee < 0 || !double.IsFinite(reservation.CapacitorSpent) || reservation.CapacitorSpent < 0 ||
            reservation.Fuel is not { Length: > 0 } ||
            reservation.Fuel.Any(fuel => fuel.ItemId <= 0 || fuel.OwnerId <= 0 || fuel.Quantity <= 0))
            throw new InvalidDataException("Invalid Ansiblex payment.");

        var structure = await structures.GetAsync(job.Connection, job.Transaction, reservation.StructureId, true, token);
        var returnToBay = structure is { Snapshot.DestroyedMs: 0 } && structure.OwnerCorporationId == reservation.CorporationId;
        var changes = new List<ItemChanged>();
        foreach (var fuel in reservation.Fuel)
        {
            if (!returnToBay)
            {
                var station = fuelReturnStation is null ? null : await fuelReturnStation(fuel.OwnerId, token);
                if (station is not > 0)
                    throw new InvalidOperationException($"No delivery station for Ansiblex fuel owner {fuel.OwnerId}.");
                await items.CreateAsync(job.Connection, job.Transaction,
                    new NewItem(LiquidOzoneTypeId, fuel.OwnerId, station.Value, ItemFlags.CorpDeliveries, fuel.Quantity), token);
                continue;
            }

            var stack = await items.LockAndGetAsync(job.Connection, job.Transaction, fuel.ItemId, token);
            if (stack is { Singleton: false, TypeId: LiquidOzoneTypeId, Flag: StructureFuelBayFlag } &&
                stack.LocationId == reservation.StructureId && stack.OwnerId == fuel.OwnerId)
            {
                var after = stack with { Quantity = checked(stack.Quantity + fuel.Quantity) };
                await items.SetQuantityAsync(job.Connection, job.Transaction, stack.Id, after.Quantity, token);
                changes.Add(new ItemChanged(after, stack.LocationId, stack.Flag, stack.Quantity));
            }
            else
            {
                var id = await items.CreateAsync(job.Connection, job.Transaction,
                    new NewItem(LiquidOzoneTypeId, fuel.OwnerId, reservation.StructureId, StructureFuelBayFlag, fuel.Quantity), token);
                changes.Add(new ItemChanged(new Item(id, LiquidOzoneTypeId, fuel.OwnerId, reservation.StructureId,
                    StructureFuelBayFlag, fuel.Quantity, false, null), CharacterShips.JunkLocation, StructureFuelBayFlag, 0));
            }
        }

        if (reservation.CapacitorSpent > 0 && structure is { Snapshot.DestroyedMs: 0, TypeId: AnsiblexTypeId })
        {
            var (capacity, recharge) = await CapacitorModelAsync(token);
            if (capacity <= 0)
                throw new InvalidOperationException("The static data for an Ansiblex capacitor refund is unavailable.");
            var saved = AnsiblexCapacitor.Read(structure, capacity, job.NowMs);
            var restored = Math.Min(capacity, saved.ChargeAt(job.NowMs, capacity, recharge) + reservation.CapacitorSpent);
            await SaveChargeAsync(job.Connection, job.Transaction, reservation.StructureId, saved, restored, job.NowMs, token);
        }

        var settlement = reservation.Fee > 0
            ? await wallets.TransferAsync(job.Connection, job.Transaction,
                new WalletAccount(reservation.CorporationId, CorporationWalletKey), new WalletAccount(reservation.CharacterId),
                reservation.Fee, JournalRefType, "Ansiblex jump bridge refund", job.NowMs,
                refundKey,
                $"structure:{reservation.StructureId}", token, referenceId: reservation.StructureId)
            : null;
        if (changes.Count > 0)
            await events.PublishInTransactionAsync(job.Connection, job.Transaction, StructureFuelBayNotifications.Topic,
                new StructureFuelBayItemsChanged(reservation.StructureId, changes), $"structure:{reservation.StructureId}", token);
        job.AfterCommit(_ =>
        {
            Announce(settlement);
            events.Wake();
            space?.ExpireJumpReservation(reservation.CharacterId, refundKey);
            return Task.CompletedTask;
        });
    }

    private void Announce(WalletSettlement? settlement)
    {
        if (settlement is not null)
            foreach (var entry in settlement.Entries)
                wallets.AnnounceCommitted(new WalletBalanceChange(entry.OwnerId, entry.AccountKey, entry.Balance));
    }

    internal static bool IsWithinRange(double? distanceLy) => distanceLy is >= 0 and <= MaximumRangeLy + 0.000001;

    public async ValueTask<PyValue> TravelAsync(ServiceCall call)
    {
        var structureId = call.Arg(0) switch
        {
            PyInt value when value.Value > 0 => value.Value,
            PyLong value when value.Value > 0 => value.Value,
            _ => 0,
        };
        if (structureId <= 0)
            throw Notify("That jump bridge is no longer available.");

        // A lost RPC reply may be retried while the simulation is still completing the accepted jump. Replay
        // the successful session-change result for this session/source instead of charging again or exposing
        // the simulation's generic "jump in progress" error to the client.
        var sessionJump = _sessionJumps.GetValue(call.Session, static _ => new SessionJumpState());
        await sessionJump.Gate.WaitAsync(call.Cancellation).ConfigureAwait(false);
        try
        {
            if (sessionJump.Accepted is { } accepted)
            {
                if (space?.IsStructureJumpPending(call.Session, accepted.SourceStructureId) == true)
                {
                    if (accepted.SourceStructureId == structureId)
                        return accepted.Result;
                    throw Notify("Another jump bridge activation is still pending.");
                }

                sessionJump.Accepted = null;
            }

            return await TravelCoreAsync(call, structureId, sessionJump).ConfigureAwait(false);
        }
        finally
        {
            sessionJump.Gate.Release();
        }
    }

    private async ValueTask<PyValue> TravelCoreAsync(ServiceCall call, long structureId, SessionJumpState sessionJump)
    {
        if (space is null || call.Session.CharacterId is not { } characterId ||
            space.ShipIdOf(call.Session) is not { } shipId || !space.IsInSpace(call.Session))
            throw Notify("You need an active ship to use a jump bridge.");

        var travel = await directory.GetJumpBridgeTravelStateAsync(call, structureId, call.Cancellation);
        if (travel is null)
            throw MachoErrors.ThrowUserError("NoLinkToDestination");
        var currentSystem = space.SolarSystemOf(call.Session);
        if (currentSystem != travel.SolarSystemId)
            throw Notify("You are not in the same solar system as that jump bridge.");
        await using var connection = await database.OpenConnectionAsync(call.Cancellation);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation);
        if (!travel.SourceServiceOnline)
            throw MachoErrors.ThrowUserError("StructureServiceUnavailable");
        var locked = new Dictionary<long, StructureRecord>();
        foreach (var id in new[] { structureId, travel.DestinationStructureId }.Where(id => id > 0).Order())
        {
            var record = await structures.GetAsync(connection, transaction, id, true, call.Cancellation);
            if (record is null || record.Snapshot.DestroyedMs > 0 || record.TypeId != AnsiblexTypeId)
                throw Notify("That jump bridge is no longer available.");
            locked.Add(id, record);
        }

        var sourceRecord = locked[structureId];
        if (sourceRecord.SolarSystemId != travel.SolarSystemId ||
            !await StructureServiceOnlineAsync(connection, transaction, structureId, call.Cancellation))
            throw MachoErrors.ThrowUserError("StructureServiceUnavailable");
        if (await HasProximityConflictAsync(connection, transaction, sourceRecord, call.Cancellation))
            throw MachoErrors.ThrowUserError("StructureServiceUnavailable");
        if (!travel.CharacterHasAccess)
            throw MachoErrors.ThrowUserError("ActivateJumpBridgeDenied");
        if (travel.DestinationStructureId <= 0)
            throw MachoErrors.ThrowUserError("NoLinkToDestination");

        var destination = locked[travel.DestinationStructureId];
        if (StructureStore.JumpBridgeDestination(sourceRecord.Doc) != destination.SolarSystemId ||
            StructureStore.JumpBridgeDestination(destination.Doc) != sourceRecord.SolarSystemId)
            throw MachoErrors.ThrowUserError("NoLinkToDestination");
        if (destination.SolarSystemId != travel.DestinationSolarSystemId || !travel.DestinationServiceOnline ||
            !await StructureServiceOnlineAsync(connection, transaction, destination.Snapshot.StructureId, call.Cancellation))
            throw MachoErrors.ThrowUserError("StructureServiceUnavailable");
        if (await HasProximityConflictAsync(connection, transaction, destination, call.Cancellation))
            throw MachoErrors.ThrowUserError("StructureServiceUnavailable");

        var sourcePosition = await space.PositionOfAsync(call.Session, sourceRecord.Snapshot.StructureId, call.Cancellation);
        var shipPosition = await space.PositionOfAsync(call.Session, shipId, call.Cancellation);
        if (sourcePosition is not { } sourceAt || shipPosition is not { } shipAt ||
            sourceAt.SolarSystemId != currentSystem || shipAt.SolarSystemId != currentSystem)
            throw Notify("That jump bridge is not reachable from your current location.");
        var surfaceDistance = Distance(sourceAt.X, sourceAt.Y, sourceAt.Z,
            shipAt.X, shipAt.Y, shipAt.Z) - Math.Max(0, sourceAt.Radius ?? 0) - Math.Max(0, shipAt.Radius ?? 0);
        if (Math.Max(0, surfaceDistance) > SpaceSessions.StructureJumpRangeMeters)
            throw MachoErrors.ThrowUserError("NotCloseEnoughToJump", ("maxdist", new PyInt(SpaceSessions.StructureJumpRangeMeters)));
        if (await space.IsWarpScrambledAsync(call.Session, call.Cancellation))
            throw Notify("You cannot use an Ansiblex while warp disrupted.");

        var distanceLy = systems.LightYearsBetween(sourceRecord.SolarSystemId, destination.SolarSystemId);
        if (!IsWithinRange(distanceLy))
            throw Notify("That jump bridge connection is beyond the maximum Ansiblex range.");
        var shipMass = await space.ActiveShipMassAsync(call.Session, call.Cancellation);
        if (shipMass is not { } mass || !double.IsFinite(mass) || mass <= 0)
            throw Notify("You need an active ship to use a jump bridge.");
        if (mass > MaximumShipMassKg)
            throw MachoErrors.ThrowUserError("CannotUseJumpGateShipTooHeavy");

        if (component is not null && !await ShipCanUseBridgeAsync(call.Session, call.Cancellation))
        {
            var activeTypeId = space.ShipTypeIdOf(call.Session);
            throw MachoErrors.ThrowUserError("JumpBridgeRestrictedShip",
                ("shipName", new PyStr(activeTypeId is { } typeId ? dogma.Type(typeId)?.Name ?? "" : "")));
        }

        var chargeAt = scheduler.Now;
        var spent = 0d;
        var availableCharge = 0d;
        AnsiblexCapacitor savedCharge = default;
        if (component is { } rules)
        {
            var baseCost = await space.JumpBridgeBaseCostAsync(call.Session, call.Cancellation);
            var (capacity, recharge) = await CapacitorModelAsync(call.Cancellation);
            if (baseCost is not { } baseUnits || capacity <= 0 || recharge <= 0 ||
                rules.Cost(baseUnits, systems, travel.AllianceCapital, destination.SolarSystemId) is not { } required)
                throw MachoErrors.ThrowUserError("StructureServiceUnavailable");
            spent = required;
            savedCharge = AnsiblexCapacitor.Read(sourceRecord, capacity, chargeAt);
            availableCharge = savedCharge.ChargeAt(chargeAt, capacity, recharge);
            if (spent > availableCharge)
                throw MachoErrors.ThrowUserError("JumpBridgeCapacitorLow", ("requiredCapacitor", new PyReal(spent)));
        }

        var ozoneRequired = Math.Max(50L, checked((long)Math.Ceiling(mass * (distanceLy ?? 0) * 0.000003 + 50)));
        var fuel = (await items.LockContainerAsync(connection, transaction, structureId, call.Cancellation))
            .Where(item => item.TypeId == LiquidOzoneTypeId && item.Flag == StructureFuelBayFlag &&
                (item.Singleton ? 1 : item.Quantity) > 0)
            .OrderBy(item => item.Id)
            .ToArray();
        var availableOzone = fuel.Sum(item => item.Singleton ? 1L : item.Quantity);
        if (availableOzone < ozoneRequired)
            throw Notify("That jump bridge does not have enough Liquid Ozone.");

        var refundKey = $"ansiblex:{Guid.NewGuid():N}:refund";
        async ValueTask Reserve(CancellationToken cancellationToken)
        {
            var remaining = ozoneRequired;
            var reservedFuel = new List<ReservedFuel>();
            var changes = new List<ItemChanged>();
            var remainingByType = new Dictionary<int, long>();
            foreach (var item in fuel)
            {
                var quantity = item.Singleton ? 1 : item.Quantity;
                var taken = Math.Min(remaining, quantity);
                if (taken > 0)
                {
                    Item after;
                    if (taken == quantity)
                    {
                        await items.DeleteAsync(connection, transaction, item.Id, cancellationToken);
                        after = item with { LocationId = CharacterShips.JunkLocation };
                    }
                    else
                    {
                        after = item with { Quantity = item.Quantity - taken };
                        await items.SetQuantityAsync(connection, transaction, item.Id, after.Quantity, cancellationToken);
                    }
                    changes.Add(new ItemChanged(after, structureId, item.Flag, item.Quantity));
                    reservedFuel.Add(new ReservedFuel(item.Id, item.OwnerId, taken));
                    remaining -= taken;
                }
                var left = quantity - taken;
                if (left > 0)
                    remainingByType[item.TypeId] = remainingByType.GetValueOrDefault(item.TypeId) + left;
            }
            if (remaining != 0)
                throw new InvalidOperationException("locked Ansiblex Liquid Ozone stacks became short");
            if (changes.Count > 0)
                await events.PublishInTransactionAsync(connection, transaction, StructureFuelBayNotifications.Topic,
                    new StructureFuelBayItemsChanged(structureId, changes,
                        remainingByType.Select(pair => new StructureFuelRemaining(pair.Key, pair.Value)).ToArray()),
                    $"structure:{structureId}", cancellationToken);

            if (spent > 0)
                await SaveChargeAsync(connection, transaction, structureId, savedCharge, availableCharge - spent, chargeAt, cancellationToken);

            await scheduler.ScheduleAsync(connection, transaction,
                new JobSpec(RefundJobKind, scheduler.Now + SpaceJumpDrive.SpoolGraceMs)
                {
                    Key = refundKey,
                    Payload = new Reservation(structureId, characterId, sourceRecord.OwnerCorporationId, 0m, reservedFuel.ToArray(), spent),
                }, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            events.Wake();
        }

        var result = await space.StructureJumpAsync(call.Session, structureId, destination.SolarSystemId,
            destination.Snapshot.StructureId, null, call.Cancellation, Reserve,
            (db, tx, token) => scheduler.CancelAsync(db, tx, RefundJobKind, refundKey, token), refundKey);
        sessionJump.Accepted = new AcceptedJump(structureId, result);
        return result;
    }

    private async Task<bool> StructureServiceOnlineAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long structureId, CancellationToken cancellationToken)
    {
        var services = await structures.ServicesAsync(connection, transaction, structureId, cancellationToken);
        return services.GetValueOrDefault(JumpBridgeServiceId) == ServiceState.Online;
    }

    private async Task<bool> HasProximityConflictAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, StructureRecord structure, CancellationToken cancellationToken)
    {
        var records = await structures.ListInSystemAsync(connection, transaction, structure.SolarSystemId, cancellationToken);
        await dogma.EnsureTypesAsync(records.Select(record => record.TypeId), cancellationToken);
        var ownType = dogma.Type(structure.TypeId);
        if (ownType is null || ownType.CategoryId != 65)
            return false;
        var ownRadius = StructureAnchorAuthority.Radius(ownType);
        var ownDistance = StructureAnchorAuthority.DeploymentDistance(ownType);
        foreach (var candidate in records)
        {
            if (candidate.Snapshot.StructureId == structure.Snapshot.StructureId || candidate.Snapshot.DestroyedMs > 0 ||
                dogma.Type(candidate.TypeId) is not { CategoryId: 65 } candidateType)
                continue;
            var candidateDistance = StructureAnchorAuthority.DeploymentDistance(candidateType);
            var minimumDistance = Math.Min(ownDistance, candidateDistance);
            if (minimumDistance <= 0)
                continue;
            var threshold = minimumDistance + ownRadius + StructureAnchorAuthority.Radius(candidateType);
            if (Distance(structure.X, structure.Y, structure.Z, candidate.X, candidate.Y, candidate.Z) < threshold)
                return true;
        }
        return false;
    }

    private static double Distance(double ax, double ay, double az, double bx, double by, double bz)
    {
        var dx = ax - bx;
        var dy = ay - by;
        var dz = az - bz;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static MachoWrappedException Notify(string text) =>
        MachoErrors.ThrowUserError("CustomNotify", ("notify", new PyStr(text)));
}
