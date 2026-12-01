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
                return (200u, payload.ToArray());
            }),
            [TransactionApi + "GetStatisticsRequest"] = ForAccount("GetStatisticsResponse", async (account, _, token) =>
            {
                var stats = await wallets.ReadPlexStatisticsAsync(account, token);
                var payload = new ProtoWriter();
                if (stats.EarliestMs is { } earliest)
                {
                    var entry = new ProtoWriter();
                    entry.Bool(2, true); // No invoice classification is recorded for this ledger.
                    entry.Message(3, Currency(stats.Income));
                    entry.Message(4, Currency(-stats.Expenses));
                    entry.Uint(5, checked((uint)stats.Count));
                    payload.Message(1, entry.ToArray());
                    payload.Message(2, Timestamp(earliest));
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

    private static byte[] Timestamp(long unixMs)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
        var payload = new ProtoWriter();
        payload.Uint(1, unchecked((ulong)at.ToUnixTimeSeconds()));
        payload.Uint(2, (ulong)(at.UtcDateTime.Ticks % TimeSpan.TicksPerSecond * 100));
        return payload.ToArray();
    }
}
