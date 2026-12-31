using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Host.Persistence.Structures;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

public sealed partial class PersistenceStructureAssetSafetyReadModel : Eve.Services.Core.IStructureAssetSafetyReadCallbacks
{
    internal Eve.Events.EventBus? Events { get; init; }
    internal const string WrappedTopic = "structure.asset_safety.wrapped";
    internal sealed record AssetsWrapped(long WrapId, long OwnerId, bool IsCorporation, long StructureId, int TypeId,
        int SystemId, long SenderId, string Name, long CreatedMs, long? StationId, int[] DeliverySystems);

    public static System.Collections.Generic.IReadOnlyList<Eve.Data.Migration> MigrationSet() =>
    [
        new Eve.Data.Migration("0001_asset_safety", """
            CREATE TABLE asset_safety_wraps (
                wrap_id bigint PRIMARY KEY,
                scope smallint NOT NULL CHECK (scope IN (1, 2)),
                owner_id bigint NOT NULL CHECK (owner_id > 0),
                corporation_id bigint NOT NULL DEFAULT 0,
                source_structure_id bigint NOT NULL CHECK (source_structure_id > 0),
                source_system_id integer NOT NULL CHECK (source_system_id > 0),
                source_type_id integer NOT NULL CHECK (source_type_id > 0),
                source_name text NOT NULL,
                system_name text NOT NULL,
                wrap_name text NOT NULL,
                created_at_ms bigint NOT NULL,
                state smallint NOT NULL CHECK (state IN (0, 1, 2)),
                destination_id bigint,
                delivered_at_ms bigint
            );
            CREATE INDEX asset_safety_wraps_owner_state
                ON asset_safety_wraps (scope, owner_id, state, created_at_ms);
            CREATE INDEX asset_safety_wraps_due
                ON asset_safety_wraps (created_at_ms, wrap_id)
                WHERE state = 0;
            CREATE TABLE asset_safety_operation_receipts (
                operation_key text PRIMARY KEY,
                action text NOT NULL,
                wrap_id bigint NOT NULL DEFAULT 0,
                result_state integer NOT NULL,
                created_at_ms bigint NOT NULL
            );
            """),
        new Eve.Data.Migration("0002_corporation_asset_safety_search", """
            CREATE INDEX asset_safety_wraps_corporation_system
                ON asset_safety_wraps (owner_id, source_system_id) WHERE scope = 2 AND state = 0;
            """),
        new Eve.Data.Migration("0003_asset_safety_recovery_receipt", """
            ALTER TABLE asset_safety_operation_receipts ADD COLUMN recovered_item_id bigint;
            """),
    ];

    public static Task MigrateAsync(Npgsql.NpgsqlDataSource source, string schema = DefaultSchema) =>
        Eve.Data.Migrations.ApplyAsync(source, SchemaName(schema), MigrationSet());

