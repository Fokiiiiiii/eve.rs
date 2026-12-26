namespace Eve.Modding;

public enum ModElementKind { Text, Header, Icon, Button, TextInput, Number, Checkbox, Choice, List, Progress, Row, Column }

/// <summary>Plain text only. Choice and list values are one-based option numbers. Progress is a percentage.</summary>
public sealed record ModElement(string Id, ModElementKind Kind, string Text = "")
{
    public bool Enabled { get; init; } = true;
    public int TypeId { get; init; }
    public int Min { get; init; }
    public int Max { get; init; } = 100;
    public int MaxLength { get; init; } = 128;
    public string Value { get; init; } = "";
    public IReadOnlyList<string> Options { get; init; } = [];
    public IReadOnlyList<ModElement> Children { get; init; } = [];
}

public sealed record ModWindow(string Id, string Title, IReadOnlyList<ModElement> Elements, int Width = 460, int Height = 360);

public sealed record ModWindowAnswer(ModPlayer Player, string WindowId, string ElementId, IReadOnlyDictionary<string, string> Values);

public delegate Task ModWindowHandler(ModWindowAnswer answer, CancellationToken cancellationToken);

/// <summary>Live windows scoped to this mod and player. Operations return false for a missing session or window.</summary>
public interface IModWindows
{
    /// <summary>Opens or replaces a window. A button submits the enabled fields together.</summary>
    bool Show(ModPlayer player, ModWindow window, ModWindowHandler handler);

    /// <summary>Replaces one element and its descendants by id, preserving edits outside that part.</summary>
    bool Update(ModPlayer player, string windowId, ModElement replacement);

    bool Close(ModPlayer player, string windowId);
}
