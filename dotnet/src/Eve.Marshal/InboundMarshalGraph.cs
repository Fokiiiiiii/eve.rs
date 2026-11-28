namespace Eve.Marshal;

/// <summary>Bounds the fully expanded client value before consumers walk, compare, or re-encode it.</summary>
internal sealed class InboundMarshalGraph(bool allowReferences = true)
{
    // Variable integers can be coerced to decimal text by MachoNet. Keep that work bounded too.
    internal const int MaxIntegerBytes = 256;

    private readonly record struct Cost(int Height, int Values, long Bytes);
    private static readonly Cost Reference = new(1, 1, 0);
    private readonly Dictionary<PyValue, Cost?> _costs = new(ReferenceEqualityComparer.Instance);

    public static void Validate(PyValue value) => new InboundMarshalGraph().Visit(value, 0);

    public static void ValidateTreeProjection(PyValue value) => new InboundMarshalGraph(allowReferences: false).Visit(value, 0);

    private static int IntegerBytes(int count)
    {
        if (count > MaxIntegerBytes)
            throw MarshalException.OutOfRange("client variable-width integer is too large");
        return count;
    }

    private Cost Visit(PyValue value, int depth)
    {
        if (depth >= MarshalCodec.MaxDepth)
            throw MarshalException.TooDeep();
        if (_costs.TryGetValue(value, out var previous))
        {
            if (previous is null && !allowReferences)
                throw MarshalException.Unencodable("a tree projection cannot represent a cyclic marshal value");
            // An edge back to an active node is a saved reference. Completed
            // nodes contribute their cached expansion at every incoming edge.
            var cost = previous ?? Reference;
            if (depth + cost.Height > MarshalCodec.MaxDepth)
                throw MarshalException.TooDeep();
            return cost;
        }

        _costs.Add(value, null);
        var height = 1;
        var values = 1;
        var bytes = value switch
        {
            PyBytes b => b.Value.Length,
            PyBuffer b => b.Value.Length,
            PyCPickled p => p.Value.Length,
            PyBigUnsigned u => IntegerBytes(u.Bytes.Length),
            PyBigInteger i => IntegerBytes(i.Value.GetByteCount()),
            PyStr s => 2L * s.Value.Length,
            PyWString s => 2L * s.Value.Length,
            PyToken t => 2L * t.Value.Length,
            PySubStream { Decoded: null } stream => stream.Raw.Length,
            PyPackedRow row => row.Rle?.Length ?? 0,
            PyNone or PyBool or PyInt or PyLong or PyReal => 0L,
            _ when PyValueStructure.IsCompound(value) => 0L,
            _ => throw MarshalException.Unencodable(value.GetType().Name),
        };
        CheckBudget();

        void CheckBudget()
        {
            if (values > MarshalCodec.MaxDecodedAllocationUnits || bytes > MarshalCodec.MaxInflatedInboundBytes)
                throw MarshalException.AllocationBudgetExceeded();
        }

        void Add(PyValue child)
        {
            var cost = Visit(child, depth + 1);
            height = Math.Max(height, cost.Height + 1);
            values += cost.Values;
            bytes += cost.Bytes;
            CheckBudget();
        }

        if (PyValueStructure.IsCompound(value))
            foreach (var child in PyValueStructure.Children(value))
                Add(child);
        var result = new Cost(height, values, bytes);
        _costs[value] = result;
        return result;
    }
}
