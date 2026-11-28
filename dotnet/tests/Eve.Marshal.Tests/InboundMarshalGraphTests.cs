using System.Numerics;

namespace Eve.Marshal.Tests;

public sealed class InboundMarshalGraphTests
{
    [Fact]
    public void The_exact_client_decoder_preserves_the_root_and_refuses_trailing_bytes()
    {
        var value = new PyInt(42);
        var encoded = MarshalCodec.Encode(value);
        byte[] withTrailingByte = [.. encoded, 0];

        Assert.Equal(value, MarshalCodec.DecodeInboundExact(encoded));
        Assert.Equal(MarshalErrorKind.TrailingData,
            Assert.Throws<MarshalException>(() => MarshalCodec.DecodeInboundExact(withTrailingByte)).Kind);
    }

    [Fact]
    public void Packed_row_column_name_conversion_is_charged_before_materializing_text()
    {
        var name = new PyBytes(new byte[MarshalCodec.MaxDecodedAllocationUnits]);
        var column = PyTuple.Of(name, new PyInt(DbType.I4));
        var header = new PyObjectEx(ObjectExKind.Ex1,
            PyTuple.Of(new PyToken("blue.DBRowDescriptor"), PyTuple.Of(PyTuple.Of(column))), [], []);
        var row = new PyPackedRow(new Descriptor(header, [new PackedColumn("column", DbType.I4)]), [new PyInt(7)]);
        var encoded = MarshalCodec.Encode(row);

        Assert.Equal(MarshalErrorKind.AllocationBudgetExceeded,
            Assert.Throws<MarshalException>(() => MarshalCodec.DecodeInbound(encoded)).Kind);
    }

    [Fact]
    public void Bounded_encoding_accepts_the_exact_length_and_refuses_one_byte_less()
    {
        var value = new PyBuffer(new byte[300]);
        var expected = MarshalCodec.Encode(value);

        Assert.Equal(expected, MarshalCodec.Encode(value, expected.Length));
        Assert.Equal(MarshalErrorKind.EncodedSizeLimitExceeded,
            Assert.Throws<MarshalException>(() => MarshalCodec.Encode(value, expected.Length - 1)).Kind);
    }

    [Fact]
    public void Shared_values_are_allowed_when_their_expansion_fits()
    {
        var inner = PyTuple.Of(new PyInt(42));
        var shared = PyTuple.Of(inner, inner);

        InboundMarshalGraph.Validate(shared);

        Assert.Same(shared.Items[0], shared.Items[1]);
    }

    [Fact]
    public void Inbound_self_referencing_lists_keep_their_identity_when_reencoded()
    {
        var root = Assert.IsType<PyList>(
            MarshalCodec.DecodeInboundExact(Convert.FromHexString("7e0100000055011b0101000000")));
        Assert.Same(root, Assert.Single(root.Items));

        var roundTrip = Assert.IsType<PyList>(MarshalCodec.DecodeInboundExact(MarshalCodec.Encode(root)));
        Assert.Same(roundTrip, Assert.Single(roundTrip.Items));
    }

    [Fact]
    public void Saved_slots_follow_opcode_order_when_inner_cycles_are_referenced_first()
    {
        var outerItems = new PyValue[2];
        var innerItems = new PyValue[1];
        var outer = new PyList(outerItems);
        var inner = new PyList(innerItems);
        (outerItems[0], outerItems[1], innerItems[0]) = (inner, outer, inner);

        var decodedOuter = Assert.IsType<PyList>(MarshalCodec.DecodeInboundExact(MarshalCodec.Encode(outer)));
        var decodedInner = Assert.IsType<PyList>(decodedOuter.Items[0]);
        Assert.Same(decodedOuter, decodedOuter.Items[1]);
        Assert.Same(decodedInner, Assert.Single(decodedInner.Items));
    }

