namespace Eve.GameStore.Tests;

public sealed class WarKillmailTests
{
    [PgFact]
    public async Task War_report_aggregates_its_own_losses_and_pages_by_numeric_kill_id()
    {
        await using var pg = await PgScope.CreateAsync();
        await pg.Store.EnsureTableAsync("killmails");
        await pg.ExecuteAsync($"""
            INSERT INTO {pg.Q("killmails")} (key, doc)
            SELECT 'records' || chr(31) || id, jsonb_build_object(
                'warID', war, 'victimCorporationID', owner, 'victimShipTypeID', type, 'iskLost', isk)
            FROM (VALUES (10, 73, 100, 587, 5), (100, 73, 201, 621, 25),
                         (101, 72, 200, 587, 99)) AS kills(id, war, owner, type, isk)
            UNION ALL
            SELECT 'records', jsonb_build_object('9', jsonb_build_object(
                'warID', 73, 'victimCorporationID', 200, 'victimShipTypeID', 587, 'iskLost', 15.5))
            """);
        await pg.Store.EnsureWarKillmailIndexAsync();

        var losses = await pg.Store.ReadWarKillmailLossesAsync(73, 100, [200, 201], default);
        Assert.Equal(new[] { (587L, false, 1L, 15.5m), (587L, true, 1L, 5m), (621L, false, 1L, 25m) },
            losses.OrderBy(loss => loss.TypeId).ThenBy(loss => loss.AttackerLoss));

        var first = await pg.Store.ReadWarKillmailPageAsync(73, 100, [200, 201], null, null, 0, 2, default);
        Assert.Equal([100L, 10L], first.Select(kill => kill.Id));
        var next = await pg.Store.ReadWarKillmailPageAsync(73, 100, [200, 201], null, null, first[^1].Id, 2, default);
        Assert.Equal(9L, Assert.Single(next).Id);
        var filtered = await pg.Store.ReadWarKillmailPageAsync(73, 100, [200, 201], false, [587], 0, 2, default);
        Assert.Equal(9L, Assert.Single(filtered).Id);
    }
}
