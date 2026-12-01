namespace Eve.Host.PublicGateway;

internal sealed class GatewayCdnAsset(string path, ReadOnlyMemory<byte> content)
{
    public const int ClientPort = 443;

    private readonly uint _crc = Crc32(content.Span);

    public string Path { get; } = path;
    public ReadOnlyMemory<byte> Content { get; } = content;

    public GatewayHandler Checkpoint(string responseType, string prereleaseTag = "", string buildTag = "") => (request, _) =>
    {
        var host = request.CdnHost;
        var hostType = Uri.CheckHostName(host);
        // It passes the URL authority verbatim to HTTPSConnection with an explicit port, so IPv6 brackets are not stripped.
        if (host is null || hostType == UriHostNameType.IPv6)
            // A mismatched Any makes the client treat the unavailable CDN as an unpack failure.
            return Task.FromResult(new GatewayAnswer(503, "CDN unavailable", request.TypeName, []));
        if (hostType == UriHostNameType.Unknown)
            return Task.FromResult(new GatewayAnswer(400, "request host is unavailable", responseType, []));

        // The FlatBuffer downloader connects to the checkpoint's host on HTTPS port 443.
        var url = new UriBuilder(Uri.UriSchemeHttps, host) { Path = Path }.Uri.AbsoluteUri;
        var version = new ProtoWriter();
        version.Uint(1, 1);
        version.String(4, prereleaseTag);
        version.String(5, buildTag);
        var checksum = new ProtoWriter();
        checksum.Uint(1, _crc);
        var checkpoint = new ProtoWriter();
        checkpoint.String(1, url);
        checkpoint.Message(2, version.ToArray());
        checkpoint.Message(3, checksum.ToArray());
        var payload = new ProtoWriter();
        payload.Message(1, checkpoint.ToArray());
        return Task.FromResult(new GatewayAnswer(200, "", responseType, payload.ToArray()));
    };

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
        }
        return ~crc;
    }
}
