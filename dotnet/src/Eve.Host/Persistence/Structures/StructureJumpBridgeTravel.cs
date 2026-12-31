using System.Text.Json.Nodes;
using Eve.Data;
using Eve.Dogma;
using Eve.Events;
using Eve.Host.Persistence;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Scheduler;
using Eve.Sde;
using Eve.Services.Core;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Space;
using Eve.Structures;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using System.Globalization;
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
    Func<CancellationToken, Task<SdeTypeList?>>? readShipRestrictions = null,
    Lazy<Task<double[]?>>? zoneMultipliers = null,
    Func<long, CancellationToken, Task<int?>>? readCapitalSystem = null)
{
    private sealed record AcceptedJump(long SourceStructureId, PyValue Result);

    private sealed class SessionJumpState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public AcceptedJump? Accepted { get; set; }
    }

    private readonly ConditionalWeakTable<ClientSession, SessionJumpState> _sessionJumps = new();

    private const int AnsiblexTypeId = StructureStore.AnsiblexJumpBridgeTypeId;
    private const int CapacitorCapacityAttribute = 482, CapacitorRechargeAttribute = 55, BaseJumpCapacitorCostAttribute = 6364;
    private const int JumpBridgeServiceId = StructureServiceIds.JumpBridge;
    private const int JumpBridgeServiceSettingId = 34;
    internal const int LiquidOzoneTypeId = 16_273;
    private const int StructureFuelBayFlag = 172;
    private const int JournalRefType = 140;
    private const double MaximumRangeLy = 5;
    private const double MaximumShipMassKg = 1_480_000_000;
    private const decimal MaximumIskPerLiquidOzone = 2_000;
    private const string FeeReason = "Ansiblex jump bridge activation";
    private const int CorporationWalletKey = 1_001;
    internal const string RefundJobKind = "space.ansiblex.refund";

    private sealed record ReservedFuel(long ItemId, long OwnerId, long Quantity);
    private sealed record Reservation(long StructureId, long CharacterId, long CorporationId, decimal Fee, ReservedFuel[] Fuel,
        bool FeeEscrowed = false, double CapacitorCostGJ = 0);

    public void RegisterRecovery()
    {
        scheduler.Register(RefundJobKind, RefundAsync);
        if (space is null)
            return;
        space.ReadJumpBridgeInfo = ReadComponentAsync;
        if (zoneMultipliers is not null)
            events.Subscribe("structure-jump-bridge-capacitor", [StructureFuelBayNotifications.Topic], (context, _) =>
            {
                if (context.Event.Payload<StructureFuelBayItemsChanged>() is { JumpBridgeCapacitorVersion: > 0 } change)
                    context.AfterCommit(_ =>
                    {
                        space.JumpBridgeChargeChanged(change.StructureId, change.JumpBridgeCapacitorVersion);
                        return Task.CompletedTask;
                    });
                return Task.CompletedTask;
            });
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

        await dogma.EnsureTypesAsync([AnsiblexTypeId], call.Cancellation);
        var available = zoneMultipliers is not null && await zoneMultipliers.Value.WaitAsync(call.Cancellation) is not null
            ? CapacitorAt(record, scheduler.Now).Charge
            : dogma.Type(AnsiblexTypeId)?.Attributes.GetValueOrDefault(CapacitorCapacityAttribute) ?? 0;
        var validShip = await RestrictedShipAsync(call.Session, call.Cancellation) is null &&
            await space.ActiveShipMassAsync(call.Session, call.Cancellation) is > 0 and <= MaximumShipMassKg;
        return new PyObjectEx(ObjectExKind.Ex1, Py.Tuple(
            new PyToken("jumpbridge.common.jump_bridge_authorized_info.JumpBridgeAuthorizedInfo"),
            Py.Tuple(validShip ? PyBool.True : PyBool.False, new PyReal(available))), [], []);
    }

    private async Task<TypeDef?> RestrictedShipAsync(ClientSession session, CancellationToken token)
    {
        if (space?.ShipTypeIdOf(session) is not { } typeId || readShipRestrictions is null ||
            await readShipRestrictions(token) is not { } restrictions)
            return null;

        await dogma.EnsureTypesAsync([typeId], token);
        return dogma.Type(typeId) is { } type && restrictions.Names(typeId, type.GroupId, type.CategoryId) ? type : null;
    }

    private (double Charge, double Capacity) CapacitorAt(StructureRecord structure, long now)
    {
        var attributes = dogma.Type(structure.TypeId)?.Attributes;
        var capacity = attributes?.GetValueOrDefault(CapacitorCapacityAttribute) ?? 0;
        if (structure.Doc["jumpBridgeCapacitor"] is not JsonObject saved || capacity <= 0)
            return (capacity, capacity);

        var charge = Math.Clamp(StoredJson.Number(saved["chargeGJ"]), 0, capacity);
        var elapsed = Math.Max(0, now - StoredJson.Integer(saved["atMs"], now));
        var recharge = attributes?.GetValueOrDefault(CapacitorRechargeAttribute) ?? 0;
        if (recharge <= 0 || elapsed <= 0)
            return (charge, capacity);

        // JumpBridgeValuesAccess.current_charge_value starts from the last reported GJ.
        var ratio = 1 + (Math.Sqrt(charge / capacity) - 1) * Math.Exp(-5.0 * elapsed / recharge);
        return (ratio * ratio * capacity, capacity);
    }

    private async Task RefundAsync(JobContext job, CancellationToken token)
    {
        var reservation = job.Payload<Reservation>() ?? throw new InvalidDataException("Missing Ansiblex payment.");
        if (job.Key is not { } refundKey ||
            reservation.StructureId <= 0 || reservation.CharacterId <= 0 || reservation.CorporationId <= 0 ||
            reservation.Fee < 0 || !double.IsFinite(reservation.CapacitorCostGJ) || reservation.CapacitorCostGJ < 0 ||
            reservation.Fuel is null ||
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

        long capacitorVersion = 0;
        if (returnToBay && reservation.CapacitorCostGJ > 0)
        {
            await dogma.EnsureTypesAsync([AnsiblexTypeId], token);
            var current = CapacitorAt(structure!, job.NowMs);
            capacitorVersion = await structures.SaveJumpBridgeCapacitorAsync(job.Connection, job.Transaction, reservation.StructureId,
                Math.Min(current.Capacity, current.Charge + reservation.CapacitorCostGJ), job.NowMs, token);
        }

        WalletSettlement? settlement = null;
        var deferredLegacyFee = false;
        try
        {
            if (reservation.Fee > 0)
                settlement = reservation.FeeEscrowed
                    ? await wallets.AdjustAsync(job.Connection, job.Transaction, new WalletAccount(reservation.CharacterId),
                        reservation.Fee, reservation.CorporationId, JournalRefType, "Ansiblex jump bridge refund", job.NowMs,
                        refundKey, $"structure:{reservation.StructureId}", token, referenceId: reservation.StructureId)
                    : await wallets.TransferAsync(job.Connection, job.Transaction,
                        new WalletAccount(reservation.CorporationId, CorporationWalletKey), new WalletAccount(reservation.CharacterId),
                        reservation.Fee, JournalRefType, "Ansiblex jump bridge refund", job.NowMs,
                        refundKey, $"structure:{reservation.StructureId}", token, referenceId: reservation.StructureId);
        }
        catch (InsufficientFundsException) when (!reservation.FeeEscrowed && reservation.Fuel.Length > 0)
        {
            // Older reservations paid the corporation immediately. Return fuel now, and retain the
            // unpaid fee as a separate durable job so a failed wallet debit cannot roll back the fuel.
            await scheduler.ScheduleAsync(job.Connection, job.Transaction, new JobSpec(RefundJobKind, job.NowMs)
            {
                Key = refundKey + ":fee",
                Payload = reservation with { Fuel = [], CapacitorCostGJ = 0 },
            }, token);
            deferredLegacyFee = true;
        }
        if (changes.Count > 0 || capacitorVersion > 0)
            await events.PublishInTransactionAsync(job.Connection, job.Transaction, StructureFuelBayNotifications.Topic,
                new StructureFuelBayItemsChanged(reservation.StructureId, changes, JumpBridgeCapacitorVersion: capacitorVersion),
                $"structure:{reservation.StructureId}", token);
        job.AfterCommit(_ =>
        {
            Announce(settlement);
            events.Wake();
            if (deferredLegacyFee) scheduler.Wake();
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
            throw MachoErrors.Notice("That jump bridge is no longer available.");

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
                    throw MachoErrors.Notice("Another jump bridge activation is still pending.");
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
            throw MachoErrors.Notice("You need an active ship to use a jump bridge.");

        var travel = await directory.GetJumpBridgeTravelStateAsync(call, structureId, call.Cancellation);
        if (travel is null)
            throw MachoErrors.ThrowUserError("NoLinkToDestination");
        var currentSystem = space.SolarSystemOf(call.Session);
        if (currentSystem != travel.SolarSystemId)
            throw MachoErrors.Notice("You are not in the same solar system as that jump bridge.");
        // Restoration may wait for damage from an earlier simulation link to commit.
        if (travel is { SourceServiceOnline: true, DestinationServiceOnline: true, CharacterHasAccess: true, DestinationStructureId: > 0 })
            await space.RestoreJumpDestinationAsync(travel.DestinationSolarSystemId, call.Cancellation);
        await using var connection = await database.OpenConnectionAsync(call.Cancellation);
        await using var transaction = await connection.BeginTransactionAsync(call.Cancellation);
        var locked = new Dictionary<long, StructureRecord>();
        foreach (var id in new[] { structureId, travel.DestinationStructureId }.Where(id => id > 0).Order())
        {
            var record = await structures.GetAsync(connection, transaction, id, true, call.Cancellation);
            if (record is null || record.Snapshot.DestroyedMs > 0 || record.TypeId != AnsiblexTypeId)
                throw MachoErrors.Notice("That jump bridge is no longer available.");
            locked.Add(id, record);
        }

        var sourceRecord = locked[structureId];
        if (sourceRecord.SolarSystemId != travel.SolarSystemId || !travel.SourceServiceOnline ||
            !await StructureServiceOnlineAsync(connection, transaction, structureId, call.Cancellation))
            throw ServiceUnavailable(sourceRecord.Name);
        if (await HasProximityConflictAsync(connection, transaction, sourceRecord, call.Cancellation))
            throw ServiceUnavailable(sourceRecord.Name);
        if (!travel.CharacterHasAccess)
            throw MachoErrors.ThrowUserError("ActivateJumpBridgeDenied", ("structureName", new PyStr(sourceRecord.Name)));
        if (travel.DestinationStructureId <= 0)
            throw MachoErrors.ThrowUserError("NoLinkToDestination");

        var destination = locked[travel.DestinationStructureId];
        if (StructureStore.JumpBridgeDestination(sourceRecord.Doc) != destination.SolarSystemId ||
            StructureStore.JumpBridgeDestination(destination.Doc) != sourceRecord.SolarSystemId)
            throw MachoErrors.ThrowUserError("NoLinkToDestination");
        if (destination.SolarSystemId != travel.DestinationSolarSystemId || !travel.DestinationServiceOnline ||
            !await StructureServiceOnlineAsync(connection, transaction, destination.Snapshot.StructureId, call.Cancellation))
            throw ServiceUnavailable(destination.Name);
        if (await HasProximityConflictAsync(connection, transaction, destination, call.Cancellation))
            throw ServiceUnavailable(destination.Name);

        // JumpBridge.ValidateJumpAttempt supplies the localized ship name for a restricted type.
        if (await RestrictedShipAsync(call.Session, call.Cancellation) is { } restrictedShip)
            throw MachoErrors.ThrowUserError("JumpBridgeRestrictedShip", ("shipName", new PyStr(restrictedShip.Name)));

        var sourcePosition = await space.PositionOfAsync(call.Session, sourceRecord.Snapshot.StructureId, call.Cancellation);
        var shipPosition = await space.PositionOfAsync(call.Session, shipId, call.Cancellation);
        if (sourcePosition is not { } sourceAt || shipPosition is not { } shipAt ||
            sourceAt.SolarSystemId != currentSystem || shipAt.SolarSystemId != currentSystem)
            throw MachoErrors.Notice("That jump bridge is not reachable from your current location.");
        var surfaceDistance = Distance(sourceAt.X, sourceAt.Y, sourceAt.Z,
            shipAt.X, shipAt.Y, shipAt.Z) - Math.Max(0, sourceAt.Radius ?? 0) - Math.Max(0, shipAt.Radius ?? 0);
        if (Math.Max(0, surfaceDistance) > SpaceSessions.StructureJumpRangeMeters)
            throw MachoErrors.ThrowUserError("NotCloseEnoughToJump", ("maxdist", new PyInt(SpaceSessions.StructureJumpRangeMeters)));
        if (await space.IsWarpScrambledAsync(call.Session, call.Cancellation))
            throw MachoErrors.Notice("You cannot use an Ansiblex while warp disrupted.");

        var distanceLy = systems.LightYearsBetween(sourceRecord.SolarSystemId, destination.SolarSystemId);
        if (!IsWithinRange(distanceLy))
            throw MachoErrors.Notice("That jump bridge connection is beyond the maximum Ansiblex range.");
        var shipMass = await space.ActiveShipMassAsync(call.Session, call.Cancellation);
        if (shipMass is not { } mass || !double.IsFinite(mass) || mass <= 0)
            throw MachoErrors.Notice("You need an active ship to use a jump bridge.");
        if (mass > MaximumShipMassKg)
            throw MachoErrors.ThrowUserError("CannotUseJumpGateShipTooHeavy",
                ("maxMass", new PyStr(MaximumShipMassKg.ToString("N0", CultureInfo.InvariantCulture))),
                ("shipMass", new PyStr(mass.ToString("N0", CultureInfo.InvariantCulture))));

        var zones = zoneMultipliers is null ? null : await zoneMultipliers.Value.WaitAsync(call.Cancellation);
        double capacitorCost = 0;
        if (zones is not null && space.ShipTypeIdOf(call.Session) is { } shipType)
        {
            var capital = readCapitalSystem is null ? null : await readCapitalSystem(travel.SovereignAllianceId, call.Cancellation);
            var capitalDistance = capital is { } system ? systems.LightYearsBetween(system, travel.DestinationSolarSystemId) : null;
            var zone = capitalDistance switch { <= 5 => 0, <= 10 => 1, <= 15 => 2, <= 20 => 3, _ => 4 };
            await dogma.EnsureTypesAsync([shipType, AnsiblexTypeId], call.Cancellation);
            capacitorCost = (dogma.Type(shipType)?.Attributes.GetValueOrDefault(BaseJumpCapacitorCostAttribute) ?? 0) * zones[zone];
            if (CapacitorAt(sourceRecord, scheduler.Now).Charge + 1e-6 < capacitorCost)
                throw MachoErrors.ThrowUserError("JumpBridgeCapacitorLow",
                    ("requiredCapacitor", Py.Number(checked((long)Math.Ceiling(capacitorCost)))));
        }

        // V24.01 (2026-09-21) replaced the Liquid Ozone and its fee by the capacitor.
        var ozoneRequired = zones is not null ? 0 : Math.Max(50L, checked((long)Math.Ceiling(mass * (distanceLy ?? 0) * 0.000003 + 50)));
        var fuel = (await items.LockContainerAsync(connection, transaction, structureId, call.Cancellation))
            .Where(item => item.TypeId == LiquidOzoneTypeId && item.Flag == StructureFuelBayFlag &&
                (item.Singleton ? 1 : item.Quantity) > 0)
            .OrderBy(item => item.Id)
            .ToArray();
        var availableOzone = fuel.Sum(item => item.Singleton ? 1L : item.Quantity);
        if (availableOzone < ozoneRequired)
            throw MachoErrors.Notice("That jump bridge does not have enough Liquid Ozone.");

        var rate = zones is null ? Math.Clamp(travel.IskPerLiquidOzone, 0m, MaximumIskPerLiquidOzone) : 0m;
        var fee = decimal.Round(ozoneRequired * rate, 2, MidpointRounding.AwayFromZero);
        var characterWallet = new WalletAccount(characterId);
        // EVEJS credits a corporation wallet division (CORPORATION_WALLET_KEY_START), not the
        // corporation's master wallet account.
        var corporationWallet = new WalletAccount(sourceRecord.OwnerCorporationId, CorporationWalletKey);
        if (fee > 0)
        {
            var balances = await wallets.LockBalancesAsync(connection, transaction, [characterWallet, corporationWallet], call.Cancellation);
            if (!balances.TryGetValue(characterWallet, out var balance) || balance < fee)
                throw MachoErrors.ThrowUserError("NotEnoughMoney",
                    ("balance", new PyReal((double)(balances.GetValueOrDefault(characterWallet)))),
                    ("amount", new PyReal((double)fee)));
        }

        var key = $"ansiblex:{Guid.NewGuid():N}";
        var refundKey = key + ":refund";
        WalletSettlement? arrivalSettlement = null;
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
            long capacitorVersion = 0;
            if (capacitorCost > 0)
            {
                var now = scheduler.Now;
                capacitorVersion = await structures.SaveJumpBridgeCapacitorAsync(connection, transaction, structureId,
                    Math.Max(0, CapacitorAt(sourceRecord, now).Charge - capacitorCost), now, cancellationToken);
            }
            if (changes.Count > 0 || capacitorVersion > 0)
                await events.PublishInTransactionAsync(connection, transaction, StructureFuelBayNotifications.Topic,
                    new StructureFuelBayItemsChanged(structureId, changes,
                        remainingByType.Select(pair => new StructureFuelRemaining(pair.Key, pair.Value)).ToArray(),
                        JumpBridgeCapacitorVersion: capacitorVersion),
                    $"structure:{structureId}", cancellationToken);

            WalletSettlement? settlement = null;
            if (fee > 0)
            {
                settlement = await wallets.AdjustAsync(connection, transaction, characterWallet, -fee, corporationWallet.OwnerId,
                    JournalRefType, FeeReason, scheduler.Now, key, $"structure:{structureId}", cancellationToken,
                    referenceId: structureId);
            }
            await scheduler.ScheduleAsync(connection, transaction,
                new JobSpec(RefundJobKind, scheduler.Now + SpaceJumpDrive.SpoolGraceMs)
                {
                    Key = refundKey,
                    Payload = new Reservation(structureId, characterId, corporationWallet.OwnerId, fee, reservedFuel.ToArray(), FeeEscrowed: true,
                        CapacitorCostGJ: capacitorCost),
                }, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            Announce(settlement);
            events.Wake();
        }

        var result = await space.StructureJumpAsync(call.Session, structureId, destination.SolarSystemId,
            destination.Snapshot.StructureId, null, call.Cancellation, Reserve,
            async (db, tx, token) =>
            {
                if (!await scheduler.CancelAsync(db, tx, RefundJobKind, refundKey, token))
                    return false;
                if (fee > 0)
                    arrivalSettlement = await wallets.AdjustAsync(db, tx, corporationWallet, fee, characterId,
                        JournalRefType, FeeReason, scheduler.Now, key + ":arrival", $"structure:{structureId}", token, referenceId: structureId);
                return true;
            }, refundKey, afterCommit: () => Announce(arrivalSettlement), destinationRestored: true);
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

    private static MachoWrappedException ServiceUnavailable(string structureName) => MachoErrors.ThrowUserError("StructureServiceUnavailable",
        ("serviceName", new PyStr("jump bridge")), ("structureName", new PyStr(structureName)));
}
