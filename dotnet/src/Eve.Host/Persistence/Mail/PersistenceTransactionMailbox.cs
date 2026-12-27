using System.Globalization;
using System.Text.Json.Nodes;
using Eve.Events;
using Eve.GameStore;
using Eve.Marshal;
using Eve.Services;
using Npgsql;

namespace Eve.Host.Persistence.Mail;

internal sealed class PersistenceTransactionMailbox
{
    private const string NotificationsTable = "notifications";

    private readonly NpgsqlDataSource _source;
    private readonly PersistenceStore _store;
    private readonly GameStoreCache _cache;
    private readonly OwnerSession _owner;
    private readonly SemaphoreSlim _mutationGate;
    private readonly Func<long> _nowUnixMs;
    private readonly Action<long, PyValue[]> _sendNotification;

    public PersistenceTransactionMailbox(
        NpgsqlDataSource source,
        PersistenceStore store,
        GameStoreCache cache,
        OwnerSession owner,
        SemaphoreSlim mutationGate,
        Func<long> nowUnixMs,
        Action<long, PyValue[]> sendNotification)
    {
        _source = source;
        _store = store;
        _cache = cache;
        _owner = owner;
        _mutationGate = mutationGate;
        _nowUnixMs = nowUnixMs;
        _sendNotification = sendNotification;
    }

    public Task<int> WriteNotificationsAsync(
        long senderId,
        int typeId,
        int groupId,
        IEnumerable<long> recipientCharacterIds,
        string idempotencyKey,
        JsonObject data,
        CancellationToken cancellationToken = default,
        EventContext? context = null,
        long? createdFileTime = null,
        bool emitLive = true,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<Action?>>? charge = null) =>
        WriteAsync(senderId, typeId, groupId, recipientCharacterIds, idempotencyKey, data, cancellationToken, context, createdFileTime, emitLive, charge);

    public Task<int> WriteStandingNotificationAsync(long ownerId, long characterId, JsonArray data, EventContext context, CancellationToken token) =>
        WriteAsync(ownerId, 3001, 4, [characterId], $"npc-standing:{context.Event.Id}", data, token, context);

    private async Task<int> WriteAsync(
        long senderId,
        int typeId,
        int groupId,
        IEnumerable<long> recipientCharacterIds,
        string idempotencyKey,
        JsonNode data,
        CancellationToken cancellationToken = default,
        EventContext? context = null,
        long? createdFileTime = null,
        bool emitLive = true,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<Action?>>? charge = null)
    {

        if (senderId < 0) throw new ArgumentOutOfRangeException(nameof(senderId));
        if (typeId <= 0) throw new ArgumentOutOfRangeException(nameof(typeId));
        if (groupId < 0) throw new ArgumentOutOfRangeException(nameof(groupId));
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentNullException.ThrowIfNull(recipientCharacterIds);
        ArgumentNullException.ThrowIfNull(data);

        var recipients = recipientCharacterIds.Distinct().OrderBy(id => id).ToArray();
        if (recipients.Any(id => id <= 0))
            throw new ArgumentOutOfRangeException(nameof(recipientCharacterIds));
        if (recipients.Length == 0)
            return 0;

        if (context is null)
            await _mutationGate.WaitAsync(cancellationToken);
        else
            await context.AcquireSemaphoreUntilCompletionAsync(_mutationGate, cancellationToken);
        try
        {
            _owner.AssertHealthy();
            await _cache.LoadAsync(NotificationsTable, cancellationToken);
            await _store.InitializeNotificationIdsAsync(() => MaximumNotificationId(_cache), cancellationToken);
            var created = createdFileTime ?? ToFileTime(_nowUnixMs());
            if (created <= 0)
                throw new ArgumentOutOfRangeException(nameof(createdFileTime));
            var changed = new List<(string Key, JsonObject Box)>();
            var pending = new List<(long Recipient, JsonObject Records, string Operation)>();
            var cacheWrites = new List<(string RecipientKey, string NotificationKey, JsonObject Record)>();
            var liveNotifications = new List<(long RecipientId, long NotificationId)>();

            await using var ownedConnection = context is null ? await _source.OpenConnectionAsync(cancellationToken) : null;
            var connection = context?.Connection ?? ownedConnection!;
            await using var ownedTransaction = context is null ? await connection.BeginTransactionAsync(cancellationToken) : null;
            var transaction = context?.Transaction ?? ownedTransaction!;
            var keys = recipients.Select(id => BoxRowKey(Key(id))).ToArray();
            var savedBoxes = await _store.ReadRowsAsync(connection, transaction, NotificationsTable, keys, cancellationToken);
            foreach (var (recipientId, rowKey) in recipients.Zip(keys))
            {
                var recipientKey = Key(recipientId);
                var cachedBox = _cache.Read(NotificationsTable, $"/boxes/{recipientKey}").Data as JsonObject;
                var saved = savedBoxes.GetValueOrDefault(rowKey);
                var persistedBox = saved is null
                    ? null
                    : JsonNode.Parse(saved) as JsonObject ?? throw new InvalidOperationException("The persisted notification box is not an object.");
                var box = MergeBox(persistedBox, cachedBox);
                var records = box["byID"] as JsonObject;
                if (records is null)
                    box["byID"] = records = new JsonObject();

                // These single-recipient events already have durable, unsuffixed keys in older inboxes.
                var recipientIdempotencyKey = typeId is 56 or 57 or 69 or 117
                    ? idempotencyKey : $"{idempotencyKey}:{recipientKey}";
                var existing = FindIdempotentRecord(records, recipientIdempotencyKey);
                if (existing is { } duplicate)
                {
                    if (cachedBox?["byID"] is not JsonObject cachedRows || cachedRows[duplicate.Key] is null)
                        cacheWrites.Add((recipientKey, duplicate.Key, (JsonObject)duplicate.Value.DeepClone()));
                    if (persistedBox is null || !JsonNode.DeepEquals(box, persistedBox))
                        changed.Add((rowKey, box));
                    continue;
                }

                changed.Add((rowKey, box));
                pending.Add((recipientId, records, recipientIdempotencyKey));
            }

            var announceCharge = pending.Count > 0 && charge is not null
                ? await charge(connection, transaction, cancellationToken) : null;
            var ids = await _store.NextNotificationIdsAsync(connection, transaction, pending.Count, cancellationToken);
            foreach (var (entry, notificationId) in pending.Zip(ids))
            {
                var (recipientId, records, recipientIdempotencyKey) = entry;
                var recipientKey = Key(recipientId);
                var notificationKey = Key(notificationId);
                var record = new JsonObject
                {
                    ["notificationID"] = notificationId,
                    ["typeID"] = typeId,
                    ["senderID"] = senderId,
                    ["receiverID"] = recipientId,
                    ["groupID"] = groupId,
                    ["processed"] = false,
                    ["created"] = created,
                    ["data"] = data.DeepClone(),
                    ["idempotencyKey"] = recipientIdempotencyKey,
                };
                records[notificationKey] = record;
                cacheWrites.Add((recipientKey, notificationKey, (JsonObject)record.DeepClone()));
                liveNotifications.Add((recipientId, notificationId));
            }

            if (changed.Count > 0)
            {
                var upserts = changed.Select(row => new RowUpsert(row.Key, row.Box.ToJsonString())).ToArray();
                _owner.AssertHealthy();
                await _store.ApplyChangesAsync(connection, transaction, NotificationsTable, upserts, [], _owner.Fence, cancellationToken);
            }
            if (context is null)
                await transaction.CommitAsync(cancellationToken);

            Task PublishCommitted(CancellationToken _)
            {
                foreach (var (recipientKey, notificationKey, record) in cacheWrites)
                {
                    var updated = _cache.Write(NotificationsTable, $"/boxes/{recipientKey}/byID/{notificationKey}", record);
                    if (!updated.Success)
                        throw new InvalidOperationException("The committed notification could not update the mailbox cache.");
                }

                announceCharge?.Invoke();
                if (emitLive)
                    foreach (var (recipientId, notificationId) in liveNotifications)
                        _sendNotification(recipientId, WireArguments(notificationId, typeId, senderId, created, data));
                return Task.CompletedTask;
            }
            if (context is null)
                await PublishCommitted(cancellationToken);
            else
                context.AfterCommit(PublishCommitted);

            return liveNotifications.Count;
        }
        finally
        {
            if (context is null)
                _mutationGate.Release();
        }
    }

