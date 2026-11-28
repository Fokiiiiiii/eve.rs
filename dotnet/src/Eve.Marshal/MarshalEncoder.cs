using System.Text;

namespace Eve.Marshal;

internal sealed class MarshalEncoder
{
    private static readonly Dictionary<string, byte> TableIndex = BuildTableIndex();

    private sealed class SharedValue(int opcodePosition, byte opcode)
    {
        public int OpcodePosition { get; } = opcodePosition;
        public byte Opcode { get; } = opcode;
        public int? ReferenceId { get; set; }
    }

    private readonly Dictionary<PyValue, SharedValue?> _active = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PyValue, SharedValue> _shared = new(ReferenceEqualityComparer.Instance);
    private readonly List<SharedValue> _references = [];
    private readonly int _mapCountPosition;
    private int _depth;
    private PyValue? _parent;
    private bool _completed;

    public MarshalEncoder(ByteBuffer output, int depth = 0)
    {
        Out = output;
        _depth = depth;
        _mapCountPosition = output.Length - sizeof(uint);
    }

    public ByteBuffer Out { get; }

    /// <summary>Appends the save-table indexes in the order of their saved opcodes.</summary>
    public void Complete()
    {
        if (_completed)
        {
            throw MarshalException.Unencodable("marshal stream encoder was completed more than once");
        }
        _completed = true;
        if (_references.Count == 0)
        {
            return;
        }

        Out.SetUInt32(_mapCountPosition, (uint)_references.Count);
        foreach (var value in _references.OrderBy(value => value.OpcodePosition))
        {
            Out.WriteUInt32((uint)value.ReferenceId!.Value);
        }
    }

    private static Dictionary<string, byte> BuildTableIndex()
    {
        var map = new Dictionary<string, byte>(StringTable.Entries.Length, StringComparer.Ordinal);
        for (var position = 0; position < StringTable.Entries.Length; position++)
        {
            // First occurrence wins, as in the JS reference.
            map.TryAdd(StringTable.Entries[position], (byte)(position + 1));
        }
        return map;
    }

    /// <summary>The <c>PutSizeEx</c> length: one byte below 255, else 0xFF and a u32.</summary>
    public void Size(long size)
    {
        if (size < 0xff)
        {
            Out.Write((byte)size);
        }
        else
        {
            if (size > uint.MaxValue)
            {
                throw MarshalException.OutOfRange("length larger than 4 GiB");
            }
            Out.Write(0xff);
            Out.WriteUInt32((uint)size);
        }
    }

    private void Integer(long value)
    {
        switch (value)
        {
            case -1:
                Out.Write(Op.MinusOne);
                break;
            case 0:
                Out.Write(Op.ZeroInteger);
                break;
            case 1:
                Out.Write(Op.OneInteger);
                break;
            case >= -128 and <= 127:
                Out.Write(Op.Byte, unchecked((byte)(sbyte)value));
                break;
            case >= -32768 and <= 32767:
                Out.Write(Op.SignedShort);
                Out.WriteInt16((short)value);
                break;
            case >= int.MinValue and <= int.MaxValue:
                Out.Write(Op.Long);
                Out.WriteInt32((int)value);
                break;
            default:
                Out.Write(Op.LongLong);
                Out.WriteInt64(value);
                break;
        }
    }

    private void WriteString(string text)
    {
        // EveJS values arriving here are JavaScript strings: it sends ASCII as a
        // Python 2 byte string and non-ASCII as PyWStringUTF8. Keep raw Python
        // byte strings explicit through PyBytes.
        if (text.Any(character => character > 0x7f))
        {
            WriteWString(text);
            return;
        }

        var length = Encoding.UTF8.GetByteCount(text);
        switch (length)
        {
            case 0:
                Out.Write(Op.EmptyString);
                break;
            case 1:
                Out.Write(Op.CharString, (byte)text[0]);
                break;
            default:
                if (TableIndex.TryGetValue(text, out var index))
                {
                    Out.Write(Op.StringTableItem, index);
                }
                else
                {
                    Out.Write(Op.LongString);
                    Size(length);
                    WriteUtf8(text, length);
                }
                break;
        }
    }

    private void WriteWString(string text)
    {
        if (text.Length == 0)
        {
            Out.Write(Op.EmptyWString);
        }
        else
        {
            SizedText(Op.WStringUtf8, text);
        }
    }

    private void WriteUtf8(string text, int length)
    {
        if (length <= 512)
        {
            Span<byte> scratch = stackalloc byte[length];
            Encoding.UTF8.GetBytes(text, scratch);
            Out.Write(scratch);
        }
        else
        {
            Out.Write(Encoding.UTF8.GetBytes(text));
        }
    }

