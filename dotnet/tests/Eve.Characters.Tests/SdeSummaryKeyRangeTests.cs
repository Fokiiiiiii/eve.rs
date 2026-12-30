using Eve.Data;
using Eve.Sde;
using Npgsql;

namespace Eve.Characters.Tests;

public sealed class SdeSummaryKeyRangeTests
{
    [PgFact]
    public Task Uncached_summaries_skip_only_unrepresentable_keys() => CheckAsync(false);

    [PgFact]
    public Task Build_cached_summaries_skip_only_unrepresentable_keys() => CheckAsync(true);

    private static async Task CheckAsync(bool cache)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var schema = "summary_keys_" + Guid.NewGuid().ToString("N")[..12];
        await using var source = NpgsqlDataSource.Create(PgConnection.ForTest(PgSchemas.Url!));
        await using var connection = await source.OpenConnectionAsync(ct);
        await Sql.ExecuteAsync(connection, null, $"CREATE SCHEMA {schema}", ct);
        try
        {
            await Sql.ExecuteAsync(connection, null, $"CREATE TABLE {schema}.types (ord bigint NOT NULL, key text NOT NULL, doc jsonb NOT NULL)", ct);
            var rows = new (string Key, string Doc)[]
            {
                ("2147483647", """{"groupID":9,"name":{"en":"Max"},"published":false,"metaGroupID":4}"""),
                ("4294967297", """{"groupID":9,"name":{"en":"Alias"}}"""),
                ("0", """{"groupID":0,"name":{"en":"Zero"},"published":false}"""),
                ("12", """{"name":{"en":"MissingGroup"}}"""),
                ("-1", """{"groupID":3,"name":{"fr":"No English"}}"""),
                ("-2147483648", """{"groupID":5,"name":{"en":"Min"},"metaGroupID":7}"""),
                ("2147483648", """{"groupID":9,"name":{"en":"High"}}"""),
                ("bad", """{"groupID":9}"""),
                ("1", """{"groupID":2,"name":{"en":"One"},"metaGroupID":"bad"}"""),
                ("-2147483649", """{"groupID":9,"name":{"en":"Low"}}"""),
                (" +7 ", """{"groupID":"8","name":{"en":"Spaced"},"published":true}"""),
                ("13", """{"groupID":2147483648,"name":{"en":"GroupOverflow"}}""")
            };
            for (var i = 0; i < rows.Length; i++)
                await Sql.ExecuteAsync(connection, null,
                    $"INSERT INTO {schema}.types(ord,key,doc) VALUES($1,$2,$3::jsonb)", ct, (long)i, rows[i].Key, rows[i].Doc);
            var reader = new SdeReader(source, schema);
            if (cache)
            {
                await Sql.ExecuteAsync(connection, null,
                    $"CREATE TABLE {schema}._build (build_number bigint NOT NULL); INSERT INTO {schema}._build VALUES (123)", ct);
                Assert.Equal(123L, await reader.BuildAsync(ct));
            }
            SdeTypeSummary[] expected =
            [
                new(int.MaxValue,9,"Max",false,4), new(0,0,"Zero",false),
                new(-1,3,"",true), new(int.MinValue,5,"Min",true,7),
                new(1,2,"One",true), new(7,8,"Spaced",true)
            ];
            var actual = await reader.ReadTypeSummariesAsync(ct);
            Assert.Equal(expected, actual.ToArray());
            if (cache) Assert.Same(actual, await reader.ReadTypeSummariesAsync(ct));
        }
        finally
        {
            await Sql.ExecuteAsync(connection, null, $"DROP SCHEMA IF EXISTS {schema} CASCADE", CancellationToken.None);
        }
    }
}
