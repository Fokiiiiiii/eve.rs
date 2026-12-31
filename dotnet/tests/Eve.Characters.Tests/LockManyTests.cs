using Eve.Inventory;

namespace Eve.Characters.Tests;

public class LockManyTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [PgFact]
    public async Task Many_items_are_locked_in_one_query_as_they_are_one_by_one()
    {
        await using var s = await PgSchemas.CreateAsync();
        var ids = new List<long>();
        await using (var connection = await s.Source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            for (var i = 0; i < 300; i++)
                ids.Add(await s.Items.CreateAsync(connection, transaction, new NewItem(34, 90_000_001, 60_000_610, 4, i + 1)));
            await transaction.CommitAsync();
        }

        await using var first = await s.Source.OpenConnectionAsync();
        await using var held = await first.BeginTransactionAsync();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var single = new List<Item>();
        foreach (var id in ids) single.Add((await s.Items.LockAndGetAsync(first, held, id))!);
        var one = clock.Elapsed;
        clock.Restart();
        var many = await s.Items.LockManyAsync(first, held, [.. ids.AsEnumerable().Reverse(), 1]);
        output.WriteLine($"300 items: one by one {one.TotalMilliseconds:F0} ms, together {clock.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Equal(single, ids.Select(id => many[id]));
        Assert.Equal(ids.Count, many.Count);

        // the rows are held: another transaction cannot take one
        await using var second = await s.Source.OpenConnectionAsync();
        await using var other = await second.BeginTransactionAsync();
        await using var taking = new Npgsql.NpgsqlCommand($"SELECT id FROM {s.InventorySchema}.items WHERE id = $1 FOR UPDATE NOWAIT", second, other)
        {
            Parameters = { new() { Value = ids[^1] } },
        };
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => taking.ExecuteScalarAsync());
        Assert.Equal("55P03", error.SqlState);
    }
}
