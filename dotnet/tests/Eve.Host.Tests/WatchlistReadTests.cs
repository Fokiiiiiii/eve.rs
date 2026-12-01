using System.Text.Json.Nodes;
using Eve.GameStore;

namespace Eve.Host.Tests;

public sealed class WatchlistReadTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("ENTRY_NOT_FOUND")]
    [InlineData("TABLE_NOT_FOUND")]
    public async Task Reads_only_the_requested_contacts_and_falls_back_only_for_an_unloaded_table(string? cacheError)
    {
        var paths = new List<(string, string)>();
        var tableReads = 0;
        var contacts = JsonNode.Parse("""{"2":{"inWatchlist":"true"},"3":{"contactID":2,"inWatchlist":1},"4":{"inWatchlist":false}}""");
        var ids = await CharacterServicesComposition.ReadWatchlistAsync(17, CancellationToken.None,
            (table, path) =>
            {
                paths.Add((table, path));
                return new ReadResult(cacheError is null, cacheError, cacheError is null ? contacts : null);
            },
            (table, _) =>
            {
                Assert.Equal("characters", table);
                tableReads++;
                return Task.FromResult(JsonNode.Parse("""{"17":{"personalContacts":[{"contactID":5,"inWatchlist":true}]}}""")!.AsObject());
            });

        Assert.Equal(new[] { ("characters", "/17/personalContacts") }, paths);
        Assert.Equal(cacheError == "TABLE_NOT_FOUND" ? 1 : 0, tableReads);
        Assert.Equal(cacheError switch { null => new long[] { 2 }, "TABLE_NOT_FOUND" => [5], _ => [] }, ids);
    }
}
