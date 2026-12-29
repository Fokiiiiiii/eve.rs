using Eve.Wallet;

namespace Eve.Host.PublicGateway;

internal static class PlexVaultGateway
{
    private const string TransactionApi = "eve_public.plex.vault.transaction.api.";
    internal const string BalanceChangedNotice = "eve_public.plex.vault.api.BalanceChangedNotice";

    public static IReadOnlyDictionary<string, GatewayHandler> HistoryHandlers(PgWalletStore wallets) =>
        new Dictionary<string, GatewayHandler>(StringComparer.Ordinal)
        {
            [TransactionApi + "GetAllLoggedForUserRequest"] = ForAccount("GetAllLoggedForUserResponse", async (account, _, token) =>
            {
                var payload = new ProtoWriter();
                foreach (var id in await wallets.ReadPlexLogIdsAsync(account, token))
                    payload.Message(1, Identifier(id));
                return (200u, payload.ToArray());
            }),
            [TransactionApi + "GetLogRequest"] = ForAccount("GetLogResponse", async (account, request, token) =>
            {
                var identifier = ProtoReader.Fields(request).FirstOrDefault(field => field is { Number: 1, WireType: 2 }).Bytes;
                var id = (long)ProtoReader.Fields(identifier).FirstOrDefault(field => field is { Number: 1, WireType: 0 }).Scalar;
                if (id <= 0 || await wallets.ReadPlexLogAsync(account, id, token) is not { } entry)
                    return (404u, []);
                var payload = new ProtoWriter();
                payload.Message(1, Attributes(entry));
                if (entry.Invoice is { } invoice)
                    payload.Message(3, Invoice(invoice));
                return (200u, payload.ToArray());
            }),
            [TransactionApi + "GetStatisticsRequest"] = ForAccount("GetStatisticsResponse", async (account, _, token) =>
            {
                var categories = await wallets.ReadPlexCategoryStatisticsAsync(account, token);
                var payload = new ProtoWriter();
                if (categories.Count > 0)
                {
                    foreach (var category in categories)
                    {
                        var entry = new ProtoWriter();
                        if (category.CategoryMessageId is { } categoryId)
                            entry.Message(1, FormattedMessage(categoryId));
                        else
                            entry.Bool(2, true);
                        entry.Message(3, Currency(category.Income));
                        entry.Message(4, Currency(-category.Expenses));
                        entry.Uint(5, checked((uint)category.Count));
                        payload.Message(1, entry.ToArray());
                    }
                    payload.Message(2, Timestamp(categories.Min(category => category.EarliestMs)));
                }
                return (200u, payload.ToArray());
            }),
        };

    private static GatewayHandler ForAccount(string response,
        Func<long, byte[], CancellationToken, Task<(uint Status, byte[] Payload)>> handle) => async (request, token) =>
    {
        var responseType = TransactionApi + response;
        if (request.AuthenticatedAccountId is not > 0)
            return new GatewayAnswer(401, "no authenticated account", responseType, []);
        var (status, payload) = await handle(request.AuthenticatedAccountId.Value, request.Payload, token);
        return new GatewayAnswer(status, status == 404 ? "PLEX_TRANSACTION_NOT_FOUND" : "", responseType, payload);
    };

    internal static byte[] Currency(long plex)
    {
        var cents = checked(plex * 100);
        var payload = new ProtoWriter();
        payload.Uint(1, unchecked((ulong)((cents << 1) ^ (cents >> 63))));
        return payload.ToArray();
    }

    internal static byte[] EncodeBalanceChanged(PlexVaultEntry entry)
    {
        var notice = new ProtoWriter();
        notice.Message(1, Identifier(entry.Id));
        notice.Message(2, Attributes(entry));
        return notice.ToArray();
    }

    private static byte[] Identifier(long id)
    {
        var payload = new ProtoWriter();
        payload.Uint(1, (ulong)id);
        return payload.ToArray();
    }

    private static byte[] Attributes(PlexVaultEntry entry)
    {
        var payload = new ProtoWriter();
        payload.Message(1, Timestamp(entry.TimestampMs));
        payload.Message(2, Currency(entry.Amount));
        payload.Message(3, Currency(entry.ResultingBalance));
        return payload.ToArray();
    }

    internal static byte[] Invoice(PlexInvoice invoice)
    {
        var identifier = new ProtoWriter();
        identifier.Bytes(1, invoice.Id.ToByteArray(bigEndian: true));
        var attributes = new ProtoWriter();
        attributes.Message(1, FormattedMessage(invoice.CategoryMessageId));
        attributes.Message(2, FormattedMessage(invoice.SummaryMessageId, invoice.CharacterId, invoice.Quantity, invoice.Name, invoice.DurationSeconds, invoice.OtherCharacterId));
        attributes.Bool(6, true);
        attributes.Bool(9, true);
        var result = new ProtoWriter();
        result.Message(1, identifier.ToArray());
        result.Message(2, attributes.ToArray());
        return result.ToArray();
    }

    private static byte[] FormattedMessage(int messageId, long? characterId = null,
        long? quantity = null, string? name = null, long? durationSeconds = null, long? otherCharacterId = null)
    {
        var identifier = new ProtoWriter();
        identifier.Uint(1, (ulong)messageId);
        var result = new ProtoWriter();
        result.Message(1, identifier.ToArray());
        if (characterId is { } character)
        {
            var parameter = new ProtoWriter();
            parameter.String(1, "characterID");
            parameter.Uint(3, (ulong)character);
            result.Message(2, parameter.ToArray());
        }
        if (quantity is { } amount)
        {
            var parameter = new ProtoWriter();
            parameter.String(1, "amount");
            parameter.Uint(3, (ulong)amount);
            result.Message(2, parameter.ToArray());
        }
        if (name is { Length: > 0 })
        {
            var parameter = new ProtoWriter();
            parameter.String(1, messageId == 1021297 ? "skinName" : "offerName");
            parameter.String(2, name);
            result.Message(2, parameter.ToArray());
        }
        if (otherCharacterId is { } recipient)
        {
            var parameter = new ProtoWriter();
            parameter.String(1, "otherCharacterID");
            parameter.Uint(3, (ulong)recipient);
            result.Message(2, parameter.ToArray());
        }
        if (durationSeconds is { } seconds)
        {
            var duration = new ProtoWriter();
            duration.Uint(1, (ulong)seconds);
            var parameter = new ProtoWriter();
            parameter.String(1, "duration");
            parameter.Message(7, duration.ToArray());
            result.Message(2, parameter.ToArray());
        }
        return result.ToArray();
    }

    private static byte[] Timestamp(long unixMs)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
        var payload = new ProtoWriter();
        payload.Uint(1, unchecked((ulong)at.ToUnixTimeSeconds()));
        payload.Uint(2, (ulong)(at.UtcDateTime.Ticks % TimeSpan.TicksPerSecond * 100));
        return payload.ToArray();
    }
}
