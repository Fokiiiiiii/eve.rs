using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Marshal;

namespace Eve.Services;

/// <summary>Integer marshal opcode choice for values read from JSON.</summary>
public enum JsonIntegerWireType
{
    PyInt,
    PyLong,
    Compact,
}

/// <summary>Builders for the value shapes services return (the reference's <c>serviceHelpers</c>).</summary>
public static class Py
{
    public static PyDict Dict(params (string Key, PyValue Value)[] entries) =>
        new([.. entries.Select(e => new KeyValuePair<PyValue, PyValue>(new PyStr(e.Key), e.Value))]);

    /// <summary><c>util.KeyVal</c>: an object whose attributes the client reads by name.</summary>
    public static PyValue KeyVal(params (string Key, PyValue Value)[] entries) => new PyObject(new PyStr("util.KeyVal"), Dict(entries));

    public static PyValue KeyVal(IEnumerable<KeyValuePair<PyValue, PyValue>> entries) => new PyObject(new PyStr("util.KeyVal"), new PyDict([.. entries]));

    /// <summary>A client row constructed with its column names and values as positional arguments.</summary>
    public static PyValue Row(IEnumerable<string> columns, IEnumerable<PyValue> values) =>
        Construct("carbon.common.script.sys.row.Row",
            Tuple(new PyList([.. columns.Select(name => (PyValue)new PyStr(name))]), new PyList([.. values])));

    /// <summary>A client list subclass with its descriptor as state and its packed rows as list items.</summary>
    public static PyValue CRowset(Descriptor descriptor, IEnumerable<PyValue> rows) =>
        Construct("carbon.common.script.sys.crowset.CRowset", Dict(("header", descriptor.Header)), [.. rows]);

    private static PyObjectEx Construct(string className, PyValue argsOrState, IReadOnlyList<PyValue>? items = null) =>
        new(ObjectExKind.Ex2, Tuple(Tuple(new PyToken(className)), argsOrState), items ?? [], []);

    /// <summary>An extended object reduced with empty constructor arguments and dictionary state.</summary>
    public static PyObjectEx ReducedObject(string className, PyDict state) =>
        new(ObjectExKind.Ex1, Tuple(new PyToken(className), Tuple(), state), [], []);

    /// <summary>A <c>Rowset</c>: named columns and their rows (the client's table type for lists of records).</summary>
    public static PyValue Rowset(IReadOnlyList<string> columns, IEnumerable<PyValue> lines) => new PyObject(
        new PyStr("eve.common.script.sys.rowset.Rowset"),
        new PyDict([
            new(new PyStr("header"), new PyList([.. columns.Select(c => (PyValue)new PyStr(c))])),
            new(new PyStr("columns"), new PyList([.. columns.Select(c => (PyValue)new PyStr(c))])),
            new(new PyStr("RowClass"), new PyToken("util.Row")),
            new(new PyStr("lines"), new PyList([.. lines])),
        ]));

    /// <summary>A number as JavaScript's marshal writes it: a whole number is an integer and anything else a real.</summary>
    public static PyValue Number(double value) =>
        value == Math.Floor(value) && Math.Abs(value) < 9_007_199_254_740_992d ? new PyInt((long)value) : new PyReal(value);

    /// <summary>A lossless integer as JavaScript's marshal writes it, retaining the full 64-bit range.</summary>
    public static PyValue Number(long value) => new PyInt(value);

    // Preserve the wire value before the caller applies its own rounding rule.
    public static bool TryDecimal(double value, out decimal amount) =>
        decimal.TryParse(value.ToString("R", CultureInfo.InvariantCulture),
            NumberStyles.Float, CultureInfo.InvariantCulture, out amount);

    /// <summary>Convert JSON values without depending on the CLR type held by an in-memory JsonValue.</summary>
    public static PyValue JsonNodeToPyValue(JsonNode? node, JsonIntegerWireType integerWireType = JsonIntegerWireType.PyInt) => node switch
    {
        null => PyNone.Instance,
        JsonObject obj => new PyDict([.. obj.Select(pair => new KeyValuePair<PyValue, PyValue>(
            new PyStr(pair.Key), JsonNodeToPyValue(pair.Value, integerWireType)))]),
        JsonArray array => new PyList([.. array.Select(item => JsonNodeToPyValue(item, integerWireType))]),
        JsonValue value => JsonValueToPyValue(value, integerWireType),
        _ => PyNone.Instance,
    };

