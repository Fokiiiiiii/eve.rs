namespace Eve.Marshal;

/// <summary>Bounds the fully expanded client value before consumers walk, compare, or re-encode it.</summary>
internal sealed class InboundMarshalGraph
{
    // Variable integers can be coerced to decimal text by MachoNet. Keep that work bounded too.
    internal const int MaxIntegerBytes = 256;

    private readonly HashSet<PyValue> _path = new(ReferenceEqualityComparer.Instance);
    private int _remainingValues = MarshalCodec.MaxDecodedAllocationUnits;
    private long _remainingBytes = MarshalCodec.MaxInflatedInboundBytes;

    public static void Validate(PyValue value) => new InboundMarshalGraph().Visit(value, 0);

    private void ChargeBytes(long count)
    {
        _remainingBytes -= count;
        if (_remainingBytes < 0)
            throw MarshalException.AllocationBudgetExceeded();
    }

    private void ChargeInteger(int count)
    {
        if (count > MaxIntegerBytes)
            throw MarshalException.OutOfRange("client variable-width integer is too large");
        ChargeBytes(count);
    }

    private void Visit(PyValue value, int depth)
    {
        if (depth >= MarshalCodec.MaxDepth)
            throw MarshalException.TooDeep();
        // Count each occurrence. A saved reference is cheap to decode but may be expanded by consumers.
        if (--_remainingValues < 0)
            throw MarshalException.AllocationBudgetExceeded();

        switch (value)
        {
            case PyNone or PyBool or PyInt or PyLong or PyReal:
                return;
            case PyBytes bytes:
                ChargeBytes(bytes.Value.Length);
                return;
            case PyBuffer buffer:
                ChargeBytes(buffer.Value.Length);
                return;
            case PyCPickled pickle:
                ChargeBytes(pickle.Value.Length);
                return;
            case PyBigUnsigned unsigned:
                ChargeInteger(unsigned.Bytes.Length);
                return;
            case PyBigInteger signed:
                ChargeInteger(signed.Value.GetByteCount());
                return;
            case PyStr text:
                ChargeBytes(2L * text.Value.Length);
                return;
            case PyWString text:
                ChargeBytes(2L * text.Value.Length);
                return;
            case PyToken token:
                ChargeBytes(2L * token.Value.Length);
                return;
            case PySubStream { Decoded: null } stream:
                ChargeBytes(stream.Raw.Length);
                return;
        }

        if (!_path.Add(value))
            throw MarshalException.SaveTable("cyclic client value");

        var next = depth + 1;
        switch (value)
        {
            case PyTuple tuple:
                VisitItems(tuple.Items, next);
                break;
            case PyList list:
                VisitItems(list.Items, next);
                break;
            case PyDict dict:
                VisitEntries(dict.Entries, next);
                break;
            case PyObject obj:
                Visit(obj.Name, next);
                Visit(obj.Args, next);
                break;
            case PyObjectEx obj:
                Visit(obj.Header, next);
                VisitItems(obj.List, next);
                VisitEntries(obj.Dict, next);
                break;
            case PySubStruct sub:
                Visit(sub.Value, next);
                break;
            case PySubStream { Decoded: { } decoded }:
                Visit(decoded, next);
                break;
            case PyChecksummed sum:
                Visit(sum.Value, next);
                break;
            case PyPackedRow row:
                ChargeBytes(row.Rle?.Length ?? 0);
                Visit(row.Header, next);
                VisitItems(row.Values, next);
                break;
            default:
                throw MarshalException.Unencodable(value.GetType().Name);
        }
        _path.Remove(value);
    }

    private void VisitItems(IReadOnlyList<PyValue> items, int depth)
    {
        for (var i = 0; i < items.Count; i++)
            Visit(items[i], depth);
    }

    private void VisitEntries(IReadOnlyList<KeyValuePair<PyValue, PyValue>> entries, int depth)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var (key, value) = entries[i];
            Visit(key, depth);
            Visit(value, depth);
        }
    }
}