    private static string BoxRowKey(string recipientKey) =>
        RowCodec.Explode(NotificationsTable, new JsonObject
        {
            ["boxes"] = new JsonObject { [recipientKey] = new JsonObject() },
        }).Keys.Single(key => key != "boxes");

    private static JsonObject MergeBox(JsonObject? persisted, JsonObject? cached)
    {
        var result = persisted is null ? new JsonObject() : (JsonObject)persisted.DeepClone();
        if (cached is null)
            return result;

        foreach (var (key, value) in cached)
        {
            if (key == "byID" && value is JsonObject cachedRows)
            {
                var rows = result["byID"] as JsonObject;
                if (rows is null)
                    result["byID"] = rows = new JsonObject();
                foreach (var (rowKey, row) in cachedRows)
                    rows[rowKey] = row?.DeepClone();
            }
            else
            {
                result[key] = value?.DeepClone();
            }
        }
        return result;
    }

    private static KeyValuePair<string, JsonObject>? FindIdempotentRecord(JsonObject records, string idempotencyKey)
    {
        foreach (var (key, value) in records)
            if (value is JsonObject record &&
                record["idempotencyKey"] is JsonValue stored &&
                stored.TryGetValue<string>(out var storedKey) &&
                string.Equals(storedKey, idempotencyKey, StringComparison.Ordinal))
                return new KeyValuePair<string, JsonObject>(key, record);
        return null;
    }

    internal static long MaximumNotificationId(GameStoreCache cache)
    {
        var maximum = 0L;
        if (cache.Read(NotificationsTable, "/boxes").Data is not JsonObject boxes)
            return maximum;

        foreach (var (_, boxNode) in boxes)
            if (boxNode is JsonObject box && box["byID"] is JsonObject records)
                foreach (var key in records.Select(entry => entry.Key))
                    if (long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                        maximum = Math.Max(maximum, id);
        return maximum;
    }

    private static string Key(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static long ToFileTime(long unixMs)
    {
        if (unixMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(unixMs));
        return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime.ToFileTimeUtc();
    }

    private static PyValue[] WireArguments(long notificationId, int typeId, long senderId, long created, JsonNode data) =>
    [
        Py.Number(notificationId),
        new PyInt(typeId),
        Py.Number(senderId),
        Eve.Services.Py.FileTimeLong(created),
        Eve.Services.Core.NotificationMgrService.ToWireData(typeId, data),
    ];
}
