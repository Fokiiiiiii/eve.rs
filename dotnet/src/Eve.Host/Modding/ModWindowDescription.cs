using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Eve.Modding;
using static Eve.Modding.ModElementKind;

namespace Eve.Host.Modding;

/// <summary>A private snapshot. Both displays and the answer validator use the same effective controls.</summary>
internal sealed class ModWindowDescription
{
    // JSON can escape each UTF-16 code unit as six ASCII bytes, even for a small initial form.
    internal const int MaxAnswerBytes = 96 * (512 * 6 + 64);

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter<ModElementKind>() }
    };

    internal ModWindow Window { get; }
    internal List<ModElement> Controls { get; } = [];
    internal Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
    private readonly List<ModElement> _lines = [];

    private static bool Identifier(string id) => id is { Length: > 0 and <= 48 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal ModWindowDescription(ModWindow window, ModElement? replacement = null, IReadOnlyDictionary<string, string>? edits = null)
    {
        if (!Identifier(window.Id) || window.Title.Length is 0 or > 120 || window.Width is < 300 or > 1600 || window.Height is < 200 or > 1200)
            throw new ArgumentException("Invalid window id, title or size.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var found = false;
        ModElement Copy(ModElement source, int depth, bool enabled, bool changed)
        {
            if (!changed && replacement is not null && replacement.Id == source.Id)
            {
                source = replacement;
                found = changed = true;
            }
            if (depth > 6 || ids.Count >= 96 || !Identifier(source.Id) || !ids.Add(source.Id) || !Enum.IsDefined(source.Kind)
                || source.Text.Length > 2048 || source.Value.Length > 512 || source.Options.Count > 64 || source.Options.Any(x => x.Length > 256)
                || source.Kind is not (Row or Column) && source.Children.Count != 0
                || source.Kind is not (List or Choice) && source.Options.Count != 0
                || source.Kind == Icon && source.TypeId <= 0 || source.Kind == TextInput && source.MaxLength is < 1 or > 512)
                throw new ArgumentException("Invalid or duplicate window element, or window too large.");
            var item = source with { Enabled = enabled && source.Enabled, Options = source.Options.ToArray(), Children = [] };
            if (item.Kind is Row or Column)
            {
                if (item.Text.Length != 0)
                    _lines.Add(item);
                return item with { Children = source.Children.Select(child => Copy(child, depth + 1, item.Enabled, changed)).ToArray() };
            }

            var field = item.Kind is TextInput or Number or Checkbox or Choice or List;
            if (field || item.Kind == Progress)
            {
                var value = item.Value.Length != 0 ? item.Value : item.Kind switch
                {
                    Checkbox => "false",
                    Choice or List => "1",
                    Number => item.Min.ToString(CultureInfo.InvariantCulture),
                    Progress => "0",
                    _ => ""
                };
                if (!Valid(item, value))
                    throw new ArgumentException($"Invalid initial value for {item.Id}.");
                if (field && item.Enabled)
                    Values.Add(item.Id, !changed && edits?.TryGetValue(item.Id, out var draft) == true ? draft : value);
                item = item with { Value = value };
            }
            _lines.Add(item);
            if (item.Enabled && (field || item.Kind == Button))
                Controls.Add(item);
            return item;
        }

        Window = window with { Elements = window.Elements.Select(item => Copy(item, 1, true, false)).ToArray() };
        if (replacement is not null && !found)
            throw new ArgumentException("Unknown window element.");
        if (JsonSerializer.SerializeToUtf8Bytes(Window, Json).Length > 65536)
            throw new ArgumentException("Window exceeds 64 KiB.");
    }

    internal static bool Valid(ModElement item, string value)
    {
        if (item.Kind == TextInput)
            return value.Length <= item.MaxLength && !value.Any(char.IsControl);
        if (item.Kind == Checkbox)
            return value is "true" or "false";
        if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
            || n.ToString(CultureInfo.InvariantCulture) != value)
            return false;
        return item.Kind switch
        {
            Number => n >= item.Min && n <= item.Max,
            Choice or List => n >= 1 && n <= item.Options.Count,
            Progress => n is >= 0 and <= 100,
            _ => false
        };
    }

    internal bool CanSubmit(string id) => Controls.Any(c => c.Id == id && (c.Kind == Button || !Controls.Any(x => x.Kind == Button)));

    internal Dictionary<string, string>? ParseValues(string json)
    {
        if (json.Length > MaxAnswerBytes)
            return null;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in document.RootElement.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.String || !Values.ContainsKey(field.Name) || !values.TryAdd(field.Name, field.Value.GetString()!))
                    return null;
            }
            return values.Count == Values.Count && Controls.All(c => c.Kind == Button || Valid(c, values[c.Id])) ? values : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { return null; }
    }

    internal string Plain(string token)
    {
        var lines = new List<string>();
        foreach (var item in _lines)
        {
            var text = WebUtility.HtmlEncode(item.Text);
            var number = Controls.IndexOf(item) + 1;
            var prefix = number > 0 ? $"{number}. " : item.Enabled ? "" : "(disabled) ";
            var value = Values.GetValueOrDefault(item.Id, item.Value);
            lines.Add(prefix + (item.Kind switch
            {
                Header => $"<b>{text}</b>",
                Icon => $"{text} (type {item.TypeId})",
                Progress => $"{text} {value}%",
                Choice or List => $"{text} [{value}] " + string.Join(" / ", item.Options.Select((label, i) => $"{i + 1}: {WebUtility.HtmlEncode(label)}")),
                TextInput => $"{text} [{WebUtility.HtmlEncode(value)}]",
                Number => $"{text} [{value}] ({item.Min}..{item.Max})",
                Checkbox => $"{text} [{value}] (true/false)",
                _ => text
            }));
        }
        if (Controls.Count != 0)
            lines.Add($"Chat: !modui {token} number [value] (0 closes)");
        return string.Join("<br>", lines);
    }
}
