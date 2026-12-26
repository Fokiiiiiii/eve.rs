using Eve.Data;
using Eve.Market;
using Eve.Universe;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class OperatorCommands
{
    internal static int ReportDays(string args) => args.Length == 0 ? 7 :
        int.TryParse(args, out var days) && days is >= 1 and <= 31 ? days :
        throw new ArgumentException("Expected 1 to 31 UTC days.");

    private Task<string> IncursionsAsync(CancellationToken ct)
    {
        var space = Sql.QuoteSchema(Env("EVE_SPACE_SCHEMA", Eve.Ships.PgSpaceItemStore.DefaultSchema));
        return RowsAsync($"""
            SELECT id, band, constellation_id, staging_system_id, cardinality(systems) AS systems,
                   phase, influence AS enemy_influence, started_ms, phase_since_ms, phase_due_ms
            FROM {space}.incursions WHERE ended_ms IS NULL ORDER BY phase_due_ms, id LIMIT 100
            """, ct);
    }

    private Task<string> EconomyAsync(int days, CancellationToken ct)
    {
        var wallet = Sql.QuoteSchema(Env("EVE_WALLET_SCHEMA", Eve.Wallet.PgWalletStore.DefaultSchema));
        var now = DateTimeOffset.UtcNow;
        return RowsAsync($"""
            SELECT (to_timestamp(time_ms / 1000.0) AT TIME ZONE 'UTC')::date AS day, ref_type_id AS reason,
                   sum(greatest(amount, 0)) AS isk_in, sum(greatest(-amount, 0)) AS isk_out
            FROM {wallet}.journal WHERE time_ms >= $1 AND time_ms <= $2
            GROUP BY 1, 2 ORDER BY 1 DESC, 2 LIMIT 1000
            """, ct, new DateTimeOffset(now.UtcDateTime.Date).AddDays(1 - days).ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds());
    }

    private static int OnlineCount(IEnumerable<Eve.Services.ClientSession> snapshot) =>
        snapshot.Where(s => s.UserId is > 0).Select(s => s.UserId).Distinct().Count();

    private async Task<string> PlayersAsync(int days, CancellationToken ct)
    {
        var login = Sql.QuoteSchema(Env("EVE_LOGIN_SCHEMA", accounts.Schema));
        var snapshot = sessions.Snapshot();
        var active = snapshot.Select(s => s.GetInt("accruedSessionId")).OfType<long>().ToArray();
        var today = DateTime.UtcNow.Date;
        // A crash can leave an open interval behind. Only current sessions may span days without a logout.
        var rows = await RowsAsync($"""
            WITH dates AS (
                SELECT $1::date - n AS day, $2::bigint - n * 864000000000::bigint AS start_ticks
                FROM generate_series(0, $3::int - 1) n
            )
            SELECT day,
                (SELECT count(DISTINCT account_id) FROM {login}.accrued_sessions
                 WHERE int8range(started_ticks, ended_ticks, '[)') &&
                       int8range(start_ticks, start_ticks + 864000000000, '[)')
                   AND (ended_ticks IS NOT NULL OR started_ticks >= start_ticks OR id = ANY($4))) AS online,
                (SELECT count(*) FROM {_identity}.accounts
                 WHERE created_at >= day::timestamp AT TIME ZONE 'UTC'
                   AND created_at < (day + 1)::timestamp AT TIME ZONE 'UTC') AS new_accounts
            FROM dates ORDER BY day DESC LIMIT 31
            """, ct, DateOnly.FromDateTime(today), today.Ticks, days, active);
        return $"online_now={OnlineCount(snapshot)}\n{rows}";
    }

    private async Task<string> MarketDiffAsync(string path, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("marketdiff ABSOLUTE_SNAPSHOT_PATH");
        await using var file = File.OpenRead(path);
        var sde = new Eve.Sde.SdeReader(source);
        var stations = await StationCatalog.LoadAsync(sde, ct);
        var snapshot = MarketSeedV4.Read(file, ct);
        var market = new MarketStore(source, Env("EVE_MARKET_SCHEMA", MarketStore.DefaultSchema));
        var result = await market.PreviewSeedV4Async(MarketSeedV4.ToSeedsAsync(snapshot.Orders, stations, ct), ct);
        if ((await snapshot.Completion).SdeBuild != await sde.BuildAsync(ct))
            throw new ArgumentException("The snapshot does not match the loaded SDE.");
        return result;
    }
}
