namespace Eve.GameStore.Tests;

public sealed class KillmailHistoryTests
{
    [PgFact]
    public async Task Character_history_pages_kills_and_losses_separately_and_excludes_npc_victims()
    {
        await using var pg = await PgScope.CreateAsync();
        await pg.Store.EnsureTableAsync("killmails");
        await pg.ExecuteAsync($"""
            INSERT INTO {pg.Q("killmails")} (key, doc) VALUES
                ('pending', jsonb_build_array(jsonb_build_object('killID', 23, 'victimCharacterID', 4))),
                ('records', jsonb_build_object(
                     '23', jsonb_build_object('victimCharacterID', 5, 'finalCharacterID', '4'),
                     '12', jsonb_build_object('victimCharacterID', 5, 'finalCharacterID', 4),
                     '98', jsonb_build_object('victimCharacterID', 4))),
                ('records' || chr(31) || '3000000001', jsonb_build_object('victimCharacterID', 4)),
                ('records' || chr(31) || '333', jsonb_build_object('finalCharacterID', 4)),
                ('records' || chr(31) || '99', jsonb_build_object('victimCharacterID', 4)),
                ('records' || chr(31) || '98', jsonb_build_object('victimCharacterID', 5, 'finalCharacterID', 4))
            """);

        async Task<long[]> Page(long before) =>
            (await pg.Store.ReadKillmailHistoryAsync(KillmailHistory.Character, 4, 2, before)).Select(row => row.Id).ToArray();

        var first = await Page(0);
        var second = await Page(98);
        var last = await Page(23);
        Assert.Equal([3_000_000_001L, 99L, 98L, 23L], first);
        Assert.Equal([23L, 12L], second);
        Assert.Equal([12L], last);
        Assert.Empty(await Page(12));
    }

    [PgFact]
    public async Task Corporation_history_orders_by_cursor_id_even_when_kill_times_disagree()
    {
        await using var pg = await PgScope.CreateAsync();
        await pg.Store.EnsureTableAsync("killmails");
        await pg.ExecuteAsync($"""
            INSERT INTO {pg.Q("killmails")} (key, doc)
            SELECT 'records' || chr(31) || id,
                   jsonb_build_object('killID', id, 'victimCharacterID', 5, 'victimCorporationID', 7,
                     'killmailTime', CASE id WHEN 1 THEN 999 ELSE id END,
                     'attackers', jsonb_build_array(jsonb_build_object('corporationID', '4')))
            FROM generate_series(1, 26) AS ids(id)
            UNION ALL
            SELECT 'records' || chr(31) || '27', jsonb_build_object('killID', 27, 'victimCharacterID', 5,
                'victimCorporationID', 4, 'finalCorporationID', 4, 'selfDestructed', true)
            """);

        var first = await pg.Store.ReadKillmailHistoryAsync(KillmailHistory.CorporationKills, 4, 25, 0);
        Assert.Equal(Enumerable.Range(2, 25).Reverse().Select(id => (long)id), first.Select(row => row.Id));
        var second = await pg.Store.ReadKillmailHistoryAsync(KillmailHistory.CorporationKills, 4, 25, first[^1].Id);
        Assert.Equal(1L, Assert.Single(second).Id);
        var losses = await pg.Store.ReadKillmailHistoryAsync(KillmailHistory.CorporationLosses, 7, 1, 0);
        Assert.Equal(26L, Assert.Single(losses).Id);
        var selfDestruct = await pg.Store.ReadKillmailHistoryAsync(KillmailHistory.CorporationLosses, 4, 1, 0);
        Assert.Equal(27L, Assert.Single(selfDestruct).Id);
    }

    [PgFact]
    public async Task Killmail_detail_reads_a_single_record_and_prefers_the_current_row()
    {
        await using var pg = await PgScope.CreateAsync();
        Assert.Null(await pg.Store.ReadGroupEntityAsync("killmails", "records", "10"));
        await pg.Store.EnsureTableAsync("killmails");
        await pg.ExecuteAsync($"""
            INSERT INTO {pg.Q("killmails")} (key, doc) VALUES
                ('records', jsonb_build_object('10', jsonb_build_object('killID', 10, 'victimShipTypeID', 1),
                                               '11', jsonb_build_object('killID', 11))),
                ('records' || chr(31) || '10', jsonb_build_object('killID', 10, 'victimShipTypeID', 2)),
                ('pending' || chr(31) || '12', jsonb_build_object('killID', 12))
            """);

        var current = await pg.Store.ReadGroupEntityAsync("killmails", "records", "10");
        Assert.Equal(2, (int?)current?["victimShipTypeID"]);
        var legacy = await pg.Store.ReadGroupEntityAsync("killmails", "records", "11");
        Assert.Equal(11, (int?)legacy?["killID"]);
        Assert.Null(await pg.Store.ReadGroupEntityAsync("killmails", "records", "12"));
    }
}
