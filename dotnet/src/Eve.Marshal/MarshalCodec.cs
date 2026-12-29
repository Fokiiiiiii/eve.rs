using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Eve.Marshal;

/// <summary>
/// EVE MachoNet marshal codec. Byte-compatible with the JS reference
/// (<c>server/src/network/tcp/utils/marshal.js</c>) and the Rust codec; compatibility is enforced by
/// the golden fixtures under <c>oracle/fixtures/marshal</c>, which the tests replay.
/// </summary>
public static class MarshalCodec
{
    /// <summary>
    /// Deepest nesting the codec accepts in either direction. The JS reference only stops at the
    /// engine's stack limit; a native decoder fed by a network peer needs an explicit bound.
    /// </summary>
    public const int MaxDepth = 256;

    /// <summary>Maximum decoded values and collection slots charged to one inbound marshal stream.</summary>
    public const int MaxDecodedAllocationUnits = 1_000_000;

    internal const int MaxInflatedInboundBytes = 64 << 20;

    /// <summary>
    /// Decodes a marshal stream, tolerating bytes after the root value: the same leniency as the JS
    /// reference's <c>marshalDecode</c>. Reads may not cross the payload boundary or enter the save
    /// table. Strings and buffers in the result are slices of <paramref name="input"/>: keep it alive
    /// and unchanged while using them.
    /// </summary>
    public static PyValue Decode(ReadOnlyMemory<byte> input) => MarshalDecoder.DecodeStream(input, false, 0);

    /// <summary>Decodes an inbound client stream, inflating Eve's zlib-wrapped packets when present.</summary>
    public static PyValue DecodeInbound(ReadOnlyMemory<byte> input)
    {
        if (input.IsEmpty || input.Span[0] != 0x78)
        {
            return DecodeClientValue(input, requireExactEnd: false);
        }

        using var source = MemoryMarshal.TryGetArray(input, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(input.ToArray(), writable: false);
        using var zlib = new ZLibStream(source, CompressionMode.Decompress);
        using var inflated = new MemoryStream();
        const int bufferSize = 81920;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            while (true)
            {
                var read = zlib.Read(buffer, 0, bufferSize);
                if (read == 0)
                {
                    break;
                }
                if (inflated.Length + read > MaxInflatedInboundBytes)
                {
                    throw new MarshalException(MarshalErrorKind.OutOfRange, "zlib inbound packet expands beyond 64 MiB");
                }
                inflated.Write(buffer, 0, read);
            }
        }
        catch (InvalidDataException)
        {
            throw new MarshalException(MarshalErrorKind.InvalidHeader, "invalid zlib-compressed inbound packet");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return DecodeClientValue(inflated.GetBuffer().AsMemory(0, (int)inflated.Length), requireExactEnd: false);
    }

    /// <summary>Decodes an already inflated client stream and requires it to be consumed exactly.</summary>
    public static PyValue DecodeInboundExact(ReadOnlyMemory<byte> input) =>
        DecodeClientValue(input, requireExactEnd: true);

    private static PyValue DecodeClientValue(ReadOnlyMemory<byte> input, bool requireExactEnd)
    {
        if (input.Length > MaxInflatedInboundBytes)
        {
            throw MarshalException.OutOfRange("inbound marshal stream is larger than 64 MiB");
        }
        var value = MarshalDecoder.DecodeStream(input, requireExactEnd, 0);
        InboundMarshalGraph.Validate(value);
        return value;
    }

    /// <summary>Decodes a marshal stream and requires that it is consumed exactly.</summary>
    public static PyValue DecodeExact(ReadOnlyMemory<byte> input) => MarshalDecoder.DecodeStream(input, true, 0);

    /// <summary>Checks that an inbound graph can be expanded into a bounded tree, for formats such as JSON.</summary>
    public static void ValidateTreeProjection(PyValue value) => InboundMarshalGraph.ValidateTreeProjection(value);

    /// <summary>
    /// Encodes <paramref name="value"/> as a marshal stream: the 0x7E magic, a save count, the value and
    /// any saved references. This is the payload of a packet, without the length prefix.
    /// </summary>
    public static byte[] Encode(PyValue value) => Encode(value, int.MaxValue);

    /// <summary>Encodes a marshal value within the given byte limit, including its header and save table.</summary>
    public static byte[] Encode(PyValue value, int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        using var buffer = new ByteBuffer(maxLength: maxBytes);
        EncodeInto(value, buffer);
        return buffer.ToArray();
    }

    /// <summary>Encodes <paramref name="value"/> and prefixes the 4-byte little-endian payload length.</summary>
    public static byte[] EncodePacket(PyValue value) => EncodePacket(value, ReadOnlySpan<byte>.Empty, int.MaxValue);

    /// <summary>Encodes a length-prefixed frame with a prefix before the marshal stream. The byte limit applies to the marshal stream.</summary>
    public static byte[] EncodePacket(PyValue value, ReadOnlySpan<byte> prefix, int maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var maxLength = (int)Math.Min(int.MaxValue, sizeof(uint) + (long)prefix.Length + maxBytes);
        using var buffer = new ByteBuffer(maxLength: maxLength);
        buffer.WriteUInt32(0);
        buffer.Write(prefix);
        EncodeInto(value, buffer);
        buffer.SetUInt32(0, (uint)(buffer.Length - sizeof(uint)));
        return buffer.ToArray();
    }

    private static void EncodeInto(PyValue value, ByteBuffer buffer)
    {
        buffer.Write(Wire.Header);
        buffer.WriteUInt32(0);
        var encoder = new MarshalEncoder(buffer);
        encoder.Value(value);
        encoder.Complete();
    }

    /// <summary>
    /// Splits a <c>[u32 length][payload]</c> frame off the front of <paramref name="input"/>.
    /// Returns false when <paramref name="input"/> does not yet hold a whole frame.
    /// </summary>
    public static bool TrySplitPacket(ReadOnlyMemory<byte> input, out ReadOnlyMemory<byte> payload, out ReadOnlyMemory<byte> rest)
    {
        payload = default;
        rest = input;
        if (input.Length < 4)
        {
            return false;
        }
        var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(input.Span);
        if (input.Length - 4L < length)
        {
            return false;
        }
        payload = input.Slice(4, (int)length);
        rest = input[(4 + (int)length)..];
        return true;
    }

    /// <summary>Compresses a packed row's fixed-width block (see <see cref="PyPackedRow"/>).</summary>
    public static byte[] CompressRle(ReadOnlySpan<byte> input) => PackedRowCodec.CompressRle(input);

    /// <summary>The inverse of <see cref="CompressRle"/>, producing exactly <paramref name="expected"/> bytes.</summary>
    public static byte[] DecompressRle(ReadOnlySpan<byte> input, int expected) => PackedRowCodec.DecompressRle(input, expected);
}
