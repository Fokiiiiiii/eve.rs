using System.Numerics;

namespace Eve.Marshal;

/// <summary>
/// A marshal value. One type serves both directions. The decoder never produces
/// a value the encoder cannot write back.
///
/// The JS reference collapses several wire types into one JS type (every string
/// opcode decodes to a <c>Buffer</c>, every small integer to a <c>number</c>).
/// This model keeps them apart because the distinction is meaningful on the wire:
/// <see cref="PyBytes"/> is a Python <c>str</c>, <see cref="PyBuffer"/> a
/// the server, <see cref="PyWString"/> a unicode string.
///
/// Values compare structurally (<c>==</c> on two <see cref="PyTuple"/>s compares
/// their items), so tests can assert on whole values.
/// </summary>
public abstract record PyValue
{
    public static readonly PyValue None = PyNone.Instance;

    public static PyValue Of(bool value) => value ? PyBool.True : PyBool.False;

    public static PyValue Of(long value) => new PyInt(value);

    public static PyValue Of(double value) => new PyReal(value);

    public static PyValue Of(string? value) => value is null ? PyNone.Instance : new PyStr(value);

    /// <summary>Deep structural equality (also available as <c>==</c> / <c>Equals</c>).</summary>
    public static bool DeepEquals(PyValue? left, PyValue? right) => Equals(left, right);

    /// <summary>
    /// A Python <c>set</c>. The protocol has no set opcode: <c>set.__reduce__</c> gives
    /// <c>(set, (list(items),))</c>, so the wire is a PyObjectEx1 whose header is the token
    /// <c>__builtin__.set</c> and a tuple holding the list.
    /// </summary>
    public static PyObjectEx PythonSet(IEnumerable<PyValue> items) => new(
        ObjectExKind.Ex1,
        new PyTuple([new PyToken("__builtin__.set"), new PyTuple([new PyList([.. items])])]),
        [],
        []);

    public static PyList? PythonSetItems(PyValue value) => value is PyObjectEx
    {
        Kind: ObjectExKind.Ex1,
        Header: PyTuple
        {
            Items: [PyToken { Value: "__builtin__.set" or "builtins.set" }, PyTuple { Items: [PyList items] }]
        }
    } ? items : null;
}

internal static class Seq
{
    public static int Hash(ReadOnlyMemory<byte> bytes)
    {
        var hash = new HashCode();
        hash.AddBytes(bytes.Span);
        return hash.ToHashCode();
    }
}

public sealed record PyNone : PyValue
{
    public static readonly PyNone Instance = new();

    private PyNone()
    {
    }
}

public sealed record PyBool : PyValue
{
    public static readonly PyBool True = new(true);
    public static readonly PyBool False = new(false);

    private PyBool(bool value) => Value = value;

    public bool Value { get; }
}

/// <summary>
/// An integer written with the smallest of PyByte / PySignedShort / PyLong /
/// PyLongLong (and PyMinusOne / PyZeroInteger / PyOneInteger). Beyond
/// <see cref="int"/> it goes out as PyLongLong and decodes as <see cref="PyLong"/>.
/// </summary>
public sealed record PyInt(long Value) : PyValue;

/// <summary>Always written as PyLongLong, however small.</summary>
public sealed record PyLong(long Value) : PyValue;

/// <summary>PyReal; a zero is written as the one-byte PyZeroReal.</summary>
public sealed record PyReal(double Value) : PyValue;

/// <summary>
/// A variable-width integer that does not fit in a JS safe integer, as minimal
/// little-endian bytes (no trailing zero byte).
/// </summary>
public sealed record PyBigUnsigned(byte[] Bytes) : PyValue
{
    public bool Equals(PyBigUnsigned? other) => other is not null && Bytes.AsSpan().SequenceEqual(other.Bytes);

    public override int GetHashCode() => Seq.Hash(Bytes);
}

/// <summary>A signed variable-width integer whose value is outside JavaScript's safe integer range.</summary>
public sealed record PyBigInteger(BigInteger Value) : PyValue;

/// <summary>A JavaScript string: ASCII encodes as a Python 2 byte string, non-ASCII as UTF-8 unicode.</summary>
public sealed record PyStr(string Value) : PyValue;

/// <summary>A Python <c>str</c>: PyEmptyString, PyCharString, PyShortString or PyLongString.</summary>
public sealed record PyBytes(ReadOnlyMemory<byte> Value) : PyValue
{
    public bool Equals(PyBytes? other) => other is not null && Value.Span.SequenceEqual(other.Value.Span);

    public override int GetHashCode() => Seq.Hash(Value);
}

/// <summary>A Python <c>buffer</c>: PyBuffer.</summary>
public sealed record PyBuffer(ReadOnlyMemory<byte> Value) : PyValue
{
    public bool Equals(PyBuffer? other) => other is not null && Value.Span.SequenceEqual(other.Value.Span);