    [Fact]
    public void Back_edges_across_container_types_are_allowed_at_the_client_boundary()
    {
        var children = new List<PyValue>();
        var root = new PyList(children);
        children.Add(new PySubStruct(new PyChecksummed(0, root)));

        InboundMarshalGraph.Validate(root);
        Assert.Equal(MarshalErrorKind.Unencodable,
            Assert.Throws<MarshalException>(() => MarshalCodec.ValidateTreeProjection(root)).Kind);
    }

    [Fact]
    public void Depth_is_checked_after_following_shared_references()
    {
        PyValue value = PyNone.Instance;
        for (var i = 1; i < MarshalCodec.MaxDepth; i++)
            value = new PySubStruct(value);

        InboundMarshalGraph.Validate(value);
        var root = PyTuple.Of(((PySubStruct)value).Value, value);
        Assert.Equal(MarshalErrorKind.TooDeep,
            Assert.Throws<MarshalException>(() => InboundMarshalGraph.Validate(root)).Kind);
    }

    [Fact]
    public void A_cycle_does_not_hide_an_expanding_subgraph()
    {
        var children = new List<PyValue>();
        var root = new PyList(children);
        children.Add(root);
        PyValue shared = root;
        for (var i = 0; i < 24; i++)
            shared = PyTuple.Of(shared, shared);

        Assert.Equal(MarshalErrorKind.AllocationBudgetExceeded,
            Assert.Throws<MarshalException>(() => InboundMarshalGraph.Validate(shared)).Kind);
    }

    [Fact]
    public void Structural_equality_and_hashing_terminate_on_cyclic_objects()
    {
        var one = new PyObject(new PyToken("t"), PyNone.Instance);
        one.Complete(one);
        var two = new PyObject(new PyToken("t"), PyNone.Instance);
        var three = new PyObject(new PyToken("t"), two);
        two.Complete(three);

        Assert.True(PyValue.DeepEquals(one, two));
        Assert.Equal(one.GetHashCode(), two.GetHashCode());
        Assert.Contains(nameof(PyObject), one.ToString());
        Assert.False(PyValue.DeepEquals(one, new PyObject(new PyToken("different"), one)));
    }

    [Fact]
    public void Repeated_subtrees_count_toward_the_expansion_limit()
    {
        PyValue value = PyNone.Instance;
        for (var visits = 1; visits <= (MarshalCodec.MaxDecodedAllocationUnits - 1) / 2; visits = 1 + 2 * visits)
            value = PyTuple.Of(value, value);

        InboundMarshalGraph.Validate(value);
        var root = PyTuple.Of(value, value);
        Assert.Equal(MarshalErrorKind.AllocationBudgetExceeded,
            Assert.Throws<MarshalException>(() => InboundMarshalGraph.Validate(root)).Kind);
    }

    [Fact]
    public void Shared_buffer_bytes_count_for_every_occurrence()
    {
        var buffer = new PyBuffer(new byte[1 << 20]);
        var copies = MarshalCodec.MaxInflatedInboundBytes / buffer.Value.Length;

        InboundMarshalGraph.Validate(PyTuple.Of(Enumerable.Repeat<PyValue>(buffer, copies).ToArray()));
        var root = PyTuple.Of(Enumerable.Repeat<PyValue>(buffer, copies + 1).ToArray());
        Assert.Equal(MarshalErrorKind.AllocationBudgetExceeded,
            Assert.Throws<MarshalException>(() => InboundMarshalGraph.Validate(root)).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Variable_integer_width_is_bounded_at_the_client_boundary(bool signed)
    {
        var bytes = new byte[InboundMarshalGraph.MaxIntegerBytes + 1];
        bytes[^2] = 1;
        bytes[^1] = 1;

        PyValue Integer(byte[] magnitude) => signed
            ? new PyBigInteger(-new BigInteger(magnitude, isUnsigned: true))
            : new PyBigUnsigned(magnitude);

        InboundMarshalGraph.Validate(Integer(bytes[..^1]));
        Assert.Equal(MarshalErrorKind.OutOfRange,
            Assert.Throws<MarshalException>(() => InboundMarshalGraph.Validate(Integer(bytes))).Kind);
    }
}
