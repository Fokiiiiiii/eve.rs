using System.Runtime.CompilerServices;
using System.Text;
using Eve.Marshal;

namespace Eve.Macho;

/// <summary>
/// How the reference server reads a decoded value. Its decoder turns every string opcode into a
/// <c>Buffer</c> and only string-table items into JS strings, and its packet code then tests
/// values with <c>||</c>, <c>typeof</c> and <c>Array.isArray</c>. These helpers give the same
/// answers for <see cref="PyValue"/>s so ported packet code behaves identically:
/// <see cref="PyStr"/> is a JS string, <see cref="PyBytes"/>/<see cref="PyBuffer"/> a Buffer,
/// <see cref="PyTuple"/> the only array, <see cref="PyLong"/> a BigInt.
/// </summary>
public static class JsSemantics
{
    /// <summary>JS truthiness (<c>value || fallback</c>).</summary>
    public static bool Truthy(PyValue? value) => value switch
    {
        null or PyNone => false,
        PyBool flag => flag.Value,
        PyInt number => number.Value != 0,
        PyLong number => number.Value != 0,
        PyReal number => number.Value != 0 && !double.IsNaN(number.Value),
        PyStr text => text.Value.Length > 0,
        _ => true, // Buffers, objects and arrays are always truthy, even when empty
    };

    /// <summary><c>value || null</c>.</summary>
    public static PyValue OrNull(PyValue? value) => Truthy(value) ? value! : PyNone.Instance;

    /// <summary><c>typeof value === "number"</c> (a JS number, not a BigInt).</summary>
    public static bool IsNumber(PyValue? value) => value is PyInt or PyReal;

    public static double NumberValue(PyValue value) => value switch
    {
        PyInt number => number.Value,
        PyLong number => number.Value,
        PyReal number => number.Value,
        _ => 0,
    };

    /// <summary>
    /// <c>strVal</c>: a string from a string, a Buffer, or a <c>{type: "wstring" | "token"}</c> wrapper;
    /// null for anything else.
    /// </summary>
    public static string? StringValue(PyValue? value) => value switch
    {
        PyStr text => text.Value,
        PyBytes bytes => Encoding.UTF8.GetString(bytes.Value.Span),
        PyBuffer buffer => Encoding.UTF8.GetString(buffer.Value.Span),
        PyWString text => text.Value,
        PyToken text => text.Value,
        _ => null,
    };

    /// <summary>The text of a JS string or Buffer, null otherwise (no wrapper objects).</summary>
    public static string? PlainText(PyValue? value) => value switch
    {
        PyStr text => text.Value,
        PyBytes bytes => Encoding.UTF8.GetString(bytes.Value.Span),
        PyBuffer buffer => Encoding.UTF8.GetString(buffer.Value.Span),
        _ => null,
    };

    /// <summary><c>String(value)</c> for the values that occur as dictionary keys.</summary>
    public static string ToJsString(PyValue? value) => value switch
    {
        null or PyNone => "null",
        PyStr text => text.Value,
        PyWString text => text.Value,
        PyBytes bytes => Encoding.UTF8.GetString(bytes.Value.Span),
        PyBuffer buffer => Encoding.UTF8.GetString(buffer.Value.Span),
        PyInt number => number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        PyLong number => number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        PyBigInteger number => number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        PyBool flag => flag.Value ? "true" : "false",
        PyReal number => number.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        PyTuple tuple => TupleString(tuple),
        _ => "[object Object]",
    };

    private static string TupleString(PyTuple tuple)
    {
        var text = new StringBuilder();
        var remaining = MarshalCodec.MaxDecodedAllocationUnits;
        AppendTuple(text, tuple, new HashSet<PyTuple>(ReferenceEqualityComparer.Instance), ref remaining);
        return text.ToString();
    }

    private static void AppendTuple(StringBuilder text, PyTuple tuple, HashSet<PyTuple> path, ref int remaining)
    {
        // Array.join renders an array already on the current join path as empty.
        if (!path.Add(tuple))
            return;
        if (path.Count > MarshalCodec.MaxDepth)
            throw new MarshalException(MarshalErrorKind.TooDeep, "tuple key nested too deeply");

        for (var i = 0; i < tuple.Items.Count; i++)
        {
            if (--remaining < 0)
                throw new MarshalException(MarshalErrorKind.AllocationBudgetExceeded, "tuple key expands beyond the value limit");
            if (i > 0)
                AppendTupleText(text, ",");
            if (tuple.Items[i] is PyTuple nested)
                AppendTuple(text, nested, path, ref remaining);
            else
                AppendTupleText(text, ToJsString(tuple.Items[i]));
        }
        path.Remove(tuple);
    }

    private static void AppendTupleText(StringBuilder text, string part)
    {
        if (part.Length > (64 << 20) - text.Length)
            throw new MarshalException(MarshalErrorKind.AllocationBudgetExceeded, "tuple key expands beyond the text limit");
        text.Append(part);
    }

    /// <summary>
    /// What the reference server sends when it echoes a value it received: it decodes every Python
    /// <c>str</c> to a Buffer (written back as a <c>buffer</c>), every integral real to a number (written
    /// back as an integer) and every 64-bit or larger integer to a BigInt (written back as a long). A
    /// service that returns received values must do the same to stay byte-compatible.
    /// </summary>
    public static PyValue AsReceived(PyValue value) => IsReceivedContainer(value)
        ? new ReceivedGraph().Convert(value)
        : ReceivedLeaf(value);