    /// <summary>Read an integral JSON number independently of its in-memory CLR numeric type.</summary>
    public static bool TryGetJsonInteger(JsonNode? node, out long integer)
    {
        integer = 0;
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.Number ||
            !TryGetJsonNumberText(value, out var text))
            return false;
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer))
            return true;
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var decimalValue) ||
            decimalValue != decimal.Truncate(decimalValue) ||
            decimalValue < long.MinValue || decimalValue > long.MaxValue ||
            decimalValue == 0 && !IsJsonNumberZero(text))
            return false;
        integer = (long)decimalValue;
        return true;
    }

    /// <summary>Read a finite JSON number independently of its in-memory CLR numeric type.</summary>
    public static bool TryGetJsonNumber(JsonNode? node, out double number)
    {
        number = 0;
        return node is JsonValue value && value.GetValueKind() == JsonValueKind.Number &&
            TryGetJsonNumberText(value, out var text) &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
            double.IsFinite(number);
    }

    private static PyValue JsonValueToPyValue(JsonValue value, JsonIntegerWireType integerWireType) => value.GetValueKind() switch
    {
        JsonValueKind.True => PyBool.True,
        JsonValueKind.False => PyBool.False,
        JsonValueKind.String => JsonStringToPyValue(value),
        JsonValueKind.Number => JsonNumberToPyValue(value, integerWireType),
        _ => PyNone.Instance,
    };

    private static PyValue JsonStringToPyValue(JsonValue value)
    {
        if (value.TryGetValue<string>(out var text))
            return new PyStr(text);
        return new PyStr(JsonSerializer.Deserialize<string>(value.ToJsonString()) ?? string.Empty);
    }

    private static PyValue JsonNumberToPyValue(JsonValue value, JsonIntegerWireType integerWireType)
    {
        if (TryGetJsonInteger(value, out var integer))
        {
            return integerWireType switch
            {
                JsonIntegerWireType.PyInt => new PyInt(integer),
                JsonIntegerWireType.PyLong => new PyLong(integer),
                JsonIntegerWireType.Compact when integer is >= int.MinValue and <= int.MaxValue => new PyInt(integer),
                JsonIntegerWireType.Compact => new PyLong(integer),
                _ => throw new ArgumentOutOfRangeException(nameof(integerWireType)),
            };
        }
        return TryGetJsonNumber(value, out var number) ? new PyReal(number) : PyNone.Instance;
    }

    private static bool TryGetJsonNumberText(JsonValue value, out string text)
    {
        try
        {
            text = value.ToJsonString();
            return true;
        }
        catch (JsonException)
        {
            text = string.Empty;
            return false;
        }
    }

    private static bool IsJsonNumberZero(string text)
    {
        var exponent = text.IndexOfAny(['e', 'E']);
        var significand = exponent < 0 ? text : text[..exponent];
        return !significand.Any(character => character is >= '1' and <= '9');
    }

    public static PyValue IntegerOrNone(int? value) => value is { } number ? new PyInt(number) : PyNone.Instance;

    public static PyValue LongOrNone(long? value) => value is { } number ? new PyLong(number) : PyNone.Instance;

    public static PyList List(params PyValue[] items) => new(items);

    public static PyTuple Tuple(params PyValue[] items) => new(items);

    /// <summary>A Windows FILETIME as the long the client expects.</summary>
    public static PyValue FileTimeLong(long fileTime) => new PyLong(fileTime);

    private const long UnixEpochAsFileTime = 116444736000000000L;
    private const long TicksPerMillisecond = 10000L;

    /// <summary>The FILETIME of a Unix time in milliseconds (<c>currentFileTime</c> for a given clock).</summary>
    public static long FileTimeFromUnixMs(long unixMs) => (unixMs * TicksPerMillisecond) + UnixEpochAsFileTime;
}