    public override int GetHashCode() => Seq.Hash(Value);
}

public sealed record PyWString(string Value) : PyValue;

public sealed record PyToken(string Value) : PyValue;

public sealed record PyTuple(IReadOnlyList<PyValue> Items) : PyValue
{
    public static PyTuple Of(params PyValue[] items) => new(items);

    public bool Equals(PyTuple? other) => PyValueStructure.Equal(this, other);

    public override int GetHashCode() => PyValueStructure.Hash(this);
}

public sealed record PyList(IReadOnlyList<PyValue> Items) : PyValue
{
    public static PyList Of(params PyValue[] items) => new(items);

    public bool Equals(PyList? other) => PyValueStructure.Equal(this, other);

    public override int GetHashCode() => PyValueStructure.Hash(this);
}

/// <summary>Entries in wire order. The wire stores each pair value first, then key.</summary>
public sealed record PyDict(IReadOnlyList<KeyValuePair<PyValue, PyValue>> Entries) : PyValue
{
    public bool Equals(PyDict? other) => PyValueStructure.Equal(this, other);

    public override int GetHashCode() => PyValueStructure.Hash(this);
}

public sealed record PyObject : PyValue
{
    public PyObject(PyValue name, PyValue args) => (Name, Args) = (name, args);

    public PyValue Name { get; }

    public PyValue Args { get; private set; }

    internal void Complete(PyValue args) => Args = args;

    public bool Equals(PyObject? other) => PyValueStructure.Equal(this, other);

    public override int GetHashCode() => PyValueStructure.Hash(this);

    public override string ToString() => $"PyObject {{ Name = {Name.GetType().Name}, Args = {Args.GetType().Name} }}";
}

public enum ObjectExKind
{
    /// <summary>PyObjectEx1 (0x22)</summary>
    Ex1,

    /// <summary>PyObjectEx2 (0x23)</summary>
    Ex2,
}

public sealed record PyObjectEx(
    ObjectExKind Kind,
    PyValue Header,
    IReadOnlyList<PyValue> List,
    IReadOnlyList<KeyValuePair<PyValue, PyValue>> Dict) : PyValue
{
    public bool Equals(PyObjectEx? other) => PyValueStructure.Equal(this, other);

    public override int GetHashCode() => PyValueStructure.Hash(this);

    public override string ToString() => $"PyObjectEx {{ Kind = {Kind}, Header = {Header.GetType().Name}, List = {List.Count}, Dict = {Dict.Count} }}";
}

public sealed record PySubStruct(PyValue Value) : PyValue
{
    public bool Equals(PySubStruct? other) => PyValueStructure.Equal(this, other);

    public override int GetHashCode() => PyValueStructure.Hash(this);

    public override string ToString() => $"PySubStruct {{ Value = {Value.GetType().Name} }}";
}

/// <summary>
/// A nested marshal stream. <see cref="Decoded"/> is the value it decoded to (or is
/// to be encoded from); <see cref="Raw"/> preserves the received stream bytes when
/// available, including when decoding succeeds.
/// </summary>
public sealed record PySubStream : PyValue
{
    public PySubStream(PyValue decoded) => Decoded = decoded;

    public PySubStream(ReadOnlyMemory<byte> raw) => Raw = raw;

    public PySubStream(ReadOnlyMemory<byte> raw, PyValue decoded)
    {
        Raw = raw;
        Decoded = decoded;
    }

    public PyValue? Decoded { get; }

    public ReadOnlyMemory<byte> Raw { get; }

    public bool Equals(PySubStream? other) => Decoded is not null
        ? PyValueStructure.Equal(this, other)
        : other is { Decoded: null } && Raw.Span.SequenceEqual(other.Raw.Span);

    public override int GetHashCode() => Decoded is not null ? PyValueStructure.Hash(this) : Seq.Hash(Raw);

    public override string ToString() => $"PySubStream {{ Decoded = {Decoded?.GetType().Name}, Raw = {Raw.Length} bytes }}";
}

public sealed record PyChecksummed(uint Checksum, PyValue Value) : PyValue
{
    public bool Equals(PyChecksummed? other) => PyValueStructure.Equal(this, other);

    public override int GetHashCode() => PyValueStructure.Hash(this);

    public override string ToString() => $"PyChecksummed {{ Checksum = {Checksum}, Value = {Value.GetType().Name} }}";
}

/// <summary>Raw Python pickle bytes (cPicked).</summary>
public sealed record PyCPickled(ReadOnlyMemory<byte> Value) : PyValue
{
    public bool Equals(PyCPickled? other) => other is not null && Value.Span.SequenceEqual(other.Value.Span);

    public override int GetHashCode() => Seq.Hash(Value);
}
