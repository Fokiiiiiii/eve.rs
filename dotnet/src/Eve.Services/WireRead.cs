using Eve.Macho;
using Eve.Marshal;

namespace Eve.Services;

/// <summary>What a client's argument says. The client sends a whole number as an int or a long and a sequence as a list or a tuple.</summary>
public static class WireRead
{
    public static long? Integer(PyValue? value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        _ => null,
    };

    public static long IntegerOrZero(PyValue? value) => Integer(value) ?? 0;

    /// <summary>An identifier or a count; 0 for anything that cannot be one.</summary>
    public static long Positive(PyValue? value) => Math.Max(0, IntegerOrZero(value));

    public static long? PositiveOrNull(PyValue? value) => Integer(value) is > 0 and var number ? number : null;

    /// <summary>A whole number, also one the client sends as a real.</summary>
    public static long? Whole(PyValue? value) => value is PyReal real
        ? double.IsFinite(real.Value) && real.Value == Math.Floor(real.Value) ? (long)real.Value : null
        : Integer(value);

    /// <summary>A number of any kind.</summary>
    public static double? Number(PyValue? value) => value is PyReal real ? real.Value : Integer(value);

    /// <summary>The text of any of the client's string kinds; empty for anything else.</summary>
    public static string Text(PyValue value) => JsSemantics.StringValue(value) ?? "";

    /// <summary>A flag: a bool, or the numbers 0 and 1.</summary>
    public static bool TryBoolean(PyValue? value, out bool result)
    {
        result = value is PyBool { Value: true } || Integer(value) == 1;
        return value is PyBool || Integer(value) is 0 or 1;
    }

    /// <summary>The members of a sequence or of a pickled set.</summary>
    public static IEnumerable<PyValue> Members(PyValue? value) => value switch
    {
        PyObjectEx { Header: PyTuple { Items.Count: 2 } header } set
            when header.Items[0] is PyToken { Value: "__builtin__.set" } && header.Items[1] is PyTuple { Items.Count: 1 } payload
            => (payload.Items[0] is PyList first ? first.Items : []).Concat(set.List),
        _ => Items(value),
    };

    /// <summary>The positive identifiers of a sequence, each once, in its order.</summary>
    public static IReadOnlyList<long> PositiveIds(PyValue? value) => [.. Items(value).Select(Positive).Where(id => id > 0).Distinct()];

    public static IReadOnlyList<PyValue> Items(PyValue? value) => value switch
    {
        PyList list => list.Items,
        PyTuple tuple => tuple.Items,
        _ => [],
    };
}