    private void ByteString(ReadOnlySpan<byte> bytes)
    {
        switch (bytes.Length)
        {
            case 0:
                Out.Write(Op.EmptyString);
                break;
            case 1:
                Out.Write(Op.CharString, bytes[0]);
                break;
            case <= 255:
                Out.Write(Op.ShortString, (byte)bytes.Length);
                Out.Write(bytes);
                break;
            default:
                Out.Write(Op.LongString);
                Size(bytes.Length);
                Out.Write(bytes);
                break;
        }
    }

    private void Sized(byte opcode, ReadOnlySpan<byte> bytes)
    {
        Out.Write(opcode);
        Size(bytes.Length);
        Out.Write(bytes);
    }

    private void SizedText(byte opcode, string text)
    {
        Out.Write(opcode);
        var length = Encoding.UTF8.GetByteCount(text);
        Size(length);
        WriteUtf8(text, length);
    }

    private void Pairs(IReadOnlyList<KeyValuePair<PyValue, PyValue>> pairs, bool valueFirst)
    {
        for (var index = 0; index < pairs.Count; index++)
        {
            var pair = pairs[index];
            if (valueFirst)
            {
                Value(pair.Value);
                Value(pair.Key);
            }
            else
            {
                Value(pair.Key);
                Value(pair.Value);
            }
        }
    }

    public void Value(PyValue value)
    {
        if (_depth >= MarshalCodec.MaxDepth)
        {
            throw MarshalException.TooDeep();
        }
        var compound = PyValueStructure.IsCompound(value);
        if (compound)
        {
            if (value is PyTuple && ReferenceEquals(value, _parent))
                throw MarshalException.Unencodable("a tuple cannot contain itself directly");
            if (_shared.TryGetValue(value, out var shared))
            {
                WriteReference(shared);
                return;
            }
            if (_active.TryGetValue(value, out var open))
            {
                if (open is null)
                    throw MarshalException.Unencodable("cycle through a value whose save slot is not available");
                _shared.Add(value, open);
                WriteReference(open);
                return;
            }
            _active.Add(value, null);
        }

        var parent = _parent;
        _parent = value;
        _depth++;
        try
        {
            ValueInner(value);
        }
        finally
        {
            _depth--;
            _parent = parent;
            if (compound)
                _active.Remove(value);
        }
    }

    private void Publish(PyValue value, int opcodePosition, byte opcode)
    {
        var entry = new SharedValue(opcodePosition, opcode);
        _active[value] = entry;
        if (value is PyObjectEx obj && IsRowDescriptor(obj))
            _shared.Add(value, entry);
    }

    private void WriteReference(SharedValue value)
    {
        if (value.ReferenceId is null)
        {
            value.ReferenceId = _references.Count + 1;
            _references.Add(value);
            Out.Set(value.OpcodePosition, (byte)(value.Opcode | Wire.SaveMask));
        }
        Out.Write(Op.SavedStreamElement);
        Size(value.ReferenceId.Value);
    }

