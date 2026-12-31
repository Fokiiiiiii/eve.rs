using System.Text.Json.Nodes;
using Eve.GameStore;

namespace Eve.Host.Tests;

public sealed class WatchlistReadTests
{
    [Theory]
    [InlineData(null, null, 2)]
    [InlineData("ENTRY_NOT_FOUND", null, 0)]
    [InlineData("TABLE_NOT_FOUND", """{"personalContacts":[{"contactID":5,"inWatchlist":true}]}""", 5)]
    [InlineData("TABLE_NOT_FOUND", null, 0)]
    [InlineData("TABLE_NOT_FOUND", "[]", 0)]
    public async Task Reads_only_the_requested_contacts_and_falls_back_to_one_row_for_an_unloaded_table(
        string? cacheError, string? storedRow, long expectedContact)
    {
        var paths = new List<(string, string)>();
        var rowReads = new List<(string, string)>();
        var contacts = JsonNode.Parse("""{"2":{"inWatchlist":"true"},"3":{"contactID":2,"inWatchlist":1},"4":{"inWatchlist":false}}""");
        var ids = await CharacterServicesComposition.ReadWatchlistAsync(17, CancellationToken.None,
            (table, path) =>
            {
                paths.Add((table, path));
                return new ReadResult(cacheError is null, cacheError, cacheError is null ? contacts : null);
            },
            (table, key, _) =>
            {
                rowReads.Add((table, key));
                return Task.FromResult(storedRow);
            });

        Assert.Equal([("characters", "/17/personalContacts")], paths);
        Assert.Equal(cacheError == "TABLE_NOT_FOUND" ? [("characters", "17")] : [], rowReads);
        Assert.Equal(expectedContact > 0 ? [expectedContact] : [], ids);
    }
}
