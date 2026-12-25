using System.Text.Json;

namespace Eve.Sde;

/// <summary>
/// A type list of the static data (<c>typeLists</c>): the types it names by id, group or category, less those it excludes the same way. The client builds the
/// lists of its windows from the same rows.
/// </summary>
public sealed class SdeTypeList
{
    private readonly (IReadOnlySet<int> Types, IReadOnlySet<int> Groups, IReadOnlySet<int> Categories) _included, _excluded;

    private SdeTypeList(JsonElement row)
    {
        _included = (Ids(row, "includedTypeIDs"), Ids(row, "includedGroupIDs"), Ids(row, "includedCategoryIDs"));
        _excluded = (Ids(row, "excludedTypeIDs"), Ids(row, "excludedGroupIDs"), Ids(row, "excludedCategoryIDs"));
        Description = row.TryGetProperty("displayDescription", out var text) && SdeReader.English(text) is { Length: > 0 } english ? english : null;
    }

    /// <summary>What the client says about the list, for a list that has a text.</summary>
    public string? Description { get; }

    public static SdeTypeList Of(JsonElement row) => new(row);

    public bool Names(int typeId, int groupId, int categoryId) => Has(_included, typeId, groupId, categoryId) && !Has(_excluded, typeId, groupId, categoryId);

    private static bool Has((IReadOnlySet<int> Types, IReadOnlySet<int> Groups, IReadOnlySet<int> Categories) ids, int typeId, int groupId, int categoryId) =>
        ids.Types.Contains(typeId) || ids.Groups.Contains(groupId) || ids.Categories.Contains(categoryId);

    private static HashSet<int> Ids(JsonElement row, string name) =>
        row.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array ? [.. values.EnumerateArray().Select(value => value.GetInt32())] : [];
}