    private void ValueInner(PyValue value)
    {
        switch (value)
        {
            case PyNone:
                Out.Write(Op.None);
                break;
            case PyBool flag:
                Out.Write(flag.Value ? Op.True : Op.False);
                break;
            case PyInt number:
                Integer(number.Value);
                break;
            case PyLong number:
                Out.Write(Op.LongLong);
                Out.WriteInt64(number.Value);
                break;
            case PyReal number:
                if (number.Value == 0.0)
                {
                    Out.Write(Op.ZeroReal);
                }
                else
                {
                    Out.Write(Op.Real);
                    Out.WriteDouble(number.Value);
                }
                break;
            case PyBigUnsigned big:
                VarInteger(big.Bytes, unsigned: true);
                break;
            case PyBigInteger big:
                VarInteger(big.Value.ToByteArray(isUnsigned: false, isBigEndian: false), unsigned: false);
                break;
            case PyStr text:
                WriteString(text.Value);
                break;
            case PyBytes bytes:
                ByteString(bytes.Value.Span);
                break;
            case PyBuffer bytes:
                Sized(Op.Buffer, bytes.Value.Span);
                break;
            case PyWString text:
                WriteWString(text.Value);
                break;
            case PyToken text:
                SizedText(Op.Token, text.Value);
                break;
            case PyTuple tuple:
                var tupleOpcode = tuple.Items.Count switch { 1 => Op.OneTuple, 2 => Op.TwoTuple, _ => Op.Tuple };
                if (tuple.Items.Count != 0)
                    Publish(tuple, Out.Length, tupleOpcode);
                switch (tuple.Items.Count)
                {
                    case 0:
                        Out.Write(Op.EmptyTuple);
                        break;
                    case 1:
                        Out.Write(Op.OneTuple);
                        break;
                    case 2:
                        Out.Write(Op.TwoTuple);
                        break;
                    default:
                        Out.Write(Op.Tuple);
                        Size(tuple.Items.Count);
                        break;
                }
                for (var index = 0; index < tuple.Items.Count; index++)
                {
                    Value(tuple.Items[index]);
                }
                break;
            case PyList list:
                if (list.Items.Count != 0)
                    Publish(list, Out.Length, list.Items.Count == 1 ? Op.OneList : Op.List);
                switch (list.Items.Count)
                {
                    case 0:
                        Out.Write(Op.EmptyList);
                        break;
                    case 1:
                        Out.Write(Op.OneList);
                        Value(list.Items[0]);
                        break;
                    default:
                        Out.Write(Op.List);
                        Size(list.Items.Count);
                        for (var index = 0; index < list.Items.Count; index++)
                        {
                            Value(list.Items[index]);
                        }
                        break;
                }
                break;
            case PyDict dict:
                Publish(dict, Out.Length, Op.Dict);
                Out.Write(Op.Dict);
                Size(dict.Entries.Count);
                // The wire stores each pair value first, then key.
                Pairs(dict.Entries, valueFirst: true);
                break;
            case PyObject obj:
                var objectPosition = Out.Length;
                Out.Write(Op.Object);
                Value(obj.Name);
                Publish(obj, objectPosition, Op.Object);
                Value(obj.Args);
                break;
            case PyObjectEx ex:
                ObjectEx(ex);
                break;
            case PySubStruct inner:
                Out.Write(Op.SubStruct);
                Value(inner.Value);
                break;
            case PySubStream { Decoded: { } decoded }:
                Out.Write(Op.SubStream);
                LengthPrefixed(() =>
                {
                    Out.Write(Wire.Header);
                    Out.WriteUInt32(0);
                    var nestedEncoder = new MarshalEncoder(Out, _depth);
                    nestedEncoder.Value(decoded);
                    nestedEncoder.Complete();
                });
                break;
            case PySubStream stream:
                Sized(Op.SubStream, stream.Raw.Span);
                break;
            case PyChecksummed checksummed:
                Out.Write(Op.ChecksummedStream);
                Out.WriteUInt32(checksummed.Checksum);
                Value(checksummed.Value);
                break;
            case PyCPickled pickled:
                if (PickleBoundary.FindEnd(pickled.Value.Span, 0) != pickled.Value.Length)
                {
                    throw MarshalException.Unencodable("pickle has bytes after its STOP opcode");
                }
                Out.Write(Op.CPickled);
                Out.Write(pickled.Value.Span);
                break;
            case PyPackedRow row:
                PackedRowCodec.Encode(this, row);
                break;
            default:
                throw MarshalException.Unencodable(value.GetType().Name);
        }
    }

    private void ObjectEx(PyObjectEx value)
    {
        var opcodePosition = Out.Length;
        var opcode = value.Kind == ObjectExKind.Ex1 ? Op.ObjectEx1 : Op.ObjectEx2;
        Out.Write(opcode);
        Value(value.Header);
        Publish(value, opcodePosition, opcode);
        for (var index = 0; index < value.List.Count; index++)
        {
            Value(value.List[index]);
        }
        Out.Write(Op.PackedTerminator);
        Pairs(value.Dict, valueFirst: false);
        Out.Write(Op.PackedTerminator);
    }

    private static bool IsRowDescriptor(PyObjectEx value) =>
        value.Kind == ObjectExKind.Ex1 &&
        value.Header is PyTuple { Items.Count: > 0 } header &&
        header.Items[0] is PyToken { Value: "blue.DBRowDescriptor" };

    private void VarInteger(ReadOnlySpan<byte> bytes, bool unsigned)
    {
        Out.Write(Op.VarInteger);
        var needsPositiveSignByte = unsigned && bytes.Length > 0 && (bytes[^1] & 0x80) != 0;
        Size(bytes.Length + (needsPositiveSignByte ? 1 : 0));
        Out.Write(bytes);
        if (needsPositiveSignByte)
        {
            Out.Write((byte)0);
        }
    }

    /// <summary>
    /// Writes a size field followed by whatever <paramref name="body"/> appends, without building
    /// the body in a scratch buffer: the body is encoded in place behind a one-byte size slot,
    /// and widened afterwards if it turns out to need the five-byte form.
    /// </summary>
    private void LengthPrefixed(Action body)
    {
        var slot = Out.Length;
        Out.Write(0);
        var start = Out.Length;
        body();
        var length = Out.Length - start;
        if (length < 0xff)
        {
            Out.Set(slot, (byte)length);
        }
        else
        {
            Out.Set(slot, 0xff);
            Span<byte> width = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(width, (uint)length);
            Out.Insert(start, width);
        }
    }
}
