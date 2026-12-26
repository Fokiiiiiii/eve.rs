using System.IO.Compression;
using System.Text.Json;
using Eve.Dungeons.Incursions;
using Eve.Universe;

namespace Eve.Services.Space;

/// <summary>Optional native groupRewards export. Each threshold gives the amount per pilot, not a pool to split.</summary>
public sealed class ClientGroupRewards
{
    private readonly Dictionary<(int Group, int Type, int Security, bool Delayed), (int Count, long Amount)[]> _tables = [];

    public static ClientGroupRewards Load(string? directory)
    {
        var rewards = new ClientGroupRewards();
        if (ClientStaticData.ExportPath(directory, "native/grouprewards.jsonl.gz") is not { } path) return rewards;
        using var input = new StreamReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress));
        while (input.ReadLine() is { } line)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var row = document.RootElement;
                if (Number(row, "_key") is not (> 0 and <= int.MaxValue) || !row.TryGetProperty("tables", out var tables) ||
                    tables.ValueKind != JsonValueKind.Array) continue;
                var id = row.GetProperty("_key").GetInt32();
                foreach (var table in tables.EnumerateArray()) rewards.Add(id, table);
            }
            catch (JsonException)
            {
                // Ignore an unreadable line just as for client mission records.
            }
        }
        return rewards;
    }

    private static long? Number(JsonElement row, string field) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private void Add(int id, JsonElement table)
    {
        if (Number(table, "rewardType") is not (1 or 2) ||
            Number(table, "securityCriteria") is not (>= 0 and <= 4) ||
            !table.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array ||
            entries.GetArrayLength() == 0) return;
        var delayed = table.TryGetProperty("delayed", out var flag) &&
            (flag.ValueKind == JsonValueKind.True || Number(table, "delayed") == 1);
        var rows = new (int Count, long Amount)[entries.GetArrayLength()];
        var index = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            if (Number(entry, "playerCount") is not long count || count < 0 || count > int.MaxValue ||
                Number(entry, "quantity") is not long amount || amount < 0 ||
                index > 0 && count <= rows[index - 1].Count) return;
            rows[index++] = ((int)count, amount);
        }
        _tables[(id, table.GetProperty("rewardType").GetInt32(), table.GetProperty("securityCriteria").GetInt32(), delayed)] = rows;
    }

    public long? ImmediateIsk(int group, IncursionBand band, int pilots) => Each(group, 2, band, false, pilots);
    public long? DelayedLp(int group, IncursionBand band, int pilots) => Each(group, 1, band, true, pilots);

    private long? Each(int group, int type, IncursionBand band, bool delayed, int pilots)
    {
        // grouprewards.data.get_reward_for_player_count uses the last applicable threshold, including explicit zeros.
        var security = band switch { IncursionBand.HighSec => 1, IncursionBand.LowSec => 2, _ => 3 };
        if (!_tables.TryGetValue((group, type, security, delayed), out var rows) &&
            !_tables.TryGetValue((group, type, 0, delayed), out rows)) return null;
        for (var i = rows.Length - 1; i >= 0; i--)
            if (rows[i].Count <= pilots) return rows[i].Amount;
        return 0;
    }
}