    private static bool IsReceivedContainer(PyValue value) => value is PyTuple or PyList or PyDict or PyObject
        or PyObjectEx or PySubStruct or PySubStream { Decoded: not null };

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Complete")]
    private static extern void CompleteObject(PyObject instance, PyValue args);

    private sealed class ReceivedGraph
    {
        private readonly Dictionary<PyValue, PyValue> _values = new(ReferenceEqualityComparer.Instance);
        private readonly Queue<Action> _fill = new();

        public PyValue Convert(PyValue value)
        {
            var result = Copy(value);
            while (_fill.TryDequeue(out var fill))
                fill();
            return result;
        }

        private PyValue Copy(PyValue value, int depth = 0)
        {
            if (_values.TryGetValue(value, out var existing))
                return existing;
            if (depth >= MarshalCodec.MaxDepth)
                throw new MarshalException(MarshalErrorKind.TooDeep, "received value nested too deeply");

            // Publish a shell before filling its mutable slots, just like the decoder.
            var converted = value switch
            {
                PyTuple tuple => new PyTuple(Items(tuple.Items)),
                PyList list => new PyList(Items(list.Items)),
                PyDict dict => new PyDict(Entries(dict.Entries)),
                PyObject obj => Object(obj, depth),
                PyObjectEx ex => new PyObjectEx(ex.Kind, Copy(ex.Header, depth + 1), Items(ex.List), Entries(ex.Dict)),
                PySubStruct inner => new PySubStruct(Copy(inner.Value, depth + 1)),
                PySubStream { Decoded: { } decoded } => new PySubStream(Copy(decoded, depth + 1)),
                _ => ReceivedLeaf(value),
            };
            _values.Add(value, converted);
            return converted;
        }

        private PyObject Object(PyObject obj, int depth)
        {
            var result = new PyObject(Copy(obj.Name, depth + 1), PyNone.Instance);
            _fill.Enqueue(() => CompleteObject(result, Copy(obj.Args)));
            return result;
        }

        private PyValue[] Items(IReadOnlyList<PyValue> items)
        {
            var result = new PyValue[items.Count];
            if (result.Length != 0)
                _fill.Enqueue(() =>
                {
                    for (var i = 0; i < result.Length; i++)
                        result[i] = Copy(items[i]);
                });
            return result;
        }

        private KeyValuePair<PyValue, PyValue>[] Entries(IReadOnlyList<KeyValuePair<PyValue, PyValue>> entries)
        {
            var result = new KeyValuePair<PyValue, PyValue>[entries.Count];
            if (result.Length != 0)
                _fill.Enqueue(() =>
                {
                    for (var i = 0; i < result.Length; i++)
                        result[i] = new(Copy(entries[i].Key), Copy(entries[i].Value));
                });
            return result;
        }
    }

    private static PyValue ReceivedLeaf(PyValue value)
    {
        switch (value)
        {
            case PyBytes bytes:
                return new PyBuffer(bytes.Value);
            case PyReal real when double.IsFinite(real.Value) && Math.Truncate(real.Value) == real.Value:
                return real.Value >= -9_223_372_036_854_775_808.0 && real.Value < 9_223_372_036_854_775_808.0
                    ? new PyInt((long)real.Value)
                    : throw new MarshalException(MarshalErrorKind.OutOfRange, "value out of range: integer beyond int64");
            case PyBigUnsigned big:
                var magnitude = new System.Numerics.BigInteger(big.Bytes, isUnsigned: true);
                return magnitude <= long.MaxValue ? new PyLong((long)magnitude) : throw new MarshalException(MarshalErrorKind.OutOfRange, "value out of range: BigInt beyond int64");
            case PyBigInteger big:
                return big.Value >= long.MinValue && big.Value <= long.MaxValue
                    ? new PyLong((long)big.Value)
                    : throw new MarshalException(MarshalErrorKind.OutOfRange, "value out of range: BigInt beyond int64");
            default:
                return value;
        }
    }

    /// <summary><c>Number(value)</c>: NaN for anything a number cannot be made of; an absent value (undefined) is NaN too.</summary>
    public static double ToNumber(PyValue? value) => value is null ? double.NaN : JsNumber.ValueToNumber(value);

    /// <summary>The whole-number-above-zero test of <c>toPositiveInteger</c>; the fallback (0) for anything else.</summary>
    public static long ToPositiveInteger(PyValue? value)
    {
        var number = ToNumber(value);
        return double.IsFinite(number) && Math.Truncate(number) == number && number > 0 && number <= 9_007_199_254_740_991.0
            ? (long)number
            : 0;
    }

    /// <summary>The entries of a dict value (<c>extractDictEntries</c>); empty for anything else.</summary>
    public static IReadOnlyList<KeyValuePair<PyValue, PyValue>> DictEntries(PyValue? value) =>
        value is PyDict dict ? dict.Entries : [];

    /// <summary>The tuple's items when <paramref name="value"/> is a JS array (a tuple).</summary>
    public static bool TryArray(PyValue? value, out IReadOnlyList<PyValue> items)
    {
        if (value is PyTuple tuple)
        {
            items = tuple.Items;
            return true;
        }
        items = [];
        return false;
    }
}