    public async System.Threading.Tasks.ValueTask<Eve.Marshal.PyList> GetItemsInSafetyForCharacterAsync(
        long characterId,
        System.Threading.CancellationToken cancellationToken)
    {
        if (characterId <= 0)
            return new Eve.Marshal.PyList([]);

        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new Npgsql.NpgsqlCommand(
            $"""
            SELECT wrap_id, source_system_id, wrap_name, created_at_ms, source_type_id
            FROM {_schema}.asset_safety_wraps
            WHERE scope = $1 AND owner_id = $2 AND state = $3
            ORDER BY created_at_ms, wrap_id
            """, connection);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Personal });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = characterId });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Stored });
        var rows = new System.Collections.Generic.List<(long WrapId, int SourceSystemId, string Name, long CreatedAt, int TypeId)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4)));
        await reader.DisposeAsync();
        if (rows.Count == 0)
            return new Eve.Marshal.PyList([]);

        var data = await CatalogAsync(cancellationToken);
        return new Eve.Marshal.PyList(rows.Select(row => WrapPayload(
            row.WrapId, row.SourceSystemId, row.TypeId, row.Name, row.CreatedAt,
            DefaultStation(row.SourceSystemId, row.TypeId, data))).ToArray());
    }

    public async System.Threading.Tasks.ValueTask<Eve.Marshal.PyList> GetItemsInSafetyForCorpAsync(
        long characterId,
        long corporationId,
        System.Threading.CancellationToken cancellationToken)
    {
        if (characterId <= 0 || corporationId <= 0)
            return new Eve.Marshal.PyList([]);

        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (!await IsCorporationExecutiveAsync(connection, transaction, characterId, corporationId, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return new Eve.Marshal.PyList([]);
        }

        await using var command = new Npgsql.NpgsqlCommand(
            $"""
            SELECT wrap_id, source_system_id, wrap_name, created_at_ms, source_type_id
            FROM {_schema}.asset_safety_wraps
            WHERE scope = $1 AND owner_id = $2 AND state = $3
            ORDER BY created_at_ms, wrap_id
            """, connection, transaction);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Corporation });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = corporationId });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Stored });
        var rows = new System.Collections.Generic.List<(long WrapId, int SourceSystemId, string Name, long CreatedAt, int TypeId)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4)));
        await reader.DisposeAsync();
        if (rows.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new Eve.Marshal.PyList([]);
        }

        var data = await CatalogAsync(cancellationToken);
        var result = rows.Select(row => WrapPayload(
            row.WrapId, row.SourceSystemId, row.TypeId, row.Name, row.CreatedAt,
            DefaultStation(row.SourceSystemId, row.TypeId, data))).ToArray();
        await transaction.CommitAsync(cancellationToken);
        return new Eve.Marshal.PyList(result);
    }

    internal async ValueTask<IReadOnlyList<Eve.Inventory.Item>> ReadStoredCorporationAssetWrapsAsync(
        long corporationId, long? locationId, CancellationToken cancellationToken)
    {
        if (locationId is not null and (< 1 or > int.MaxValue)) return [];

        var locationsByWrap = new Dictionary<long, int>();
        await using (var command = _source.CreateCommand($"""
            SELECT wrap_id, source_system_id FROM {_schema}.asset_safety_wraps
            WHERE scope = {Corporation} AND state = {Stored} AND owner_id = $1
            {(locationId.HasValue ? "AND source_system_id = $2" : "")}
            """))
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = corporationId });
            if (locationId is { } systemId)
                command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = (int)systemId });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                locationsByWrap.Add(reader.GetInt64(0), reader.GetInt32(1));
        }

        // Stored inventory markers have no location until projected at the source system for search.
        var markers = await _items.GetManyAsync(locationsByWrap.Keys, cancellationToken);
        return markers.Where(item => item.OwnerId == corporationId)
            .Select(item => item with { LocationId = locationsByWrap[item.Id] }).ToArray();
    }

    public async System.Threading.Tasks.ValueTask<Eve.Marshal.PyDict> GetWrapNamesAsync(
        long characterId,
        long corporationId,
        System.Collections.Generic.IReadOnlyList<long> wrapIds,
        System.Threading.CancellationToken cancellationToken)
    {
        if (characterId <= 0 || wrapIds.Count == 0)
            return new Eve.Marshal.PyDict([]);

        var mayReadCorp = corporationId > 0 && await IsCorporationExecutiveAsync(characterId, corporationId, cancellationToken);
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new Npgsql.NpgsqlCommand(
            $"""
            SELECT wrap_id, scope, owner_id, wrap_name
            FROM {_schema}.asset_safety_wraps
            WHERE wrap_id = ANY($1) AND state IN ($2, $3)
            ORDER BY wrap_id
            """, connection);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = wrapIds.Distinct().ToArray() });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Stored });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Delivered });
        var entries = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<Eve.Marshal.PyValue, Eve.Marshal.PyValue>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var scope = reader.GetInt16(1);
            var owner = reader.GetInt64(2);
            var allowed = scope == Personal
                ? owner == characterId
                : scope == Corporation && owner == corporationId && mayReadCorp;
            if (allowed)
            {
                entries.Add(new(
                    new Eve.Marshal.PyLong(reader.GetInt64(0)),
                    new Eve.Marshal.PyStr(reader.GetString(3))));
            }
        }
        return new Eve.Marshal.PyDict(entries);
    }

    public async ValueTask<PyValue> GetDefaultAssetSafetyDestinationAsync(long systemId, long typeId, CancellationToken cancellationToken) =>
        NearestStationPayload(DefaultStation(systemId, typeId, await CatalogAsync(cancellationToken)));

    public async System.Threading.Tasks.ValueTask<Eve.Marshal.PyList> GetStructuresICanDeliverToAsync(
        long characterId,
        long corporationId,
        long solarSystemId,
        long structureTypeId,
        System.Threading.CancellationToken cancellationToken)
    {
        if (characterId <= 0 || solarSystemId <= 0)
            return new Eve.Marshal.PyList([]);

        var data = await CatalogAsync(cancellationToken);
        var destinations = new System.Collections.Generic.List<Eve.Marshal.PyValue>();
        foreach (var station in data.Stations.All.Where(s => IsDeliverySystem(solarSystemId, structureTypeId, s.SolarSystemId)).OrderBy(s => s.Id))
            destinations.Add(DestinationPayload(station.Id, station.TypeId, station.SolarSystemId, station.Name));

        var affiliation = await _affiliationOf(characterId, cancellationToken);
        if (corporationId > 0 && affiliation.Corporation == corporationId)
        {
            var rows = await ReadPersistedStructuresAsync(solarSystemId, structureTypeId, data, cancellationToken);
            var snapshots = rows.Count == 0
                ? System.Array.Empty<Eve.Services.Core.StructureDockingAccessSnapshot>()
                : await _structures.GetDockingAccessSnapshotsAsync(
                    characterId, corporationId, affiliation.Alliance ?? 0, rows.Select(r => r.Id).ToArray(), cancellationToken);
            foreach (var row in rows)
            {
                var snapshot = snapshots.FirstOrDefault(s => s.StructureId == row.Id);
                if (snapshot is not null && AllowsDocking(snapshot, characterId, corporationId, affiliation.Alliance ?? 0))
                    destinations.Add(DestinationPayload(row.Id, row.TypeId, row.SystemId, row.Name));
            }
        }

        return new Eve.Marshal.PyList(destinations);
    }

    public async System.Threading.Tasks.ValueTask<bool> MoveEjectTimeGMAsync(
        Eve.Services.ServiceCall call,
        long assetWrapId,
        int days,
        System.Threading.CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (assetWrapId <= 0 || days is not (5 or 30) || call.Session is null ||
            !Eve.Services.GameMasterRoles.Has(call.Session, Eve.Services.GameMasterRoles.Gml))
            return false;

        var deltaMs = checked((long)days * DayMs);
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = new Npgsql.NpgsqlCommand(
            $"""
            UPDATE {_schema}.asset_safety_wraps
            SET created_at_ms = created_at_ms + $2
            WHERE wrap_id = $1 AND state = $3
            RETURNING wrap_id
            """,
            connection);
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = assetWrapId });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = deltaMs });
        command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Stored });
        var updated = await command.ExecuteScalarAsync(cancellationToken);
        return updated is not null && updated is not System.DBNull;
    }

    public System.Threading.Tasks.ValueTask<Eve.Services.Core.AssetSafetyActionState> MovePersonalAssetsToSafetyAsync(
        Eve.Services.ServiceCall call,
        long solarSystemId,
        long structureId,
        System.Threading.CancellationToken cancellationToken) =>
        TriggerAssetsAsync(call, solarSystemId, structureId, Personal, call.Session.CharacterId ?? 0, cancellationToken);

    public System.Threading.Tasks.ValueTask<Eve.Services.Core.AssetSafetyActionState> MoveCorpAssetsToSafetyAsync(
        Eve.Services.ServiceCall call,
        long solarSystemId,
        long structureId,
        System.Threading.CancellationToken cancellationToken)
    {
        var corporationId = call.Session.GetInt("corpid") ?? 0;
        if (corporationId <= 0)
            return System.Threading.Tasks.ValueTask.FromResult(Eve.Services.Core.AssetSafetyActionState.NotAuthorized);
        return TriggerAssetsAsync(call, solarSystemId, structureId, Corporation, corporationId, cancellationToken);
    }

    internal Task<decimal?> AssetSafetySelectionPriceAsync(
        ServiceCall call, long wrapId, IReadOnlySet<long>? selected) =>
        QuoteAsync(call.Session, wrapId, selected, call.Cancellation);

    public async Task<decimal?> QuoteAsync(ClientSession session, long wrapId, IReadOnlyCollection<long>? selected,
        CancellationToken token)
    {
        if (session.CharacterId is not { } character || session.DockedLocationId is not { } location)
            return null;
        var data = await CatalogAsync(token);
        var destinationSystem = data.Stations.Get(location)?.SolarSystemId
            ?? (await ReadPersistedStructureAsync(location, data, token))?.SystemId;
        if (destinationSystem is null)
            return null;

        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (!await LockDeliveryLocationAsync(connection, transaction, location, token))
            return null;
        var wrap = await ReadWrapForUpdateAsync(connection, transaction, wrapId, token);
        if (wrap is null || wrap.State is not (Stored or Delivered))
            return null;
        var allowed = wrap.Scope == Personal ? wrap.OwnerId == character
            : wrap.Scope == Corporation && session.GetInt("corpid") == wrap.OwnerId
                && await IsCorporationExecutiveAsync(connection, transaction, character, wrap.OwnerId, token);
        if (!allowed)
            return null;
        if (wrap.State == Delivered &&
            (wrap.DestinationId != location ||
             await _items.LockAndGetAsync(connection, transaction, wrapId, token) is not
                { TypeId: InvBrokerService.AssetSafetyWrapTypeId, Flag: ItemFlags.AssetSafety } marker ||
             marker.LocationId != location || marker.OwnerId != wrap.OwnerId))
            return null;
        if (selected is null)
            return 0m;

        var contents = await LockItemTreeAsync(connection, transaction, wrapId, wrap.OwnerId, token);
        var byId = contents.ToDictionary(item => item.Id);
        if (!selected.All(id => byId.TryGetValue(id, out var item) && item.OwnerId == wrap.OwnerId))
            return null;
        return await FeeAsync(RecoverySelection(wrap, byId, selected.ToArray(), null, null),
            wrap.SourceSystemId == destinationSystem, token);
    }

    public async System.Threading.Tasks.ValueTask<Eve.Services.Core.AssetSafetyActionState> MoveSafetyWrapToStructureAsync(
        Eve.Services.ServiceCall call,
        long assetWrapId,
        long solarSystemId,
        long destinationId,
        System.Threading.CancellationToken cancellationToken)
    {
        if (assetWrapId <= 0 || solarSystemId <= 0 || destinationId <= 0 || call.Session.CharacterId is not { } characterId || characterId <= 0)
            return Eve.Services.Core.AssetSafetyActionState.InvalidDestination;

        var operationKey = RequestKey(call, "release", assetWrapId, solarSystemId, destinationId);
        try
        {
            await using var connection = await _source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
            var replay = await BeginReceiptAsync(connection, transaction, operationKey, "release", cancellationToken);
            if (replay is { } prior)
            {
                await transaction.CommitAsync(cancellationToken);
                return prior.State;
            }

            var destinationAvailable = await LockDeliveryLocationAsync(connection, transaction, destinationId, cancellationToken);
            var wrap = await ReadWrapForUpdateAsync(connection, transaction, assetWrapId, cancellationToken);
            if (wrap is null)
                return await FinishReceiptAsync(connection, transaction, operationKey, Eve.Services.Core.AssetSafetyActionState.InvalidDestination, assetWrapId, cancellationToken);

            if (wrap.State == Delivered)
                return await FinishReceiptAsync(connection, transaction, operationKey, Eve.Services.Core.AssetSafetyActionState.WrapDelivered, assetWrapId, cancellationToken);
            if (wrap.State != Stored)
                return await FinishReceiptAsync(connection, transaction, operationKey, Eve.Services.Core.AssetSafetyActionState.InvalidDestination, assetWrapId, cancellationToken);

            if (wrap.Scope == Personal)
            {
                if (wrap.OwnerId != characterId)
                    return await FinishReceiptAsync(connection, transaction, operationKey, Eve.Services.Core.AssetSafetyActionState.NotAuthorized, assetWrapId, cancellationToken);
            }
            else if (wrap.Scope == Corporation)
            {
                if ((call.Session.GetInt("corpid") ?? 0) != wrap.OwnerId
                    || !await IsCorporationExecutiveAsync(connection, transaction, characterId, wrap.OwnerId, cancellationToken))
                    return await FinishReceiptAsync(connection, transaction, operationKey, Eve.Services.Core.AssetSafetyActionState.NotAuthorized, assetWrapId, cancellationToken);
            }
            else
            {
                return await FinishReceiptAsync(connection, transaction, operationKey, Eve.Services.Core.AssetSafetyActionState.InvalidDestination, assetWrapId, cancellationToken);
            }

            if (!IsDeliverySystem(wrap.SourceSystemId, wrap.SourceTypeId, solarSystemId))
                return await FinishReceiptAsync(connection, transaction, operationKey, Eve.Services.Core.AssetSafetyActionState.SolarSystemMismatch, assetWrapId, cancellationToken);
            if (wrap.DeliveredAtMs is null && _now() - wrap.CreatedAtMs < 5 * DayMs)
                return await FinishReceiptAsync(connection, transaction, operationKey, Eve.Services.Core.AssetSafetyActionState.DeliveryNotReady, assetWrapId, cancellationToken);

            var data = await CatalogAsync(cancellationToken);
            var target = await ValidateDestinationAsync(
                characterId, wrap.Scope == Corporation ? wrap.OwnerId : (call.Session.GetInt("corpid") ?? 0),
                destinationId, solarSystemId, data, cancellationToken);
            if (target.State != Eve.Services.Core.AssetSafetyActionState.WrapDelivered)
                return await FinishReceiptAsync(connection, transaction, operationKey, target.State, assetWrapId, cancellationToken);
            if (!destinationAvailable)
                return await FinishReceiptAsync(connection, transaction, operationKey, AssetSafetyActionState.InvalidDestination, assetWrapId, cancellationToken);

            var change = await PlaceDeliveredWrapAsync(connection, transaction, wrap, destinationId, cancellationToken);
            var result = await FinishReceiptAsync(connection, transaction, operationKey, AssetSafetyActionState.WrapDelivered, assetWrapId, cancellationToken);
            DeliveredWrapCommitted?.Invoke(call.Session, change, wrap.Scope == Corporation);
            return result;
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            _log?.Invoke($"asset safety delivery for wrap {assetWrapId} failed: {error.Message}");
            return Eve.Services.Core.AssetSafetyActionState.PersistenceFailure;
        }
    }

    public async System.Threading.Tasks.ValueTask ProcessDueAutomaticDeliveriesAsync(
        System.Threading.CancellationToken cancellationToken)
    {
        var now = _now();
        var due = new System.Collections.Generic.List<long>();
        await using (var connection = await _source.OpenConnectionAsync(cancellationToken))
        await using (var command = new Npgsql.NpgsqlCommand(
            $"""
            SELECT wrap_id
            FROM {_schema}.asset_safety_wraps
            WHERE state = $1 AND (created_at_ms <= $2 OR delivered_at_ms IS NOT NULL)
            ORDER BY created_at_ms, wrap_id
            """, connection))
        {
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = Stored });
            command.Parameters.Add(new Npgsql.NpgsqlParameter { Value = now - 20 * DayMs });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                due.Add(reader.GetInt64(0));
        }

        if (due.Count == 0)
            return;

        var data = await CatalogAsync(cancellationToken);

        foreach (var wrapId in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await DeliverAutomaticallyAsync(wrapId, data, cancellationToken);
            }
            catch (System.OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                _log?.Invoke($"automatic asset safety delivery for wrap {wrapId} failed: {error.Message}");
            }
        }
    }

    private async System.Threading.Tasks.ValueTask<Eve.Services.Core.AssetSafetyActionState> TriggerAssetsAsync(
        Eve.Services.ServiceCall call,
        long solarSystemId,
        long structureId,
        short scope,
        long ownerId,
        System.Threading.CancellationToken cancellationToken)
    {
        var characterId = call.Session.CharacterId ?? 0;
        var corporationId = scope == Corporation ? ownerId : call.Session.GetInt("corpid") ?? 0;
        if (characterId <= 0 || ownerId <= 0 || solarSystemId <= 0 || structureId <= 0)
            return Eve.Services.Core.AssetSafetyActionState.NotAuthorized;
        if (scope == Corporation && corporationId != (call.Session.GetInt("corpid") ?? 0))
            return Eve.Services.Core.AssetSafetyActionState.NotAuthorized;

        var operationKey = RequestKey(call, scope == Corporation ? "corp-trigger" : "personal-trigger", structureId, solarSystemId, ownerId);
        try
        {
            await using var connection = await _source.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
            var replay = await BeginReceiptAsync(connection, transaction, operationKey, scope == Corporation ? "corp-trigger" : "personal-trigger", cancellationToken);
            if (replay is { } prior)
            {
                await transaction.CommitAsync(cancellationToken);
                return prior.State;
            }

            if (scope == Corporation
                && !await IsCorporationExecutiveAsync(connection, transaction, characterId, corporationId, cancellationToken))
                return await FinishReceiptAsync(connection, transaction, operationKey, Eve.Services.Core.AssetSafetyActionState.NotAuthorized, 0, cancellationToken);

            var activeShipId = scope == Personal && call.Session.DockedLocationId == structureId
                ? call.Session.GetInt("shipid")
                : null;
            var (state, markerId) = await WrapItemsAsync(connection, transaction, solarSystemId, structureId, scope, ownerId,
                corporationId, cancellationToken, activeShipId: activeShipId);
            return await FinishReceiptAsync(connection, transaction, operationKey, state, markerId, cancellationToken);
        }
        catch (System.OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            _log?.Invoke($"asset safety trigger for structure {structureId} failed: {error.Message}");
            return Eve.Services.Core.AssetSafetyActionState.PersistenceFailure;
        }
    }

    /// <summary>


    /// </summary>
    private async System.Threading.Tasks.Task<(Eve.Services.Core.AssetSafetyActionState State, long MarkerId)> WrapItemsAsync(
        Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction,
        long solarSystemId,
        long structureId,
        short scope,
        long ownerId,
        long corporationId,
        System.Threading.CancellationToken cancellationToken,
        bool includeDestroyed = false,
        long? activeShipId = null)
    {
        // An owner who asks for the wrap leaves the locked items where they are; when the place goes away they go too.
        var leaveLockedItems = !includeDestroyed;
        var data = await CatalogAsync(cancellationToken);
        var source = await ReadPersistedStructureAsync(structureId, data, cancellationToken, includeDestroyed);
        if (source is null)
            return (Eve.Services.Core.AssetSafetyActionState.StructureUnavailable, 0);
        if (source.SystemId != solarSystemId)
            return (Eve.Services.Core.AssetSafetyActionState.SolarSystemMismatch, 0);
        if (!IsStandardUpwell(source.TypeId, data) && !IsPirateForwardBase(source.TypeId))
            return (Eve.Services.Core.AssetSafetyActionState.AssetSafetyUnavailable, 0);

        var ejected = IsWormholeOrPochven(source.SystemId, data);
        if (ejected && source.Position is null)
            return (Eve.Services.Core.AssetSafetyActionState.StructureUnavailable, 0);

        if (includeDestroyed && !ejected)
            await RequeueDeliveredWrapsAsync(connection, transaction, structureId, ownerId, cancellationToken);

        var contents = (await LockItemTreeAsync(connection, transaction, structureId, ownerId, cancellationToken)).ToArray();
        contents = WithoutLockedTrees(contents, structureId, leaveLockedItems, activeShipId);
        var roots = contents.Where(i => i.LocationId == structureId && i.OwnerId == ownerId).ToArray();
        if (roots.Length == 0)
            return (Eve.Services.Core.AssetSafetyActionState.NoItemsToMove, 0);

        var wrapName = $"{data.Systems[source.SystemId].Name} - {source.Name} Asset Safety";
        var markerType = GetWrapMarkerType(data);
        var markerLocation = ejected ? solarSystemId : 0;
        var markerOwner = ejected ? 0 : ownerId;
        var markerId = await _items.CreateAsync(
            connection, transaction,
            new Eve.Inventory.NewItem(markerType.TypeId, markerOwner, markerLocation, 0, Singleton: true, CustomName: wrapName),
            cancellationToken);

        if (ejected)
        {
            var spaceItem = new Eve.Ships.SpaceItem(
                markerId, checked((int)solarSystemId), source.Position!, [0, 0, 1],
                markerType.Radius > 0 ? markerType.Radius : 1,
                markerType.GroupId, 0, 0, 0, 0, 0, _now() + (long)System.TimeSpan.FromHours(2).TotalMilliseconds);
            await _spaceItems.SaveAsync(connection, transaction, spaceItem, cancellationToken);
            var rootIds = roots.Select(i => i.Id).ToHashSet();
            foreach (var item in contents)
            {
                var location = rootIds.Contains(item.Id) ? markerId : item.LocationId;
                await _items.RelocateAsync(connection, transaction, item.Id, location, item.Flag, cancellationToken, newOwnerId: 0);
            }
        }
        else
        {
            foreach (var item in roots)
                await _items.RelocateAsync(connection, transaction, item.Id, markerId, item.Flag, cancellationToken);
        }

        var createdMs = _now();
        await using (var insert = new Npgsql.NpgsqlCommand(
            $"""
            INSERT INTO {_schema}.asset_safety_wraps
                (wrap_id, scope, owner_id, corporation_id, source_structure_id, source_system_id, source_type_id,
                 source_name, system_name, wrap_name, created_at_ms, state)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
            """, connection, transaction))
        {
            foreach (var value in new object[]
            {
                markerId, scope, ownerId, corporationId, structureId, checked((int)solarSystemId), source.TypeId,
                source.Name, data.Systems[source.SystemId].Name, wrapName, createdMs, ejected ? Ejected : Stored,
            })
                insert.Parameters.Add(new Npgsql.NpgsqlParameter { Value = value });
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!ejected && Events is not null)
        {
            int[] systems = IsPirateForwardBase(source.TypeId) && source.SystemId != ZarzakhSystemId
                ? [source.SystemId, ZarzakhSystemId] : [source.SystemId];
            await Events.PublishInTransactionAsync(connection, transaction, WrappedTopic,
                new AssetsWrapped(markerId, ownerId, scope == Corporation, structureId, source.TypeId, source.SystemId,
                    source.OwnerCorporationId, source.Name, createdMs, DefaultStation(source.SystemId, source.TypeId, data)?.Id, systems),
                $"wrap:{markerId}", cancellationToken);
        }
        return (ejected ? Eve.Services.Core.AssetSafetyActionState.ItemsEjected
                    : scope == Corporation ? Eve.Services.Core.AssetSafetyActionState.CorporationWrapCreated
                                           : Eve.Services.Core.AssetSafetyActionState.PersonalWrapCreated, markerId);
    }

    /// <summary>The items at the location without the trees that hold a locked blueprint or a raffle's prize.</summary>
    private static Eve.Inventory.Item[] WithoutLockedTrees(Eve.Inventory.Item[] contents, long locationId,
        bool leaveLockedItems, long? activeShipId)
    {
        var byId = contents.ToDictionary(item => item.Id);
        long RootOf(Eve.Inventory.Item item)
        {
            for (var depth = 0; depth < byId.Count && item.LocationId != locationId && byId.TryGetValue(item.LocationId, out var parent); depth++)
                item = parent;
            return item.Id;
        }
        var held = contents.Where(item => item.Flag == ItemFlags.AssetSafety
            || item.LocationId == locationId &&
                (item.Id == activeShipId || StructureUnanchorDropAuthority.IsAttachedFlag(item.Flag)
                    || StructureUnanchorDropAuthority.IsRigFlag(item.Flag))
            || leaveLockedItems && (item.BlueprintLocked || item.Flag == ItemFlags.RaffleEscrow)).Select(RootOf).ToHashSet();
        return held.Count == 0 ? contents : contents.Where(item => !held.Contains(RootOf(item))).ToArray();
    }

    /// <summary>

    /// AssetSafetyUnavailable for a system where EVE.js has asset safety disabled (wormholes, Pochven: isAssetSafetyDisabledSolarSystem) and for a hull that is not standard

    /// </summary>
    public async System.Threading.Tasks.Task<Eve.Services.Core.AssetSafetyActionState> WrapDestroyedOwnerAsync(
        Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction,
        long structureId,
        long solarSystemId,
        long ownerId,
        bool corporation,
        System.Threading.CancellationToken cancellationToken)
    {
        var data = await CatalogAsync(cancellationToken);
        if (IsWormholeOrPochven(solarSystemId, data))
            return Eve.Services.Core.AssetSafetyActionState.AssetSafetyUnavailable;
        var (state, _) = await WrapItemsAsync(connection, transaction, solarSystemId, structureId,
            corporation ? Corporation : Personal, ownerId, corporation ? ownerId : 0, cancellationToken, includeDestroyed: true);
        return state;
    }

    /// <summary>

    /// the wrap is refused; nothing to move is not a refusal.
    /// </summary>
    public async System.Threading.Tasks.Task<bool> CreateCorporationOfficeWrapAsync(
        Npgsql.NpgsqlConnection connection,
        Npgsql.NpgsqlTransaction transaction,
        long structureId,
        long solarSystemId,
        long corporationId,
        System.Threading.CancellationToken cancellationToken)
    {
        var (state, _) = await WrapItemsAsync(connection, transaction, solarSystemId, structureId, Corporation, corporationId, corporationId, cancellationToken, includeDestroyed: true);
        return state is Eve.Services.Core.AssetSafetyActionState.NoItemsToMove
            or Eve.Services.Core.AssetSafetyActionState.CorporationWrapCreated
            or Eve.Services.Core.AssetSafetyActionState.ItemsEjected;
    }
}
