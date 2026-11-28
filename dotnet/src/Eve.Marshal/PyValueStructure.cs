namespace Eve.Marshal;

/// <summary>Structural operations on marshal records, including saved references.</summary>
internal static class PyValueStructure
{
    public static bool Equal(PyValue left, PyValue? right)
    {
        if (right is null) return false;
        if (ReferenceEquals(left, right)) return true;

        var parents = new Dictionary<PyValue, PyValue>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(PyValue Left, PyValue Right)>();
        pending.Push((left, right));
        while (pending.TryPop(out var pair))
        {
            var a = Find(pair.Left);
            var b = Find(pair.Right);
            if (ReferenceEquals(a, b)) continue;
            if (a.GetType() != b.GetType()) return false;
            if (!IsCompound(a))
            {
                if (!a.Equals(b)) return false;
                continue;
            }
            if (!SameShape(a, b)) return false;

            // Once two nodes are paired, their children supply all remaining
            // obligations. Merge the pairs so cycles of different lengths terminate.
            parents[b] = a;
            using var otherChildren = Children(b).GetEnumerator();
            foreach (var child in Children(a))
            {
                otherChildren.MoveNext();
                pending.Push((child, otherChildren.Current));
            }
        }
        return true;

        PyValue Find(PyValue value)
        {
            while (parents.TryGetValue(value, out var parent))
            {
                if (parents.TryGetValue(parent, out var grandparent))
                    parents[value] = grandparent;
                value = parent;
            }
            return value;
        }
    }

    public static int Hash(PyValue value)
    {
        var rootHash = LocalHash(value);
        if (!IsCompound(value)) return rootHash;

        var hashes = new Dictionary<PyValue, int?>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<HashFrame>();
        Push(value);
        while (pending.TryPeek(out var frame))
        {
            if (frame.Children.MoveNext())
            {
                var child = frame.Children.Current;
                if (!IsCompound(child))
                    frame.Hash.Add(LocalHash(child));
                else if (!hashes.TryGetValue(child, out var known))
                    Push(child);
                else if (known is { } hash)
                    frame.Hash.Add(hash);
                else
                    return HashCyclicPrefix(value);
                continue;
            }
            frame.Children.Dispose();
            pending.Pop();
            var result = frame.Hash.ToHashCode();
            hashes[frame.Value] = result;
            if (pending.TryPeek(out var parent))
                parent.Hash.Add(result);
            else
                return result;
        }
        return rootHash;

        void Push(PyValue node)
        {
            hashes.Add(node, null);
            pending.Push(new HashFrame(node));
        }
    }

    private static int HashCyclicPrefix(PyValue value)
    {
        // Equal cyclic values can have different reference identities and cycle
        // lengths. The same finite prefix of their unfolding hashes identically.
        const int sampleSize = 64;
        var hash = new HashCode();
        var localHashes = new Dictionary<PyValue, int>(ReferenceEqualityComparer.Instance);
        var pending = new Queue<PyValue>();
        pending.Enqueue(value);
        var scheduled = 1;
        while (pending.TryDequeue(out var node))
        {
            if (!localHashes.TryGetValue(node, out var local))
            {
                local = LocalHash(node);
                localHashes.Add(node, local);
            }
            hash.Add(local);
            if (scheduled == sampleSize)
                continue;
            foreach (var child in Children(node))
            {
                pending.Enqueue(child);
                if (++scheduled == sampleSize)
                    break;
            }
        }
        return hash.ToHashCode();
    }

    private sealed class HashFrame
    {
        public readonly PyValue Value;
        public readonly IEnumerator<PyValue> Children;
        public HashCode Hash;

        public HashFrame(PyValue value)
        {
            Value = value;
            Children = PyValueStructure.Children(value).GetEnumerator();
            Hash.Add(LocalHash(value));
        }
    }

    internal static bool IsCompound(PyValue value) => value is PyTuple or PyList or PyDict or PyObject
        or PyObjectEx or PySubStruct or PySubStream { Decoded: not null } or PyChecksummed or PyPackedRow;

    private static bool SameShape(PyValue left, PyValue right) => (left, right) switch
    {
        (PyTuple a, PyTuple b) => a.Items.Count == b.Items.Count,
        (PyList a, PyList b) => a.Items.Count == b.Items.Count,
        (PyDict a, PyDict b) => a.Entries.Count == b.Entries.Count,
        (PyObjectEx a, PyObjectEx b) => a.Kind == b.Kind && a.List.Count == b.List.Count
            && a.Dict.Count == b.Dict.Count,
        (PySubStream a, PySubStream b) => a.Decoded is not null && b.Decoded is not null,
        (PyChecksummed a, PyChecksummed b) => a.Checksum == b.Checksum,
        (PyPackedRow a, PyPackedRow b) => a.Values.Count == b.Values.Count
            && a.Descriptor.Columns.SequenceEqual(b.Descriptor.Columns),
        _ => true,
    };

    private static int LocalHash(PyValue value) => value switch
    {
        PyTuple t => HashCode.Combine(typeof(PyTuple), t.Items.Count),
        PyList l => HashCode.Combine(typeof(PyList), l.Items.Count),
        PyDict d => HashCode.Combine(typeof(PyDict), d.Entries.Count),
        PyObjectEx o => HashCode.Combine(typeof(PyObjectEx), o.Kind, o.List.Count, o.Dict.Count),
        PyChecksummed c => HashCode.Combine(typeof(PyChecksummed), c.Checksum),
        PyPackedRow r => HashCode.Combine(typeof(PyPackedRow), r.Values.Count, r.Descriptor.Columns.Count),
        PyObject or PySubStruct or PySubStream { Decoded: not null } => value.GetType().GetHashCode(),
        _ => value.GetHashCode(),
    };

    internal static IEnumerable<PyValue> Children(PyValue value)
    {
        switch (value)
        {
            case PyTuple tuple:
                foreach (var item in tuple.Items) yield return item;
                break;
            case PyList list:
                foreach (var item in list.Items) yield return item;
                break;
            case PyDict dict:
                foreach (var (key, item) in dict.Entries) { yield return key; yield return item; }
                break;
            case PyObject obj:
                yield return obj.Name;
                yield return obj.Args;
                break;
            case PyObjectEx obj:
                yield return obj.Header;
                foreach (var item in obj.List) yield return item;
                foreach (var (key, item) in obj.Dict) { yield return key; yield return item; }
                break;
            case PySubStruct sub:
                yield return sub.Value;
                break;
            case PySubStream { Decoded: { } decoded }:
                yield return decoded;
                break;
            case PyChecksummed sum:
                yield return sum.Value;
                break;
            case PyPackedRow row:
                yield return row.Header;
                foreach (var item in row.Values) yield return item;
                break;
        }
    }
}
