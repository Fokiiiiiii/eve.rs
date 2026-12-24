using System.Text.RegularExpressions;

namespace Eve.Modding;

/// <summary>Splits the argument of a command.</summary>
public static partial class ModWords
{
    [GeneratedRegex("\"([^\"]*)\"|(\\S+)")]
    private static partial Regex Word();

    /// <summary>The words of a text; a part in double quotes is one word and may hold spaces.</summary>
    public static IReadOnlyList<string> Split(string text) =>
        [.. Word().Matches(text).Select(match => match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value)];
}
