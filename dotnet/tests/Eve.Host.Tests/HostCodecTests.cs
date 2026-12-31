using System.Text.Json.Nodes;
using Eve.Marshal;
using Xunit.Abstractions;

namespace Eve.Host.Tests;

/// <summary>
/// Replays oracle/fixtures/hostlink/messages.json, the golden frames of docs/design/adr/0002 (the Rust front
/// replays the same file): every valid frame encodes to its bytes and decodes back, every invalid one is
/// refused for the stated reason.
/// </summary>
public class HostCodecTests(ITestOutputHelper output)
{
    private static readonly JsonObject Fixtures = (JsonObject)JsonNode.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "hostlink", "messages.json")))!;

    public static IEnumerable<object[]> Valid() => ((JsonArray)Fixtures["valid"]!).Select(c => new object[] { (string)c!["name"]! });

    public static IEnumerable<object[]> Invalid() => ((JsonArray)Fixtures["invalid"]!).Select(c => new object[] { (string)c!["name"]! });

    private static JsonObject Case(string section, string name) =>
        (JsonObject)((JsonArray)Fixtures[section]!).Single(c => (string)c!["name"]! == name)!;

    private static byte[] Hex(string text) => Convert.FromHexString(text);

    private static HostMessage MessageOf(JsonObject c)
    {
        uint U32(string field) => (uint)c[field]!.GetValue<long>();
        ulong U64(string field) => ulong.Parse((string)c[field]!, System.Globalization.CultureInfo.InvariantCulture);
        string Text(string field) => (string)c[field]!;
        return (string)c["kind"]! switch
        {
            "Hello" => new Hello((ushort)U32("version"), U32("nodeId")),
            "HelloAck" => new HelloAck((ushort)U32("version")),
            "AuthRequest" => new AuthRequest(U32("corr"),
                Text("credentialKind") switch
                {
                    "Password" => AuthCredentialKind.Password,
                    "Sso" => AuthCredentialKind.Sso,
                    var other => throw new InvalidOperationException(other),
                },
                Text("userName"), Hex(Text("passwordHash")), Text("ssoToken") is { Length: > 0 } token ? token : null,
                Text("language"), Text("address")),
            "AuthReply" => new AuthReply(U32("corr"), c["ok"]!.GetValue<bool>()
                ? new Accepted(U32("userId"), U64("role"), Text("countryCode"))
                : new Rejected(Text("reason"))),
            "SessionOpen" => new SessionOpen(U64("sessionId"), U64("clientId"), U32("userId"), U64("role"), Text("address"), Text("language"), Text("countryCode")),
            "SessionClose" => new SessionClose(U64("sessionId")),
            "Packet" => new Packet(U64("sessionId"), Hex(Text("payload"))),
            "Send" => new Send(U64("sessionId"), Hex(Text("payload"))),
            "Disconnect" => new Disconnect(U64("sessionId"), Text("reason")),
            "ClusterConfig" => new ClusterConfig(Hex(Text("payload"))),
            var other => throw new InvalidOperationException(other),
        };
    }

    /// <summary>Records compare byte-string members by reference; compare the wire form instead.</summary>
    private static void AssertSame(HostMessage expected, HostMessage actual)
    {
        Assert.Equal(expected.GetType(), actual.GetType());
        Assert.Equal(Convert.ToHexString(HostCodec.Encode(expected)), Convert.ToHexString(HostCodec.Encode(actual)));
    }

    [Fact]
    public void The_fixtures_cover_every_message_kind()
    {
        var kinds = ((JsonArray)Fixtures["valid"]!).Select(c => (string)c!["kind"]!).Distinct().Order().ToArray();
        Assert.Equal(["AuthReply", "AuthRequest", "ClusterConfig", "Disconnect", "Hello", "HelloAck", "Packet", "Send", "SessionClose", "SessionOpen"], kinds);
        Assert.True(((JsonArray)Fixtures["invalid"]!).Count >= 9);
    }

    [Theory]
    [MemberData(nameof(Valid))]
    public void A_valid_frame_encodes_to_its_bytes_and_decodes_back(string name)
    {
        var c = Case("valid", name);
        var expected = Hex((string)c["hex"]!);
        var message = MessageOf(c);

        Assert.Equal(Convert.ToHexString(expected), Convert.ToHexString(HostCodec.Encode(message)));
        AssertSame(message, HostCodec.Decode(expected.AsMemory(4)));
    }

    [Theory]
    [MemberData(nameof(Invalid))]
    public void An_invalid_frame_is_refused_for_its_reason(string name)
    {
        var c = Case("invalid", name);
        var raw = Hex((string)c["hex"]!);
        var error = Assert.Throws<HostLinkException>(() => HostCodec.Decode(raw.AsMemory(4)));
        var expected = (string)c["reason"]! switch
        {
            "empty" => HostLinkError.Empty,
            "unknown-kind" => HostLinkError.UnknownKind,
            "truncated" => HostLinkError.Truncated,
            "trailing" => HostLinkError.Trailing,
            "utf8" => HostLinkError.Utf8,
            "bad-status" => HostLinkError.BadStatus,
            "bad-credential-kind" => HostLinkError.BadCredentialKind,
            var other => throw new InvalidOperationException(other),
        };
        Assert.Equal(expected, error.Error);
    }

    [Fact]
    public void A_decoder_never_reads_past_the_payload_it_was_given()
    {
        for (var length = 0; length < 40; length++)
        {
            var payload = Enumerable.Range(0, length).Select(i => (byte)((i * 37) + 3)).ToArray();
            try
            {
                HostCodec.Decode(payload);
            }
            catch (HostLinkException)
            {
            }
        }
    }

    [Fact]
    public void Preparing_a_send_frame_avoids_the_intermediate_payload_and_preserves_the_marshal_limit()
    {
        const ulong session = 0x0102_0304_0506_0708UL;
        var savedList = MarshalCodec.DecodeExact(Convert.FromHexString("7e0100000055011b0101000000"));
        var packet = new PyTuple([new PyBuffer(new byte[256 * 1024]), savedList]);
        var payloadLength = MarshalCodec.Encode(packet).Length;

        byte[] EncodeWithCopy() => HostCodec.Encode(new Send(session, MarshalCodec.Encode(packet, payloadLength)));
        byte[] EncodeDirectly() => HostCodec.EncodeSendPacket(session, packet, payloadLength);
        var expected = EncodeWithCopy();
        Assert.Equal(expected, EncodeDirectly());

        static long MinimumAllocation(Func<byte[]> encode)
        {
            var least = long.MaxValue;
            for (var iteration = 0; iteration < 3; iteration++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                encode();
                least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            return least;
        }

        var old = MinimumAllocation(EncodeWithCopy);
        var current = MinimumAllocation(EncodeDirectly);
        output.WriteLine($"Managed allocation for one Send: {old:N0} -> {current:N0} bytes.");
        Assert.True(old - current >= payloadLength / 2);

        var decoded = Assert.IsType<Send>(HostCodec.Decode(EncodeDirectly().AsMemory(4)));
        Assert.Equal(session, decoded.SessionId);
        var items = Assert.IsType<PyTuple>(MarshalCodec.DecodeExact(decoded.Payload)).Items;
        var roundTrip = Assert.IsType<PyList>(items[1]);
        Assert.Same(roundTrip, Assert.Single(roundTrip.Items));
        var error = Assert.Throws<MarshalException>(
            () => HostCodec.EncodeSendPacket(session, packet, payloadLength - 1));
        Assert.Equal(MarshalErrorKind.EncodedSizeLimitExceeded, error.Kind);
    }

    [Fact]
    public async Task The_front_reuses_its_header_buffer_across_split_reads_and_preserves_the_handshake()
    {
        const int packetCount = 4096;
        var hello = HostCodec.Encode(new Hello(HostCodec.ProtocolVersion, 1));
        var packet = HostCodec.Encode(new Packet(1, new byte[] { 1, 2, 3 }));
        var input = new byte[hello.Length + packet.Length * packetCount];
        hello.CopyTo(input, 0);
        for (var index = 0; index < packetCount; index++)
            packet.CopyTo(input, hello.Length + packet.Length * index);

        using var stream = new SplitFrontStream(input, hello.Length, packet.Length);
        byte[] config = [1, 2];
        await using var front = new FrontConnection(stream, new HostOptions(),
            new Eve.Services.PacketDispatcher(new Eve.Services.ServiceRegistry(), () => 0),
            new Eve.Identity.InMemoryAccountDirectory(new Eve.Identity.AccountOptions()),
            () => config, new LoginAttemptLimiter());

        await front.RunAsync(CancellationToken.None);

        byte[] expected = [.. HostCodec.Encode(new HelloAck(HostCodec.ProtocolVersion)), .. HostCodec.Encode(new ClusterConfig(config))];
        Assert.Equal(expected, stream.Output.ToArray());
        Assert.Equal(packetCount + 2, stream.HeaderReads); // Hello, the packets and the clean EOF.
        output.WriteLine($"Header buffers for {stream.HeaderReads:N0} reads: {stream.HeaderBuffers.Count:N0}.");
        Assert.Single(stream.HeaderBuffers);
    }

    private sealed class SplitFrontStream(byte[] input, int helloSize, int packetSize) : MemoryStream(input, writable: false)
    {
        public MemoryStream Output { get; } = new();
        public int HeaderReads { get; private set; }
        public HashSet<byte[]> HeaderBuffers { get; } = new(ReferenceEqualityComparer.Instance);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0 || Position >= helloSize && (Position - helloSize) % packetSize == 0)
            {
                Assert.Equal(sizeof(uint), buffer.Length);
                HeaderReads++;
                Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray<byte>(buffer, out var segment));
                HeaderBuffers.Add(segment.Array!);
                return base.ReadAsync(buffer[..2], cancellationToken);
            }
            return base.ReadAsync(buffer, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Output.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing) Output.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void Text_longer_than_a_length_field_is_refused_when_encoding()
    {
        Assert.Throws<ArgumentException>(() => HostCodec.Encode(new Disconnect(1, new string('x', 70_000))));
    }
}
